using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using M57.Core.Bench;
using M57.Core.Comm.Fengke;
using M57.Core.Comm.Rsu;
using M57.Core.Scripts;

namespace M57.Core.Tests;

/// <summary>
/// 代码审查修复的回归测试：交换机 T1 ping 的返回值是状态码而不是字节数；
/// 多个工位的 A2B 采集共用同一个本地端口（134 台架上 6 个工位都是 192.168.246.199:8080）时互不串数据。
/// </summary>
public sealed class ReviewFixRegressionTests
{
    private const string T1Ip = "192.168.10.2";

    /// <summary>按顺序回放 NWSwitchReceiveCmdResult 的结果：状态码 + 以 0 结尾的输出文本。</summary>
    private static Func<byte[], int, int> ScriptedReceive(params (int Status, string Text)[] steps)
    {
        var queue = new Queue<(int Status, string Text)>(steps);
        return (buffer, waitMs) =>
        {
            if (queue.Count == 0)
            {
                Thread.Sleep(Math.Min(waitMs, 5));
                return FkNative.SwitchReadEmpty;
            }
            var (status, text) = queue.Dequeue();
            if (status == FkNative.SwitchSuccess)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                var n = Math.Min(bytes.Length, buffer.Length - 1);
                Array.Copy(bytes, buffer, n);
                buffer[n] = 0;
            }
            return status;
        };
    }

    [Fact]
    public void Switch_ping_reads_the_reply_when_receive_returns_the_success_status()
    {
        // NWSwitchReceiveCmdResult 成功时返回 0；旧代码把它当作“读到 0 字节”，T1 永远判成离线。
        string? sent = null;
        var stops = 0;
        var receive = ScriptedReceive(
            (FkNative.SwitchSuccess, $"PING {T1Ip} ({T1Ip}): 56 data bytes\n64 bytes from {T1Ip}: seq=0 ttl=64 time=0.512 ms\n"),
            (FkNative.SwitchSuccess, $"\n--- {T1Ip} ping statistics ---\n1 packets transmitted, 1 packets received, 0% packet loss\n"),
            (FkNative.SwitchSuccess, "[exit]"));

        Assert.True(FkSwitchClient.PingOnline(cmd => { sent = cmd; return FkNative.SwitchSuccess; }, receive, () => ++stops, T1Ip, 2000));
        Assert.Equal($"sh -c 'ping -c 1 -W 1 {T1Ip}'", sent);
        Assert.Equal(0, stops);     // 命令正常结束，不需要停
    }

    [Fact]
    public void Switch_ping_keeps_reading_through_empty_reads_until_the_reply_arrives()
    {
        var stops = 0;
        var receive = ScriptedReceive(
            (FkNative.SwitchReadEmpty, ""),
            (FkNative.SwitchTimeout, ""),
            (FkNative.SwitchSuccess, $"64 bytes from {T1Ip}: seq=0 ttl=64 time=0.4 ms\n"),
            (FkNative.SwitchSuccess, "1 packets transmitted, 1 packets received, 0% packet loss\n[exit]"));

        Assert.True(FkSwitchClient.PingOnline(_ => FkNative.SwitchSuccess, receive, () => ++stops, T1Ip, 2000));
        Assert.Equal(0, stops);
    }

    [Fact]
    public void Switch_ping_reports_offline_for_packet_loss_read_errors_and_send_failures()
    {
        var stops = 0;
        var lost = ScriptedReceive((FkNative.SwitchSuccess,
            $"PING {T1Ip} ({T1Ip}): 56 data bytes\n\n--- {T1Ip} ping statistics ---\n1 packets transmitted, 0 packets received, 100% packet loss\n[exit]"));
        Assert.False(FkSwitchClient.PingOnline(_ => FkNative.SwitchSuccess, lost, () => ++stops, T1Ip, 2000));
        Assert.Equal(0, stops);

        // 连接断开等错误码：立即停止读取，不空等到超时；命令没有正常结束，停掉并清空缓存
        var receiveCalls = 0;
        Assert.False(FkSwitchClient.PingOnline(_ => FkNative.SwitchSuccess, (_, _) => { receiveCalls++; return -1; }, () => ++stops, T1Ip, 2000));
        Assert.Equal(1, receiveCalls);
        Assert.Equal(1, stops);

        var readAfterSendFailure = false;
        Assert.False(FkSwitchClient.PingOnline(_ => -1, (_, _) => { readAfterSendFailure = true; return FkNative.SwitchSuccess; }, () => ++stops, T1Ip, 2000));
        Assert.False(readAfterSendFailure);
        Assert.Equal(1, stops);
    }

    [Fact]
    public void Switch_ping_gives_up_after_the_timeout_when_nothing_comes_back()
    {
        var stops = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(FkSwitchClient.PingOnline(_ => FkNative.SwitchSuccess, ScriptedReceive(), () => ++stops, T1Ip, 150));
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Ping probe took {sw.ElapsedMilliseconds} ms");
        Assert.Equal(1, stops);
    }

    [Fact]
    public void Switch_ping_consumes_the_exit_marker_so_the_next_probe_reads_its_own_reply()
    {
        // 交换机输出缓存按实例保存：上一次探测没读走的内容，下一次会先读到
        var pending = new Queue<string>();
        int Receive(byte[] buffer, int waitMs)
        {
            if (pending.Count == 0) return FkNative.SwitchReadEmpty;
            var bytes = Encoding.UTF8.GetBytes(pending.Dequeue());
            Array.Copy(bytes, buffer, bytes.Length);
            buffer[bytes.Length] = 0;
            return FkNative.SwitchSuccess;
        }
        int Send(string command, string[] chunks)
        {
            foreach (var chunk in chunks) pending.Enqueue(chunk);
            return FkNative.SwitchSuccess;
        }

        var stops = 0;
        // 第一次目标离线，统计行和 [exit] 分两次到达
        Assert.False(FkSwitchClient.PingOnline(cmd => Send(cmd, ["1 packets transmitted, 0 packets received, 100% packet loss\n", "[exit]"]),
            Receive, () => ++stops, T1Ip, 2000));
        Assert.Empty(pending);
        // 第二次目标在线：不能被上一次留下的 [exit] 截断
        Assert.True(FkSwitchClient.PingOnline(cmd => Send(cmd, [$"64 bytes from {T1Ip}: seq=0 ttl=64 time=0.4 ms\n1 packets received, 0% packet loss\n", "[exit]"]),
            Receive, () => ++stops, T1Ip, 2000));
        Assert.Equal(0, stops);
    }

    [Fact]
    public async Task A2b_stations_sharing_one_local_port_read_their_own_board_in_parallel()
    {
        // 两个工位的上位机端都用 127.0.0.1:localPort（对应台架上的 192.168.246.199:8080），
        // 板卡 A 在 127.0.0.1（1 kHz），板卡 B 在 127.0.0.2（3 kHz）。
        int localPort;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            localPort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        var stationEndpoint = new IPEndPoint(IPAddress.Loopback, localPort);

        using var boardA = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.1"), 0));
        using var boardB = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
        // 第三块板卡（127.0.0.3，5 kHz）往同一个本地端口发报文，相当于别的工位还没停下来的板卡。
        using var strayBoard = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.3"), 0));
        async Task SendStrayPacketsAsync()
        {
            for (var pkt = 0; pkt < 3; pkt++)
                await strayBoard.SendAsync(BuildA2bPacket(5000.0, pkt * 128), stationEndpoint);
        }

        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var boardALinked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverA = RunFakeA2bBoard(boardA, 1000.0, SendStrayPacketsAsync, cmd =>
        {
            commands.Enqueue("A:" + cmd);
            if (cmd == "link?") boardALinked.TrySetResult();
        });
        var serverB = RunFakeA2bBoard(boardB, 3000.0, SendStrayPacketsAsync, cmd => commands.Enqueue("B:" + cmd));
        var profileA = new LegacyA2bProfile("A2B1", "127.0.0.1", "127.0.0.1", "1", "1", 10, ["F", "RMS", "SINAD", "THD"], "A2B1");
        var profileB = new LegacyA2bProfile("A2B1", "127.0.0.2", "127.0.0.1", "1", "1", 10, ["F", "RMS", "SINAD", "THD"], "A2B1");
        var portA = ((IPEndPoint)boardA.Client.LocalEndPoint!).Port;
        var portB = ((IPEndPoint)boardB.Client.LocalEndPoint!).Port;

        // 工位 A 先占住本地端口，切换后等 2 s（比工位 B 的 link? 重试窗口 5×300 ms 长）；工位 B 在这期间开始采集。
        var acquireA = Task.Run(() => ScriptLabViewExecutor.AcquireA2bSamplesAsync(profileA, CancellationToken.None, portA, localPort, switchSettleMs: 2000));
        await boardALinked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var acquireB = Task.Run(() => ScriptLabViewExecutor.AcquireA2bSamplesAsync(profileB, CancellationToken.None, portB, localPort, switchSettleMs: 10));
        var samples = await Task.WhenAll(acquireA, acquireB).WaitAsync(TimeSpan.FromSeconds(20));
        await Task.WhenAll(serverA, serverB).WaitAsync(TimeSpan.FromSeconds(10));

        var (freqA, _, sinadA, _) = LxiAiNativeClient.AnalyzeAudio(samples[0], 48_000.0);
        var (freqB, _, sinadB, _) = LxiAiNativeClient.AnalyzeAudio(samples[1], 48_000.0);
        Assert.InRange(freqA, 995.0, 1005.0);
        Assert.InRange(freqB, 2985.0, 3015.0);
        // 混进别的板卡的报文会让 SINAD 大幅下降
        Assert.True(sinadA > 60.0, $"Station A SINAD {sinadA:0.0} dB");
        Assert.True(sinadB > 60.0, $"Station B SINAD {sinadB:0.0} dB");

        // 工位之间不排队：B 在 A 等待切换稳定期间就完成了采集（排队的话单项 15 s 超时内排不完 6 个工位）
        var order = commands.ToArray();
        Assert.True(Array.IndexOf(order, "B:start") >= 0 && Array.IndexOf(order, "B:start") < Array.IndexOf(order, "A:start"),
            "Station B waited for station A: " + string.Join(", ", order));

        // 两个工位都结束后，共用的本地端口已经释放
        using var rebind = new UdpClient(new IPEndPoint(IPAddress.Loopback, localPort));
    }

    /// <summary>
    /// 模拟 A2B 板卡：link? → linkpass，switch1# → Ok，start → 40 个 1024 字节的小端 24-in-32 双声道 PCM 包，reset 结束。
    /// 回复 switch1# 和开始推流之前，先让 <paramref name="beforeReply"/> 往同一本地端口塞入别的板卡的报文。
    /// </summary>
    private static Task RunFakeA2bBoard(UdpClient board, double toneHz, Func<Task> beforeReply, Action<string> onCommand) => Task.Run(async () =>
    {
        while (true)
        {
            UdpReceiveResult req;
            try { req = await board.ReceiveAsync(); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset) { continue; }
            var text = Encoding.ASCII.GetString(req.Buffer);
            onCommand(text);
            if (text == "link?")
                await board.SendAsync(Encoding.ASCII.GetBytes("linkpass"), req.RemoteEndPoint);
            else if (text == "switch1#")
            {
                await beforeReply();
                await board.SendAsync(Encoding.ASCII.GetBytes("Ok"), req.RemoteEndPoint);
            }
            else if (text == "start")
            {
                await beforeReply();
                for (var pkt = 0; pkt < 40; pkt++)
                    await board.SendAsync(BuildA2bPacket(toneHz, pkt * 128), req.RemoteEndPoint);
            }
            else if (text == "reset") break;
        }
    });

    private static byte[] BuildA2bPacket(double toneHz, int firstFrame)
    {
        var buf = new byte[1024];
        for (var f = 0; f < 128; f++)
        {
            var v = 0.9 * Math.Sin(2.0 * Math.PI * toneHz * (firstFrame + f) / 48_000.0);
            var s32 = (int)Math.Clamp(Math.Round(v * int.MaxValue), int.MinValue, int.MaxValue) & unchecked((int)0xFFFFFF00);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(f * 8, 4), s32);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(f * 8 + 4, 4), s32);
        }
        return buf;
    }
}
