using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using M57.Core.Comm.Uds;

namespace M57.Core.Comm.DoIp;

/// <summary>DoIP 报文类型（ISO 13400-2）。</summary>
public static class DoIpPayloadType
{
    public const ushort GenericNack = 0x0000;
    public const ushort RoutingActivationRequest = 0x0005;
    public const ushort RoutingActivationResponse = 0x0006;
    public const ushort AliveCheckRequest = 0x0007;
    public const ushort AliveCheckResponse = 0x0008;
    public const ushort DiagnosticMessage = 0x8001;
    public const ushort DiagnosticAck = 0x8002;
    public const ushort DiagnosticNack = 0x8003;
}

/// <summary>DoIP 通用帧读写。</summary>
public static class DoIpFrame
{
    public const int HeaderLength = 8;
    public const int MaxPayload = 4 * 1024 * 1024;

    public static byte[] Build(byte version, ushort type, ReadOnlySpan<byte> payload)
    {
        var buf = new byte[HeaderLength + payload.Length];
        buf[0] = version;
        buf[1] = (byte)~version;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2), type);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4), (uint)payload.Length);
        payload.CopyTo(buf.AsSpan(HeaderLength));
        return buf;
    }

    public static async Task<(ushort Type, byte[] Payload)> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[HeaderLength];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        if ((byte)~header[0] != header[1]) throw new InvalidDataException("Invalid DoIP protocol version in the header");
        var type = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
        var len = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
        if (len > MaxPayload) throw new InvalidDataException($"Invalid DoIP payload length: {len}");
        var payload = new byte[len];
        if (len > 0) await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return (type, payload);
    }
}

public sealed class DoIpException : Exception
{
    public DoIpException(string message) : base(message) { }
    public DoIpException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>DoIP 客户端（ISO 13400-2，TCP 13400）：路由激活 + 诊断报文收发。</summary>
public sealed class DoIpClient : IUdsTransport
{
    public const int DefaultMaxReceiveFrames = 128;
    public const long DefaultMaxReceiveBytes = 16L * 1024 * 1024;

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _connectGate = new();
    private CancellationTokenSource? _inFlightConnectCts;
    private DoIpSession? _session;
    private int _maxReceiveFrames = DefaultMaxReceiveFrames;
    private long _maxReceiveBytes = DefaultMaxReceiveBytes;
    private int _disposedState;

    /// <summary>仅用于测试注入内存或假传输连接；生产路径走默认 TcpClient。</summary>
    internal Func<string, int, CancellationToken, Task<(Stream Stream, IDisposable? Owner)>>? TransportConnector { get; init; }

