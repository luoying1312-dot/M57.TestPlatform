using System.Globalization;
using System.Net.Sockets;
using System.Text;
using M57.Core.Models;

namespace M57.Core.Comm.Instruments;

/// <summary>可编程直流电源（如 Keysight N6705C）。</summary>
public interface IPowerSupply
{
    Task SetVoltageAsync(double volts, CancellationToken ct = default);
    Task SetOutputAsync(bool on, CancellationToken ct = default);
    /// <summary>回读程控电源当前输出电流（A）；不支持或未连接时返回 null。</summary>
    Task<double?> MeasureOutputCurrentAmpsAsync(CancellationToken ct = default) => Task.FromResult<double?>(null);
    /// <summary>回读程控电源当前输出电压（V）；不支持时返回 null。</summary>
    Task<double?> MeasureOutputVoltageAsync(CancellationToken ct = default) => Task.FromResult<double?>(null);
}

/// <summary>电流测量仪器（如 Keysight 34461A），返回 mA。</summary>
public interface ICurrentMeter
{
    Task<double> MeasureCurrentmAAsync(CancellationToken ct = default);
}

/// <summary>多通道电流采集：一次读回每一路的电流（mA），无效通道为 NaN。多工位时每个工位占一路。</summary>
public interface IChannelCurrentMeter : ICurrentMeter
{
    Task<IReadOnlyList<double>> MeasureChannelsmAAsync(CancellationToken ct = default);
}

/// <summary>
/// 连接断开时之前发出的写命令还没确认：仪器可能没收到它们。会话随后换新连接，这个报错只报一次，
/// 所以不能当成普通的通信失败忽略掉（例如遥测轮询碰到时要记下来）。
/// </summary>
public sealed class UnconfirmedWriteException(string message, Exception? innerException = null)
    : IOException(message, innerException);

/// <summary>SCPI over TCP（原始套接字，默认端口 5025）。串行化复用长连接并在断线时自动重连。</summary>
public sealed class ScpiTcpClient : IScpiSession
{
    /// <summary>报错时最多列出的未确认写命令条数，更早的只计数。</summary>
    private const int MaxListedWrites = 5;

    private readonly string _host;
    private readonly int _port;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly byte[] _probe = new byte[1];
    // 当前连接上自上次收到回复以来发出的写命令：环形保存最近几条，总数单独计。收到回复之前不知道它们有没有送到仪器
    private readonly string[] _recentWrites = new string[MaxListedWrites];
    private long _unconfirmedWriteCount;
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private StreamReader? _reader;
    private int _disposed;

    public ScpiTcpClient(string address)
    {
        var parts = address.Split(':', 2, StringSplitOptions.TrimEntries);
        _host = parts[0];
        _port = parts.Length > 1 && int.TryParse(parts[1], out var p) ? p : 5025;
    }

    /// <summary>每条命令的超时（写入加读回复）。只有测试会改短。</summary>
    internal int TimeoutMs { get; init; } = 5000;

    private enum LinkState { Open, Closed, Reset }

    /// <summary>
    /// 不发数据地检查现有连接。Windows 上对端关闭后 TcpClient.Connected 仍为 true，这时写入会在本地成功、数据却丢了。
    /// 可读但没有数据说明对端已经关闭：Peek 返回 0 是正常关闭（FIN），抛异常是连接被复位（RST）。
    /// 即使是正常关闭，也无法通过 TCP 确认仪器已经执行了之前的 SCPI 写命令。
    /// </summary>
    private LinkState ProbeConnection()
    {
        var socket = _tcp?.Client;
        if (socket is null) return LinkState.Reset;
        try
        {
            if (!socket.Poll(0, SelectMode.SelectRead) || socket.Available > 0) return LinkState.Open;
            return socket.Receive(_probe, 0, 1, SocketFlags.Peek) == 0 ? LinkState.Closed : LinkState.Open;
        }
        catch (SocketException) { return LinkState.Reset; }
        catch (ObjectDisposedException) { return LinkState.Reset; }
    }

