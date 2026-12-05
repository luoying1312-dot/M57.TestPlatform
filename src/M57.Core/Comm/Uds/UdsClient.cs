using System.Diagnostics;
using M57.Core.Comm.Can;
using M57.Core.Models;

namespace M57.Core.Comm.Uds;

/// <summary>UDS 传输层抽象：DoIP（ISO 13400-2）与 DoCAN（ISO 15765-2）共用。</summary>
public interface IUdsTransport : IAsyncDisposable
{
    string Name { get; }
    bool IsConnected { get; }
    event Action<bool>? ConnectionChanged;
    /// <summary>发送一条 UDS 请求。</summary>
    Task SendAsync(byte[] uds, bool functional, CancellationToken ct);
    /// <summary>接收一条 UDS 响应；超时抛出 <see cref="TimeoutException"/>。</summary>
    Task<byte[]> ReceiveAsync(int timeoutMs, CancellationToken ct);
    /// <summary>丢弃尚未读取的历史响应。</summary>
    void DiscardPending();
    /// <summary>传输层内部是否已自动处理 NRC 0x78（Response Pending）并等待最终响应。</summary>
    bool HandlesResponsePendingInternally => false;
}

/// <summary>UDS 否定响应。</summary>
public sealed class UdsNegativeResponseException : Exception
{
    public byte ServiceId { get; }
    public byte Nrc { get; }

    public UdsNegativeResponseException(byte sid, byte nrc)
        : base($"Negative response 7F {sid:X2} {nrc:X2} ({Describe(nrc)})")
    {
        ServiceId = sid;
        Nrc = nrc;
    }

    public static string Describe(byte nrc) => nrc switch
    {
        0x10 => "generalReject",
        0x11 => "serviceNotSupported",
        0x12 => "subFunctionNotSupported",
        0x13 => "incorrectMessageLengthOrInvalidFormat",
        0x14 => "responseTooLong",
        0x21 => "busyRepeatRequest",
        0x22 => "conditionsNotCorrect",
        0x24 => "requestSequenceError",
        0x31 => "requestOutOfRange",
        0x33 => "securityAccessDenied",
        0x35 => "invalidKey",
        0x36 => "exceededNumberOfAttempts",
        0x37 => "requiredTimeDelayNotExpired",
        0x70 => "uploadDownloadNotAccepted",
        0x71 => "transferDataSuspended",
        0x72 => "generalProgrammingFailure",
        0x73 => "wrongBlockSequenceCounter",
        0x78 => "responsePending",
        0x7E => "subFunctionNotSupportedInActiveSession",
        0x7F => "serviceNotSupportedInActiveSession",
        // 项目自定义 NRC（诊断调查表 UDS Services 页备注）
        0x01 => "No reply from Adata (6 s timeout)",
        0x02 => "Adata received no IPC reply (5 s timeout)",
        0x03 => "Could not initialize the DoIP MOS handle",
        0x04 => "Adata MOS is not Ready",
        0x05 => "Invalid data format in the Adata reply",
        0x06 => "Invalid positive response format",
        _ => "Unknown NRC",
    };
}

/// <summary>DTC 记录（3 字节故障码 + 状态字节）。</summary>
public sealed record DtcRecord(int Code, byte Status)
{
    public string Hex => Code.ToString("X6");
}

/// <summary>UDS 客户端（ISO 14229-1）：串行化请求、处理 NRC 0x78、TesterPresent 保活。</summary>
public sealed class UdsClient : IAsyncDisposable
{
    private readonly IUdsTransport _transport;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly object _tpSync = new();
    private CancellationTokenSource? _tpCts;
    private Task? _tpTask;
    private bool _disposed;

    public const int DefaultP2StarClientMs = 6000;

    public int P2ClientMs { get; set; } = 2000;
    public int P2StarClientMs { get; set; } = DefaultP2StarClientMs;
    public int TesterPresentIntervalMs { get; set; } = 2000;
    public IUdsTransport Transport => _transport;
    public bool IsConnected => _transport.IsConnected;
    /// <summary>
    /// 最近一次确认的诊断会话。经本客户端发出的 0x10 / 0x11 请求（包括脚本步骤直接发的）都会更新它；
    /// 没有收到肯定响应、或链路断开后为 <see cref="UnknownSession"/>。
    /// </summary>
    public byte CurrentSession { get; private set; } = 0x01;
    /// <summary>安全访问已解锁。会话切换、ECU 复位和链路断开后都回到 false。</summary>
    public bool Unlocked { get; private set; }

