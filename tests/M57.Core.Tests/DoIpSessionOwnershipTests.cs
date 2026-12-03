using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading.Channels;
using M57.Core.Comm.DoIp;

namespace M57.Core.Tests;

/// <summary>
/// 验证 DoIP 会话所有权隔离：旧连接写路径晚失败、写锁排队、心跳晚失败、显式关闭与重连切换互不干扰。
/// </summary>
public sealed class DoIpSessionOwnershipTests
{
    private static Func<string, int, CancellationToken, Task<(Stream Stream, IDisposable? Owner)>> CreateSequencedConnector(
        params FakeDoIpStream[] streams)
    {
        var sessionIndex = 0;
        return (_, _, _) =>
        {
            var idx = Interlocked.Increment(ref sessionIndex) - 1;
            var stream = streams[idx];
            return Task.FromResult<(Stream, IDisposable?)>((stream, stream));
        };
    }

    [Fact]
    public async Task Late_write_failure_from_closed_session_does_not_close_or_corrupt_reconnected_session()
    {
        var events = new ConcurrentQueue<bool>();
        using var stream1 = new FakeDoIpStream
        {
            BlockDiagnosticWrites = true,
            DiagnosticWriteException = new IOException("Simulated late socket failure on session 1"),
        };
        using var stream2 = new FakeDoIpStream
        {
            EchoDiagnosticResponse = true,
        };

        await using var doip = new DoIpClient
        {
            ConnectTimeoutMs = 2000,
            TransportConnector = CreateSequencedConnector(stream1, stream2),
        };
        doip.ConnectionChanged += events.Enqueue;

        await doip.ConnectAsync("fake-doip-1", 13400);
        Assert.True(doip.IsConnected);

        // 旧会话发起 SendAsync，并在会话 1 的写锁内阻塞在 FakeDoIpStream 同步屏障上
        var oldSendTask = doip.SendAsync([0x22, 0xF1, 0x90], functional: false, CancellationToken.None);
        await stream1.DiagnosticWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 在旧写操作仍未结束时重连到会话 2：不得卡死，且立即切换为新会话
        await doip.ConnectAsync("fake-doip-2", 13400);
        Assert.True(doip.IsConnected);
        Assert.Null(doip.LastError);
        Assert.True(stream1.IsDisposed);
        Assert.False(stream2.IsDisposed);
        Assert.Equal([true, false, true], events.ToArray());

        // 放行旧会话的写操作，使其在“已切换到新会话后”晚失败
        stream1.ReleaseDiagnosticWrite();
        var oldEx = await Assert.ThrowsAsync<DoIpException>(() => oldSendTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("Simulated late socket failure on session 1", oldEx.Message);

        // 验证新会话完全未受影响：保持连接、无错误、流未关闭、无重复断开事件，且正常收发
        Assert.True(doip.IsConnected);
        Assert.Null(doip.LastError);
        Assert.False(stream2.IsDisposed);
        Assert.Equal([true, false, true], events.ToArray());

        await doip.SendAsync([0x22, 0xF1, 0x90], functional: false, CancellationToken.None);
        var resp = await doip.ReceiveAsync(2000, CancellationToken.None);
        Assert.Equal([0x62, 0xF1, 0x90], resp);

        await doip.CloseAsync();
        Assert.False(doip.IsConnected);
        Assert.Equal([true, false, true, false], events.ToArray());
    }

    [Fact]
    public async Task Queued_write_waiting_on_old_session_lock_does_not_block_or_close_new_session()
    {
        var events = new ConcurrentQueue<bool>();
        using var stream1 = new FakeDoIpStream
        {
            BlockDiagnosticWrites = true,
            DiagnosticWriteException = new ObjectDisposedException("FakeDoIpStream1"),
        };
        using var stream2 = new FakeDoIpStream
        {
            EchoDiagnosticResponse = true,
        };

        await using var doip = new DoIpClient
        {
            ConnectTimeoutMs = 2000,
            TransportConnector = CreateSequencedConnector(stream1, stream2),
        };
        doip.ConnectionChanged += events.Enqueue;

        await doip.ConnectAsync("fake-doip-1", 13400);

        // writer1 持有会话 1 的写锁并阻塞在流写入上；writer2 在会话 1 写锁上排队
        var writer1 = doip.SendAsync([0x10, 0x01], functional: false, CancellationToken.None);
        await stream1.DiagnosticWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var writer2 = doip.SendAsync([0x22, 0xF1, 0x86], functional: false, CancellationToken.None);

        // 先 Close 再 Connect 到会话 2；旧写锁排队者应退出，不能阻塞或拆毁新会话
        await doip.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<DoIpException>(() => writer2.WaitAsync(TimeSpan.FromSeconds(5)));

        await doip.ConnectAsync("fake-doip-2", 13400).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(doip.IsConnected);
        await doip.SendAsync([0x22, 0xF1, 0x90], functional: false, CancellationToken.None);
        var resp = await doip.ReceiveAsync(2000, CancellationToken.None);
        Assert.Equal([0x62, 0xF1, 0x90], resp);

        // 晚释放持有旧写锁的 writer1
        stream1.ReleaseDiagnosticWrite();
        await Assert.ThrowsAsync<DoIpException>(() => writer1.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(doip.IsConnected);
        Assert.Null(doip.LastError);
        Assert.False(stream2.IsDisposed);
        Assert.Equal([true, false, true], events.ToArray());

        // 验证会话 2 仍可正常通信
        await doip.SendAsync([0x3E, 0x00], functional: true, CancellationToken.None);
        var tpResp = await doip.ReceiveAsync(2000, CancellationToken.None);
        Assert.Equal([0x7E, 0x00], tpResp);
    }

    [Fact]
    public async Task Late_alive_check_failure_from_old_session_does_not_affect_new_session()
    {
        var events = new ConcurrentQueue<bool>();
        using var stream1 = new FakeDoIpStream
        {
            BlockAliveCheckWrites = true,
            AliveCheckWriteException = new IOException("Late alive check write error"),
        };
        using var stream2 = new FakeDoIpStream
        {
            EchoDiagnosticResponse = true,
        };

        await using var doip = new DoIpClient
        {
            ConnectTimeoutMs = 2000,
            TransportConnector = CreateSequencedConnector(stream1, stream2),
        };
        doip.ConnectionChanged += events.Enqueue;

        await doip.ConnectAsync("fake-doip-1", 13400);
        stream1.EnqueueIncomingFrame(DoIpPayloadType.AliveCheckRequest, []);
        await stream1.AliveCheckWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 切换到会话 2 后再放行会话 1 的心跳写失败
        await doip.ConnectAsync("fake-doip-2", 13400);
        stream1.ReleaseAliveCheckWrite();
        await Task.Delay(30);

        Assert.True(doip.IsConnected);
        Assert.Null(doip.LastError);
        Assert.False(stream2.IsDisposed);
        Assert.Equal([true, false, true], events.ToArray());

        await doip.SendAsync([0x22, 0xF1, 0x90], functional: false, CancellationToken.None);
        var resp = await doip.ReceiveAsync(2000, CancellationToken.None);
        Assert.Equal([0x62, 0xF1, 0x90], resp);
    }

    [Fact]
    public async Task Clean_close_followed_by_late_write_failure_preserves_clean_state_and_single_disconnect_event()
    {
        var events = new ConcurrentQueue<bool>();
        using var stream1 = new FakeDoIpStream
        {
            BlockDiagnosticWrites = true,
            DiagnosticWriteException = new IOException("Late write exception after clean close"),
        };

        await using var doip = new DoIpClient
        {
            ConnectTimeoutMs = 2000,
            TransportConnector = CreateSequencedConnector(stream1),
        };
        doip.ConnectionChanged += events.Enqueue;

        await doip.ConnectAsync("fake-doip-1", 13400);
        var sendTask = doip.SendAsync([0x22, 0xF1, 0x90], functional: false, CancellationToken.None);
        await stream1.DiagnosticWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await doip.CloseAsync();
        Assert.False(doip.IsConnected);
        Assert.Null(doip.LastError);
        Assert.Equal([true, false], events.ToArray());

        stream1.ReleaseDiagnosticWrite();
        await Assert.ThrowsAsync<DoIpException>(() => sendTask.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.False(doip.IsConnected);
        Assert.Null(doip.LastError);
        Assert.Equal([true, false], events.ToArray());
    }

    [Fact]
    public async Task Explicit_close_cancels_in_flight_connect_and_dispose_does_not_deadlock_with_blocked_writer()
    {
        // 1. 显式 CloseAsync 立即取消进行中的 ConnectAsync，不等待 ConnectTimeoutMs
        var connectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var client1 = new DoIpClient
        {
            ConnectTimeoutMs = 30_000,
            TransportConnector = async (_, _, ct) =>
            {
                connectEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException("Unreachable");
            },
        })
        {
            var connectTask = client1.ConnectAsync("fake-doip", 13400);
            await connectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var closeTask = client1.CloseAsync();
            await closeTask.WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAsync<DoIpException>(() => connectTask.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(client1.IsConnected);
        }

        // 2. DisposeAsync 在写任务被阻塞时仍可立即完成并取消读循环，后续释放写屏障不抛 ObjectDisposedException
        using var blockedStream = new FakeDoIpStream
        {
            BlockDiagnosticWrites = true,
            DiagnosticWriteException = new IOException("Write failed after dispose"),
        };
        var client2 = new DoIpClient
        {
            ConnectTimeoutMs = 2000,
            TransportConnector = CreateSequencedConnector(blockedStream),
        };

        await client2.ConnectAsync("fake-doip", 13400);
        var blockedWrite = client2.SendAsync([0x22, 0xF1, 0x90], functional: false, CancellationToken.None);
        await blockedStream.DiagnosticWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await client2.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(blockedStream.IsDisposed);

        blockedStream.ReleaseDiagnosticWrite();
        await Assert.ThrowsAsync<DoIpException>(() => blockedWrite.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Normal_send_receive_alive_check_overload_and_reconnect_preserve_p2_behavior()
    {
        using var stream1 = new FakeDoIpStream { EchoDiagnosticResponse = false };
        using var stream2 = new FakeDoIpStream { EchoDiagnosticResponse = true };

        await using var doip = new DoIpClient
        {
            MaxReceiveFrames = 2,
            MaxReceiveBytes = 64,
            ConnectTimeoutMs = 2000,
            TransportConnector = CreateSequencedConnector(stream1, stream2),
        };

        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        doip.ConnectionChanged += connected => { if (!connected) disconnected.TrySetResult(); };

        await doip.ConnectAsync("fake-doip-1", 13400);

        // 心跳应答正常发出，诊断收发正常
        stream1.EnqueueIncomingFrame(DoIpPayloadType.AliveCheckRequest, []);
        var aliveResp = await stream1.WaitNextWrittenFrameAsync(DoIpPayloadType.AliveCheckResponse, TimeSpan.FromSeconds(5));
        Assert.Equal([0x0E, 0x80], aliveResp);

        // 先入队 1 帧并消费，再验证 DiscardPending
        stream1.EnqueueIncomingFrame(DoIpPayloadType.DiagnosticMessage, [0x07, 0x56, 0x0E, 0x80, 0x62, 0x01]);
        var first = await doip.ReceiveAsync(2000, CancellationToken.None);
        Assert.Equal([0x62, 0x01], first);

        stream1.EnqueueIncomingFrame(DoIpPayloadType.DiagnosticMessage, [0x07, 0x56, 0x0E, 0x80, 0x99]);
        await SpinWaitUntilAsync(() => doip.QueuedReceiveFrames == 1, TimeSpan.FromSeconds(2));
        doip.DiscardPending();
        Assert.Equal(0, doip.QueuedReceiveFrames);
        Assert.Equal(0, doip.QueuedReceiveBytes);

        // 连续入队 3 帧（上限 2 帧）触发 P2 显式溢出报告并关闭当前会话
        stream1.EnqueueIncomingFrame(DoIpPayloadType.DiagnosticMessage, [0x07, 0x56, 0x0E, 0x80, 0xAA]);
        stream1.EnqueueIncomingFrame(DoIpPayloadType.DiagnosticMessage, [0x07, 0x56, 0x0E, 0x80, 0xBB]);
        stream1.EnqueueIncomingFrame(DoIpPayloadType.DiagnosticMessage, [0x07, 0x56, 0x0E, 0x80, 0xCC]);

        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(doip.IsConnected);
        Assert.Equal(0, doip.QueuedReceiveFrames);
        Assert.Equal(0, doip.QueuedReceiveBytes);
        Assert.NotNull(doip.LastError);
        Assert.Contains("overflow", doip.LastError, StringComparison.OrdinalIgnoreCase);

        var recvEx = await Assert.ThrowsAsync<DoIpException>(() => doip.ReceiveAsync(500, CancellationToken.None));
        Assert.Contains("overflow", recvEx.Message, StringComparison.OrdinalIgnoreCase);

        // 重连到会话 2：错误状态清零并恢复正常通信
        await doip.ConnectAsync("fake-doip-2", 13400);
        Assert.True(doip.IsConnected);
        Assert.Null(doip.LastError);
        await doip.SendAsync([0x22, 0xF1, 0x90], functional: false, CancellationToken.None);
        var resp = await doip.ReceiveAsync(2000, CancellationToken.None);
        Assert.Equal([0x62, 0xF1, 0x90], resp);
    }

    private static async Task SpinWaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out waiting for DoIP queue state.");
            await Task.Delay(5);
        }
    }

    private sealed class FakeDoIpStream : Stream
    {
        private readonly Channel<byte> _rxBytes = Channel.CreateUnbounded<byte>();
        private readonly Channel<(ushort Type, byte[] Payload)> _writtenFrames =
            Channel.CreateUnbounded<(ushort Type, byte[] Payload)>();
        private readonly TaskCompletionSource _diagWriteRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _aliveWriteRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;

        public TaskCompletionSource DiagnosticWriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AliveCheckWriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockDiagnosticWrites { get; init; }
        public Exception? DiagnosticWriteException { get; init; }
        public bool BlockAliveCheckWrites { get; init; }
        public Exception? AliveCheckWriteException { get; init; }
        public bool EchoDiagnosticResponse { get; init; }
        public bool IsDisposed => Volatile.Read(ref _disposed) == 1;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public void ReleaseDiagnosticWrite() => _diagWriteRelease.TrySetResult();
        public void ReleaseAliveCheckWrite() => _aliveWriteRelease.TrySetResult();

        public void EnqueueIncomingFrame(ushort type, ReadOnlySpan<byte> payload, byte version = 0x02)
        {
            var frame = DoIpFrame.Build(version, type, payload);
            foreach (var b in frame)
                _rxBytes.Writer.TryWrite(b);
        }

        public async Task<byte[]> WaitNextWrittenFrameAsync(ushort expectedType, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            while (true)
            {
                var (type, payload) = await _writtenFrames.Reader.ReadAsync(cts.Token);
                if (type == expectedType)
                    return payload;
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (IsDisposed)
                throw new ObjectDisposedException(nameof(FakeDoIpStream));

            try
            {
                var first = await _rxBytes.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (IsDisposed)
                    throw new ObjectDisposedException(nameof(FakeDoIpStream));
                buffer.Span[0] = first;
                var read = 1;
                while (read < buffer.Length && _rxBytes.Reader.TryRead(out var next))
                    buffer.Span[read++] = next;
                return read;
            }
            catch (ChannelClosedException)
            {
                return 0;
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length < DoIpFrame.HeaderLength)
                throw new InvalidDataException("Short DoIP frame");

            var span = buffer.Span;
            var type = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
            var len = (int)BinaryPrimitives.ReadUInt32BigEndian(span.Slice(4, 4));
            var payload = span.Slice(DoIpFrame.HeaderLength, len).ToArray();

            if (type == DoIpPayloadType.RoutingActivationRequest)
            {
                _writtenFrames.Writer.TryWrite((type, payload));
                EnqueueIncomingFrame(DoIpPayloadType.RoutingActivationResponse, [0x0E, 0x80, 0x07, 0x56, 0x10]);
                return;
            }

            if (type == DoIpPayloadType.DiagnosticMessage && BlockDiagnosticWrites)
            {
                DiagnosticWriteEntered.TrySetResult();
                await _diagWriteRelease.Task.ConfigureAwait(false);
                if (DiagnosticWriteException is not null)
                    throw DiagnosticWriteException;
            }

            if (type == DoIpPayloadType.AliveCheckResponse && BlockAliveCheckWrites)
            {
                AliveCheckWriteEntered.TrySetResult();
                await _aliveWriteRelease.Task.ConfigureAwait(false);
                if (AliveCheckWriteException is not null)
                    throw AliveCheckWriteException;
            }

            if (IsDisposed)
                throw new ObjectDisposedException(nameof(FakeDoIpStream));

            _writtenFrames.Writer.TryWrite((type, payload));

            if (type == DoIpPayloadType.DiagnosticMessage && EchoDiagnosticResponse && payload.Length > 4)
            {
                var udsReq = payload.AsSpan(4);
                var udsResp = new byte[udsReq.Length];
                udsReq.CopyTo(udsResp);
                udsResp[0] = (byte)(udsReq[0] + 0x40);
                var respPayload = new byte[4 + udsResp.Length];
                BinaryPrimitives.WriteUInt16BigEndian(respPayload, 0x0756);
                BinaryPrimitives.WriteUInt16BigEndian(respPayload.AsSpan(2), 0x0E80);
                udsResp.CopyTo(respPayload, 4);
                EnqueueIncomingFrame(DoIpPayloadType.DiagnosticMessage, respPayload);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _rxBytes.Writer.TryComplete();
                _writtenFrames.Writer.TryComplete();
            }
            base.Dispose(disposing);
        }
    }
}
