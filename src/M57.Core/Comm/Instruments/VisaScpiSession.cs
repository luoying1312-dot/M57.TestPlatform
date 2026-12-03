using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace M57.Core.Comm.Instruments;

/// <summary>通过 VISA 消息会话执行 SCPI。一次事务持有设备锁，直到读完应答或驱动返回错误。</summary>
internal sealed class VisaScpiSession : IScpiSession
{
    private const int TimeoutMs = 5000;
    // 同一进程内多个独立 VisaScpiSession 实例访问同一底层 VISA 资源（如 "Power"）时必须串行化，
    // 并复用底层原生句柄，避免高频 viOpen/viClose 导致 USB-TMC 驱动假死或独占锁泄露。
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> NativeResourceGates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, IVisaMessageSession> NativePersistentSessions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> NativeReplyUncertain = new(StringComparer.OrdinalIgnoreCase);
    private static long _nativePoolGeneration;

    private readonly string _resourceName;
    private readonly string _resourceKey;
    private readonly Func<string, int, IVisaMessageSession> _open;
    private readonly bool _useNativePool;
    private readonly bool _allowClearRecovery;
    private readonly SemaphoreSlim _operations;
    private bool _replyUncertain;
    private int _disposed;

    public VisaScpiSession(string resourceName, Func<string, int, IVisaMessageSession>? open = null, bool? allowClearRecovery = null)
    {
        _resourceName = resourceName;
        _resourceKey = resourceName.Trim();
        _open = open ?? NativeVisaMessageSession.Open;
        _useNativePool = open is null && _resourceKey.Length > 0;
        _allowClearRecovery = allowClearRecovery ?? (open is null);
        _operations = _useNativePool
            ? NativeResourceGates.GetOrAdd(_resourceKey, static _ => new SemaphoreSlim(1, 1))
            : new SemaphoreSlim(1, 1);
    }

    /// <summary>关闭并释放所有池化的原生 VISA 会话（应用退出或重置仪表连接时调用）。</summary>
    public static void CloseAllNativeSessions()
    {
        Interlocked.Increment(ref _nativePoolGeneration);
        foreach (var key in NativePersistentSessions.Keys.ToArray())
        {
            if (NativePersistentSessions.TryRemove(key, out var session))
            {
                try { session.Dispose(); } catch { }
            }
            NativeReplyUncertain.TryRemove(key, out _);
        }
    }

    private bool IsReplyUncertain() =>
        _useNativePool ? NativeReplyUncertain.GetValueOrDefault(_resourceKey) : _replyUncertain;

    private void SetReplyUncertain(bool uncertain)
    {
        if (_useNativePool) NativeReplyUncertain[_resourceKey] = uncertain;
        else _replyUncertain = uncertain;
    }

    public Task WriteAsync(string command, CancellationToken ct = default) => ExecuteAsync(command, query: false, ct);

    public async Task<string> QueryAsync(string command, CancellationToken ct = default) =>
        await ExecuteAsync(command, query: true, ct).ConfigureAwait(false)
        ?? throw new IOException($"VISA resource '{_resourceName}' returned no response");

    private async Task<string?> ExecuteAsync(string command, bool query, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_resourceName.Length == 0)
            throw new InvalidOperationException("A VISA resource name or NI-MAX alias is required after VISA:");
        if (string.IsNullOrWhiteSpace(command) || command.Any(c => !char.IsAscii(c)))
            throw new ArgumentException("A nonempty ASCII SCPI command is required", nameof(command));
        await _operations.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (query && IsReplyUncertain() && !_allowClearRecovery)
                throw new IOException($"VISA resource '{_resourceName}' has an incomplete previous response. Check the instrument before reconnecting.");
            // 即使底层 visa32.dll 原生调用在驱动内部挂起，也不能让 Task.Run 永久阻塞或锁死 _operations；
            // 硬超时不直接链接 ct，以保持“取消时先在事务超时内排干已发出查询的响应”这一既定语义。
            using var hardTimeoutCts = new CancellationTokenSource(TimeoutMs + 2000);
            try
            {
                return await Task.Run(() => Exchange(command, query, ct), ct)
                    .WaitAsync(hardTimeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (hardTimeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                if (_useNativePool) NativePersistentSessions.TryRemove(_resourceKey, out _);
                if (query) SetReplyUncertain(true);
                throw new TimeoutException($"VISA resource '{_resourceName}' did not respond within {TimeoutMs + 2000} ms");
            }
            catch (OperationCanceledException) when (hardTimeoutCts.IsCancellationRequested && ct.IsCancellationRequested)
            {
                if (_useNativePool) NativePersistentSessions.TryRemove(_resourceKey, out _);
                if (query) SetReplyUncertain(true);
                throw new OperationCanceledException(ct);
            }
        }
        finally
        {
            _operations.Release();
        }
    }