    /// <summary>会话状态未知（请求未得到确认或链路断开）。</summary>
    public const byte UnknownSession = 0x00;

    /// <summary>每次请求/响应完成后触发（含失败），用于日志。</summary>
    public event Action<RawExchange>? Exchanged;

    public UdsClient(IUdsTransport transport)
    {
        _transport = transport;
        _transport.ConnectionChanged += OnTransportConnectionChanged;
    }

    /// <summary>一次请求的总体截止：连续收到 NRC 0x78 时按 P2* 续期，但不超过这个时间。</summary>
    public static int MaxRequestDurationMs(int p2StarClientMs) =>
        (int)Math.Max(p2StarClientMs * 6.0, 30_000.0);

    private void OnTransportConnectionChanged(bool connected)
    {
        // 链路断开时 ECU 端的诊断会话也随之结束（DoIP 断开 TCP 即回默认会话），缓存的状态作废
        if (connected) return;
        CurrentSession = UnknownSession;
        Unlocked = false;
    }

    /// <summary>会话控制和 ECU 复位都会让 ECU 重新上锁；在拿到肯定响应前会话按未知处理。</summary>
    private void BeforeRequest(byte[] request)
    {
        if (request[0] is not (0x10 or 0x11)) return;
        Unlocked = false;
        CurrentSession = UnknownSession;
    }

    private void OnPositiveResponse(byte[] request)
    {
        switch (request[0])
        {
            case 0x10 when request.Length >= 2:
                CurrentSession = (byte)(request[1] & 0x7F);
                break;
            case 0x11:
                CurrentSession = 0x01;      // 复位后回到默认会话
                break;
        }
    }

    public static string Hex(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return "";
        return string.Create(data.Length * 3 - 1, data.ToArray(), static (chars, bytes) =>
        {
            const string hex = "0123456789ABCDEF";
            for (var i = 0; i < bytes.Length; i++)
            {
                if (i > 0) chars[i * 3 - 1] = ' ';
                var b = bytes[i];
                chars[i * 3] = hex[b >> 4];
                chars[i * 3 + 1] = hex[b & 0x0F];
            }
        });
    }

    public static byte[] ParseHex(string text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<byte>();
        Span<char> buffer = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        var len = 0;
        foreach (var ch in text)
        {
            if (Uri.IsHexDigit(ch)) buffer[len++] = ch;
        }
        return Convert.FromHexString(buffer[..len]);
    }

    /// <summary>发送请求并返回肯定响应（含响应 SID）。否定响应抛出 <see cref="UdsNegativeResponseException"/>。</summary>
    public async Task<byte[]> RequestAsync(byte[] request, CancellationToken ct = default, IList<RawExchange>? trace = null)
    {
        if (request.Length == 0) throw new ArgumentException("Empty request", nameof(request));
        var ex = new RawExchange { Channel = _transport.Name, Request = Hex(request), Time = DateTime.Now };
        var sw = Stopwatch.StartNew();
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_transport.IsConnected) throw new InvalidOperationException("ECU diagnostic channel is disconnected");
            _transport.DiscardPending();
            BeforeRequest(request);
            await _transport.SendAsync(request, false, ct).ConfigureAwait(false);