    public string Name => "DoIP";
    public byte ProtocolVersion { get; set; } = 0x02;
    public ushort TesterAddress { get; set; } = 0x0E80;
    public ushort EcuAddress { get; set; } = 0x0756;
    public ushort FunctionalAddress { get; set; } = 0xE400;
    public byte ActivationType { get; set; } = 0x00;
    public int ConnectTimeoutMs { get; set; } = 3000;
    public int MaxReceiveFrames
    {
        get => _maxReceiveFrames;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, 0);
            _maxReceiveFrames = value;
        }
    }
    public long MaxReceiveBytes
    {
        get => _maxReceiveBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, 0);
            _maxReceiveBytes = value;
        }
    }
    public bool IsConnected => Volatile.Read(ref _session)?.IsConnected ?? false;
    public string? LastError => Volatile.Read(ref _session)?.LastError;
    internal int QueuedReceiveFrames => Volatile.Read(ref _session)?.Rx.Count ?? 0;
    internal long QueuedReceiveBytes => Volatile.Read(ref _session)?.Rx.Bytes ?? 0;
    public event Action<bool>? ConnectionChanged;

    /// <summary>建立 TCP 连接并完成路由激活；失败抛出异常。</summary>
    public async Task ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposedState) != 0, this);
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposedState) != 0, this);
            await CloseCurrentSessionLockedAsync().ConfigureAwait(false);

            using var connectCts = new CancellationTokenSource();
            lock (_connectGate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposedState) != 0, this);
                _inFlightConnectCts = connectCts;
            }

            Stream? stream = null;
            IDisposable? owner = null;
            try
            {
                using var linkedCt = CancellationTokenSource.CreateLinkedTokenSource(ct, connectCts.Token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linkedCt.Token);
                timeout.CancelAfter(ConnectTimeoutMs);
                try
                {
                    (stream, owner) = await OpenTransportAsync(host, port, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!linkedCt.IsCancellationRequested)
                {
                    throw new DoIpException($"Timed out connecting to {host}:{port}");
                }

                // 路由激活请求：SA(2) + 激活类型(1) + 保留(4)
                var payload = new byte[7];
                BinaryPrimitives.WriteUInt16BigEndian(payload, TesterAddress);
                payload[2] = ActivationType;
                using var respTimeout = CancellationTokenSource.CreateLinkedTokenSource(linkedCt.Token);
                respTimeout.CancelAfter(ConnectTimeoutMs);
                try
                {
                    await stream.WriteAsync(
                        DoIpFrame.Build(ProtocolVersion, DoIpPayloadType.RoutingActivationRequest, payload),
                        respTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!linkedCt.IsCancellationRequested)
                {
                    throw new DoIpException("Timed out sending routing activation request");
                }

                while (true)
                {
                    (ushort type, byte[] data) frame;
                    try
                    {
                        frame = await DoIpFrame.ReadAsync(stream, respTimeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!linkedCt.IsCancellationRequested)
                    {
                        throw new DoIpException("Timed out waiting for routing activation");
                    }
                    catch (EndOfStreamException)
                    {
                        throw new DoIpException("The peer closed the connection during routing activation. The ECU may still be starting.");
                    }

                    if (frame.type == DoIpPayloadType.GenericNack)
                        throw new DoIpException($"DoIP generic negative acknowledgment 0x{(frame.data.Length > 0 ? frame.data[0] : 0):X2}");
                    if (frame.type != DoIpPayloadType.RoutingActivationResponse) continue;
                    if (frame.data.Length < 5) throw new DoIpException("Invalid routing activation response length");
                    var code = frame.data[4];
                    if (code != 0x10 && code != 0x11)
                        throw new DoIpException($"Routing activation rejected with response code 0x{code:X2}");
                    break;
                }

                lock (_connectGate)
                {
                    if (ReferenceEquals(_inFlightConnectCts, connectCts))
                        _inFlightConnectCts = null;
                }

                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposedState) != 0, this);
                if (connectCts.IsCancellationRequested && !ct.IsCancellationRequested)
                    throw new DoIpException("DoIP connection closed");
                ct.ThrowIfCancellationRequested();

                var session = new DoIpSession(stream, owner, _maxReceiveFrames, _maxReceiveBytes, ProtocolVersion, TesterAddress);
                stream = null;
                owner = null;

                var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                session.StartReadLoop(startGate.Task, ReadLoopAsync);
                Volatile.Write(ref _session, session);
                try
                {
                    ConnectionChanged?.Invoke(true);
                }
                finally
                {
                    startGate.TrySetResult();
                }
            }
            catch (OperationCanceledException) when (connectCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                DisposeTransport(stream, owner);
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposedState) != 0, this);
                throw new DoIpException("DoIP connection closed");
            }
            catch
            {
                DisposeTransport(stream, owner);
                throw;
            }
            finally
            {
                lock (_connectGate)
                {
                    if (ReferenceEquals(_inFlightConnectCts, connectCts))
                        _inFlightConnectCts = null;
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task<(Stream Stream, IDisposable? Owner)> OpenTransportAsync(string host, int port, CancellationToken ct)
    {
        if (TransportConnector is { } connector)
            return await connector(host, port, ct).ConfigureAwait(false);

        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(host, port, ct).ConfigureAwait(false);
            return (tcp.GetStream(), tcp);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private async Task ReadLoopAsync(DoIpSession session, Task startGate)
    {
        try
        {
            await startGate.ConfigureAwait(false);
            var ct = session.Cts.Token;
            var stream = session.Stream;
            if (stream is null) return;

            while (!ct.IsCancellationRequested)
            {
                var (type, data) = await DoIpFrame.ReadAsync(stream, ct).ConfigureAwait(false);
                switch (type)
                {
                    case DoIpPayloadType.GenericNack:
                        var nackMsg = $"DoIP generic negative acknowledgment 0x{(data.Length > 0 ? data[0] : 0):X2}";
                        session.SetErrorIfOpen(nackMsg);
                        if (!session.EnqueueOrFailOverload(new DoIpException(nackMsg), 0))
                            return;
                        break;
                    case DoIpPayloadType.DiagnosticMessage when data.Length > 4:
                    {
                        var ta = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2, 2));
                        if (ta != session.TesterAddress) break;
                        var payload = data.AsSpan(4).ToArray();
                        if (!session.EnqueueOrFailOverload(payload, payload.Length))
                            return;
                        break;
                    }
                    case DoIpPayloadType.DiagnosticNack:
                    {
                        if (data.Length >= 4 && BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2, 2)) != session.TesterAddress) break;
                        var msg = $"Diagnostic message negatively acknowledged with code 0x{(data.Length > 4 ? data[4] : 0):X2}";
                        session.SetErrorIfOpen(msg);
                        if (!session.EnqueueOrFailOverload(new DoIpException(msg), 0))
                            return;
                        break;
                    }
                    case DoIpPayloadType.AliveCheckRequest:
                        var sa = new byte[2];
                        BinaryPrimitives.WriteUInt16BigEndian(sa, session.TesterAddress);
                        // 单独异步回复心跳请求，避免写锁拥堵拖慢或卡死接收主循环。
                        var frame = DoIpFrame.Build(session.ProtocolVersion, DoIpPayloadType.AliveCheckResponse, sa);
                        _ = session.SendAliveCheckResponseAsync(frame);
                        break;
                    // 0x8002 肯定应答及其他类型：忽略
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            session.SetErrorIfOpenAndNull("DoIP connection lost: " + e.Message);
        }
        finally
        {
            session.CloseResourcesAndNotify(drainRx: false, ConnectionChanged);
            session.EndOp();
        }
    }

    public async Task SendAsync(byte[] uds, bool functional, CancellationToken ct)
    {
        var session = Volatile.Read(ref _session);
        if (session is null || !session.IsConnected)
            throw new DoIpException(session?.LastError ?? "DoIP is disconnected");

        var payload = new byte[4 + uds.Length];
        BinaryPrimitives.WriteUInt16BigEndian(payload, session.TesterAddress);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2), functional ? FunctionalAddress : EcuAddress);
        uds.CopyTo(payload, 4);
        var frame = DoIpFrame.Build(session.ProtocolVersion, DoIpPayloadType.DiagnosticMessage, payload);

        if (!session.TryBeginOp())
            throw new DoIpException(session.LastError ?? "DoIP is disconnected");

        try
        {
            await session.WriteAsync(frame, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException ||
                                  (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            var fallbackErr = e is OperationCanceledException
                ? "DoIP connection closed"
                : "DoIP transmission failed: " + e.Message;
            var err = session.FailFromWrite(fallbackErr);
            session.CloseResourcesAndNotify(drainRx: true, ConnectionChanged);
            throw new DoIpException(err, e);
        }
        finally
        {
            session.EndOp();
        }
    }

    public async Task<byte[]> ReceiveAsync(int timeoutMs, CancellationToken ct)
    {
        var session = Volatile.Read(ref _session);
        if (session is null)
            throw new DoIpException("DoIP is disconnected");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        object item;
        try
        {
            item = await session.Rx.ReadAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(session.LastError ?? "Timed out waiting for a DoIP diagnostic response");
        }
        catch (ChannelClosedException)
        {
            throw new DoIpException(session.LastError ?? "DoIP connection lost");
        }
        if (item is byte[] data) return data;
        if (item is Exception e)
        {
            ExceptionDispatchInfo.Capture(e).Throw();
        }
        throw new DoIpException("Invalid data in the DoIP receive queue");
    }

    public void DiscardPending() => Volatile.Read(ref _session)?.Rx.DiscardPending();

    public async Task CloseAsync()
    {
        CancelInFlightConnect();
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseCurrentSessionLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposedState, 1);
        CancelInFlightConnect();
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseCurrentSessionLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void CancelInFlightConnect()
    {
        lock (_connectGate)
        {
            try { _inFlightConnectCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task CloseCurrentSessionLockedAsync()
    {
        var session = Volatile.Read(ref _session);
        if (session is not null)
            await session.CloseAndWaitAsync(ConnectionChanged).ConfigureAwait(false);
    }

    private static void DisposeTransport(Stream? stream, IDisposable? owner)
    {
        try { stream?.Dispose(); } catch { /* ignore */ }
        if (owner is not null && !ReferenceEquals(owner, stream))
        {
            try { owner.Dispose(); } catch { /* ignore */ }
        }
    }

    private sealed class DoIpSession
    {
        private readonly object _gate = new();
        private Stream? _stream;
        private IDisposable? _transportOwner;
        private int _connectedState = 1;
        private int _activeOps;
        private bool _closed;
        private bool _disposed;
        private string? _lastError;

        public DoIpSession(
            Stream stream,
            IDisposable? transportOwner,
            int maxReceiveFrames,
            long maxReceiveBytes,
            byte protocolVersion,
            ushort testerAddress)
        {
            _stream = stream;
            _transportOwner = transportOwner;
            Rx = new BoundedReceiveQueue(maxReceiveFrames, maxReceiveBytes);
            Cts = new CancellationTokenSource();
            WriteLock = new SemaphoreSlim(1, 1);
            ProtocolVersion = protocolVersion;
            TesterAddress = testerAddress;
        }

        public Stream? Stream => Volatile.Read(ref _stream);
        public BoundedReceiveQueue Rx { get; }
        public CancellationTokenSource Cts { get; }
        public SemaphoreSlim WriteLock { get; }
        public byte ProtocolVersion { get; }
        public ushort TesterAddress { get; }
        public Task? ReadTask { get; private set; }
        public bool IsConnected => Volatile.Read(ref _connectedState) == 1;
        public string? LastError
        {
            get { lock (_gate) return _lastError; }
        }

        public bool TryBeginOp()
        {
            lock (_gate)
            {
                if (_closed || _disposed)
                    return false;
                _activeOps++;
                return true;
            }
        }

        public void EndOp()
        {
            bool shouldDispose;
            lock (_gate)
            {
                _activeOps--;
                shouldDispose = ShouldDisposeSyncPrimitivesLocked();
            }
            if (shouldDispose)
                DisposeSyncPrimitives();
        }

        public void TryFinishDispose()
        {
            bool shouldDispose;
            lock (_gate)
            {
                _closed = true;
                shouldDispose = ShouldDisposeSyncPrimitivesLocked();
            }
            if (shouldDispose)
                DisposeSyncPrimitives();
        }

        private bool ShouldDisposeSyncPrimitivesLocked()
        {
            if (!_closed || _activeOps != 0 || _disposed)
                return false;
            _disposed = true;
            return true;
        }

        private void DisposeSyncPrimitives()
        {
            Cts.Dispose();
            WriteLock.Dispose();
        }

        public void StartReadLoop(Task startGate, Func<DoIpSession, Task, Task> readLoop)
        {
            if (!TryBeginOp())
                throw new InvalidOperationException("Cannot start read loop on a closed DoIP session.");
            try
            {
                ReadTask = Task.Run(() => readLoop(this, startGate));
            }
            catch
            {
                EndOp();
                throw;
            }
        }

        public void SetErrorIfOpen(string message)
        {
            lock (_gate)
            {
                if (!_closed)
                    _lastError = message;
            }
        }

        public void SetErrorIfOpenAndNull(string message)
        {
            lock (_gate)
            {
                if (!_closed && _lastError is null)
                    _lastError = message;
            }
        }

        public string FailFromWrite(string fallbackMessage)
        {
            lock (_gate)
            {
                if (!_closed)
                {
                    _lastError ??= fallbackMessage;
                    _closed = true;
                }
                return _lastError ?? fallbackMessage;
            }
        }

        private void SetErrorAndCloseOnOverload(string error)
        {
            lock (_gate)
            {
                if (!_closed)
                {
                    _lastError = error;
                    _closed = true;
                }
            }
        }

        public bool EnqueueOrFailOverload(object item, int byteSize)
        {
            if (Rx.TryEnqueue(item, byteSize, SetErrorAndCloseOnOverload))
                return true;
            CloseTransportResources();
            return false;
        }

        public void CloseTransportResources()
        {
            var stream = Interlocked.Exchange(ref _stream, null);
            var owner = Interlocked.Exchange(ref _transportOwner, null);
            DisposeTransport(stream, owner);
        }

        public void CloseResourcesAndNotify(bool drainRx, Action<bool>? connectionChanged)
        {
            bool canCancel;
            lock (_gate)
            {
                _closed = true;
                canCancel = !_disposed;
            }
            if (canCancel)
            {
                try { Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            Rx.Complete(drain: drainRx);
            CloseTransportResources();
            if (Interlocked.Exchange(ref _connectedState, 0) == 1)
                connectionChanged?.Invoke(false);
        }

        public async Task CloseAndWaitAsync(Action<bool>? connectionChanged)
        {
            CloseResourcesAndNotify(drainRx: true, connectionChanged);
            var readTask = ReadTask;
            if (readTask is not null)
            {
                try { await readTask.ConfigureAwait(false); }
                catch { /* 退出时忽略读取收尾异常 */ }
            }
            TryFinishDispose();
        }

        public async Task WriteAsync(byte[] frame, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, Cts.Token);
            await WriteLock.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                var stream = Volatile.Read(ref _stream);
                if (!IsConnected || stream is null)
                    throw new DoIpException(LastError ?? "DoIP is disconnected");
                await stream.WriteAsync(frame, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                WriteLock.Release();
            }
        }

        public async Task SendAliveCheckResponseAsync(byte[] frame)
        {
            if (!TryBeginOp())
                return;

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cts.Token);
                timeout.CancelAfter(1000);
                await WriteLock.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    var stream = Volatile.Read(ref _stream);
                    if (!IsConnected || stream is null)
                        return;
                    await stream.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    WriteLock.Release();
                }
            }
            catch { /* 断开或写入超时由读写主路径感知 */ }
            finally
            {
                EndOp();
            }
        }
    }

    private sealed class BoundedReceiveQueue
    {
        private readonly object _gate = new();
        private readonly Channel<(object Item, int Bytes)> _channel =
            Channel.CreateUnbounded<(object Item, int Bytes)>(new UnboundedChannelOptions { SingleWriter = true });
        private readonly int _maxFrames;
        private readonly long _maxBytes;
        private int _frames;
        private long _bytes;
        private bool _completed;
        private string? _overloadError;

        public BoundedReceiveQueue(int maxFrames, long maxBytes)
        {
            _maxFrames = maxFrames;
            _maxBytes = maxBytes;
        }

        public int Count
        {
            get { lock (_gate) return _frames; }
        }

        public long Bytes
        {
            get { lock (_gate) return _bytes; }
        }

        public bool TryEnqueue(object item, int byteSize, Action<string> onOverload)
        {
            lock (_gate)
            {
                if (_completed)
                    return false;

                var nextFrames = _frames + 1;
                var nextBytes = _bytes + byteSize;
                if (nextFrames > _maxFrames || nextBytes > _maxBytes)
                {
                    var error = $"DoIP receive queue overflow ({nextFrames} frames / {nextBytes} bytes exceeded limit {_maxFrames} frames / {_maxBytes} bytes)";
                    _overloadError = error;
                    _completed = true;
                    onOverload(error);
                    _channel.Writer.TryComplete();
                    while (_channel.Reader.TryRead(out _)) { }
                    _frames = 0;
                    _bytes = 0;
                    return false;
                }

                _frames = nextFrames;
                _bytes = nextBytes;
                _channel.Writer.TryWrite((item, byteSize));
                return true;
            }
        }

        public async ValueTask<object> ReadAsync(CancellationToken ct)
        {
            var entry = await _channel.Reader.ReadAsync(ct).ConfigureAwait(false);
            lock (_gate)
            {
                if (_overloadError is { } err)
                    throw new DoIpException(err);
                if (_frames > 0) _frames--;
                _bytes = Math.Max(0, _bytes - entry.Bytes);
            }
            return entry.Item;
        }

        public void DiscardPending()
        {
            lock (_gate)
            {
                while (_channel.Reader.TryRead(out var entry))
                {
                    if (_frames > 0) _frames--;
                    _bytes = Math.Max(0, _bytes - entry.Bytes);
                }
            }
        }

        public void Complete(bool drain)
        {
            lock (_gate)
            {
                _completed = true;
                _channel.Writer.TryComplete();
                if (drain)
                {
                    while (_channel.Reader.TryRead(out _)) { }
                    _frames = 0;
                    _bytes = 0;
                }
            }
        }
    }
}