    private string? Exchange(string command, bool query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var poolGeneration = Volatile.Read(ref _nativePoolGeneration);
        var clock = Stopwatch.StartNew();
        var replyPending = false;
        IVisaMessageSession? session = null;
        var borrowedFromPool = false;
        var keepPooled = false;
        try
        {
            if (_useNativePool && NativePersistentSessions.TryRemove(_resourceKey, out var cached))
            {
                session = cached;
                borrowedFromPool = true;
            }
            else
            {
                session = _open(_resourceName, RemainingMilliseconds(clock));
            }
            ct.ThrowIfCancellationRequested();
            if (query && IsReplyUncertain())
            {
                if (!session.TryClear(RemainingMilliseconds(clock)))
                    throw new IOException($"VISA resource '{_resourceName}' has an incomplete previous response. Check the instrument before reconnecting.");
                SetReplyUncertain(false);
            }
            var writeTimeout = RemainingMilliseconds(clock);
            replyPending = query;
            session.Write(command, writeTimeout);
            // 取消时仍在本次事务内读尽已发出的查询响应，后续调用不能拿到迟到数据。
            var response = query ? session.Read(RemainingMilliseconds(clock)) : null;
            replyPending = false;
            keepPooled = _useNativePool;
            ct.ThrowIfCancellationRequested();
            RemainingMilliseconds(clock);
            return response;
        }
        catch (TimeoutException) when (ct.IsCancellationRequested)
        {
            keepPooled = false;
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch
        {
            keepPooled = false;
            // 若复用旧句柄失败且尚未进入待读态，关闭旧句柄后按新句柄自动重试一次（恢复设备断连/休眠）。
            if (borrowedFromPool && !replyPending && !ct.IsCancellationRequested && session is not null)
            {
                try { session.Dispose(); } catch { }
                session = null;
                borrowedFromPool = false;
                return ExchangeFreshNative(command, query, clock, ct);
            }
            throw;
        }
        finally
        {
            if (replyPending) SetReplyUncertain(true);
            if (session is not null)
            {
                if (keepPooled && Volatile.Read(ref _nativePoolGeneration) == poolGeneration)
                {
                    if (!NativePersistentSessions.TryAdd(_resourceKey, session))
                    {
                        try { session.Dispose(); } catch { }
                    }
                }
                else
                {
                    try { session.Dispose(); } catch { }
                }
            }
        }
    }

    private string? ExchangeFreshNative(string command, bool query, Stopwatch clock, CancellationToken ct)
    {
        var poolGeneration = Volatile.Read(ref _nativePoolGeneration);
        var replyPending = false;
        var session = _open(_resourceName, RemainingMilliseconds(clock));
        var keepPooled = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (query && IsReplyUncertain())
            {
                if (!session.TryClear(RemainingMilliseconds(clock)))
                    throw new IOException($"VISA resource '{_resourceName}' has an incomplete previous response. Check the instrument before reconnecting.");
                SetReplyUncertain(false);
            }
            var writeTimeout = RemainingMilliseconds(clock);
            replyPending = query;
            session.Write(command, writeTimeout);
            var response = query ? session.Read(RemainingMilliseconds(clock)) : null;
            replyPending = false;
            keepPooled = _useNativePool;
            ct.ThrowIfCancellationRequested();
            RemainingMilliseconds(clock);
            return response;
        }
        catch (TimeoutException) when (ct.IsCancellationRequested)
        {
            keepPooled = false;
            ct.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            if (replyPending) SetReplyUncertain(true);
            if (keepPooled && Volatile.Read(ref _nativePoolGeneration) == poolGeneration)
            {
                if (!NativePersistentSessions.TryAdd(_resourceKey, session))
                {
                    try { session.Dispose(); } catch { }
                }
            }
            else
            {
                try { session.Dispose(); } catch { }
            }
        }
    }