    private async Task EnsureConnectedAsync(string command, CancellationToken ct)
    {
        if (_tcp is not null && _stream is not null && _reader is not null)
        {
            var state = ProbeConnection();
            if (state == LinkState.Open) return;
            if (DescribeUnconfirmedWrites() is { } lost)
            {
                // 换新连接继续的话，后面的 *OPC? 会在新连接上回 1，把这些可能丢了的写命令当成已执行
                var several = _unconfirmedWriteCount > 1;
                var reason = state == LinkState.Reset ? "reset" : "closed";
                ResetConnection();
                throw new UnconfirmedWriteException(
                    $"Connection to instrument {_host}:{_port} was {reason} after {lost} {(several ? "were" : "was")} sent, so the instrument may not have received {(several ? "them" : "it")}. \"{command}\" was not sent.");
            }
        }

        ResetConnection();
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(_host, _port, ct).ConfigureAwait(false);
            var stream = tcp.GetStream();
            _tcp = tcp;
            _stream = stream;
            _reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private void ResetConnection()
    {
        try { _reader?.Dispose(); } catch { }
        try { _stream?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        _reader = null;
        _stream = null;
        _tcp = null;
        _unconfirmedWriteCount = 0;
    }

    private void RecordUnconfirmedWrite(string command)
    {
        _recentWrites[(int)(_unconfirmedWriteCount % MaxListedWrites)] = command;
        _unconfirmedWriteCount++;
    }

    /// <summary>
    /// 列出未确认的写命令（按发送顺序），例如 "VOLT 13.8", "OUTP ON"；超过 <see cref="MaxListedWrites"/> 条时
    /// 写成 "2 earlier commands and ..."。没有未确认的写命令时返回 null。
    /// </summary>
    private string? DescribeUnconfirmedWrites()
    {
        var count = _unconfirmedWriteCount;
        if (count == 0) return null;
        var listed = Math.Min(count, MaxListedWrites);
        var names = new List<string>((int)listed);
        for (var i = count - listed; i < count; i++)
            names.Add($"\"{_recentWrites[(int)(i % MaxListedWrites)]}\"");
        var text = string.Join(", ", names);
        var earlier = count - listed;
        return earlier > 0 ? $"{earlier} earlier command{(earlier == 1 ? "" : "s")} and {text}" : text;
    }

    private async Task<string?> ExecuteAsync(string command, bool query, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        await _lock.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var payload = Encoding.ASCII.GetBytes(command + "\n");
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                timeout.CancelAfter(TimeoutMs);
                var writeStarted = false;
                try
                {
                    await EnsureConnectedAsync(command, timeout.Token).ConfigureAwait(false);
                    writeStarted = true;
                    await _stream!.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
                    await _stream.FlushAsync(timeout.Token).ConfigureAwait(false);
                    if (!query)
                    {
                        RecordUnconfirmedWrite(command);
                        return null;
                    }

                    var line = await _reader!.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                    if (line is null) throw new IOException($"Instrument {_host}:{_port} closed the connection");
                    // 回复和之前的写命令走的是同一条连接，收到回复说明它们都已送达
                    _unconfirmedWriteCount = 0;
                    return line.Trim();
                }
                catch (OperationCanceledException) when (!linked.Token.IsCancellationRequested)
                {
                    var lost = DescribeUnconfirmedWrites();
                    ResetConnection();
                    var timedOut = new TimeoutException($"Instrument {_host}:{_port} did not respond to command {command}");
                    // 超时后连接被关掉，之前没确认的写命令也就不知道送没送到。只报超时的话，把超时当成瞬态错误的调用方（例如遥测轮询）会把它们一起忽略掉
                    if (lost is not null)
                        throw new UnconfirmedWriteException(
                            $"{timedOut.Message}; the connection was closed, so the instrument may not have received {lost}.", timedOut);
                    throw timedOut;
                }
                catch (OperationCanceledException)
                {
                    ResetConnection();
                    throw;
                }
                catch (Exception ex) when (ex is (IOException or SocketException) and not UnconfirmedWriteException)
                {
                    var lost = DescribeUnconfirmedWrites();
                    ResetConnection();
                    // 有未确认的写命令时不能换新连接重试：新连接上的回复证明不了那些写命令执行过
                    if (lost is not null)
                        throw new UnconfirmedWriteException($"Connection to instrument {_host}:{_port} was lost during \"{command}\", so the instrument may not have received {lost}.", ex);
                    // 只对查询或尚未发出字节的连接阶段重连重试；未知结果的写命令不盲目重发
                    if (attempt == 0 && (query || !writeStarted))
                        continue;
                    throw;
                }
            }
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task WriteAsync(string command, CancellationToken ct = default) => ExecuteAsync(command, false, ct);

    public async Task<string> QueryAsync(string command, CancellationToken ct = default) =>
        await ExecuteAsync(command, true, ct).ConfigureAwait(false) ?? throw new IOException("Instrument returned no data");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _disposeCts.Cancel(); } catch { }
        var acquired = false;
        try
        {
            acquired = _lock.Wait(2000);
            ResetConnection();
        }
        finally
        {
            if (acquired)
            {
                _lock.Release();
                _lock.Dispose();
                _disposeCts.Dispose();
            }
        }
    }
}