            // 使用总体截止保护，防止总线干扰帧或连续 NRC 0x78 无限延期。
            // 若底层原生库已在库内吸收 NRC 0x78 并等待最终响应，首轮窗口需覆盖 P2* 以免在 2 s 假超时。
            var windowMs = _transport.HandlesResponsePendingInternally
                ? Math.Max(P2ClientMs, P2StarClientMs)
                : P2ClientMs;
            var windowDeadlineMs = sw.Elapsed.TotalMilliseconds + windowMs;
            var hardDeadlineMs = sw.Elapsed.TotalMilliseconds + MaxRequestDurationMs(P2StarClientMs);
            while (true)
            {
                var elapsed = sw.Elapsed.TotalMilliseconds;
                var remainingMs = (int)Math.Ceiling(Math.Min(windowDeadlineMs, hardDeadlineMs) - elapsed);
                if (remainingMs <= 0) throw new TimeoutException();
                var resp = await _transport.ReceiveAsync(remainingMs, ct).ConfigureAwait(false);
                if (resp.Length >= 3 && resp[0] == 0x7F)
                {
                    if (resp[1] != request[0]) continue;          // 其他服务的迟到响应，继续用剩余窗口等待
                    if (resp[2] == 0x78)
                    {
                        windowMs = P2StarClientMs;
                        windowDeadlineMs = sw.Elapsed.TotalMilliseconds + windowMs;
                        continue;
                    }
                    ex.Response = Hex(resp);
                    ex.RxCanData = (_transport as IsoTpTransport)?.LastReceivedSingleFrame;
                    throw new UdsNegativeResponseException(resp[1], resp[2]);
                }
                if (MatchesPositiveResponse(request, resp))
                {
                    ex.Response = Hex(resp);
                    ex.RxCanData = (_transport as IsoTpTransport)?.LastReceivedSingleFrame;
                    OnPositiveResponse(request);
                    return resp;
                }
                // 非本请求的响应，继续在当前窗口剩余时间内等待
            }
        }
        catch (TimeoutException te)
        {
            ex.Response = "<No response>";
            throw new TimeoutException($"No response to UDS request {ex.Request} before the timeout: {te.Message}", te);
        }
        catch (Exception e) when (e is not UdsNegativeResponseException && e is not OperationCanceledException)
        {
            if (string.IsNullOrEmpty(ex.Response)) ex.Response = $"<Error: {e.Message}>";
            throw;
        }
        finally
        {
            _lock.Release();
            ex.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            trace?.Add(ex);
            Exchanged?.Invoke(ex);
        }
    }

    /// <summary>0x10 诊断会话控制（会话与解锁状态由 <see cref="RequestAsync"/> 更新）。</summary>
    public async Task<byte[]> SessionControlAsync(byte session, CancellationToken ct = default, IList<RawExchange>? trace = null)
    {
        var resp = await RequestAsync(new byte[] { 0x10, session }, ct, trace).ConfigureAwait(false);
        if (session == 0x01) StopTesterPresent();
        return resp;
    }

    /// <summary>0x27 安全访问。seedSub 为 requestSeed 子功能，sendKey = seedSub + 1。</summary>
    public async Task SecurityAccessAsync(byte seedSub, Func<uint, uint> algorithm, CancellationToken ct = default, IList<RawExchange>? trace = null)
    {
        var resp = await RequestAsync(new byte[] { 0x27, seedSub }, ct, trace).ConfigureAwait(false);
        var seedBytes = resp.AsSpan(2).ToArray();
        if (seedBytes.Length == 0) throw new InvalidDataException("The Security Access response contains no seed");
        if (seedBytes.All(b => b == 0)) { Unlocked = true; return; }   // 已解锁
        if (seedBytes.Length > 4) throw new InvalidDataException($"Unsupported seed length {seedBytes.Length}");
        uint seed = 0;
        foreach (var b in seedBytes) seed = (seed << 8) | b;
        var key = algorithm(seed);
        var req = new byte[2 + seedBytes.Length];
        req[0] = 0x27;
        req[1] = (byte)(seedSub + 1);
        for (var i = 0; i < seedBytes.Length; i++)
            req[2 + i] = (byte)(key >> (8 * (seedBytes.Length - 1 - i)));
        await RequestAsync(req, ct, trace).ConfigureAwait(false);
        Unlocked = true;
    }

    /// <summary>0x22 按标识符读数据，返回 DID 之后的数据区。</summary>
    public async Task<byte[]> ReadDidAsync(int did, CancellationToken ct = default, IList<RawExchange>? trace = null)
    {
        var resp = await RequestAsync(new byte[] { 0x22, (byte)(did >> 8), (byte)did }, ct, trace).ConfigureAwait(false);
        if (resp.Length < 3 || resp[1] != (byte)(did >> 8) || resp[2] != (byte)did)
            throw new InvalidDataException($"Invalid DID {did:X4} response: {Hex(resp)}");
        return resp.AsSpan(3).ToArray();
    }

    /// <summary>0x14 清除全部 DTC（FF FF FF）。</summary>
    public Task<byte[]> ClearAllDtcAsync(CancellationToken ct = default, IList<RawExchange>? trace = null) =>
        RequestAsync(new byte[] { 0x14, 0xFF, 0xFF, 0xFF }, ct, trace);

    /// <summary>0x19 0x02 reportDTCByStatusMask。</summary>
    public async Task<List<DtcRecord>> ReadDtcByStatusMaskAsync(byte mask, CancellationToken ct = default, IList<RawExchange>? trace = null)
    {
        var resp = await RequestAsync(new byte[] { 0x19, 0x02, mask }, ct, trace).ConfigureAwait(false);
        var list = new List<DtcRecord>();
        for (var i = 3; i + 3 < resp.Length; i += 4)
            list.Add(new DtcRecord((resp[i] << 16) | (resp[i + 1] << 8) | resp[i + 2], resp[i + 3]));
        return list;
    }

    /// <summary>0x31 例程控制，返回 RID 之后的数据区。</summary>
    public async Task<byte[]> RoutineControlAsync(byte subFunction, int rid, byte[]? option = null, CancellationToken ct = default, IList<RawExchange>? trace = null)
    {
        var req = new byte[4 + (option?.Length ?? 0)];
        req[0] = 0x31;
        req[1] = subFunction;
        req[2] = (byte)(rid >> 8);
        req[3] = (byte)rid;
        option?.CopyTo(req, 4);
        var resp = await RequestAsync(req, ct, trace).ConfigureAwait(false);
        return resp.Length > 4 ? resp.AsSpan(4).ToArray() : Array.Empty<byte>();
    }

    private static bool MatchesPositiveResponse(byte[] request, byte[] resp)
    {
        if (resp.Length < 1 || resp[0] != (byte)(request[0] + 0x40)) return false;
        return request[0] switch
        {
            0x10 or 0x11 or 0x19 or 0x27 or 0x28 or 0x3E or 0x85 when request.Length >= 2
                => resp.Length >= 2 && resp[1] == (request[1] & 0x7F),
            0x22 or 0x2E when request.Length >= 3
                => resp.Length >= 3 && resp[1] == request[1] && resp[2] == request[2],
            0x31 when request.Length >= 4
                => resp.Length >= 4 && resp[1] == (request[1] & 0x7F) && resp[2] == request[2] && resp[3] == request[3],
            _ => true,
        };
    }

    /// <summary>启动 TesterPresent（3E 80，抑制肯定响应）周期发送，维持非默认会话。</summary>
    public void StartTesterPresent()
    {
        lock (_tpSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_tpTask is { IsCompleted: false } && _tpCts is { IsCancellationRequested: false }) return;
            try { _tpCts?.Dispose(); } catch (ObjectDisposedException) { }
            var cts = new CancellationTokenSource();
            _tpCts = cts;
            var token = cts.Token;
            _tpTask = Task.Run(async () =>
            {
                try
                {
                    var frame = new byte[] { 0x3E, 0x80 };
                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(TesterPresentIntervalMs, token).ConfigureAwait(false);
                            if (!_transport.IsConnected) continue;
                            await _lock.WaitAsync(token).ConfigureAwait(false);
                            try { await _transport.SendAsync(frame, false, token).ConfigureAwait(false); }
                            finally { _lock.Release(); }
                        }
                        catch (OperationCanceledException) { break; }
                        catch { /* 链路异常由连接状态事件处理 */ }
                    }
                }
                finally
                {
                    lock (_tpSync)
                    {
                        if (ReferenceEquals(_tpCts, cts))
                            _tpCts = null;
                    }
                    try { cts.Dispose(); } catch (ObjectDisposedException) { }
                }
            }, CancellationToken.None);
        }
    }

    public void StopTesterPresent()
    {
        CancellationTokenSource? cts;
        lock (_tpSync)
        {
            cts = _tpCts;
            _tpCts = null;
        }
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    public bool TesterPresentRunning
    {
        get
        {
            lock (_tpSync) return _tpTask is { IsCompleted: false } && _tpCts is { IsCancellationRequested: false };
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? cts;
        Task? tpTask;
        lock (_tpSync)
        {
            if (_disposed) return;
            _disposed = true;
            cts = _tpCts;
            _tpCts = null;
            tpTask = _tpTask;
            _tpTask = null;
        }
        _transport.ConnectionChanged -= OnTransportConnectionChanged;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (tpTask is not null)
        {
            try { await tpTask.ConfigureAwait(false); } catch { /* 停止时的取消或链路异常可忽略 */ }
        }
        try { cts?.Dispose(); } catch (ObjectDisposedException) { }
        await _transport.DisposeAsync().ConfigureAwait(false);
        _lock.Dispose();
    }
}