    private int RemainingMilliseconds(Stopwatch clock)
    {
        var remaining = TimeoutMs - clock.ElapsedMilliseconds;
        return remaining > 0
            ? (int)remaining
            : throw new TimeoutException($"VISA resource '{_resourceName}' did not complete the command in {TimeoutMs} ms");
    }

    public void Dispose()
    {
        // 原生句柄归当前事务，不能在驱动还在读写时从另一线程关闭。
        Interlocked.Exchange(ref _disposed, 1);
    }
}

internal interface IVisaMessageSession : IDisposable
{
    void Write(string command, int timeoutMs);
    string Read(int timeoutMs);
    /// <summary>尝试通过设备清理（如 viClear）丢弃未读完的迟到应答缓冲；不支持或失败返回 false。</summary>
    bool TryClear(int timeoutMs) => false;
}

/// <summary>原生 VISA C 会话。沿用 FigKey 的消息读写方式，句柄和数据布局按本机 VISA SDK 定义。</summary>
internal sealed class NativeVisaMessageSession : IVisaMessageSession
{
    private const int SuccessMaxCount = 0x3FFF0006;
    private const int SuccessDeviceNotPresent = 0x3FFF007D;
    private const int ErrorTimeout = unchecked((int)0xBFFF0015);
    private const int ErrorLibraryNotFound = unchecked((int)0xBFFF009E);
    // 使用 VI_NO_LOCK (0)：进程内同资源并发已由 NativeResourceGates 串行化，
    // 避免 NI-VISA 独占锁在驱动超时/线程取消时永久残留锁死整机 USB-TMC 资源。
    private const uint NoLock = 0;
    private const uint TermCharacter = 0x3FFF0018;
    private const uint TimeoutValue = 0x3FFF001A;
    private const uint TermCharacterEnabled = 0x3FFF0038;
    private const int MaxResponseBytes = 64 * 1024;

    private readonly string _resourceName;
    private uint _manager;
    private uint _session;

    private NativeVisaMessageSession(string resourceName) => _resourceName = resourceName;

