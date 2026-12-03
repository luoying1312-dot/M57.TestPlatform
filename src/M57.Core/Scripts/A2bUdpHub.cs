using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace M57.Core.Scripts;

/// <summary>
/// A2B 板卡的 UDP 收发通道。台架上各工位的板卡把应答和 PCM 流都发到上位机同一个本地端点
/// （134 台架：192.168.246.101~106 → 192.168.246.199:8080）。Windows 上多个套接字用 ReuseAddress 绑定同一端点时，
/// 单播报文只交给最先绑定的那个套接字：后开始的工位收不到自己板卡的报文，先开始的工位则会混进别的板卡的数据。
/// 因此同一本地端点只开一个套接字，后台接收循环按发送方 IP 把报文分给正在采集的工位，各工位仍可同时采集。
/// 本地端口为 0 时由系统分配临时端口，每次采集单独使用，不共用。
/// </summary>
internal sealed class A2bUdpHub
{
    private static readonly object SharedLock = new();
    private static readonly Dictionary<IPEndPoint, A2bUdpHub> SharedHubs = new();

    private readonly IPEndPoint _localEp;
    private readonly bool _shared;
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<IPAddress, Channel<byte[]>> _inboxes = new();
    private int _leases;    // 仅共享通道使用，由 SharedLock 保护
    private bool _closed;   // 由 SharedLock 保护，防止 Open/Fail 竞态把 inbox 挂入已关闭 Hub
    private int _stopDisposed;

    private A2bUdpHub(IPEndPoint localEp, bool shared)
    {
        _localEp = localEp;
        _shared = shared;
        _udp = new UdpClient(localEp.AddressFamily);
        try
        {
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(localEp);
        }
        catch
        {
            _udp.Dispose();
            _stop.Dispose();
            throw;
        }
        _ = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>
    /// 在 <paramref name="localEp"/> 上开始接收板卡 <paramref name="board"/> 的报文。
    /// 同一端点上同一块板卡同时只能有一个接收者，由调用方排队。
    /// </summary>
    public static Lease Open(IPEndPoint localEp, IPAddress board)
    {
        var inbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2048)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        A2bUdpHub hub;
        if (localEp.Port == 0)
        {
            hub = new A2bUdpHub(localEp, shared: false);
            if (!hub._inboxes.TryAdd(board, inbox))
            {
                hub.Release();
                throw new InvalidOperationException($"A2B board {board} is already being read on {localEp}.");
            }
            return new Lease(hub, board, inbox);
        }

        lock (SharedLock)
        {
            if (!SharedHubs.TryGetValue(localEp, out hub!) || hub._closed)
            {
                hub = new A2bUdpHub(localEp, shared: true);
                SharedHubs[localEp] = hub;
            }
            if (!hub._inboxes.TryAdd(board, inbox))
                throw new InvalidOperationException($"A2B board {board} is already being read on {localEp}.");
            hub._leases++;
        }
        return new Lease(hub, board, inbox);
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (true)
            {
                UdpReceiveResult received;
                try
                {
                    received = await _udp.ReceiveAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (Exception) when (_stop.IsCancellationRequested)
                {
                    return;     // 通道已关闭
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
                {
                    continue;   // Windows 把先前发送触发的 ICMP 端口不可达报在下一次接收上，与收包无关
                }
                catch (Exception e)
                {
                    Fail(e);
                    return;
                }
                // 只把报文交给正在采集这块板卡的工位；其他来源（已结束采集的板卡等）直接丢弃
                if (_inboxes.TryGetValue(received.RemoteEndPoint.Address, out var inbox))
                    inbox.Writer.TryWrite(received.Buffer);
            }
        }
        finally
        {
            if (Interlocked.Exchange(ref _stopDisposed, 1) == 0)
            {
                try { _stop.Dispose(); } catch { }
            }
        }
    }

    private void Fail(Exception error)
    {
        var failure = new IOException($"A2B UDP receive on {_localEp} failed: {error.Message}", error);
        lock (SharedLock)
        {
            _closed = true;
            // 后续采集重新打开套接字
            if (_shared && SharedHubs.TryGetValue(_localEp, out var current) && ReferenceEquals(current, this))
                SharedHubs.Remove(_localEp);
        }
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        try { _udp.Dispose(); } catch { }
        foreach (var inbox in _inboxes.Values)
            inbox.Writer.TryComplete(failure);
    }

    private void Release()
    {
        if (_shared)
        {
            lock (SharedLock)
            {
                if (--_leases > 0) return;
                _closed = true;
                if (SharedHubs.TryGetValue(_localEp, out var current) && ReferenceEquals(current, this))
                    SharedHubs.Remove(_localEp);
            }
        }
        else
        {
            lock (SharedLock) _closed = true;
        }
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        try { _udp.Dispose(); } catch { }
    }

    /// <summary>一次采集对某块板卡的收发登记；Dispose 后不再接收这块板卡的报文，最后一个登记释放时关闭套接字。</summary>
    internal sealed class Lease : IDisposable
    {
        private readonly A2bUdpHub _hub;
        private readonly IPAddress _board;
        private readonly Channel<byte[]> _inbox;
        private int _disposed;

        internal Lease(A2bUdpHub hub, IPAddress board, Channel<byte[]> inbox)
        {
            _hub = hub;
            _board = board;
            _inbox = inbox;
        }

        public ValueTask<int> SendAsync(byte[] datagram, IPEndPoint remote, CancellationToken ct) =>
            _hub._udp.SendAsync(datagram, remote, ct);

        /// <summary>等待这块板卡的下一个报文，超时返回 null。</summary>
        public async Task<byte[]?> ReceiveAsync(int timeoutMs, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutMs);
            try
            {
                return await _inbox.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
            catch (ChannelClosedException e)
            {
                throw new IOException(e.InnerException?.Message ?? $"A2B UDP receiver for {_board} was closed.", e.InnerException ?? e);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _hub._inboxes.TryRemove(new KeyValuePair<IPAddress, Channel<byte[]>>(_board, _inbox));
            _inbox.Writer.TryComplete();
            _hub.Release();
        }
    }
}