/// <summary>测试运行用到的仪器命令：结束时必须送达的关电和继电器复位，运行中的电源电流轮询。</summary>
public static class InstrumentCommands
{
    /// <summary>
    /// 失败一次就再执行一次：SCPI 会话出错时已经断开连接，重试会走新连接。连接在未确认的写命令之后被复位时，
    /// 第一次会被拒发（<see cref="ScpiTcpClient"/> 不在新连接上继续），只有重试才会真正把命令发出去。
    /// 默认不重试超时：程控电源在超时内没有响应多半是掉线了，再等一轮只会让收尾多卡一个超时。
    /// 串口这类超时很短、偶发丢字节也表现为超时的，传 <paramref name="retryAfterTimeout"/>。取消不重试。
    /// 第一次就成功返回 null；重试才成功返回第一次的异常，调用方应该记下来；
    /// 两次都失败时抛出的 <see cref="IOException"/> 带上两次的原因。
    /// </summary>
    public static async Task<Exception?> RetryOnceAsync(Func<Task> operation, bool retryAfterTimeout = false)
    {
        Exception first;
        try
        {
            await operation().ConfigureAwait(false);
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException && (retryAfterTimeout || !IsTimeout(e)))
        {
            first = e;
        }

        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (Exception retry) when (retry is not OperationCanceledException)
        {
            throw new IOException($"{first.Message} Retry failed: {retry.Message}", retry);
        }
        return first;
    }

    private static bool IsTimeout(Exception e) =>
        e is TimeoutException or UnconfirmedWriteException { InnerException: TimeoutException };

    /// <summary>
    /// 测试结束时关掉每台电源的输出。失败不中断收尾，但记错误日志；重试才成功的记警告。
    /// 返回 false 表示至少一台电源的关断操作报错。实际确认范围取决于电源驱动和工程配置的回读。
    /// </summary>
    public static async Task<bool> SwitchOffAsync(IEnumerable<IPowerSupply> supplies, Action<string, string> log)
    {
        var allOff = true;
        foreach (var psu in supplies)
        {
            try
            {
                if (await RetryOnceAsync(() => psu.SetOutputAsync(false)).ConfigureAwait(false) is { } first)
                    log("WARN", $"Power supply output OFF succeeded on the second attempt. First attempt failed: {first.Message}");
            }
            catch (Exception e)
            {
                allOff = false;
                log("ERROR", $"Power supply output OFF failed: {e.Message}");
            }
        }
        return allOff;
    }

    /// <summary>
    /// 测试结束时复位各工位的 DMC 继电器（断开 KL30 和 IGON），<c>Reset</c> 在后台线程上执行。串口超时也重试一次。
    /// 失败不中断收尾，但记错误日志：继电器可能还吸合着，不能当成已经断开。返回 false 表示有工位没有确认断开。
    /// </summary>
    public static async Task<bool> ResetRelaysAsync(IEnumerable<(string Station, Action Reset)> boards, Action<string, string> log)
    {
        var allReset = true;
        foreach (var (station, reset) in boards)
        {
            try
            {
                if (await RetryOnceAsync(() => Task.Run(reset), retryAfterTimeout: true).ConfigureAwait(false) is { } first)
                    log("WARN", $"{station}: DMC relay reset (KL30 / IGON off) succeeded on the second attempt. First attempt failed: {first.Message}");
            }
            catch (Exception e)
            {
                allReset = false;
                log("ERROR", $"{station}: DMC relay reset (KL30 / IGON off) failed, so the relays may still be closed: {e.Message}");
            }
        }
        return allReset;
    }