    public static IReadOnlyList<string> FindVisaResources(string pattern = "?*INSTR")
    {
        var expr = string.IsNullOrWhiteSpace(pattern) ? "?*INSTR" : pattern.Trim();
        var list = new List<string>();
        uint manager = 0;
        uint findList = 0;
        try
        {
            if (Native.viOpenDefaultRM(out manager) < 0 || manager == 0)
                return list;

            var buf = new byte[512];
            if (Native.viFindRsrc(manager, expr, out findList, out var count, buf) < 0 || count == 0)
                return list;

            AddResourceBuffer(list, buf);
            for (uint i = 1; i < count; i++)
            {
                Array.Clear(buf, 0, buf.Length);
                if (Native.viFindNext(findList, buf) < 0)
                    break;
                AddResourceBuffer(list, buf);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return Array.Empty<string>();
        }
        finally
        {
            if (findList != 0)
                try { _ = Native.viClose(findList); } catch { }
            if (manager != 0)
                try { _ = Native.viClose(manager); } catch { }
        }
        return list;
    }

    private static void AddResourceBuffer(List<string> list, byte[] buf)
    {
        var len = Array.IndexOf(buf, (byte)0);
        if (len < 0) len = buf.Length;
        var text = System.Text.Encoding.ASCII.GetString(buf, 0, len).Trim();
        if (text.Length > 0 && !list.Contains(text, StringComparer.OrdinalIgnoreCase))
            list.Add(text);
    }

    public static NativeVisaMessageSession Open(string resourceName, int timeoutMs)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The native VISA driver requires Windows");

        var result = new NativeVisaMessageSession(resourceName);
        try
        {
            var clock = Stopwatch.StartNew();
            result.Check(Native.viOpenDefaultRM(out var manager), "open the resource manager");
            result._manager = manager;
            var openTimeout = Math.Min(timeoutMs - clock.ElapsedMilliseconds, 3000);
            if (openTimeout <= 0) throw new TimeoutException($"Opening VISA resource '{resourceName}' timed out");
            var status = Native.viOpen(manager, resourceName, NoLock, (uint)openTimeout, out var session);
            result.Check(status, "open the resource");
            result._session = session;
            if (status == SuccessDeviceNotPresent)
                throw new IOException($"VISA resource '{resourceName}' opened but the instrument did not respond");
            result.Check(Native.viSetAttribute(session, TermCharacter, (nuint)'\n'), "set the response terminator");
            result.Check(Native.viSetAttribute(session, TermCharacterEnabled, 1), "enable the response terminator");
            return result;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            result.Dispose();
            throw new IOException("VISA runtime is unavailable. Install a VISA implementation such as NI-VISA that matches the application bitness.", error);
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    public void Write(string command, int timeoutMs)
    {
        SetTimeout(timeoutMs);
        var bytes = Encoding.ASCII.GetBytes(command.TrimEnd('\r', '\n') + "\n");
        Check(Native.viWrite(_session, bytes, (uint)bytes.Length, out var written), "write the command");
        if (written != bytes.Length)
            throw new IOException($"VISA resource '{_resourceName}' wrote {written} of {bytes.Length} command bytes");
    }

    public string Read(int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        var buffer = new byte[4096];
        using var response = new MemoryStream();
        while (true)
        {
            var remaining = timeoutMs - clock.ElapsedMilliseconds;
            if (remaining <= 0) throw new TimeoutException($"Reading VISA resource '{_resourceName}' timed out");
            SetTimeout((int)remaining);
            var status = Native.viRead(_session, buffer, (uint)buffer.Length, out var count);
            Check(status, "read the response");
            if (count > buffer.Length || response.Length + count > MaxResponseBytes)
                throw new IOException($"VISA resource '{_resourceName}' returned an oversized response");
            response.Write(buffer, 0, (int)count);
            if (status != SuccessMaxCount) break;
            if (count == 0) throw new IOException($"VISA resource '{_resourceName}' returned an incomplete response");
        }
        var text = Encoding.ASCII.GetString(response.GetBuffer(), 0, (int)response.Length).Trim();
        return text.Length > 0 ? text : throw new IOException($"VISA resource '{_resourceName}' returned an empty response");
    }

    public bool TryClear(int timeoutMs)
    {
        if (_session == 0) return false;
        try
        {
            SetTimeout(timeoutMs);
            return Native.viClear(_session) >= 0;
        }
        catch
        {
            return false;
        }
    }

    private void SetTimeout(int timeoutMs) =>
        Check(Native.viSetAttribute(_session, TimeoutValue, (nuint)timeoutMs), "set the I/O timeout");

    private void Check(int status, string action)
    {
        if (status >= 0) return;
        var message = $"VISA resource '{_resourceName}' could not {action} (0x{status:X8})";
        if (status == ErrorTimeout) throw new TimeoutException(message);
        if (status == ErrorLibraryNotFound)
            message += ". Install a VISA vendor runtime such as NI-VISA";
        throw new IOException(message);
    }

    public void Dispose()
    {
        if (_session != 0)
        {
            Native.viClose(_session);
            _session = 0;
        }
        if (_manager != 0)
        {
            Native.viClose(_manager);
            _manager = 0;
        }
    }

    private static class Native
    {
        private const string Library = "visa32.dll";

        [DllImport(Library, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int viOpenDefaultRM(out uint manager);

        [DllImport(Library, ExactSpelling = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int viOpen(uint manager, string resource, uint accessMode, uint openTimeout, out uint session);

        [DllImport(Library, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int viClose(uint visaObject);

        [DllImport(Library, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int viClear(uint session);

        [DllImport(Library, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int viSetAttribute(uint visaObject, uint attribute, nuint value);

        [DllImport(Library, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int viWrite(uint session, [In] byte[] buffer, uint count, out uint written);

        [DllImport(Library, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int viRead(uint session, [Out] byte[] buffer, uint count, out uint received);

        [DllImport(Library, ExactSpelling = true, CharSet = CharSet.Ansi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int viFindRsrc(uint session, string expression, out uint findList, out uint returnCount, [Out] byte[] desc);

        [DllImport(Library, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int viFindNext(uint findList, [Out] byte[] desc);
    }
}
