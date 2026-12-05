using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using M57.Core.Bench;
using M57.Core.Comm.Can;
using M57.Core.Comm.Fengke;
using M57.Core.Comm.Instruments;
using M57.Core.Comm.Rsu;
using M57.Core.Cycle;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;
using M57.Core.Simulation;

namespace M57.Core.Tests;

/// <summary>
/// 全量复查找出的问题的回归测试：SCPI 断线后写命令的确认、电流采集并发读取、PWM 占空比判定；
/// 以及审查这几项改动后补的修复：报错列出全部未确认写命令、FIN 不能确认写入、收尾关电重试、采集器释放、PWM 回读等待；
/// 再审查后补的：收尾继电器复位报错、电流轮询不吞写命令丢失、电源操作不被轮询插队、超时报未确认写命令、
/// 重试记下第一次失败且不重试超时、手动窗口电压回读、采集器释放不等通道打开。
/// </summary>
public sealed class RecheckFixTests
{
    /// <summary>逐字节读一行，保证模拟仪器不会顺带读走后面还没处理的命令。</summary>
    private static async Task<string?> ReadLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one, ct) == 1)
        {
            if (one[0] == (byte)'\n') return Encoding.ASCII.GetString(line.ToArray());
            line.Add(one[0]);
        }
        return line.Count == 0 ? null : Encoding.ASCII.GetString(line.ToArray());
    }

    private static Task ReplyAsync(NetworkStream stream, string line, CancellationToken ct) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\n"), ct).AsTask();

    /// <summary>等对端发来的字节都进了接收缓冲区，但不读走；这时关闭连接，协议栈会回 RST。</summary>
    private static async Task WaitForUnreadAsync(TcpClient client, int bytes, CancellationToken ct)
    {
        while (client.Available < bytes) await Task.Delay(5, ct);
    }

    [Fact]
    public async Task Scpi_write_after_the_instrument_closed_an_idle_connection_goes_out_on_a_new_connection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var idleClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            using (var first = await listener.AcceptTcpClientAsync(timeout.Token))
            {
                var stream = first.GetStream();
                Assert.Equal("*IDN?", await ReadLineAsync(stream, timeout.Token));
                await ReplyAsync(stream, "PSU", timeout.Token);
            }   // 仪器把空闲连接正常关掉（FIN）
            idleClosed.SetResult();
            using var second = await listener.AcceptTcpClientAsync(timeout.Token);
            return await ReadLineAsync(second.GetStream(), timeout.Token);
        });

        using var scpi = new ScpiTcpClient($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        Assert.Equal("PSU", await scpi.QueryAsync("*IDN?", timeout.Token));
        await idleClosed.Task.WaitAsync(timeout.Token);
        await Task.Delay(100, timeout.Token);
        // 对端关闭后 Connected 仍为 true：以前这条命令写进已关闭的连接，本地返回成功，命令却丢了
        await scpi.WriteAsync("OUTP ON", timeout.Token);
        Assert.Equal("OUTP ON", await server);
    }

    [Fact]
    public async Task Scpi_completion_query_does_not_confirm_a_write_that_was_lost_with_the_old_connection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var secondConnection = new List<string>();
        var server = Task.Run(async () =>
        {
            using (var first = await listener.AcceptTcpClientAsync(timeout.Token))
            {
                var stream = first.GetStream();
                Assert.Equal("VOLT 13.8", await ReadLineAsync(stream, timeout.Token));
                Assert.Equal("*OPC?", await ReadLineAsync(stream, timeout.Token));
                await ReplyAsync(stream, "1", timeout.Token);
                Assert.Equal("SYST:ERR?", await ReadLineAsync(stream, timeout.Token));
                await ReplyAsync(stream, "+0,\"No error\"", timeout.Token);
                // 电源掉线前没来得及处理 OUTP ON：它和随后的 *OPC? 都还在接收缓冲区里
                await WaitForUnreadAsync(first, "OUTP ON\n*OPC?\n".Length, timeout.Token);
            }
            // 重连后的新连接会正常回答 *OPC?；以前客户端在这里重试，把丢掉的 OUTP ON 当成已完成
            using var second = await listener.AcceptTcpClientAsync(timeout.Token);
            var replies = second.GetStream();
            while (await ReadLineAsync(replies, timeout.Token) is { } command)
            {
                lock (secondConnection) secondConnection.Add(command);
                if (command == "*OPC?") await ReplyAsync(replies, "1", timeout.Token);
                else if (command == "SYST:ERR?") await ReplyAsync(replies, "+0,\"No error\"", timeout.Token);
            }
        });

        using (var bench = new ScpiBench(new InstrumentConfig
        {
            PowerSupplyAddress = $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}",
            PowerSupplySetCommand = "VOLT {0}",
            PowerSupplyOnCommand = "OUTP ON",
            PowerSupplyCompletionQuery = "*OPC?",
            PowerSupplyErrorQuery = "SYST:ERR?",
            SettleMs = 0,
        }))
        {
            await bench.SetVoltageAsync(13.8, timeout.Token);
            // 具体类型要对：电流轮询靠它区分"写命令可能没送到"和普通读数失败
            var lost = await Assert.ThrowsAsync<UnconfirmedWriteException>(() => bench.SetOutputAsync(true, timeout.Token));
            Assert.Contains("OUTP ON", lost.Message);
            lock (secondConnection) Assert.Empty(secondConnection);

            // 报错之后再执行一次，会在新连接上重发 OUTP ON 并重新确认
            await bench.SetOutputAsync(true, timeout.Token);
            lock (secondConnection) Assert.Equal(new[] { "OUTP ON", "*OPC?", "SYST:ERR?" }, secondConnection);
        }
        await server;
    }

    [Fact]
    public async Task Scpi_reset_after_an_unconfirmed_write_is_reported_instead_of_answered_on_a_new_connection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondConnection = new List<string>();
        var server = Task.Run(async () =>
        {
            using (var first = await listener.AcceptTcpClientAsync(timeout.Token))
            {
                var stream = first.GetStream();
                Assert.Equal("*IDN?", await ReadLineAsync(stream, timeout.Token));
                await ReplyAsync(stream, "RELAY", timeout.Token);
                // 继电器板重启：收到的 RLY:K1 ON 还没处理就断开
                await WaitForUnreadAsync(first, "RLY:K1 ON\n".Length, timeout.Token);
            }
            dropped.SetResult();
            using var second = await listener.AcceptTcpClientAsync(timeout.Token);
            var replies = second.GetStream();
            while (await ReadLineAsync(replies, timeout.Token) is { } command)
            {
                lock (secondConnection) secondConnection.Add(command);
                if (command == "*OPC?") await ReplyAsync(replies, "1", timeout.Token);
            }
        });

        using (var scpi = new ScpiTcpClient($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"))
        {
            Assert.Equal("RELAY", await scpi.QueryAsync("*IDN?", timeout.Token));
            await scpi.WriteAsync("RLY:K1 ON", timeout.Token);
            await dropped.Task.WaitAsync(timeout.Token);
            await Task.Delay(100, timeout.Token);

            var lost = await Assert.ThrowsAnyAsync<IOException>(() => scpi.QueryAsync("*OPC?", timeout.Token));
            Assert.Contains("RLY:K1 ON", lost.Message);
            lock (secondConnection) Assert.Empty(secondConnection);

            // 只报一次，之后正常重连
            Assert.Equal("1", await scpi.QueryAsync("*OPC?", timeout.Token));
            lock (secondConnection) Assert.Equal(new[] { "*OPC?" }, secondConnection);
        }
        await server;
    }

    [Fact]
    public async Task Scpi_graceful_close_does_not_confirm_a_pending_write_on_a_new_connection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            using (var first = await listener.AcceptTcpClientAsync(timeout.Token))
                Assert.Equal("VOLT 13.8", await ReadLineAsync(first.GetStream(), timeout.Token));   // 读完命令后正常关闭（FIN）
            closed.SetResult();
            using var second = await listener.AcceptTcpClientAsync(timeout.Token);
            var stream = second.GetStream();
            var command = await ReadLineAsync(stream, timeout.Token);
            await ReplyAsync(stream, "0.012", timeout.Token);
            return command;
        });

        using var scpi = new ScpiTcpClient($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        await scpi.WriteAsync("VOLT 13.8", timeout.Token);
        await closed.Task.WaitAsync(timeout.Token);
        await Task.Delay(50, timeout.Token);
        // 写命令之后收到 FIN 仍有未确认写命令：首次查询 *OPC? 必须报错，不能在新连接上伪造对旧写的确认
        var lost = await Assert.ThrowsAsync<UnconfirmedWriteException>(() => scpi.QueryAsync("*OPC?", timeout.Token));
        Assert.Contains("VOLT 13.8", lost.Message);
        Assert.Contains("\"*OPC?\" was not sent", lost.Message);
        // 报错之后显式发送下一条命令，才在第二条连接上发送
        Assert.Equal("0.012", await scpi.QueryAsync("MEAS:CURR?", timeout.Token));
        Assert.Equal("MEAS:CURR?", await server);
    }

    private static byte[] CollectorFrame(double channel0mA)
    {
        var data = new byte[64];
        for (var i = 0; i < 8; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * 4), i == 0 ? (int)Math.Round(channel0mA * 1000) : unchecked((int)0x80000001));
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(32 + i * 4), 12_000_000);
        }
        return data;
    }

    [Fact]
    public async Task Collector_reads_that_overlap_take_turns_instead_of_clearing_each_other()
    {
        var bus = new CanBusConfig { Channel = "bus-" + Guid.NewGuid().ToString("N") };
        using var module = new VirtualCanAdapter();
        module.Open(bus);
        using var stop = new CancellationTokenSource();
        var sender = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                module.Send(new CanFrame(0x100, CollectorFrame(1.5)));
                await Task.Delay(10);
            }
        });
        try
        {
            using var collector = new FkCurrentCollector(new VirtualCanAdapter(), bus) { TimeoutMs = 1000, WindowMs = 100 };
            await collector.ReadSnapshotAsync();   // 先把通道打开，下面只看两次读取的帧缓冲会不会互相干扰
            // 手动遥测和测试步骤同时读：以前后结束的那个会拿到空缓冲，报 "No current data"
            var reads = await Task.WhenAll(collector.ReadSnapshotAsync(), collector.ReadSnapshotAsync());
            Assert.All(reads, snapshot =>
            {
                Assert.True(snapshot.Frames > 0);
                Assert.Equal(1.5, snapshot.CurrentsmA[0], 3);
            });
        }
        finally
        {
            stop.Cancel();
            await sender;
        }
    }

    [Fact]
    public async Task Pwm_duty_is_judged_against_the_commanded_duty_cycle()
    {
        Assert.Equal((25.0, 35.0), ScriptLabViewExecutor.PwmDutyLimits(30));
        Assert.Equal((0.0, 7.0), ScriptLabViewExecutor.PwmDutyLimits(2));
        Assert.Equal((93.0, 100.0), ScriptLabViewExecutor.PwmDutyLimits(98));

        await using var hub = new DeviceHub();
        var profile = ProfileFactory.CreateL243();
        await hub.StartSimulationAsync(profile);
        var step = new TestItemDefinition
        {
            Id = "pwm-30",
            Group = "Synthetic",
            Name = "200|30",
            Executor = ScriptFormat.LabViewExecutor,
            Params = new JsonObject { ["lv_type"] = "PWM", ["lv_command"] = "200|30", ["src_type"] = "PWM" },
        };
        var res = await ScriptDebugRunner.RunAsync(hub, ExecutorRegistry.CreateDefault(), profile,
            new TestProject { UseSimulation = true }, step, _ => { }, CancellationToken.None);

        Assert.True(res.Status == TestStatus.Pass, $"{res.Status} {res.Message}");
        var duty = Assert.Single(res.Measurements, m => m.Name == "PWM Duty");
        Assert.Equal(30, duty.Numeric!.Value, 1);
        // 以前判定范围是 0~100，任何回读值（包括 0% 或 100% 的常电平）都算通过
        Assert.Equal(25, duty.Min);
        Assert.Equal(35, duty.Max);
    }

    // ---------------- 审查上面几项改动后补的修复 ----------------

    [Fact]
    public async Task Scpi_reset_report_names_every_write_sent_since_the_last_reply()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            using (var first = await listener.AcceptTcpClientAsync(timeout.Token))
            {
                var stream = first.GetStream();
                Assert.Equal("*IDN?", await ReadLineAsync(stream, timeout.Token));
                await ReplyAsync(stream, "PSU", timeout.Token);
                // 没有配置完成查询：两条写命令都还在接收缓冲区里就断开
                await WaitForUnreadAsync(first, "VOLT 13.8\nOUTP ON\n".Length, timeout.Token);
            }
            dropped.SetResult();
            using var second = await listener.AcceptTcpClientAsync(timeout.Token);
            var replies = second.GetStream();
            while (await ReadLineAsync(replies, timeout.Token) is { } command)
                if (command == "*OPC?") await ReplyAsync(replies, "1", timeout.Token);
        });

        using (var scpi = new ScpiTcpClient($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"))
        {
            Assert.Equal("PSU", await scpi.QueryAsync("*IDN?", timeout.Token));
            await scpi.WriteAsync("VOLT 13.8", timeout.Token);
            await scpi.WriteAsync("OUTP ON", timeout.Token);
            await dropped.Task.WaitAsync(timeout.Token);
            await Task.Delay(100, timeout.Token);

            // 只报最后一条的话，看起来像是 VOLT 13.8 已经生效、只要重发 OUTP ON
            var lost = await Assert.ThrowsAnyAsync<IOException>(() => scpi.QueryAsync("*OPC?", timeout.Token));
            Assert.Contains("\"VOLT 13.8\", \"OUTP ON\" were sent", lost.Message);
            Assert.Equal("1", await scpi.QueryAsync("*OPC?", timeout.Token));
        }
        await server;
    }

    [Fact]
    public async Task Scpi_reset_report_lists_the_latest_writes_and_counts_the_earlier_ones()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var commands = Enumerable.Range(1, 7).Select(i => $"RLY:K{i} ON").ToArray();
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            // 继电器板从不回复，写命令一直没有确认
            using (var first = await listener.AcceptTcpClientAsync(timeout.Token))
                await WaitForUnreadAsync(first, commands.Sum(c => c.Length + 1), timeout.Token);
            dropped.SetResult();
        });

        using var scpi = new ScpiTcpClient($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        foreach (var command in commands) await scpi.WriteAsync(command, timeout.Token);
        await dropped.Task.WaitAsync(timeout.Token);
        await Task.Delay(100, timeout.Token);
        var lost = await Assert.ThrowsAnyAsync<IOException>(() => scpi.WriteAsync("RLY:K8 ON", timeout.Token));
        Assert.Contains("2 earlier commands and \"RLY:K3 ON\", \"RLY:K4 ON\", \"RLY:K5 ON\", \"RLY:K6 ON\", \"RLY:K7 ON\" were sent", lost.Message);
        Assert.Contains("\"RLY:K8 ON\" was not sent", lost.Message);
        await server;
    }

    [Fact]
    public async Task Power_off_is_sent_on_a_new_connection_when_the_first_attempt_is_refused()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            // 电源在长步骤期间断开了连接，之前的 VOLT 13.8 一直没确认
            using (var first = await listener.AcceptTcpClientAsync(timeout.Token))
                await WaitForUnreadAsync(first, "VOLT 13.8\n".Length, timeout.Token);
            dropped.SetResult();
            using var second = await listener.AcceptTcpClientAsync(timeout.Token);
            return await ReadLineAsync(second.GetStream(), timeout.Token);
        });

        using var scpi = new ScpiTcpClient($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        await scpi.WriteAsync("VOLT 13.8", timeout.Token);
        await dropped.Task.WaitAsync(timeout.Token);
        await Task.Delay(100, timeout.Token);
        // 第一次 OUTP OFF 因为 VOLT 13.8 没确认被拒发；测试结束关电时重试一次，在新连接上发出去
        var first = await InstrumentCommands.RetryOnceAsync(() => scpi.WriteAsync("OUTP OFF", timeout.Token));
        Assert.Equal("OUTP OFF", await server);
        var refused = Assert.IsType<UnconfirmedWriteException>(first);
        Assert.Contains("VOLT 13.8", refused.Message);
    }

    [Fact]
    public async Task Retry_once_reports_both_failures_and_does_not_retry_a_cancellation()
    {
        var calls = 0;
        Task Fail() => Task.FromException(++calls == 1 ? new IOException("refused") : (Exception)new TimeoutException("no answer"));
        var error = await Assert.ThrowsAsync<IOException>(() => InstrumentCommands.RetryOnceAsync(Fail));
        Assert.Equal(2, calls);
        Assert.Contains("refused", error.Message);
        Assert.Contains("no answer", error.Message);

        calls = 0;
        Task Cancelled()
        {
            calls++;
            return Task.FromCanceled(new CancellationToken(canceled: true));
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InstrumentCommands.RetryOnceAsync(Cancelled));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Collector_read_queued_when_the_collector_is_disposed_does_not_reopen_the_channel()
    {
        var channel = new GatedCanAdapter();
        using var stop = new CancellationTokenSource();
        var sender = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                channel.Deliver(new CanFrame(0x100, CollectorFrame(1.5)));
                await Task.Delay(10);
            }
        });
        try
        {
            var collector = new FkCurrentCollector(channel, new CanBusConfig()) { TimeoutMs = 1000, WindowMs = 200 };
            await collector.ReadSnapshotAsync();
            var inFlight = collector.ReadSnapshotAsync();
            var queued = collector.ReadSnapshotAsync();
            // 例如重新配置仪器时释放了旧采集器：以前排在后面的读取会重新打开通道，之后再没人关它
            collector.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
            await Record.ExceptionAsync(() => inFlight);   // 正在进行的这次可能拿到部分数据，也可能超时
            Assert.Equal(1, channel.Opens);
            Assert.False(channel.IsOpen);
        }
        finally
        {
            stop.Cancel();
            await sender;
        }
    }

    [Fact]
    public async Task Pwm_input_is_read_only_after_the_new_output_has_settled()
    {
        Assert.Equal(100, ScriptLabViewExecutor.PwmSettleMs(200));
        Assert.Equal(300, ScriptLabViewExecutor.PwmSettleMs(10));
        Assert.Equal(3000, ScriptLabViewExecutor.PwmSettleMs(0.5));
        Assert.Equal(100, ScriptLabViewExecutor.PwmSettleMs(0));

        // PWMO45 在槽位 5（127.0.0.5），PWMI45 在槽位 4（127.0.0.4），同一个端口。
        // PWMI45 回读的是最近测到的周期：新设置生效后 40 ms 内还报上一个设置的 50%
        using var pwmo = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.5"), 0));
        var port = ((IPEndPoint)pwmo.Client.LocalEndPoint!).Port;
        using var pwmi = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.4"), port));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        long appliedAt = 0;
        var output = Task.Run(async () =>
        {
            var request = await pwmo.ReceiveAsync(timeout.Token);
            Interlocked.Exchange(ref appliedAt, Environment.TickCount64);
            await pwmo.SendAsync(AsLxiReply(request.Buffer.ToArray()), request.RemoteEndPoint, timeout.Token);
        });
        var input = Task.Run(async () =>
        {
            var request = await pwmi.ReceiveAsync(timeout.Token);
            const uint periodNs = 5_000_000;   // 200 Hz
            var settled = Environment.TickCount64 - Interlocked.Read(ref appliedAt) >= 40;
            var highNs = settled ? periodNs * 3 / 10 : periodNs / 2;
            var reply = request.Buffer.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(9, 4), highNs);
            BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(13, 4), periodNs - highNs);
            await pwmi.SendAsync(AsLxiReply(reply), request.RemoteEndPoint, timeout.Token);
        });

        using var rsu = new LxiRsuClient(simulated: false) { SubnetPrefix = "127.0.0", Port = port, TimeoutMs = 2000 };
        var measured = await ScriptLabViewExecutor.SetAndReadPwmAsync(rsu, pwmoPos: 5, pwmiPos: 4, channel: 1,
            frequencyHz: 200, dutyPercent: 30, timeout.Token);
        await Task.WhenAll(output, input);
        Assert.Equal(200, measured.FrequencyHz, 1);
        // 以前设完立刻读，拿到的是上一个设置的 50%，按 25~35% 判定会误判 FAIL
        Assert.Equal(30, measured.DutyPercent, 1);
    }

    private static byte[] AsLxiReply(byte[] frame)
    {
        frame[0] = 0x55;
        frame[1] = 0xAA;
        frame[^1] = LxiRsuClient.ComputeChecksum(frame.AsSpan(0, frame.Length - 1));
        return frame;
    }

    // ---------------- 再审查后补的修复 ----------------

    private sealed class LogRecorder
    {
        private readonly List<(string Level, string Message)> _entries = new();
        public void Log(string level, string message) { lock (_entries) _entries.Add((level, message)); }
        public (string Level, string Message)[] Entries { get { lock (_entries) return _entries.ToArray(); } }
        public void Clear() { lock (_entries) _entries.Clear(); }
    }

    /// <summary>SetOutputAsync 按顺序抛出给定的异常，之后成功；电流读数由 Measure 决定。</summary>
    private sealed class ScriptedPowerSupply(params Exception[] failures) : IPowerSupply
    {
        private readonly Queue<Exception> _failures = new(failures);
        public int OutputCalls { get; private set; }
        public Func<CancellationToken, Task<double?>> Measure { get; init; } = _ => Task.FromResult<double?>(null);
        public Task SetVoltageAsync(double volts, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOutputAsync(bool on, CancellationToken ct = default)
        {
            OutputCalls++;
            return _failures.TryDequeue(out var failure) ? Task.FromException(failure) : Task.CompletedTask;
        }
        public Task<double?> MeasureOutputCurrentAmpsAsync(CancellationToken ct = default) => Measure(ct);
    }

    /// <summary>按先后记录命令的假 SCPI 会话；HoldWrites 时写命令卡在 ReleaseWrites 上，模拟写命令和确认查询之间的空档。</summary>
    private sealed class GatedScpiSession(Func<string, string> reply) : IScpiSession
    {
        private readonly List<string> _commands = new();
        public bool HoldWrites { get; init; }
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseWrites { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string[] Commands { get { lock (_commands) return _commands.ToArray(); } }

        public async Task WriteAsync(string command, CancellationToken ct = default)
        {
            lock (_commands) _commands.Add(command);
            WriteStarted.TrySetResult();
            if (HoldWrites) await ReleaseWrites.Task.WaitAsync(ct);
        }

        public Task<string> QueryAsync(string command, CancellationToken ct = default)
        {
            lock (_commands) _commands.Add(command);
            return Task.FromResult(reply(command));
        }

        public void Dispose() { }
    }

    [Theory]
    [InlineData("0", "13.5", "0")]
    [InlineData("1", "12.0", "13.5")]
    [InlineData("1", "13.5", "12.0")]
    public async Task DmcManualPower_rejects_unexpected_final_readback_and_rolls_back(
        string finalOutput, string finalSetpoint, string finalVoltage)
    {
        var outputReads = 0;
        var setpointReads = 0;
        var voltageReads = 0;
        var limitReads = 0;
        using var supply = new GatedScpiSession(command => command switch
        {
            "*IDN?" => "ITECH Electronics,IT6726C,SN0001,1.0",
            "OUTP?" => ++outputReads switch { 3 => "1", 4 => finalOutput, _ => "0" },
            "VOLT?" => ++setpointReads == 2 ? finalSetpoint : "13.5",
            "VOLT:PROT?" => "18.0",
            "VOLT:PROT:STAT?" => "1",
            "CURR?" => ++limitReads == 2 ? "5.0" : "3.0",
            "MEAS:VOLT?" => ++voltageReads switch { 2 => "13.5", 3 => finalVoltage, _ => "0" },
            "MEAS:CURR?" => "0.1",
            _ => throw new InvalidOperationException($"Unexpected SCPI query: {command}"),
        });
        var config = new DmcManualConfig();
        await Assert.ThrowsAsync<IOException>(() => config.EnablePowerAsync(supply, 13.5, 5.0, 0, 0.5, _ => { }, CancellationToken.None));
        Assert.Equal(new[] { "CURR 5", "OUTP ON", "OUTP OFF", "CURR 3" }, supply.Commands.Where(c => !c.EndsWith('?')));
    }

    /// <summary>假 CAN 通道：记录打开和关闭的次数；ReleaseOpen 复位时 Open 卡住（最多 2 s），模拟原生打开很慢。</summary>
    private sealed class GatedCanAdapter : ICanAdapter
    {
        private int _opens, _disposes;
        private volatile bool _opening, _disposedWhileOpening, _isOpen;
        public ManualResetEventSlim OpenStarted { get; } = new();
        public ManualResetEventSlim ReleaseOpen { get; } = new(initialState: true);
        public int Opens => Volatile.Read(ref _opens);
        public int Disposes => Volatile.Read(ref _disposes);
        public bool DisposedWhileOpening => _disposedWhileOpening;
        public string Name => "gated";
        public bool IsOpen => _isOpen;
        public event Action<CanFrame>? FrameReceived;

        public void Open(CanBusConfig config)
        {
            Interlocked.Increment(ref _opens);
            _opening = true;
            OpenStarted.Set();
            ReleaseOpen.Wait(TimeSpan.FromSeconds(2));
            _isOpen = true;
            _opening = false;
        }

        public void Close() => _isOpen = false;
        public void Send(CanFrame frame) { }
        public void Deliver(CanFrame frame) => FrameReceived?.Invoke(frame);

        public void Dispose()
        {
            if (_opening) _disposedWhileOpening = true;
            Interlocked.Increment(ref _disposes);
            _isOpen = false;
        }
    }

    [Fact]
    public async Task Run_end_relay_reset_failure_is_reported_instead_of_ignored()
    {
        var log = new LogRecorder();
        // 134 台架断电走 DMC：以前复位失败直接吞掉，KL30 / IGON 可能还吸合着，日志里什么都没有
        var attempts = 0;
        void Flaky()
        {
            if (++attempts == 1) throw new TimeoutException("The operation has timed out.");
        }
        void Dead() => throw new InvalidOperationException("DMC channel 1 readback did not match the command.");

        Assert.False(await InstrumentCommands.ResetRelaysAsync([("Station 1", Flaky), ("Station 2", Dead)], log.Log));
        Assert.Equal(2, attempts);   // 串口超时很短，偶发丢字节也是超时：重试一次
        Assert.Contains(log.Entries, e => e.Level == "WARN" && e.Message.Contains("Station 1") && e.Message.Contains("timed out"));
        Assert.Contains(log.Entries, e => e.Level == "ERROR" && e.Message.Contains("Station 2") && e.Message.Contains("readback did not match"));

        log.Clear();
        Assert.True(await InstrumentCommands.ResetRelaysAsync([("Station 1", () => { })], log.Log));
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task Run_end_power_off_logs_a_failed_first_attempt_and_does_not_wait_twice_for_a_dead_supply()
    {
        var log = new LogRecorder();
        // 第一次被拒、重试成功：输出已经关了，但第一次的原因要记下来（以前重试成功就丢了）
        var refusedOnce = new ScriptedPowerSupply(new UnconfirmedWriteException("\"VOLT 13.8\" was sent, so the instrument may not have received it."));
        Assert.True(await InstrumentCommands.SwitchOffAsync([refusedOnce], log.Log));
        Assert.Equal(2, refusedOnce.OutputCalls);
        Assert.Contains(log.Entries, e => e.Level == "WARN" && e.Message.Contains("VOLT 13.8"));

        // 电源掉线、等满超时：以前再重试一次，收尾要多卡一个超时
        log.Clear();
        var offline = new ScriptedPowerSupply(new TimeoutException("Instrument 10.0.0.9:5025 did not respond to command OUTP OFF"));
        Assert.False(await InstrumentCommands.SwitchOffAsync([offline], log.Log));
        Assert.Equal(1, offline.OutputCalls);
        Assert.Contains(log.Entries, e => e.Level == "ERROR" && e.Message.Contains("did not respond"));
    }

    [Fact]
    public async Task Retry_once_returns_the_first_failure_and_retries_a_timeout_only_when_asked()
    {
        var calls = 0;
        Task FailOnce() => ++calls == 1 ? Task.FromException(new IOException("refused")) : Task.CompletedTask;
        Assert.Equal("refused", (await InstrumentCommands.RetryOnceAsync(FailOnce))?.Message);
        Assert.Equal(2, calls);

        calls = 0;
        Assert.Null(await InstrumentCommands.RetryOnceAsync(() => { calls++; return Task.CompletedTask; }));
        Assert.Equal(1, calls);

        calls = 0;
        Task TimeOut()
        {
            calls++;
            return Task.FromException(new TimeoutException("no answer"));
        }
        await Assert.ThrowsAsync<TimeoutException>(() => InstrumentCommands.RetryOnceAsync(TimeOut));
        Assert.Equal(1, calls);

        // 超时连带未确认写命令的报告也算超时
        calls = 0;
        await Assert.ThrowsAsync<UnconfirmedWriteException>(() => InstrumentCommands.RetryOnceAsync(() =>
        {
            calls++;
            return Task.FromException(new UnconfirmedWriteException("no answer", new TimeoutException()));
        }));
        Assert.Equal(1, calls);

        calls = 0;
        var both = await Assert.ThrowsAsync<IOException>(() => InstrumentCommands.RetryOnceAsync(TimeOut, retryAfterTimeout: true));
        Assert.Equal(2, calls);
        Assert.Contains("Retry failed", both.Message);
    }

    [Fact]
    public async Task Current_poll_does_not_cancel_its_query_and_reports_a_lost_write()
    {
        var log = new LogRecorder();
        CancellationToken passed = new(canceled: true);
        var psu = new ScriptedPowerSupply { Measure = ct => { passed = ct; return Task.FromResult<double?>(0.25); } };
        Assert.Equal(0.25, await InstrumentCommands.PollOutputCurrentAsync(psu, log.Log));
        // 以前轮询 800 ms 就取消查询：取消一条已经发出的查询会断开连接，之前没确认的写命令就报不出来了
        Assert.False(passed.CanBeCanceled);

        // "写命令可能没送到"只报一次：以前落到轮询上就被吞掉了
        var lost = new ScriptedPowerSupply
        {
            Measure = _ => Task.FromException<double?>(new UnconfirmedWriteException("\"VOLT 13.8\" was sent, so the instrument may not have received it.")),
        };
        Assert.Null(await InstrumentCommands.PollOutputCurrentAsync(lost, log.Log));
        Assert.Contains(log.Entries, e => e.Level == "ERROR" && e.Message.Contains("VOLT 13.8"));

        // 普通的读数失败照旧忽略，下一次再读
        log.Clear();
        var slow = new ScriptedPowerSupply { Measure = _ => Task.FromException<double?>(new TimeoutException("no answer")) };
        Assert.Null(await InstrumentCommands.PollOutputCurrentAsync(slow, log.Log));
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task Power_supply_readings_wait_until_a_write_and_its_completion_check_are_done()
    {
        var session = new GatedScpiSession(command => command switch
        {
            "*OPC?" => "1",
            "SYST:ERR?" => "+0,\"No error\"",
            "MEAS:CURR?" => "0.250",
            "MEAS:CURR:DC?" => "0.0005",
            _ => throw new InvalidOperationException("unexpected " + command),
        }) { HoldWrites = true };
        // 电源和电流表是同一台仪器：共用一条会话
        var bench = new ScpiBench(new InstrumentConfig
        {
            PowerSupplySetCommand = "VOLT {0}",
            PowerSupplyCompletionQuery = "*OPC?",
            PowerSupplyErrorQuery = "SYST:ERR?",
            PowerSupplyReadCurrentCommand = "MEAS:CURR?",
            MeterQueryCommand = "MEAS:CURR:DC?",
        }, session, session);

        var set = bench.SetVoltageAsync(13.8);
        await session.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // 运行中的电流轮询正好在写命令发出、*OPC? 还没发的时候查询：以前它插在两者之间
        var poll = bench.MeasureOutputCurrentAmpsAsync();
        var meter = bench.MeasureCurrentmAAsync();
        await Task.Delay(100);
        Assert.False(poll.IsCompleted, "the current poll ran between the write and its completion check");
        Assert.False(meter.IsCompleted, "the meter query ran between the write and its completion check");

        session.ReleaseWrites.SetResult();
        await set;
        Assert.Equal(0.25, await poll);
        Assert.Equal(0.5, await meter, 6);
        Assert.Equal(new[] { "VOLT 13.8", "*OPC?", "SYST:ERR?" }, session.Commands[..3]);
        Assert.Equal(new[] { "MEAS:CURR:DC?", "MEAS:CURR?" }, session.Commands[3..].Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Scpi_timeout_after_an_unconfirmed_write_names_the_write()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        static async Task WaitForCloseAsync(NetworkStream stream, CancellationToken ct)
        {
            try { Assert.Null(await ReadLineAsync(stream, ct)); }
            catch (IOException) { /* 客户端关闭时也可能是 RST */ }
        }
        var server = Task.Run(async () =>
        {
            // 电源忙：命令都收下了，但一直不回复，直到客户端超时关掉连接
            using (var first = await listener.AcceptTcpClientAsync(timeout.Token))
            {
                var stream = first.GetStream();
                Assert.Equal("VOLT 13.8", await ReadLineAsync(stream, timeout.Token));
                Assert.Equal("*OPC?", await ReadLineAsync(stream, timeout.Token));
                await WaitForCloseAsync(stream, timeout.Token);
            }
            using var second = await listener.AcceptTcpClientAsync(timeout.Token);
            var replies = second.GetStream();
            Assert.Equal("*IDN?", await ReadLineAsync(replies, timeout.Token));
            await WaitForCloseAsync(replies, timeout.Token);
        });

        using (var scpi = new ScpiTcpClient($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}") { TimeoutMs = 300 })
        {
            await scpi.WriteAsync("VOLT 13.8", timeout.Token);
            // 以前只报超时：把超时当瞬态错误的调用方（电流轮询）会把这条可能丢了的写命令一起忽略
            var lost = await Assert.ThrowsAsync<UnconfirmedWriteException>(() => scpi.QueryAsync("*OPC?", timeout.Token));
            Assert.IsType<TimeoutException>(lost.InnerException);
            Assert.Contains("may not have received \"VOLT 13.8\"", lost.Message);

            // 没有未确认的写命令时照旧是普通超时（步骤判 FAIL）
            await Assert.ThrowsAsync<TimeoutException>(() => scpi.QueryAsync("*IDN?", timeout.Token));
        }
        await server;
    }

    [Fact]
    public async Task Power_supply_output_voltage_is_read_back_for_the_manual_window()
    {
        Assert.Equal("MEAS:VOLT?", new InstrumentConfig().PowerSupplyReadVoltageCommand);
        var session = new GatedScpiSession(command => command == "MEAS:VOLT?" ? "+1.380000E+01" : "ERR");
        var config = new InstrumentConfig { PowerSupplyReadVoltageCommand = "MEAS:VOLT?" };
        // 以前手动窗口的输出电压从来没有读过，一直显示 0.00
        Assert.Equal(13.8, (await new ScpiBench(config, session, session).MeasureOutputVoltageAsync())!.Value, 6);
        Assert.Equal(new[] { "MEAS:VOLT?" }, session.Commands);

        // 回复解析不了要报错，不能当成 0 V
        var garbled = new GatedScpiSession(_ => "ERR");
        await Assert.ThrowsAsync<InvalidDataException>(() => new ScpiBench(config, garbled, garbled).MeasureOutputVoltageAsync());
        // 清空查询表示电源不支持
        var none = new InstrumentConfig { PowerSupplyReadVoltageCommand = "" };
        Assert.Null(await new ScpiBench(none, session, session).MeasureOutputVoltageAsync());

        // 仿真电源跟着设定电压和输出开关
        var sim = new SimulatedBench(new SimulatedEcu(ProfileFactory.CreateL243()));
        await sim.SetVoltageAsync(13.5);
        await sim.SetOutputAsync(true);
        Assert.Equal(13.5, await sim.MeasureOutputVoltageAsync());
        await sim.SetOutputAsync(false);
        Assert.Equal(0.0, await sim.MeasureOutputVoltageAsync());
    }

    [Fact]
    public async Task Collector_dispose_does_not_wait_for_a_channel_that_is_still_opening()
    {
        var channel = new GatedCanAdapter();
        channel.ReleaseOpen.Reset();
        var collector = new FkCurrentCollector(channel, new CanBusConfig()) { TimeoutMs = 500, WindowMs = 50 };
        var read = Task.Run(() => collector.ReadSnapshotAsync());
        Assert.True(channel.OpenStarted.Wait(TimeSpan.FromSeconds(5)), "the read never started opening the channel");

        // 以前打开通道时一直拿着锁，Dispose（可能在界面线程上）要等原生打开结束
        var clock = Stopwatch.StartNew();
        collector.Dispose();
        Assert.True(clock.ElapsedMilliseconds < 500, $"Dispose waited {clock.ElapsedMilliseconds} ms for the channel to open");
        Assert.Equal(0, channel.Disposes);   // 也不能和打开同时关

        channel.ReleaseOpen.Set();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => read);
        Assert.Equal(1, channel.Disposes);   // 打开结束后由那次读取关掉
        Assert.False(channel.DisposedWhileOpening);
        Assert.False(channel.IsOpen);
    }

    [Fact]
    public void SharedBench_classifies_CmwRf_DsgRf_and_SharedPower_groups_correctly()
    {
        var cmwItem = new TestItemDefinition { Id = "RF1", Group = "WIFI_TEST" };
        var dsgItem = new TestItemDefinition { Id = "FM1", Group = "FM87" };
        var dsgStep = new TestItemDefinition { Id = "AM1", Group = "Custom", Params = new JsonObject { ["lv_type"] = "RF_OFF" } };
        var bubItem = new TestItemDefinition { Id = "BUB1", Group = "BUB_Sleep_8V" };
        var pwrStep = new TestItemDefinition { Id = "P1", Group = "Other", Params = new JsonObject { ["lv_type"] = "Power" } };
        var normalItem = new TestItemDefinition { Id = "CAN1", Group = "CAN" };

        Assert.Equal(SharedInstrumentLockKind.CmwRf, SharedBenchCoordinator.GetGroupLockKind(cmwItem));
        Assert.Equal(SharedInstrumentLockKind.DsgRf, SharedBenchCoordinator.GetGroupLockKind(dsgItem));
        Assert.Equal(SharedInstrumentLockKind.DsgRf, SharedBenchCoordinator.GetGroupLockKind(dsgStep));
        // 共享电源调压改为所有工位同步执行（SetSharedVoltageAsync），不再按分组独占
        Assert.Equal(SharedInstrumentLockKind.None, SharedBenchCoordinator.GetGroupLockKind(bubItem));
        Assert.Equal(SharedInstrumentLockKind.None, SharedBenchCoordinator.GetGroupLockKind(pwrStep));
        Assert.Equal(SharedInstrumentLockKind.None, SharedBenchCoordinator.GetGroupLockKind(normalItem));
    }

    [Theory]
    [InlineData(new[] { true }, 1, TestStatus.Pass)]                 // 第一次 PASS 不重测
    [InlineData(new[] { false, false, true }, 3, TestStatus.Pass)]   // FAIL 后重测，PASS 即停
    [InlineData(new[] { false, false, false }, 3, TestStatus.Fail)]  // 测满次数，以最后一次为准
    public async Task StepRetry_stops_on_first_pass_and_otherwise_retests_up_to_the_set_count(bool[] passes, int expectedCalls, TestStatus expected)
    {
        var item = new TestItemDefinition
        {
            Id = "IO-R010", Name = "ADC", Executor = ScriptFormat.LabViewExecutor,
            Params = new JsonObject { ["retry_count"] = 3, ["lv_type"] = "ADC" },
        };
        var calls = 0;
        var logs = new List<string>();
        var (result, stopped) = await StepRetry.RunAsync(item, _ =>
        {
            var pass = passes[Math.Min(calls, passes.Length - 1)];
            calls++;
            return Task.FromResult((new TestResult { ItemId = item.Id, Status = pass ? TestStatus.Pass : TestStatus.Fail, Message = $"call {calls}" }, true));
        }, logs.Add, CancellationToken.None);

        Assert.True(stopped);
        Assert.Equal(expectedCalls, calls);
        Assert.Equal(expected, result.Status);
        Assert.Equal(expectedCalls - 1, logs.Count);
        if (expectedCalls > 1) Assert.StartsWith($"[Attempt {expectedCalls}/3] call {expectedCalls}", result.Message);
    }

    [Fact]
    public void StepRetry_leaves_UDS_and_LVDS_retries_to_their_executors()
    {
        var uds = new TestItemDefinition { Executor = ScriptFormat.UdsExecutor, Params = new JsonObject { ["retry_count"] = 5 } };
        var lvds = new TestItemDefinition { Executor = ScriptFormat.LabViewExecutor, Params = new JsonObject { ["retry_count"] = 5, ["lv_type"] = "LvdsGet" } };
        var can = new TestItemDefinition { Executor = ScriptFormat.CanExecutor, Params = new JsonObject { ["retry_count"] = 5 } };
        Assert.Equal(1, StepRetry.Attempts(uds));
        Assert.Equal(1, StepRetry.Attempts(lvds));
        Assert.Equal(5, StepRetry.Attempts(can));
    }

    [Fact]
    public void SharedBench_follows_TestGroup_sequence_P_parallel_and_S_serial()
    {
        static TestItemDefinition Item(string group, string seq, string? lvType = null)
        {
            var p = new JsonObject { [ScriptFormat.GroupSequenceParam] = seq };
            if (lvType is not null) p["lv_type"] = lvType;
            return new TestItemDefinition { Id = group + "1", Group = group, Params = p };
        }

        // S：WIFI_TEST / BT_GET / RF_TX / RF_RX 整组轮流
        Assert.Equal(SharedInstrumentLockKind.CmwRf, SharedBenchCoordinator.GetGroupLockKind(Item("WIFI_TEST", "S")));
        Assert.Equal(SharedInstrumentLockKind.CmwRf, SharedBenchCoordinator.GetGroupLockKind(Item("BT_GET", "S")));
        Assert.Equal(SharedInstrumentLockKind.CmwRf, SharedBenchCoordinator.GetGroupLockKind(Item("RF_TX", "S")));
        Assert.Equal(SharedInstrumentLockKind.CmwRf, SharedBenchCoordinator.GetGroupLockKind(Item("RF_RX", "S")));
        Assert.Equal(SharedInstrumentLockKind.SerialGroup, SharedBenchCoordinator.GetGroupLockKind(Item("CustomS", "S")));
        // P：不再按分组名整组独占
        Assert.Equal(SharedInstrumentLockKind.None, SharedBenchCoordinator.GetGroupLockKind(Item("BT_CFG_P", "P")));
        Assert.Equal(SharedInstrumentLockKind.None, SharedBenchCoordinator.GetGroupLockKind(Item("CMW_OFF", "P")));
        Assert.Equal(SharedInstrumentLockKind.None, SharedBenchCoordinator.GetGroupLockKind(Item("FM87", "P")));
        Assert.Equal(SharedInstrumentLockKind.None, SharedBenchCoordinator.GetGroupLockKind(Item("BUB_Sleep_8V", "P")));
        // P 分组里真正操作共享仪器的单步仍按仪器独占
        Assert.Equal(SharedInstrumentLockKind.DsgRf, SharedBenchCoordinator.GetGroupLockKind(Item("FM87", "P", "FM")));
        Assert.Equal(SharedInstrumentLockKind.None, SharedBenchCoordinator.GetGroupLockKind(Item("BUB_Sleep_8V", "P", "Power")));
        // S 分组里的共享电源调压也不能持锁等待（否则与排队工位互相卡死）
        var sPower = Item("RF_TX", "S", "Power");
        sPower.Executor = ScriptFormat.LabViewExecutor;
        Assert.Equal(SharedInstrumentLockKind.None, SharedBenchCoordinator.GetGroupLockKind(sPower));
    }

    private sealed class CountingSupply : IPowerSupply
    {
        public readonly List<double> Volts = new();
        public Task SetVoltageAsync(double volts, CancellationToken ct = default) { lock (Volts) Volts.Add(volts); return Task.CompletedTask; }
        public Task SetOutputAsync(bool on, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task SharedVoltage_waits_for_all_running_stations_then_sets_once()
    {
        var psu = new CountingSupply();
        var bench = new SharedBenchCoordinator(psu, null);
        bench.BeginRun([0, 1, 2]);

        var s0 = bench.SetSharedVoltageAsync(0, 8, CancellationToken.None);
        var s1 = bench.SetSharedVoltageAsync(1, 8, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(s0.IsCompleted);           // 工位 3 还在做别的测试，不能先降压
        Assert.Empty(psu.Volts);

        var s2 = bench.SetSharedVoltageAsync(2, 8, CancellationToken.None);
        await Task.WhenAll(s0, s1, s2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([8.0], psu.Volts);         // 只设一次

        // 下一次调压（回 14 V）同样同步；结束的工位退出后不再等它
        var b0 = bench.SetSharedVoltageAsync(0, 14, CancellationToken.None);
        var b1 = bench.SetSharedVoltageAsync(1, 14, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(b0.IsCompleted);
        bench.Leave(2);
        await Task.WhenAll(b0, b1).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([8.0, 14.0], psu.Volts);
    }

    [Fact]
    public async Task GroupBoundary_AM_FM_groups_wait_for_all_running_stations()
    {
        var bench = new SharedBenchCoordinator(null, null);
        bench.BeginRun([0, 1, 2]);

        // 进入 FM：工位 1、2 先到，工位 3 还在做上一组，不能先开始 FM
        var e0 = bench.PassGroupBoundaryAsync(0, "BT_GET", "FM", CancellationToken.None);
        var e1 = bench.PassGroupBoundaryAsync(1, "BT_GET", "FM", CancellationToken.None);
        await Task.Delay(100);
        Assert.False(e0.IsCompleted);
        Assert.False(e1.IsCompleted);
        var e2 = bench.PassGroupBoundaryAsync(2, "BT_GET", "FM", CancellationToken.None);
        await Task.WhenAll(e0, e1, e2).WaitAsync(TimeSpan.FromSeconds(5));

        // FM 做完进 FM87：要等所有工位都做完 FM；中途结束的工位退出后不再等它
        var x0 = bench.PassGroupBoundaryAsync(0, "FM", "FM87", CancellationToken.None);
        var x1 = bench.PassGroupBoundaryAsync(1, "FM", "FM87", CancellationToken.None);
        await Task.Delay(100);
        Assert.False(x0.IsCompleted);
        bench.Leave(2);
        await Task.WhenAll(x0, x1).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void LvdsImageStore_names_channels_from_script_and_finds_latest_image()
    {
        TestItemDefinition Comp(string cmd) => new()
        {
            Id = cmd, Name = cmd, Group = "LVDS_Test",
            Params = new System.Text.Json.Nodes.JsonObject { ["lv_type"] = "LvdsStartComp", ["lv_command"] = cmd },
        };
        var names = M57.Core.Scripts.LvdsImageStore.NamesFromScript(
        [
            Comp("FID-LvdsComp[0_0_2000_101_1500_101_400_00FF00_0_1000]"),
            Comp("ABT-LvdsComp[1_1_7000_901_2900_281_1280_FE0000_EB1414_1000]"),
            Comp("SSR-LvdsComp[2_2_2000_101_1000_101_1000_00A000_FFFFFF_1000]"),
        ]);
        Assert.Equal("FID", names[(0, 1)]);
        Assert.Equal("ABT", names[(1, 2)]);
        Assert.Equal("SSR", names[(2, 3)]);

        Assert.Equal(new DateTime(2026, 12, 4, 16, 33, 59, 351), M57.Core.Scripts.LvdsImageStore.ParseTimestamp("20261204163359351"));

        const int station = 90;   // 测试专用工位号，避免碰到真实图片目录
        var dir = M57.Core.Scripts.LvdsImageStore.ChannelDirectory(station, 1, 2);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "REF_20261204160548404.png"), [1]);
            File.WriteAllBytes(Path.Combine(dir, "ERR_20261204163412678.png"), [1]);
            File.WriteAllBytes(Path.Combine(dir, "notes.txt"), [1]);
            var latest = M57.Core.Scripts.LvdsImageStore.Latest(station, 1, 2);
            Assert.NotNull(latest);
            Assert.True(latest!.IsError);
            Assert.EndsWith("ERR_20261204163412678.png", latest.Path);
            Assert.Contains(M57.Core.Scripts.LvdsImageStore.DiscoverChannels(names), c => c.CardIndex == 1 && c.Channel == 2 && c.Name == "ABT");
            Assert.Null(M57.Core.Scripts.LvdsImageStore.Latest(station, 0, 1));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Dsg815_same_rf_setting_is_not_resent_by_other_stations()
    {
        var t0 = new DateTime(2026, 12, 4, 16, 0, 0);
        M57.Core.Scripts.RigolDsg815LfStep.ResetRfState();
        try
        {
            // 第一个工位必须完整下发
            Assert.False(M57.Core.Scripts.RigolDsg815LfStep.CanSkipRfMode("AM", null, t0));
            M57.Core.Scripts.RigolDsg815LfStep.RecordRfMode("AM", null, t0);
            // 同组其他工位：信号源已是 AM，不再重发（避免输出中断打断别的工位）
            Assert.True(M57.Core.Scripts.RigolDsg815LfStep.CanSkipRfMode("AM", null, t0.AddSeconds(2)));
            // 切到 FM：第一次要发；载波原来在 990 kHz，FM_F 也必须发
            Assert.False(M57.Core.Scripts.RigolDsg815LfStep.CanSkipRfMode("FM", null, t0.AddSeconds(3)));
            M57.Core.Scripts.RigolDsg815LfStep.RecordRfMode("FM", null, t0.AddSeconds(3));
            Assert.False(M57.Core.Scripts.RigolDsg815LfStep.CanSkipRfMode("FM_F", 99.9, t0.AddSeconds(3)));
            M57.Core.Scripts.RigolDsg815LfStep.RecordRfMode("FM_F", 99.9, t0.AddSeconds(3));
            Assert.True(M57.Core.Scripts.RigolDsg815LfStep.CanSkipRfMode("FM", null, t0.AddSeconds(4)));
            Assert.True(M57.Core.Scripts.RigolDsg815LfStep.CanSkipRfMode("FM_F", 99.9, t0.AddSeconds(4)));
            // FM87：频点不同必须发
            Assert.False(M57.Core.Scripts.RigolDsg815LfStep.CanSkipRfMode("FM_F", 87.5, t0.AddSeconds(5)));
            // 关信号源：第一次发，之后的工位跳过
            Assert.False(M57.Core.Scripts.RigolDsg815LfStep.CanSkipRfMode("RF_OFF", null, t0.AddSeconds(6)));
            M57.Core.Scripts.RigolDsg815LfStep.RecordRfMode("RF_OFF", null, t0.AddSeconds(6));
            Assert.True(M57.Core.Scripts.RigolDsg815LfStep.CanSkipRfMode("RF_OFF", null, t0.AddSeconds(7)));
            // 长时间没人用：不再信任缓存，重新完整下发
            Assert.False(M57.Core.Scripts.RigolDsg815LfStep.CanSkipRfMode("RF_OFF", null, t0.AddMinutes(10)));
        }
        finally { M57.Core.Scripts.RigolDsg815LfStep.ResetRfState(); }
    }

    [Fact]
    public async Task GroupBoundary_rf_off_in_synced_group_waits_for_all_stations()
    {
        var rfOff = new TestItemDefinition { Id = "x", Name = "RF_OFF", Group = "FM108", Params = new System.Text.Json.Nodes.JsonObject { ["lv_type"] = "RF_OFF" } };
        var rfOffDab = new TestItemDefinition { Id = "y", Name = "RF_OFF", Group = "DAB", Params = new System.Text.Json.Nodes.JsonObject { ["lv_type"] = "RF_OFF" } };
        Assert.True(SharedBenchCoordinator.NeedsStepSync(rfOff));
        Assert.False(SharedBenchCoordinator.NeedsStepSync(rfOffDab));

        var bench = new SharedBenchCoordinator(null, null);
        bench.BeginRun([0, 1]);
        var a = bench.SyncAllStationsAsync(0, "FM108 RF_OFF", CancellationToken.None);
        await Task.Delay(100);
        Assert.False(a.IsCompleted);     // 工位 2 还在测 FM108，不能先关信号源
        var b = bench.SyncAllStationsAsync(1, "FM108 RF_OFF", CancellationToken.None);
        await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task GroupBoundary_skips_other_groups_and_single_station()
    {
        Assert.False(SharedBenchCoordinator.NeedsGroupBoundarySync("SIM", "A2B"));
        Assert.False(SharedBenchCoordinator.NeedsGroupBoundarySync("FM", "FM"));
        Assert.True(SharedBenchCoordinator.NeedsGroupBoundarySync("AVAS", "AM"));
        Assert.True(SharedBenchCoordinator.NeedsGroupBoundarySync("FM108", "RF_TX"));

        var bench = new SharedBenchCoordinator(null, null);
        bench.BeginRun([0, 1]);
        // 普通分组切换不等待
        await bench.PassGroupBoundaryAsync(0, "SIM", "A2B", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        // 单工位运行不等待
        bench.BeginRun([0]);
        await bench.PassGroupBoundaryAsync(0, "AVAS", "AM", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SharedVoltage_without_parallel_run_sets_directly()
    {
        var psu = new CountingSupply();
        var bench = new SharedBenchCoordinator(psu, null);
        await bench.SetSharedVoltageAsync(0, 14, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([14.0], psu.Volts);
    }

    [Fact]
    public async Task SharedBench_power_lock_is_reentrant_for_same_station_and_exclusive_across_stations()
    {
        var bench = new SharedBenchCoordinator(null, null);
        using var outer = await bench.AcquireGroupLockAsync(SharedInstrumentLockKind.SharedPower, stationIndex: 0, CancellationToken.None);
        // 同一工位内再次请求调压锁不死锁
        using (await bench.AcquireSharedPowerLockAsync(stationIndex: 0, CancellationToken.None))
        {
            // 另一工位并发请求应阻塞直到工位 0 释放
            var secondAcquired = false;
            var secondTask = Task.Run(async () =>
            {
                using var _ = await bench.AcquireGroupLockAsync(SharedInstrumentLockKind.SharedPower, stationIndex: 1, CancellationToken.None);
                Volatile.Write(ref secondAcquired, true);
            });
            await Task.Delay(80);
            Assert.False(Volatile.Read(ref secondAcquired));
            outer.Dispose();
            await secondTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(Volatile.Read(ref secondAcquired));
        }
    }

    private sealed class ClearableVisaStub(Func<string> onRead, bool clearSucceeds) : IVisaMessageSession
    {
        public int ClearCalls { get; private set; }
        public void Write(string command, int timeoutMs) { }
        public string Read(int timeoutMs) => onRead();
        public bool TryClear(int timeoutMs)
        {
            ClearCalls++;
            return clearSucceeds;
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task Visa_session_recovers_after_timeout_when_viClear_succeeds_and_rejects_when_clear_fails()
    {
        var first = new ClearableVisaStub(() => throw new TimeoutException(), clearSucceeds: true);
        var second = new ClearableVisaStub(() => "13.80", clearSucceeds: true);
        var queue = new Queue<IVisaMessageSession>([first, second]);
        using var recoverable = new VisaScpiSession("Power", (_, _) => queue.Dequeue(), allowClearRecovery: true);

        await Assert.ThrowsAsync<TimeoutException>(() => recoverable.QueryAsync("MEAS:VOLT?"));
        var reply = await recoverable.QueryAsync("MEAS:VOLT?");
        Assert.Equal("13.80", reply);
        Assert.Equal(1, second.ClearCalls);

        var failFirst = new ClearableVisaStub(() => throw new TimeoutException(), clearSucceeds: false);
        var failSecond = new ClearableVisaStub(() => "stale", clearSucceeds: false);
        var failQueue = new Queue<IVisaMessageSession>([failFirst, failSecond]);
        using var unrecoverable = new VisaScpiSession("Power", (_, _) => failQueue.Dequeue(), allowClearRecovery: true);

        await Assert.ThrowsAsync<TimeoutException>(() => unrecoverable.QueryAsync("MEAS:VOLT?"));
        var err = await Assert.ThrowsAsync<IOException>(() => unrecoverable.QueryAsync("MEAS:VOLT?"));
        Assert.Contains("incomplete previous response", err.Message);
        Assert.Equal(1, failSecond.ClearCalls);
    }

    [Fact]
    public void NwSwitchProbe_is_isolated_from_NwSwitch_proxy()
    {
        Assert.NotSame(NativeWorkerProxy.NwSwitch, NativeWorkerProxy.NwSwitchProbe);
    }

    [Fact]
    public void ModbusTempSensor_builds_valid_frames_and_parses_positive_and_negative_temperatures()
    {
        // 验证与 pc-134 COM31 实测帧一致
        var req1 = ModbusTempSensor.BuildReadHoldingRegisterFrame(slaveId: 1, registerAddress: 1);
        Assert.Equal(new byte[] { 0x01, 0x03, 0x00, 0x01, 0x00, 0x01, 0xD5, 0xCA }, req1);

        // 实测响应：Slave 1 0x0001 -> 311 (31.1 ℃)
        byte[] resp1 = [0x01, 0x03, 0x02, 0x01, 0x37, 0xF8, 0x02];
        Assert.True(ModbusTempSensor.TryParseSingleRegisterResponse(resp1, 1, out var raw1));
        Assert.Equal((short)311, raw1);
        Assert.Equal(31.1, ModbusTempSensor.ConvertToTemperatureC(raw1));

        // 实测响应：Slave 2 0x0001 -> 274 (27.4 ℃)
        byte[] resp2 = [0x02, 0x03, 0x02, 0x01, 0x12, 0x7D, 0xD9];
        Assert.True(ModbusTempSensor.TryParseSingleRegisterResponse(resp2, 2, out var raw2));
        Assert.Equal((short)274, raw2);
        Assert.Equal(27.4, ModbusTempSensor.ConvertToTemperatureC(raw2));

        // 负温（-40.0 ℃ -> -400 = 0xFE70）及偏移
        byte[] negBody = [0x02, 0x03, 0x02, 0xFE, 0x70];
        var negCrc = ModbusTempSensor.ComputeCrc16(negBody);
        byte[] negResp = [.. negBody, (byte)(negCrc & 0xFF), (byte)(negCrc >> 8)];
        Assert.True(ModbusTempSensor.TryParseSingleRegisterResponse(negResp, 2, out var rawNeg));
        Assert.Equal(-40.0, ModbusTempSensor.ConvertToTemperatureC(rawNeg));
        Assert.Equal(-39.5, ModbusTempSensor.ConvertToTemperatureC(rawNeg, offsetC: 0.5));

        // 坏 CRC 与错误从站号必须拒绝
        byte[] badCrc = [0x01, 0x03, 0x02, 0x01, 0x37, 0x00, 0x00];
        Assert.False(ModbusTempSensor.TryParseSingleRegisterResponse(badCrc, 1, out _));
        Assert.False(ModbusTempSensor.TryParseSingleRegisterResponse(resp1, 2, out _));
    }

    [Fact]
    public void DmcManualConfig_closes_io_relays_to_idle_and_reset_clears_all_station_relays()
    {
        var dmc = new M57.Core.Bench.DmcManualConfig
        {
            Port = "COM20",
            ModuleId = 1,
            Kl30Channel = 1,
            IgnitionChannel = 17,
            NamedRelays = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["0-A2B1_1-A2B2"] = 2,
                ["IO1"] = 12,
                ["IO2"] = 13,
                ["BUTTON_BOX_IN_510R"] = 14,
                ["BUTTON_BOX_IN_6.92K"] = 15,
                ["DOIP_ACT_IN"] = 16,
                ["WLP_Alarm"] = 18,
                ["BLP_Alarm"] = 19,
                ["ECALLKEY_IN"] = 20,
                ["ResSingle"] = 21,
            },
            CanRelays = new Dictionary<string, M57.Core.Bench.DmcCanRelay>(StringComparer.OrdinalIgnoreCase)
            {
                ["BLCAN"] = new(1, 3),
            },
        };

        var bits = new char[48];
        Array.Fill(bits, '0');
        // 模拟 IO/AIRBAG 测完后残留吸合状态：KL30/IGON/IO1/IO2/DOIP/ECALL/ResSingle/BLCAN 全吸合，WLP/BLP 拉低(0)
        foreach (var ch in new[] { 1, 2, 3, 12, 13, 14, 16, 17, 20, 21 })
            bits[ch - 1] = '1';

        string Send(string cmd)
        {
            var ch = int.Parse(cmd.Substring(5, 2));
            bits[ch - 1] = cmd[^1];
            return cmd + ",OK";
        }

        // 1. IO 测试完成后关闭至安全空闲/休眠无唤醒态
        Assert.True(dmc.CloseIoRelaysToIdle(CancellationToken.None, () => new string(bits), Send));
        Assert.Equal('1', bits[0]);   // KL30 保持
        Assert.Equal('1', bits[16]);  // IGON 保持
        Assert.Equal('0', bits[11]);  // IO1 关闭
        Assert.Equal('0', bits[12]);  // IO2 关闭
        Assert.Equal('0', bits[13]);  // BUTTON_BOX 510R 悬空
        Assert.Equal('0', bits[15]);  // DOIP_ACT_IN 关闭
        Assert.Equal('0', bits[19]);  // ECALLKEY_IN 关闭
        Assert.Equal('0', bits[20]);  // ResSingle 关闭
        Assert.Equal('1', bits[17]);  // WLP_Alarm 悬空
        Assert.Equal('1', bits[18]);  // BLP_Alarm 悬空

        // 2. 停机 RESET 时所有通道（含 KL30/IGON/WLP/BLP/CAN）全部归零断开
        var (kl30, ign) = dmc.OperateRelays("RESET", false, CancellationToken.None, () => new string(bits), Send);
        Assert.False(kl30);
        Assert.False(ign);
        Assert.All(bits, b => Assert.Equal('0', b));
    }

    [Fact]
    public void DmcManualConfig_sleep_forces_horn_and_tbox_mute_inputs_on_and_leaves_other_relays()
    {
        var dmc = new M57.Core.Bench.DmcManualConfig
        {
            Port = "COM20",
            ModuleId = 1,
            Kl30Channel = 1,
            IgnitionChannel = 17,
            NamedRelays = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["IO1"] = 12,
                ["DOIP_ACT_IN"] = 16,
                ["WLP_Alarm"] = 18,
                ["ECALLKEY_IN"] = 20,
                ["ResSingle"] = 21,
            },
        };

        var bits = new char[48];
        Array.Fill(bits, '0');
        foreach (var ch in new[] { 1, 12, 16, 17, 20, 21 })
            bits[ch - 1] = '1';
        var touched = new List<int>();
        string Send(string cmd)
        {
            var ch = int.Parse(cmd.Substring(5, 2));
            touched.Add(ch);
            bits[ch - 1] = cmd[^1];
            return cmd + ",OK";
        }

        // 已是 ON：保持 ON，不下发指令；其他继电器（IO1/DOIP_ACT_IN/WLP_Alarm）一律不动
        Assert.True(dmc.ApplySleepIoStates(CancellationToken.None, () => new string(bits), Send));
        Assert.Equal('1', bits[19]);
        Assert.Equal('1', bits[20]);
        Assert.Empty(touched);
        Assert.Equal('1', bits[11]);
        Assert.Equal('1', bits[15]);
        Assert.Equal('0', bits[17]);

        // 脚本 AIRBAG 组结束时两路为 F：Sleep-T 必须把它们拉回 ON，DUT 才能休眠
        bits[19] = '0'; bits[20] = '0'; touched.Clear();
        Assert.True(dmc.ApplySleepIoStates(CancellationToken.None, () => new string(bits), Send));
        Assert.Equal('1', bits[19]);
        Assert.Equal('1', bits[20]);
        Assert.Equal([20, 21], touched.Distinct().Order());
    }

    [Fact]
    public void Sleep_quiet_gate_tracks_per_station_and_clears_cleanly()
    {
        ScriptLabViewExecutor.ClearAllSleepQuiet();
        Assert.False(ScriptLabViewExecutor.IsStationSleepQuiet(0));
        Assert.False(ScriptLabViewExecutor.IsStationSleepQuiet(1));

        ScriptLabViewExecutor.SetStationSleepQuiet(0, true);
        Assert.True(ScriptLabViewExecutor.IsStationSleepQuiet(0));
        Assert.False(ScriptLabViewExecutor.IsStationSleepQuiet(1));

        ScriptLabViewExecutor.SetStationSleepQuiet(0, false);
        Assert.False(ScriptLabViewExecutor.IsStationSleepQuiet(0));

        ScriptLabViewExecutor.SetStationSleepQuiet(2, true);
        ScriptLabViewExecutor.ClearAllSleepQuiet();
        Assert.False(ScriptLabViewExecutor.IsStationSleepQuiet(2));
    }

    [Fact]
    public void ResultStore_prunes_old_runs_beyond_retention_cap()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "m57-prune-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var store = new M57.Core.Data.ResultStore(Path.Combine(tmp, "results.db"), maxRetainedRuns: 20);
            var t0 = new DateTime(2026, 11, 1, 0, 0, 0);
            for (var i = 0; i < 60; i++)
            {
                store.SaveRun(new RunRecord
                {
                    RunId = $"run-{i:D4}",
                    ProductId = ProfileFactory.Core8M,
                    ProductName = "M57",
                    StartTime = t0.AddMinutes(i),
                    EndTime = t0.AddMinutes(i).AddSeconds(10),
                    Results = [new TestResult { ItemId = "S1", Name = "Step", Status = TestStatus.Pass, Message = "ok" }],
                });
            }
            var remaining = store.ListRuns(200);
            Assert.True(remaining.Count <= 30, $"Expected automatic pruning near 20, got {remaining.Count}");
            Assert.Equal("run-0059", remaining[0].RunId);

            store.PruneOldRuns(20);
            var exact = store.ListRuns(200);
            Assert.Equal(20, exact.Count);
            Assert.Equal("run-0059", exact[0].RunId);
            Assert.Equal("run-0040", exact[^1].RunId);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void ResultStore_automatic_simulation_pruning_never_removes_hardware_runs()
    {
        var dir = Directory.CreateTempSubdirectory("m57-retention-");
        try
        {
            var store = new M57.Core.Data.ResultStore(Path.Combine(dir.FullName, "results.db"), maxRetainedRuns: 2);
            var time = new DateTime(2026, 11, 28);
            for (var i = 0; i < 51; i++)
                store.SaveRun(new RunRecord
                {
                    RunId = $"run-{i}",
                    Simulated = i > 0,
                    StartTime = time.AddMinutes(i),
                    Results = [new TestResult { ItemId = "evidence", Status = TestStatus.Pass }],
                });
            Assert.NotNull(store.LoadRun("run-0"));
            Assert.Single(store.LoadRun("run-0")!.Results);
            Assert.Null(store.LoadRun("run-1"));
            Assert.Equal(3, store.ListRuns().Count);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void FileLogger_does_not_confirm_a_write_that_failed()
    {
        var dir = Directory.CreateTempSubdirectory("m57-logfailure-");
        try
        {
            var now = DateTime.Now;
            Directory.CreateDirectory(Path.Combine(dir.FullName, $"{now:yyyyMMdd}.log"));
            using var logger = new M57.Core.Data.FileLogger(dir.FullName);
            logger.Write(new LogEntry(now, "step", "ERROR", "cannot be written"));
            Assert.False(logger.Flush(TimeSpan.FromSeconds(5)));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void FileLogger_splits_oversized_log_files_and_cleans_expired_logs()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "m57-logrot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var expired = Path.Combine(tmp, "20200101.log");
            File.WriteAllText(expired, "old");
            File.SetLastWriteTime(expired, DateTime.Now.AddDays(-120));

            using (var logger = new M57.Core.Data.FileLogger(tmp, maxQueuedEntries: 4096, maxFileBytes: 64 * 1024, retentionDays: 90))
            {
                var payload = new string('X', 200);
                var now = DateTime.Now;
                for (var i = 0; i < 450; i++)
                    logger.Write(new LogEntry(now, "S1", "INFO", $"{i}:{payload}"));
                Assert.True(logger.Flush(TimeSpan.FromSeconds(5)));
            }

            Assert.False(File.Exists(expired));
            var logs = Directory.GetFiles(tmp, "*.log");
            Assert.True(logs.Length >= 2, $"Expected rolled log parts, found {logs.Length}");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void TdmsLogWriter_closes_data_file_if_index_creation_fails()
    {
        var dir = Path.Combine(Path.GetTempPath(), "m57-tdms-" + Guid.NewGuid().ToString("N"));
        var dataPath = Path.Combine(dir, "sample.tdms");
        var blockedIndexPath = dataPath + "_index";
        Directory.CreateDirectory(blockedIndexPath);
        try
        {
            var error = Record.Exception(() => new TdmsLogWriter(dir, "sample").Dispose());
            Assert.True(error is IOException or UnauthorizedAccessException, $"Unexpected index creation result: {error}");
            using var reopened = new FileStream(dataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            File.Delete(dataPath);
            Directory.Delete(blockedIndexPath);
            Directory.Delete(dir);
        }
    }

    [Fact]
    public void FigKeyLog_rotates_can_log_files_across_midnight()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "m57-canrot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var hub = new DeviceHub();
            var station = new M57.Core.Cycle.CycleStation(0, "DUT1", hub);
            var day1 = new DateTime(2026, 11, 28, 23, 59, 58);
            var day2 = new DateTime(2026, 11, 29, 0, 0, 2);
            string canDir;
            using (var log = new M57.Core.Cycle.FigKeyLog(tmp, day1, [station], M57.Core.Cycle.TestDataFormat.Template, enableCanLog: true, enableTdms: false))
            {
                canDir = log.CanLogDirectory;
                var frame = new M57.Core.Comm.Can.CanFrame(0x123, [0x01, 0x02, 0x03, 0x04], false, false, false);
                log.WriteCanFrame(station, 1, isTx: true, frame, day1);
                log.WriteCanFrame(station, 1, isTx: false, frame, day2);
            }
            Assert.True(File.Exists(Path.Combine(canDir, "Module1-CAN1-261128.txt")));
            Assert.True(File.Exists(Path.Combine(canDir, "Module1-CAN1-261129.txt")));
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void FigKeyLog_retains_prior_date_can_frames_when_timestamps_interleave_across_midnight()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "m57-canrot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var hub = new DeviceHub();
            var station = new M57.Core.Cycle.CycleStation(0, "DUT1", hub);
            var day1 = new DateTime(2026, 11, 28, 23, 59, 58);
            var day2 = new DateTime(2026, 11, 29, 0, 0, 1);
            string canDir;
            using (var log = new M57.Core.Cycle.FigKeyLog(tmp, day1, [station], M57.Core.Cycle.TestDataFormat.Template, enableCanLog: true, enableTdms: false))
            {
                canDir = log.CanLogDirectory;
                log.WriteCanFrame(station, 1, isTx: true, new M57.Core.Comm.Can.CanFrame(0x101, [0x01], false, false, false), day1);
                log.WriteCanFrame(station, 1, isTx: false, new M57.Core.Comm.Can.CanFrame(0x201, [0x02], false, false, false), day2);
                log.WriteCanFrame(station, 1, isTx: false, new M57.Core.Comm.Can.CanFrame(0x102, [0x03], false, false, false), day1.AddSeconds(1));
                log.WriteCanFrame(station, 1, isTx: true, new M57.Core.Comm.Can.CanFrame(0x202, [0x04], false, false, false), day2.AddSeconds(1));
            }

            var day1Lines = File.ReadAllLines(Path.Combine(canDir, "Module1-CAN1-261128.txt"), M57.Core.Cycle.FigKeyLog.Gbk);
            Assert.Equal(2, day1Lines.Length);
            Assert.Contains("0x101", day1Lines[0]);
            Assert.Contains("0x102", day1Lines[1]);

            var day2Lines = File.ReadAllLines(Path.Combine(canDir, "Module1-CAN1-261129.txt"), M57.Core.Cycle.FigKeyLog.Gbk);
            Assert.Equal(2, day2Lines.Length);
            Assert.Contains("0x201", day2Lines[0]);
            Assert.Contains("0x202", day2Lines[1]);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void FigKeyLog_reopens_most_recent_can_part_in_append_when_returning_to_old_date()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "m57-canrot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var hub = new DeviceHub();
            var station = new M57.Core.Cycle.CycleStation(0, "DUT1", hub);
            var day1 = new DateTime(2026, 11, 28, 23, 59, 58);
            var day2 = new DateTime(2026, 11, 29, 0, 0, 2);
            string canDir;
            using (var log = new M57.Core.Cycle.FigKeyLog(tmp, day1, [station], M57.Core.Cycle.TestDataFormat.Template, enableCanLog: true, enableTdms: false))
            {
                canDir = log.CanLogDirectory;
                File.WriteAllText(Path.Combine(canDir, "Module1-CAN1-261128.txt"), "old-p1\r\n", M57.Core.Cycle.FigKeyLog.Gbk);
                File.WriteAllText(Path.Combine(canDir, "Module1-CAN1-261128_p2.txt"), "old-p2\r\n", M57.Core.Cycle.FigKeyLog.Gbk);

                log.WriteCanFrame(station, 1, isTx: true, new M57.Core.Comm.Can.CanFrame(0x201, [0x01], false, false, false), day2);
                log.WriteCanFrame(station, 1, isTx: false, new M57.Core.Comm.Can.CanFrame(0x102, [0x02], false, false, false), day1);
            }

            var part1Lines = File.ReadAllLines(Path.Combine(canDir, "Module1-CAN1-261128.txt"), M57.Core.Cycle.FigKeyLog.Gbk);
            Assert.Equal(["old-p1"], part1Lines);

            var part2Lines = File.ReadAllLines(Path.Combine(canDir, "Module1-CAN1-261128_p2.txt"), M57.Core.Cycle.FigKeyLog.Gbk);
            Assert.Equal(2, part2Lines.Length);
            Assert.Equal("old-p2", part2Lines[0]);
            Assert.Contains("0x102", part2Lines[1]);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void MemoryWatchdog_classifies_pressure_and_compacts_safely()
    {
        var alerts = new List<(string Level, string Msg)>();
        using var wd = new M57.Core.Diagnostics.MemoryWatchdog(
            Path.GetTempPath(),
            log: (lvl, msg) => alerts.Add((lvl, msg)))
        {
            WarningPrivateMb = 1000,
            CriticalPrivateMb = 2000,
            WarningHandleCount = 3000,
            WarningFreeDiskGb = 5.0,
            CriticalFreeDiskGb = 1.0,
        };

        var normal = new M57.Core.Diagnostics.ResourceHealthSnapshot(DateTime.Now, 120, 250, 300, 800, 40, 50.0);
        var warnMem = normal with { PrivateMemoryMb = 1300 };
        var warnHandles = normal with { HandleCount = 3500 };
        var critMem = normal with { PrivateMemoryMb = 2100 };
        var critDisk = normal with { FreeDiskGb = 0.5 };

        Assert.Equal(M57.Core.Diagnostics.ResourceHealthLevel.Normal, wd.Classify(normal));
        Assert.Equal(M57.Core.Diagnostics.ResourceHealthLevel.Warning, wd.Classify(warnMem));
        Assert.Equal(M57.Core.Diagnostics.ResourceHealthLevel.Warning, wd.Classify(warnHandles));
        Assert.Equal(M57.Core.Diagnostics.ResourceHealthLevel.Critical, wd.Classify(critMem));
        Assert.Equal(M57.Core.Diagnostics.ResourceHealthLevel.Critical, wd.Classify(critDisk));

        Assert.True(wd.MaybeCompactBetweenRounds(force: true));
        Assert.Equal(1, wd.CompactionCount);
    }

    [Fact]
    public async Task LxiRsuClient_tx_history_is_bounded_for_long_cycle_runs()
    {
        using var rsu = new M57.Core.Comm.Rsu.LxiRsuClient(simulated: true);
        var frame = M57.Core.Comm.Rsu.LxiRsuClient.BuildMatrixSwitchFrame(2, 1, 1);
        for (var i = 0; i < M57.Core.Comm.Rsu.LxiRsuClient.MaxTxHistory + 300; i++)
            await rsu.TransceiveAsync(2, frame, M57.Core.Comm.Rsu.LxiCardType.M32X4);

        Assert.Equal(M57.Core.Comm.Rsu.LxiRsuClient.MaxTxHistory, rsu.SentFrames.Count);
    }

    [Fact]
    public void VirtualCanAdapter_removes_empty_buses_on_close()
    {
        var before = M57.Core.Comm.Can.VirtualCanAdapter.ActiveBusCount;
        var prefix = "leak-check-" + Guid.NewGuid().ToString("N");
        for (var i = 0; i < 40; i++)
        {
            using var adapter = new M57.Core.Comm.Can.VirtualCanAdapter();
            adapter.Open(new M57.Core.Comm.Can.CanBusConfig { Channel = $"{prefix}-{i}" });
            adapter.Send(new M57.Core.Comm.Can.CanFrame(0x100, [0x01, 0x02], false, false, false));
        }
        Assert.Equal(before, M57.Core.Comm.Can.VirtualCanAdapter.ActiveBusCount);
    }

    [Fact]
    public async Task Simulated_bench_histories_and_rtc_samples_are_bounded()
    {
        var relay = new M57.Core.Bench.SimulatedRelayBoard();
        var psu = new M57.Core.Bench.RecordingPowerSupply();
        for (var i = 0; i < M57.Core.Bench.SimulatedRelayBoard.MaxHistory + 150; i++)
        {
            await relay.SetAsync("VBAT1", (i & 1) == 0);
            await psu.SetVoltageAsync(12.0 + (i % 3));
        }
        Assert.Equal(M57.Core.Bench.SimulatedRelayBoard.MaxHistory, relay.History.Count);
        Assert.Equal(M57.Core.Bench.RecordingPowerSupply.MaxHistory, psu.History.Count);

        await using var hub = new DeviceHub();
        for (var i = 0; i < 500; i++) hub.RecordRtcSample(i);
        var samples = hub.ConsumeRtcSamples();
        Assert.Equal(256, samples.Length);
        Assert.Equal(499, samples[^1]);
    }
}