    /// <summary>
    /// 运行中轮询电源输出电流，读不到返回 null。查询不带超时取消：取消一条已经发出的查询会让会话断开连接，
    /// 之前还没确认的写命令就报不出来了（测试步骤随后的 *OPC? 会在新连接上回 1）；会话自己有超时。
    /// 普通的读数失败忽略，下一次再读；"写命令可能没送到"只报一次，落到轮询上时记错误日志。
    /// </summary>
    public static async Task<double?> PollOutputCurrentAsync(IPowerSupply psu, Action<string, string> log)
    {
        try
        {
            return await psu.MeasureOutputCurrentAmpsAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (UnconfirmedWriteException e)
        {
            log("ERROR", "Power supply: " + e.Message);
        }
        catch
        {
            // 轮询超时或硬件瞬态通信异常
        }
        return null;
    }
}

/// <summary>基于 SCPI 的电源与电流表，指令模板来自工程配置。</summary>
public sealed class ScpiBench : IPowerSupply, ICurrentMeter, IDisposable
{
    private readonly InstrumentConfig _cfg;
    private readonly IScpiSession _psu;
    private readonly IScpiSession _meter;
    // 电源的一次操作（写命令和随后的 *OPC?、错误查询、电压回读）独占会话：运行中每 750 ms 一次的电流轮询不能插在写命令和确认查询之间。
    // 插进去的话，连接复位时"写命令可能没送到"的报错会落到轮询上，确认查询再在新连接上回 1，写命令就被当成执行过了
    private readonly SemaphoreSlim _psuOperation = new(1, 1);
    private double? _programmedVoltage;

    public ScpiBench(InstrumentConfig cfg)
    {
        _cfg = cfg;
        _psu = ScpiSessions.Create(cfg.PowerSupplyAddress);
        _meter = ScpiSessions.IsSameResource(cfg.PowerSupplyAddress, cfg.MeterAddress)
            ? _psu
            : ScpiSessions.Create(cfg.MeterAddress);
    }

    /// <summary>测试用：直接给定电源和电流表的会话（同一台仪器时传同一个会话）。</summary>
    internal ScpiBench(InstrumentConfig cfg, IScpiSession psu, IScpiSession meter)
    {
        _cfg = cfg;
        _psu = psu;
        _meter = meter;
    }

