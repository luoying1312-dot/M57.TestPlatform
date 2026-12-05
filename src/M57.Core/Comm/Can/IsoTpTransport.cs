using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using M57.Core.Comm.Uds;

namespace M57.Core.Comm.Can;

/// <summary>
/// ISO 15765-2 传输层（DoCAN），支持经典 CAN 与 CAN FD（最大 64 字节帧）、多帧分段与流控。
/// 网络层参数取自诊断调查表：N_Bs/N_Cr 150 ms，BS=0，填充 0x55。
/// </summary>
public sealed class IsoTpTransport : IUdsTransport
{
    private sealed record SingleFrameResponse(byte[] Payload, byte[] WireData);
    private readonly ICanAdapter _can;
    private readonly bool _ownsAdapter;
    private readonly object _rxLock = new();
    private readonly Channel<object> _rx = Channel.CreateUnbounded<object>();
    private readonly Channel<(byte Status, byte BlockSize, byte StMin)> _flowControl = Channel.CreateUnbounded<(byte, byte, byte)>();
    private readonly Timer _rxTimeoutTimer;
    private byte[]? _rxBuffer;
    private int _rxFilled;
    private int _rxSequence;
    private int _disposed;

    public string Name => "DoCAN";
    internal byte[]? LastReceivedSingleFrame { get; private set; }
    public uint TxId { get; set; }
    public uint RxId { get; set; }
    public uint FunctionalId { get; set; } = 0x7DF;
    /// <summary>发送帧数据长度：8（经典 CAN）或 64（CAN FD）。</summary>
    public int TxDataLength { get; set; } = 64;
    public byte Padding { get; set; } = 0x55;
    /// <summary>本端作为接收方时在流控帧中通告的 STmin（ms）。</summary>
    public byte StMinMs { get; set; } = 20;
    public int NBsMs { get; set; } = 150;
    public int NCrMs { get; set; } = 150;
    public int MaxFlowControlWait { get; set; } = 10;
    /// <summary>单条 ISO-TP 报文最大允许接收字节数（防止畸形 32 位首帧触发 OOM）。</summary>
    public int MaxPayloadBytes { get; set; } = 4 * 1024 * 1024;
    public bool ExtendedAddressId { get; set; }
    public bool? UseCanFd { get; set; }
    public bool? UseBitrateSwitch { get; set; }
    public bool Fd => UseCanFd ?? TxDataLength > 8;
    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _can.IsOpen;
    public event Action<bool>? ConnectionChanged;

    public IsoTpTransport(ICanAdapter can, uint txId, uint rxId, bool ownsAdapter = false)
    {
        _can = can;
        _ownsAdapter = ownsAdapter;
        TxId = txId;
        RxId = rxId;
        _rxTimeoutTimer = new Timer(OnRxConsecutiveTimeout, null, Timeout.Infinite, Timeout.Infinite);
        _can.FrameReceived += OnFrame;
    }

