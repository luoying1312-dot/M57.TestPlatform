using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using M57.Core.Bench;
using M57.Core.Comm.Fengke;
using M57.Core.Comm.Rsu;
using M57.Core.Comm.Uds;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Tests;

/// <summary>
/// 代码审查第 5～13 项修复的回归测试：native-worker 管道与超时、脚本 UDS 步骤时限、FKVCI 报文录制接口、
/// UDS 会话 / 解锁缓存、RSU 错误应答、步骤超时后的执行器、交换机实例复用、台架配置字典大小写、DCAN 功能寻址 ID。
/// </summary>
public sealed class ReviewFixFollowUpTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("m57-review-");

    public void Dispose()
    {
        try { _temp.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class DelegateExecutor(string key, Func<TestItemDefinition, TestResult, TestContext, CancellationToken, Task> body) : ITestExecutor
    {
        public string Key => key;
        public Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct) => body(item, result, ctx, ct);
    }

    // ---------------- 5. native-worker：stderr 不读会卡死、应答没有时限、原生库往 stdout 打印会打乱协议 ----------------

    /// <summary>
    /// 用 pwsh 扮演 native-worker：id 1 正常应答（value 为进程号），id 2 卡住不回，
    /// id 3 先往 stderr 写 256 KB、往 stdout 打印原生库风格的杂讯再应答，id 4 直接退出。
    /// </summary>
    private static ProcessStartInfo FakeWorker()
    {
        var script = """
            $in = [Console]::In
            while ($null -ne ($line = $in.ReadLine())) {
              $req = ConvertFrom-Json $line
              switch ($req.id) {
                2 { Start-Sleep -Seconds 300 }
                3 {
                  [Console]::Error.Write('E' * 262144)
                  [Console]::Error.Flush()
                  [Console]::Out.WriteLine('lvds_api: banner printed by the native library')
                  [Console]::Out.Write('progress 50%... ')
                }
                4 { exit 3 }
              }
              [Console]::Out.WriteLine('MARKER{"ok":true,"seq":' + $req.seq + ',"value":' + $PID + '}')
              [Console]::Out.Flush()
            }
            """.Replace("MARKER", NativeWorkerHost.ResponseMarker);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return new ProcessStartInfo("pwsh", $"-NoLogo -NoProfile -NonInteractive -EncodedCommand {encoded}");
    }

    private static Task<int> Ask(NativeWorkerProxy proxy, int id) =>
        Task.Run(() => proxy.Send(new JsonObject { ["op"] = "probe", ["id"] = id })["value"]!.GetValue<int>()).WaitAsync(TimeSpan.FromSeconds(30));

    /// <summary>
    /// 扮演 LVDS worker：每个新进程都从 1 开始分配实例 ID（和真实库一样，进程重启后会撞号），
    /// is_connected 只认本进程分配过的 ID，hang 卡住不回。
    /// </summary>
    private static ProcessStartInfo FakeLvdsWorker()
    {
        var script = """
            $in = [Console]::In
            $next = 0
            $open = @{}
            while ($null -ne ($line = $in.ReadLine())) {
              $req = ConvertFrom-Json $line
              $value = 0
              switch ($req.op) {
                'hang' { Start-Sleep -Seconds 300 }
                'pid' { $value = $PID }
                'connect' { $next++; $open[$next] = $true; $value = $next }
                'is_connected' { $value = [int]$open.ContainsKey([int]$req.id) }
                'get_error_count' { $value = 100 + [int]$req.id }
                'disconnect' { $open.Remove([int]$req.id) }
              }
              [Console]::Out.WriteLine('MARKER{"ok":true,"seq":' + $req.seq + ',"value":' + $value + '}')
              [Console]::Out.Flush()
            }
            """.Replace("MARKER", NativeWorkerHost.ResponseMarker);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return new ProcessStartInfo("pwsh", $"-NoLogo -NoProfile -NonInteractive -EncodedCommand {encoded}");
    }

    private static Task<T> OnWorker<T>(Func<T> call) => Task.Run(call).WaitAsync(TimeSpan.FromSeconds(30));

    private static bool HasExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException) { return true; }
    }

    private static void Kill(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill();
        }
        catch (Exception) { }
    }

    [Fact]
    public async Task Native_worker_keeps_answering_through_stderr_floods_and_stdout_noise()
    {
        if (!OperatingSystem.IsWindows()) return;
        var proxy = new NativeWorkerProxy("lvds", FakeWorker, TimeSpan.FromSeconds(20));
        var pid = await Ask(proxy, 3);
        try
        {
            Assert.True(pid > 0);
            // 同一个子进程继续应答下一条请求，协议没有错位
            Assert.Equal(pid, await Ask(proxy, 1));
            Assert.Equal(pid, await Ask(proxy, 3));
        }
        finally { Kill(pid); }
    }

    [Fact]
    public async Task Native_worker_that_hangs_or_exits_is_restarted_for_the_next_request()
    {
        if (!OperatingSystem.IsWindows()) return;
        var proxy = new NativeWorkerProxy("lvds", FakeWorker, TimeSpan.FromSeconds(2));
        var pids = new List<int>();
        try
        {
            pids.Add(await Ask(proxy, 1));

            var sw = Stopwatch.StartNew();
            var hang = await Assert.ThrowsAsync<TimeoutException>(() => Ask(proxy, 2));
            Assert.Contains("did not answer", hang.Message);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");
            Assert.True(HasExited(pids[0]), "the stuck worker should have been stopped");

            pids.Add(await Ask(proxy, 1));
            Assert.NotEqual(pids[0], pids[1]);

            var crash = await Assert.ThrowsAsync<IOException>(() => Ask(proxy, 4));
            Assert.Contains("exited unexpectedly", crash.Message);
            pids.Add(await Ask(proxy, 1));
            Assert.NotEqual(pids[1], pids[2]);
        }
        finally { pids.ForEach(Kill); }
    }

    [Fact]
    public async Task Lvds_instances_from_a_restarted_worker_are_never_sent_to_its_replacement()
    {
        if (!OperatingSystem.IsWindows()) return;
        var proxy = new NativeWorkerProxy("lvds", FakeLvdsWorker, TimeSpan.FromSeconds(2));
        var pids = new List<int>();
        try
        {
            pids.Add(await OnWorker(() => proxy.Send(new JsonObject { ["op"] = "pid" })["value"]!.GetValue<int>()));
            var card0 = await OnWorker(() => proxy.LvdsConnect("card=0"));
            Assert.Equal(1, await OnWorker(() => proxy.LvdsIsConnected(card0)));

            // 一次原生调用卡住：子进程被结束，下一条请求换新进程
            await Assert.ThrowsAsync<TimeoutException>(() => OnWorker(() => proxy.Send(new JsonObject { ["op"] = "hang" })));
            pids.Add(await OnWorker(() => proxy.Send(new JsonObject { ["op"] = "pid" })["value"]!.GetValue<int>()));

            // 新进程同样从 1 开始分配，另一张卡拿到的原生 ID 和 card0 原来的相同
            var card1 = await OnWorker(() => proxy.LvdsConnect("card=1"));
            Assert.NotEqual(card0, card1);
            Assert.Equal(1, await OnWorker(() => proxy.LvdsIsConnected(card1)));
            Assert.Equal(101, await OnWorker(() => proxy.LvdsGetChannelErrorRecordCount(card1, 0)));

            // card0 的旧句柄不能落到 card1 的新连接上：查状态为未连接（调用方据此重连），其他操作报错，断开视为已断开
            Assert.Equal(0, await OnWorker(() => proxy.LvdsIsConnected(card0)));
            var stale = await Assert.ThrowsAsync<IOException>(() => OnWorker(() => proxy.LvdsGetChannelErrorRecordCount(card0, 0)));
            Assert.Contains("restarted", stale.Message);
            Assert.Equal(0, await OnWorker(() => proxy.LvdsDisconnect(card0)));
            Assert.Equal(1, await OnWorker(() => proxy.LvdsIsConnected(card1)));
        }
        finally { pids.ForEach(Kill); }
    }

    // ---------------- 6. 脚本 UDS 步骤的时限要容得下 NRC 0x78 挂起 ----------------

    [Fact]
    public void Script_uds_step_timeout_covers_the_uds_client_response_pending_window()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var path = Path.Combine(_temp.FullName, "template.xlsx");
        ScriptTemplateWriter.Write(profile, TestKind.EE, path);
        var perRequest = UdsClient.MaxRequestDurationMs(profile.Diag.P2StarClientMs);

        var step = ExcelScriptLoader.BuildStep(path, [profile], profile, new ScriptStep("", ScriptFormat.TypeUds, "31 01 0A 42"));
        Assert.Equal(ScriptFormat.UdsExecutor, step.Executor);
        // 原来固定 5000 ms：ECU 回 7F 31 78 后 5.5 s 才给最终响应时，UdsClient 还在等，引擎已经判超时
        Assert.True(step.TimeoutMs > perRequest, $"TimeoutMs {step.TimeoutMs}, UdsClient waits up to {perRequest}");

        var retried = ExcelScriptLoader.BuildStep(path, [profile], profile,
            new ScriptStep("", ScriptFormat.TypeUds, "31 01 0A 42", Parameter: """{"retry_count": 3, "retry_delay_ms": 500}"""));
        Assert.True(retried.TimeoutMs >= 3 * (perRequest + 500), $"TimeoutMs {retried.TimeoutMs}");
    }

    // ---------------- 7. FkVciStartRecord / FkVciStopRecord 是命令字符串接口 ----------------

    [Fact]
    public void Fkvci_record_functions_match_the_header_and_build_command_strings()
    {
        // fkvciapi.h：int FkVciStartRecord(const char* command); int FkVciStopRecord(const char* command);
        foreach (var name in new[] { nameof(FkNative.VciStartRecord), nameof(FkNative.VciStopRecord) })
        {
            var method = typeof(FkNative).GetMethod(name)!;
            Assert.Equal(new[] { typeof(string) }, method.GetParameters().Select(p => p.ParameterType).ToArray());
        }

        Assert.Equal(@"--device 2 --protocol CAN --channel 1 --logDir C:\logs\can --baseFileName run1",
            FkVciCanAdapter.BuildStartRecordCommand(2, 1, @"C:\logs\can\run1.asc"));
        Assert.Equal(@"--device 0 --protocol CAN --channel 7 --logDir ""C:\bench logs"" --baseFileName ""cold start""",
            FkVciCanAdapter.BuildStartRecordCommand(0, 7, @"C:\bench logs\cold start.asc"));
        Assert.Equal("--device 2 --protocol CAN --channel 1", FkVciCanAdapter.BuildStopRecordCommand(2, 1));
    }

    // ---------------- 8. 脚本步骤改变会话后，解锁状态不能沿用缓存 ----------------

    [Fact]
    public async Task Unlock_is_redone_after_a_script_step_changes_session_or_resets_the_ecu()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE, UseSimulation = true };
        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        await hub.ConnectEcuAsync(profile, project);
        var ctx = ScriptDebugRunner.CreateContext(hub, profile, project);
        var uds = hub.Uds!;

        await ctx.EnsureUnlockedAsync(new TestResult(), CancellationToken.None);
        Assert.True(uds.Unlocked);

        // 脚本 UDS 步骤直接发 10 01（ScriptUdsExecutor 走 RequestAsync）：ECU 回默认会话并上锁
        await uds.RequestAsync([0x10, 0x01]);
        Assert.Equal(0x01, uds.CurrentSession);
        Assert.False(uds.Unlocked);
        var relock = new TestResult();
        await ctx.EnsureUnlockedAsync(relock, CancellationToken.None);
        Assert.Contains(relock.Raw, x => x.Request.StartsWith("27 "));
        Assert.Equal(new byte[] { 0x10 }, await uds.RoutineControlAsync(0x01, 0x0A42));

        // 在扩展会话里再发一次 10 03，ECU 同样重新上锁
        await uds.RequestAsync([0x10, 0x03]);
        Assert.Equal(0x03, uds.CurrentSession);
        Assert.False(uds.Unlocked);
        await ctx.EnsureUnlockedAsync(new TestResult(), CancellationToken.None);
        Assert.Equal(new byte[] { 0x10 }, await uds.RoutineControlAsync(0x01, 0x0A42));

        // ECU 复位后回到默认会话
        await uds.RequestAsync([0x11, 0x01]);
        Assert.Equal(0x01, uds.CurrentSession);
        Assert.False(uds.Unlocked);
    }

    // ---------------- 9. 两套 RSU 实现对错误应答的判断一致 ----------------

    private static byte[] AsReply(byte[] frame)
    {
        frame[0] = 0x55;
        frame[1] = 0xAA;
        frame[^1] = LxiRsuClient.ComputeChecksum(frame.AsSpan(0, frame.Length - 1));
        return frame;
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void Lxi_rsu_client_reports_board_errors_in_either_status_byte(int statusByte)
    {
        var reply = LxiRsuClient.BuildMatrixSwitchFrame(2, channel: 5, bus: 1);
        reply[statusByte] = LxiRsuClient.BoardErrorStatus;
        AsReply(reply);
        var error = Assert.Throws<InvalidOperationException>(() => LxiRsuClient.ValidateResponse(reply, LxiCardType.M32X4, reply.Length));
        Assert.Contains("error status", error.Message);

        // 正常应答不受影响
        LxiRsuClient.ValidateResponse(AsReply(LxiRsuClient.BuildMatrixSwitchFrame(2, channel: 5, bus: 1)), LxiCardType.M32X4, reply.Length);
    }

    [Fact]
    public async Task FigKey_rsu_reports_a_board_error_reply_instead_of_timing_out()
    {
        using var board = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)board.Client.LocalEndPoint!).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var boardTask = Task.Run(async () =>
        {
            var request = await board.ReceiveAsync(timeout.Token);
            // 命令类型字节被错误状态替换（LxiRsuClient 的判断方式）
            var reply = request.Buffer.ToArray();
            reply[4] = LxiRsuClient.BoardErrorStatus;
            await board.SendAsync(AsReply(reply), request.RemoteEndPoint, timeout.Token);
        });

        var rsu = new FigKeyRsuSession(new FigKeyResource("loopback", "Rsu", new JsonObject
        {
            ["subnetPrefix"] = "127.0.0", ["localIp"] = "127.0.0.1", ["localPort"] = 0, ["port"] = port, ["commandTimeoutMs"] = 2000,
        }, false));
        try
        {
            var error = await Assert.ThrowsAsync<IOException>(() => rsu.ExecuteAsync("Rsu.Control",
                new JsonObject { ["position"] = 1, ["deviceType"] = "0xC3", ["channel"] = 4, ["value"] = 1 }, new TestResult(), timeout.Token));
            Assert.Contains("board error", error.Message);
            await boardTask;
        }
        finally
        {
            try { await rsu.ReleaseAsync(); } catch (Exception) { }
        }
    }

    // ---------------- 10. 步骤超时 / 中止后不丢下仍在运行的执行器 ----------------

    [Fact]
    public async Task Next_step_starts_only_after_a_timed_out_step_has_finished_its_cleanup()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE, UseSimulation = true };
        var events = new ConcurrentQueue<string>();
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.slow_cleanup", async (_, _, _, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally
            {
                // 收到取消后还要一会儿才放开设备（停周期报文、断开连接等）
                await Task.Delay(300, CancellationToken.None);
                events.Enqueue("cleanup done");
            }
        }));
        registry.Register(new DelegateExecutor("test.next", (_, result, _, _) =>
        {
            events.Enqueue("next started");
            result.Status = TestStatus.Pass;
            return Task.CompletedTask;
        }));
        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        var slow = new TestItemDefinition { Id = "T-SLOW", Name = "Slow cleanup", Executor = "test.slow_cleanup", TimeoutMs = 100 };
        var next = new TestItemDefinition { Id = "T-NEXT", Name = "Next", Executor = "test.next", TimeoutMs = 1000 };

        var run = await new TestEngine(hub, registry).RunAsync(profile, project, [slow, next], RunMode.Selected);
        Assert.Equal(new[] { "cleanup done", "next started" }, events.ToArray());
        Assert.Equal(TestStatus.Fail, run.Results[0].Status);
        Assert.Contains("timed out", run.Results[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("did not stop", run.Results[0].Message);

        // 单步调试同样等执行器收尾后才返回
        events.Clear();
        var debug = await ScriptDebugRunner.RunAsync(hub, registry, profile, project, slow);
        Assert.Equal(TestStatus.Fail, debug.Status);
        Assert.Equal(new[] { "cleanup done" }, events.ToArray());
    }

    [Fact]
    public async Task A_step_that_ignores_cancellation_cannot_rewrite_its_recorded_result()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE, UseSimulation = true };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateWriteDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.late_pass", async (_, result, _, _) =>
        {
            await release.Task;                 // 不理会取消，比如卡在不能中途取消的库调用里
            result.Status = TestStatus.Pass;
            result.Message = "late pass";
            lateWriteDone.TrySetResult();
        }));
        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        var engine = new TestEngine(hub, registry) { StepStopGrace = TimeSpan.FromMilliseconds(100) };
        var item = new TestItemDefinition { Id = "T-LATE", Name = "Late", Executor = "test.late_pass", TimeoutMs = 80 };

        var run = await engine.RunAsync(profile, project, [item], RunMode.Selected);
        release.TrySetResult();
        await lateWriteDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var recorded = Assert.Single(run.Results);
        Assert.Equal(TestStatus.Fail, recorded.Status);
        Assert.Contains("did not stop", recorded.Message);
    }

    // ---------------- 11. 进程内交换机调用复用实例 ----------------

    [Fact]
    public void Switch_instances_are_reused_per_endpoint_and_reopened_after_a_drop()
    {
        var connects = new List<string>();
        var closed = new List<int>();
        var alive = new HashSet<int>();
        var nextId = 0;
        var cache = new FkSwitchInstanceCache(
            endpoint => { connects.Add(endpoint); alive.Add(++nextId); return nextId; },
            id => alive.Contains(id) ? 1 : 0,
            id => { closed.Add(id); alive.Remove(id); return FkNative.SwitchSuccess; });

        // TSNS、在线探测、TSNR 在同一地址上用同一个实例（TSNS 的 iperf3 在后台跑，TSNR 要用同一个实例取日志）
        var first = cache.Use("192.168.10.1/1", id => id);
        Assert.Equal(first, cache.Use("192.168.10.1/1", id => id));
        Assert.Equal(first, cache.Use("192.168.10.1/1", id => id));
        var other = cache.Use("192.168.10.1/2", id => id);
        Assert.NotEqual(first, other);
        Assert.Equal(2, connects.Count);
        Assert.Empty(closed);

        // 连接断了：关掉旧实例再重连
        alive.Remove(first);
        var reopened = cache.Use("192.168.10.1/1", id => id);
        Assert.NotEqual(first, reopened);
        Assert.Contains(first, closed);

        cache.Close("192.168.10.1/1");
        Assert.Contains(reopened, closed);

        var unreachable = new FkSwitchInstanceCache(_ => -2, _ => 0, _ => 0);
        Assert.Throws<IOException>(() => unreachable.Use("192.168.10.9/1", id => id));
    }

    // ---------------- 12. 台架配置里按名字查找的字典忽略大小写 ----------------

    [Fact]
    public void Bench_and_project_dictionaries_stay_case_insensitive_after_loading()
    {
        var file = Path.Combine(_temp.FullName, "L243.bench.json");
        File.WriteAllText(file, """
            {
              "power": { "lines": { "acc": { "onCommand": "ACC ON", "offCommand": "ACC OFF" } } },
              "stations": [ {
                "figKeyResourceBindings": { "maindmm": "DMM-1" },
                "legacySwitchEndpoints": { "testip_1": "192.168.10.1/1" },
                "legacyA2bProfiles": { "a2b1": { "name": "A2B1", "serverIp": "192.168.246.101", "localIp": "", "switch": "1", "channel": "1", "timeMs": 10, "tests": [], "alias": "A2B1" } },
                "dmcManual": {
                  "port": "COM3", "moduleId": 1, "kl30Channel": 1, "ignitionChannel": 2,
                  "namedRelays": { "rf_switch_1": 5 },
                  "canRelays": { "dcan": { "bus": 1, "channel": 3 } },
                  "pwmOutputs": { "pwm_fan": { "port": "COM4", "moduleId": 2, "channel": 7 } }
                }
              } ]
            }
            """);
        var bench = BenchConfig.LoadOrCreate(file);
        var station = bench.Station(0)!;
        Assert.True(bench.Power.Lines.ContainsKey("ACC"));
        Assert.Equal("DMM-1", station.FigKeyResourceBindings["MainDmm"]);
        Assert.Equal("192.168.10.1/1", station.LegacySwitchEndpoints["TestIP_1"]);
        Assert.True(station.LegacyA2bProfiles.ContainsKey("A2B1"));
        Assert.Equal(5, station.DmcManual!.NamedRelays["RF_Switch_1"]);
        Assert.Equal(3, station.DmcManual.CanRelays["DCAN"].Channel);
        Assert.Equal(7, station.DmcManual.PwmOutputs["PWM_FAN"].Channel);

        var project = new TestProject { ProductId = ProfileFactory.Core8M };
        project.ProductDiagOverrides["8m-core"] = new DiagConfig();
        Assert.True(project.Clone().ProductDiagOverrides.ContainsKey("8M-CORE"));
    }

    // ---------------- 13. DCAN(U) 功能寻址 ID 不取 udsId out ----------------

    private string WriteLegacyHardwareConfig(int? funcIdForFirstModule = null)
    {
        var duts = new JsonArray();
        for (var i = 0; i < TestProject.StationCount; i++)
        {
            var index = i;
            JsonObject Can(string name, int channel, JsonObject? uds = null)
            {
                var row = new JsonObject
                {
                    ["CAN_Name"] = name, ["Channel"] = channel, ["DeviceIP"] = $"192.168.201.{130 + index}",
                    ["CAN_ChannelConfig"] = new JsonObject { ["baudRate"] = 500000, ["dataBaudRate"] = 2000000 },
                    ["LINConfig"] = new JsonObject { ["LINName"] = "", ["LINIndex"] = 0, ["BaudRate"] = 19200, ["Mode"] = 0 },
                };
                if (uds is not null)
                    row["UDS Parameter"] = new JsonObject { ["UDS Open?"] = true, ["UDS Config"] = new JsonObject { ["UDS"] = uds } };
                return row;
            }
            // 134 台架的取值：udsId out 是 FKVCI 返回的服务句柄，配置文件里为 0
            var uds = new JsonObject
            {
                ["type"] = 1, ["reqId"] = 0x721, ["resId"] = 0x729, ["udsId out"] = 0,
                ["TimeoutDiagCom"] = 500, ["TimeoutFC(Bs)"] = 30, ["TimeoutCF(Cr)"] = 100, ["STmin"] = 10,
                ["TimeoutPending"] = 5000, ["FillSize"] = 8, ["FillByte"] = 170, ["testerPresentFuncId"] = 0x721,
            };
            if (index == 0 && funcIdForFirstModule is int funcId) uds["funcId"] = funcId;
            var lvds = new JsonArray();
            for (var card = 0; card < 3; card++)
                lvds.Add(new JsonArray($"LVDS{card + 1}", $"192.168.{20 + index}.10/192.168.{20 + index}.{101 + card}/{card + 1}", card.ToString()));
            duts.Add(new JsonObject
            {
                ["Dut Selection"] = index,
                ["CANConfig"] = new JsonArray(Can("CANFD1", 0), Can("CANFD2", 1), Can("DCAN", 2, uds)),
                ["LVDSConfig"] = new JsonArray(new JsonObject { ["Resource Mapping"] = lvds }),
            });
        }
        var path = Path.Combine(_temp.FullName, $"HardwareConfiguration-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, new JsonObject { ["DutConfig_Array"] = duts }.ToJsonString());
        return path;
    }

    [Fact]
    public void Legacy_dcan_functional_id_uses_the_fkvci_default_instead_of_the_service_handle()
    {
        var bench = new BenchConfig();
        LegacyCcuHardware.ApplyMappings(bench, WriteLegacyHardwareConfig());
        Assert.All(bench.Stations, station =>
        {
            Assert.Equal(0x721, station.LegacyDcan!.RequestId);
            Assert.Equal(0x7DF, station.LegacyDcan.FunctionalId);
        });

        var explicitId = new BenchConfig();
        LegacyCcuHardware.ApplyMappings(explicitId, WriteLegacyHardwareConfig(funcIdForFirstModule: 0x700));
        Assert.Equal(0x700, explicitId.Stations[0].LegacyDcan!.FunctionalId);
        Assert.Equal(0x7DF, explicitId.Stations[1].LegacyDcan!.FunctionalId);
    }
}