    private async Task<T> OnPsuAsync<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        await _psuOperation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await operation().ConfigureAwait(false);
        }
        finally
        {
            _psuOperation.Release();
        }
    }

    private Task OnPsuAsync(Func<Task> operation, CancellationToken ct) =>
        OnPsuAsync(async () =>
        {
            await operation().ConfigureAwait(false);
            return true;
        }, ct);

    public async Task SetVoltageAsync(double volts, CancellationToken ct = default)
    {
        if (!double.IsFinite(volts))
            throw new ArgumentOutOfRangeException(nameof(volts), "Voltage must be finite");
        if (string.IsNullOrWhiteSpace(_cfg.PowerSupplySetCommand))
            throw new InvalidOperationException("Power supply set voltage command is not configured");
        await OnPsuAsync(async () =>
        {
            await _psu.WriteAsync(string.Format(CultureInfo.InvariantCulture, _cfg.PowerSupplySetCommand, volts), ct).ConfigureAwait(false);
            await VerifyPowerCommandAsync(ct).ConfigureAwait(false);
            _programmedVoltage = volts;
        }, ct).ConfigureAwait(false);
    }

    public async Task SetOutputAsync(bool on, CancellationToken ct = default)
    {
        var cmd = on ? _cfg.PowerSupplyOnCommand : _cfg.PowerSupplyOffCommand;
        if (string.IsNullOrWhiteSpace(cmd))
            throw new InvalidOperationException($"Power supply {(on ? "ON" : "OFF")} command is not configured");

        await OnPsuAsync(async () =>
        {
            var verifyVoltage = on && !string.IsNullOrWhiteSpace(_cfg.PowerSupplyVoltageReadbackQuery);
            var target = _programmedVoltage;
            var tolerance = _cfg.PowerSupplyVoltageToleranceV;
            if (verifyVoltage && (target is null || !double.IsFinite(tolerance) || tolerance < 0))
                throw new InvalidOperationException("Voltage readback requires a programmed voltage and a finite nonnegative tolerance");

            await _psu.WriteAsync(cmd, ct).ConfigureAwait(false);
            await VerifyPowerCommandAsync(ct).ConfigureAwait(false);
            if (verifyVoltage)
            {
                if (_cfg.SettleMs > 0) await Task.Delay(_cfg.SettleMs, ct).ConfigureAwait(false);
                var reply = await _psu.QueryAsync(_cfg.PowerSupplyVoltageReadbackQuery, ct).ConfigureAwait(false);
                if (target is not double expected ||
                    !double.TryParse(reply.Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var actual) ||
                    !double.IsFinite(actual) || Math.Abs(actual - expected) > tolerance)
                    throw new InvalidDataException($"Power supply voltage readback '{reply}' is outside the configured limit for {target} V");
            }
        }, ct).ConfigureAwait(false);
    }

    private async Task VerifyPowerCommandAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_cfg.PowerSupplyCompletionQuery))
        {
            var reply = await _psu.QueryAsync(_cfg.PowerSupplyCompletionQuery, ct).ConfigureAwait(false);
            if (!(double.TryParse(reply, NumberStyles.Float, CultureInfo.InvariantCulture, out var status) && status == 1))
                throw new InvalidDataException($"Power supply did not confirm completion: {reply}");
        }

        if (!string.IsNullOrWhiteSpace(_cfg.PowerSupplyErrorQuery))
        {
            var reply = await _psu.QueryAsync(_cfg.PowerSupplyErrorQuery, ct).ConfigureAwait(false);
            if (!(int.TryParse(reply.Split(',')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var error) && error == 0))
                throw new InvalidDataException($"Power supply reported an error: {reply}");
        }
    }

    public async Task<double?> MeasureOutputCurrentAmpsAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_cfg.PowerSupplyReadCurrentCommand))
            return null;
        var text = await OnPsuAsync(() => _psu.QueryAsync(_cfg.PowerSupplyReadCurrentCommand, ct), ct).ConfigureAwait(false);
        var first = text.Split(',')[0];
        return double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var amps) &&
               double.IsFinite(amps) ? amps : null;
    }

    public async Task<double?> MeasureOutputVoltageAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_cfg.PowerSupplyReadVoltageCommand))
            return null;
        var text = await OnPsuAsync(() => _psu.QueryAsync(_cfg.PowerSupplyReadVoltageCommand, ct), ct).ConfigureAwait(false);
        if (!double.TryParse(text.Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var volts) ||
            !double.IsFinite(volts))
            throw new InvalidDataException($"Could not parse the power supply voltage reading: {text}");
        return volts;
    }

    public async Task<double> MeasureCurrentmAAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_cfg.MeterQueryCommand))
            throw new InvalidOperationException("Ammeter query command is not configured");
        // 电流表和电源是同一台仪器时共用一条会话，同样不能插在电源的写命令和确认查询之间
        var text = ReferenceEquals(_meter, _psu)
            ? await OnPsuAsync(() => _meter.QueryAsync(_cfg.MeterQueryCommand, ct), ct).ConfigureAwait(false)
            : await _meter.QueryAsync(_cfg.MeterQueryCommand, ct).ConfigureAwait(false);
        var first = text.Split(',')[0];
        if (!double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var amps) ||
            !double.IsFinite(amps * 1000.0))
            throw new InvalidDataException($"Could not parse the ammeter response: {text}");
        return amps * 1000.0;
    }

    public void Dispose()
    {
        _psu.Dispose();
        if (!ReferenceEquals(_psu, _meter)) _meter.Dispose();
    }
}