    private void ArmRxTimerUnsafe()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _rxTimeoutTimer.Change(Math.Max(1, NCrMs), Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private void DisarmRxTimerUnsafe()
    {
        try { _rxTimeoutTimer.Change(Timeout.Infinite, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private void OnRxConsecutiveTimeout(object? _)
    {
        lock (_rxLock)
        {
            if (_rxBuffer is null || Volatile.Read(ref _disposed) != 0) return;
            _rxBuffer = null;
            _rxFilled = 0;
            _rxSequence = 0;
        }
        _rx.Writer.TryWrite(new TimeoutException("Timed out waiting for ISO-TP consecutive frame (N_Cr)"));
    }

    private void SendFrame(uint id, ReadOnlySpan<byte> content)
    {
        var len = Fd ? CanFd.RoundUp(Math.Max(content.Length, 8)) : 8;
        var data = new byte[len];
        Array.Fill(data, Padding);
        content.CopyTo(data);
        _can.Send(new CanFrame(id, data, ExtendedAddressId || id > 0x7FF, Fd, Fd && (UseBitrateSwitch ?? true)));
    }

    public async Task SendAsync(byte[] uds, bool functional, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();
        var id = functional ? FunctionalId : TxId;
        var dl = Fd ? TxDataLength : 8;

        // 单帧
        if (uds.Length <= 7)
        {
            var sf = new byte[1 + uds.Length];
            sf[0] = (byte)uds.Length;
            uds.CopyTo(sf, 1);
            SendFrame(id, sf);
            return;
        }
        if (Fd && uds.Length <= dl - 2)
        {
            var sf = new byte[2 + uds.Length];
            sf[0] = 0x00;
            sf[1] = (byte)uds.Length;
            uds.CopyTo(sf, 2);
            SendFrame(id, sf);
            return;
        }
        if (functional) throw new InvalidOperationException("Functional addressing does not support multi-frame messages");

        // 首帧
        while (_flowControl.Reader.TryRead(out _)) { }
        var first = new byte[dl];
        int offset;
        if (uds.Length <= 0xFFF)
        {
            first[0] = (byte)(0x10 | (uds.Length >> 8));
            first[1] = (byte)uds.Length;
            offset = dl - 2;
            Array.Copy(uds, 0, first, 2, offset);
        }
        else
        {
            first[0] = 0x10;
            first[1] = 0x00;
            first[2] = (byte)(uds.Length >> 24);
            first[3] = (byte)(uds.Length >> 16);
            first[4] = (byte)(uds.Length >> 8);
            first[5] = (byte)uds.Length;
            offset = dl - 6;
            Array.Copy(uds, 0, first, 6, offset);
        }
        SendFrame(id, first);

        var sequence = 1;
        var waitCount = 0;
        while (offset < uds.Length)
        {
            var (status, blockSize, stMin) = await WaitFlowControlAsync(ct).ConfigureAwait(false);
            if (status == 1)
            {
                if (++waitCount > MaxFlowControlWait)
                    throw new TimeoutException($"ISO-TP flow control WAIT limit ({MaxFlowControlWait}) exceeded");
                continue;                    // WAIT
            }
            if (status != 0) throw new IOException("ISO-TP receiver reported flow control overflow or abort");
            waitCount = 0;
            var delayUs = stMin <= 0x7F ? stMin * 1000 : stMin is >= 0xF1 and <= 0xF9 ? (stMin - 0xF0) * 100 : 127_000;
            var sentInBlock = 0;
            while (offset < uds.Length && (blockSize == 0 || sentInBlock < blockSize))
            {
                if (delayUs > 0) await DelaySeparationAsync(delayUs, ct).ConfigureAwait(false);
                var chunk = Math.Min(dl - 1, uds.Length - offset);
                var cf = new byte[1 + chunk];
                cf[0] = (byte)(0x20 | (sequence & 0x0F));
                Array.Copy(uds, offset, cf, 1, chunk);
                SendFrame(id, cf);
                offset += chunk;
                sequence++;
                sentInBlock++;
            }
        }
    }

    private static async Task DelaySeparationAsync(int delayUs, CancellationToken ct)
    {
        if (delayUs >= 2000)
        {
            await Task.Delay(delayUs / 1000, ct).ConfigureAwait(false);
            return;
        }
        var targetTicks = (long)(delayUs * (Stopwatch.Frequency / 1_000_000.0));
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetTimestamp() - start < targetTicks)
        {
            ct.ThrowIfCancellationRequested();
            Thread.SpinWait(64);
        }
    }

    private async Task<(byte Status, byte BlockSize, byte StMin)> WaitFlowControlAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Math.Max(1, NBsMs));
        try { return await _flowControl.Reader.ReadAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Timed out waiting for ISO-TP flow control (N_Bs)"); }
        catch (ChannelClosedException)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException("DoCAN channel closed");
        }
    }

    private void OnFrame(CanFrame frame)
    {
        if (frame.Id != RxId || frame.Remote || frame.Data.Length == 0 || (ExtendedAddressId && !frame.Extended)) return;
        var d = frame.Data;
        switch (d[0] >> 4)
        {
            case 0x0:   // 单帧
            {
                int len = d[0] & 0x0F, start = 1;
                if (len == 0 && d.Length > 8) { len = d[1]; start = 2; }
                if (len == 0 || start + len > d.Length) return;
                lock (_rxLock)
                {
                    _rxBuffer = null;
                    _rxFilled = 0;
                    _rxSequence = 0;
                    DisarmRxTimerUnsafe();
                }
                _rx.Writer.TryWrite(new SingleFrameResponse(d.AsSpan(start, len).ToArray(), d.ToArray()));
                break;
            }
            case 0x1:   // 首帧
            {
                if (d.Length < 2) return;
                int len = ((d[0] & 0x0F) << 8) | d[1], start = 2;
                if (len == 0)
                {
                    if (d.Length < 6) return;
                    uint extLen = ((uint)d[2] << 24) | ((uint)d[3] << 16) | ((uint)d[4] << 8) | d[5];
                    if (extLen == 0) return;
                    if (extLen > (uint)Math.Max(1, MaxPayloadBytes))
                    {
                        var overflowFc = new byte[] { 0x32, 0x00, StMinMs };
                        _ = Task.Run(() => { try { SendFrame(TxId, overflowFc); } catch { } });
                        return;
                    }
                    len = (int)extLen;
                    start = 6;
                }
                if (len <= d.Length - start) return;
                lock (_rxLock)
                {
                    _rxBuffer = new byte[len];
                    _rxFilled = d.Length - start;
                    Array.Copy(d, start, _rxBuffer, 0, _rxFilled);
                    _rxSequence = 1;
                    ArmRxTimerUnsafe();
                }
                // 避免在接收线程直接阻塞底层发送通道，投递流控帧由后台快速发送
                var fc = new byte[] { 0x30, 0x00, StMinMs };
                _ = Task.Run(() => { try { SendFrame(TxId, fc); } catch { /* 通道关闭时忽略 */ } });
                break;
            }
            case 0x2:   // 连续帧
            {
                byte[]? completed = null;
                IOException? seqError = null;
                lock (_rxLock)
                {
                    if (_rxBuffer is null) return;
                    var expectedSn = _rxSequence & 0x0F;
                    var actualSn = d[0] & 0x0F;
                    if (actualSn != expectedSn)
                    {
                        _rxBuffer = null;
                        _rxFilled = 0;
                        _rxSequence = 0;
                        DisarmRxTimerUnsafe();
                        seqError = new IOException($"ISO-TP consecutive frame sequence mismatch: expected 0x{expectedSn:X}, got 0x{actualSn:X}");
                    }
                    else
                    {
                        var chunk = Math.Min(_rxBuffer.Length - _rxFilled, d.Length - 1);
                        Array.Copy(d, 1, _rxBuffer, _rxFilled, chunk);
                        _rxFilled += chunk;
                        _rxSequence++;
                        if (_rxFilled >= _rxBuffer.Length)
                        {
                            completed = _rxBuffer;
                            _rxBuffer = null;
                            _rxFilled = 0;
                            DisarmRxTimerUnsafe();
                        }
                        else
                        {
                            ArmRxTimerUnsafe();
                        }
                    }
                }
                if (seqError is not null) _rx.Writer.TryWrite(seqError);
                else if (completed is not null) _rx.Writer.TryWrite(completed);
                break;
            }
            case 0x3:   // 流控帧
                if (d.Length >= 3) _flowControl.Writer.TryWrite(((byte)(d[0] & 0x0F), d[1], d[2]));
                break;
        }
    }

    public async Task<byte[]> ReceiveAsync(int timeoutMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Math.Max(1, timeoutMs));
        object item;
        try { item = await _rx.Reader.ReadAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Timed out waiting for a DoCAN diagnostic response"); }
        catch (ChannelClosedException)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException("DoCAN channel closed");
        }
        ct.ThrowIfCancellationRequested();
        LastReceivedSingleFrame = null;
        if (item is SingleFrameResponse single)
        {
            LastReceivedSingleFrame = single.WireData;
            return single.Payload;
        }
        if (item is byte[] data) return data;
        if (item is Exception ex) ExceptionDispatchInfo.Capture(ex).Throw();
        throw new IOException("Invalid data in the DoCAN receive queue");
    }

    public void DiscardPending()
    {
        lock (_rxLock)
        {
            _rxBuffer = null;
            _rxFilled = 0;
            _rxSequence = 0;
            DisarmRxTimerUnsafe();
        }
        while (_rx.Reader.TryRead(out _)) { }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _can.FrameReceived -= OnFrame;
        lock (_rxLock)
        {
            _rxBuffer = null;
            _rxFilled = 0;
            _rxSequence = 0;
            _rxTimeoutTimer.Dispose();
        }
        _rx.Writer.TryComplete();
        _flowControl.Writer.TryComplete();
        if (_ownsAdapter) _can.Dispose();
        ConnectionChanged?.Invoke(false);
        return ValueTask.CompletedTask;
    }
}
