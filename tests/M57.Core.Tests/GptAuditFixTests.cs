using System.Text.Json.Nodes;
using ClosedXML.Excel;
using M57.Core.Bench;
using M57.Core.Comm.Can;
using M57.Core.Comm.Instruments;
using M57.Core.Comm.Uds;
using M57.Core.Cycle;
using M57.Core.Data;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Reports;
using M57.Core.Scripts;

namespace M57.Core.Tests;

/// <summary>针对 GPT 首轮只读审核发现的 4 项问题（2 项 P1 + 2 项 P2）的离线回归与故障注入测试。</summary>
public sealed class GptAuditFixTests : IDisposable
{
    private readonly DirectoryInfo _temp;

    public GptAuditFixTests()
    {
        _temp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "M57GptAuditFix_" + Guid.NewGuid().ToString("N")));
    }

    public void Dispose()
    {
        try { _temp.Delete(true); } catch { }
    }

    // ---------------- P1-1: 电源或继电器关断失败后阻断退出并进入重试路径 ----------------

    [Fact]
    public async Task SafeShutdownTracker_blocks_exit_when_active_run_shutdown_fails_and_retries_until_confirmed()
    {
        var tracker = new SafeShutdownTracker();
        var activeRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopCalled = 0;
        var retryAttempts = 0;

        // 模拟运行中的批次在收到中止请求后尝试断电，但断电失败并记录失败状态
        void RequestStop()
        {
            Interlocked.Increment(ref stopCalled);
            tracker.RecordAttempt(false, powerOff: true, relaysOff: true,
                "Hardware power-off or relay reset could not be confirmed after test run.");
            activeRun.TrySetResult();
        }

        // 第一次关闭窗口：等待在途任务完成后发现断电失败，必须抛错阻断正常退出
        var firstError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tracker.EnsureHardwareShutdownBeforeExitAsync(
                activeRun.Task,
                RequestStop,
                _ => { Interlocked.Increment(ref retryAttempts); return Task.FromResult(true); }));

        Assert.Equal(1, stopCalled);
        Assert.Equal(0, retryAttempts); // 本次等待期间已由批次收尾尝试过，先弹重试提示不盲目重复轰炸
        Assert.Contains("power-off", firstError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(tracker.HasPendingFailure);

        // 用户点击“重试”但硬件仍未断电成功 -> 再次抛错阻断退出
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tracker.EnsureHardwareShutdownBeforeExitAsync(
                null,
                RequestStop,
                pending =>
                {
                    Interlocked.Increment(ref retryAttempts);
                    Assert.True(pending.PowerOff);
                    Assert.True(pending.RelaysOff);
                    return Task.FromResult(false);
                }));
        Assert.Equal(1, retryAttempts);
        Assert.True(tracker.HasPendingFailure);

        // 用户再次点击“重试”且硬件断电确认成功 -> 放行正常退出
        await tracker.EnsureHardwareShutdownBeforeExitAsync(
            null,
            RequestStop,
            _ =>
            {
                Interlocked.Increment(ref retryAttempts);
                return Task.FromResult(true);
            });
        Assert.Equal(2, retryAttempts);
        Assert.False(tracker.HasPendingFailure);
    }

    [Fact]
    public async Task SafeShutdownTracker_retries_previous_run_failure_with_command_relay_lines()
    {
        var tracker = new SafeShutdownTracker();
        tracker.RecordAttempt(false, powerOff: true, relaysOff: true,
            "Cycle test hardware power-off or relay reset could not be confirmed.",
            commandRelayLines: ["KL30", "IG1"]);

        IReadOnlyList<string>? observedLines = null;
        await tracker.EnsureHardwareShutdownBeforeExitAsync(
            null,
            () => { },
            pending =>
            {
                observedLines = pending.CommandRelayLines;
                return Task.FromResult(true);
            });

        Assert.Equal(["KL30", "IG1"], observedLines);
        Assert.False(tracker.HasPendingFailure);
    }

    [Fact]
    public async Task CycleRunner_marks_EndStateCleanupFailed_when_power_or_relay_shutdown_fails()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true };
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.ok", (_, result, _, _) =>
        {
            result.Status = TestStatus.Pass;
            result.Message = "ok";
            return Task.CompletedTask;
        }));

        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile, ownBench: false, unitIndex: 0);

        var group = new PowerCycleGroup { Id = "1", Repeat = 1 };
        group.Phases.Add(new PowerCyclePhase
        {
            Step = "S1",
            Voltage = 12.0,
            Work = true,
            Dwell = TimeSpan.FromMilliseconds(30),
            IntervalSec = 0.01,
            Lines = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["KL30"] = true },
        });
        var plan = new PowerCyclePlan
        {
            Name = "FaultyEnd",
            Sheet = "Cycle",
            DeclaredLines = ["KL30"],
        };
        plan.Groups.Add(group);
        var sequences = new CycleSequences
        {
            Steps =
            [
                new CyclePlanStep(CycleStage.Work, new TestItemDefinition
                {
                    Id = "W1",
                    Name = "Work step",
                    Executor = "test.ok",
                    TimeoutMs = 1000,
                }),
            ],
        };

        var runner = new CycleRunner(profile, project, new FailingOffPowerSupply(), new SimulatedRelayBoard(), registry);
        var summary = await runner.RunAsync(plan, sequences, [new CycleStation(0, "DUT1", hub)], new CycleOptions
        {
            Rounds = 1,
            LogRoot = _temp.FullName,
            SaveCanLog = false,
            SaveTdms = false,
            NormalEnd = new OutputEndState { PowerOutput = "Off", Relays = "Off" },
            AbortEnd = new OutputEndState { PowerOutput = "Off", Relays = "Off" },
            SettleMs = 0,
        });

        Assert.True(summary.EndStateCleanupFailed);
        Assert.Equal("ERROR", summary.Overall);
        Assert.Contains("Power supply OFF failed", summary.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CycleRunner_stops_station_and_ends_cycle_at_script_TestStop()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true };
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.ok", (item, result, _, _) =>
        {
            calls.AddOrUpdate(item.Id, 1, (_, n) => n + 1);
            result.Status = TestStatus.Pass;
            return Task.CompletedTask;
        }));

        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile, ownBench: false, unitIndex: 0);

        var group = new PowerCycleGroup { Id = "1", Repeat = 100 };
        group.Phases.Add(new PowerCyclePhase
        {
            Step = "1.1", Voltage = 14.0, Work = true,
            Dwell = TimeSpan.FromHours(1000), IntervalSec = 0,
            Lines = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["KL30"] = true },
        });
        var plan = new PowerCyclePlan { Name = "LongDwell", Sheet = "Cycle", DeclaredLines = ["KL30"] };
        plan.Groups.Add(group);
        TestItemDefinition Step(string id, string lvType = "") => new()
        {
            Id = id, Name = id, Executor = "test.ok", TimeoutMs = 1000,
            Params = new System.Text.Json.Nodes.JsonObject { ["lv_type"] = lvType },
        };
        var sequences = new CycleSequences
        {
            Steps =
            [
                new CyclePlanStep(CycleStage.Work, Step("W1")),
                new CyclePlanStep(CycleStage.Work, Step("STOP", "TestStop")),
                new CyclePlanStep(CycleStage.Work, Step("AFTER")),
            ],
        };

        var runner = new CycleRunner(profile, project, null, null, registry);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var summary = await runner.RunAsync(plan, sequences, [new CycleStation(0, "DUT1", hub)], new CycleOptions
        {
            Rounds = 100,
            LogRoot = _temp.FullName,
            SaveCanLog = false,
            SaveTdms = false,
            SettleMs = 0,
        }, timeout.Token);

        Assert.False(timeout.IsCancellationRequested);
        Assert.True(summary.TestStopped);
        Assert.False(summary.Aborted);
        Assert.Equal(1, summary.RoundsCompleted);
        Assert.Equal(1, calls.GetValueOrDefault("W1"));
        Assert.Equal(1, calls.GetValueOrDefault("STOP"));
        Assert.Equal(0, calls.GetValueOrDefault("AFTER"));
        Assert.Equal("PASS", summary.Overall);
    }

    [Fact]
    public async Task CycleRunner_CcuV17_layout_matches_labview_ccu_test_data_folder()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true };
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.ok", (_, result, _, _) => { result.Status = TestStatus.Pass; return Task.CompletedTask; }));
        registry.Register(new DelegateExecutor("test.check", (item, result, _, _) =>
        {
            result.Measurements.Add(Measurement.Number(item.Name, 1, "bool", 1, 1));
            result.Measurements.Add(Measurement.Number("Voltage setpoint", 14, "V", null, null));
            result.Status = TestStatus.Pass;
            return Task.CompletedTask;
        }));
        registry.Register(new DelegateExecutor("test.without-code", (_, result, _, _) =>
        {
            result.Status = TestStatus.Error;
            result.Message = "Could not parse iperf3 packet loss (Module1).";
            return Task.CompletedTask;
        }));
        registry.Register(new DelegateExecutor("test.lvdserr", (_, result, _, _) =>
        {
            result.Status = TestStatus.Error;
            result.Message = "IOException: LvdsGetImageCompareStatus(card=1, ch=2) failed (rc=-37).";
            return Task.CompletedTask;
        }));
        registry.Register(new DelegateExecutor("test.iperf", (_, result, _, _) =>
        {
            result.Raw.Add(new RawExchange { Channel = FigKeyLog.IperfLogChannel, Request = "Module1_2026-12-02_200946_ETH_1000M_P5.txt", Response = "Connecting to host 172.20.20.45, port 5201\niperf Done." });
            result.Measurements.Add(Measurement.Number("ETH_1000M_P5 (TSNR1)", 0, "%", 0, 1));
            result.Status = TestStatus.Pass;
            return Task.CompletedTask;
        }));

        await using var hub0 = new DeviceHub();
        await hub0.StartSimulationAsync(profile, ownBench: false, unitIndex: 0);

        var group = new PowerCycleGroup { Id = "1", Repeat = 1 };
        group.Phases.Add(new PowerCyclePhase
        {
            Step = "1.1", Voltage = 14.0, Work = true, Dwell = TimeSpan.FromMinutes(5), IntervalSec = 0, RunOnce = true,
            Lines = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["KL30"] = true },
        });
        var plan = new PowerCyclePlan { Name = "Single", Sheet = "Cycle", DeclaredLines = ["KL30"] };
        plan.Groups.Add(group);
        TestItemDefinition Step(string id, string executor, string function, string lvType, string command) => new()
        {
            Id = id, Name = id, Executor = executor, TimeoutMs = 1000, Group = function,
            Params = new System.Text.Json.Nodes.JsonObject { ["src_function"] = function, ["lv_type"] = lvType, ["lv_command"] = command },
        };
        var sequences = new CycleSequences
        {
            Steps =
            [
                new CyclePlanStep(CycleStage.Work, Step("RTC-R001", "test.check", "RTC", "UDS", "DCAN(U)::RTC_ReSET")),
                new CyclePlanStep(CycleStage.Work, Step("Wait_100", "test.ok", "Initial", "Wait", "100")),
                new CyclePlanStep(CycleStage.Work, Step("GPRF_INIT", "test.ok", "Initial", "SCPI", "INIT")),
                new CyclePlanStep(CycleStage.Work, Step("Initial-R011", "test.ok", "Initial", "LIN1", "LIN1")),
                new CyclePlanStep(CycleStage.Work, Step("LVDS_Test-R030", "test.ok", "LVDS_Test", "LvdsStartComp", "ABT-LvdsComp[1_1_7000_901_2900_281_1280_FE0000_EB1414_1000]")),
                new CyclePlanStep(CycleStage.Work, Step("LvdsResult-R008", "test.lvdserr", "LvdsResult", "LvdsResult", "ABT_1[1_1]")),
                new CyclePlanStep(CycleStage.Work, Step("ETH_1000M_P5", "test.check", "Ethernet", "TSNS1", "ETH_1000M_P5")),
                new CyclePlanStep(CycleStage.Work, Step("Ethernet-R005", "test.iperf", "Ethernet", "TSNR1", "ETH_1000M_P5")),
                new CyclePlanStep(CycleStage.Work, Step("Ethernet-R006", "test.without-code", "Ethernet", "TSNR2", "ETH_1000M_P6")),
            ],
        };

        // 本次运行期间 LVDS 采集到的画面（时间戳取运行开始后）
        var imageDir = M57.Core.Scripts.LvdsImageStore.ChannelDirectory(0, 1, 2);
        Directory.CreateDirectory(imageDir);
        var imageName = $"REF_{DateTime.Now.AddMinutes(1):yyyyMMddHHmmss}123.png";
        var imagePath = Path.Combine(imageDir, imageName);
        File.WriteAllBytes(imagePath, [0x89, 0x50]);
        try
        {
            var runner = new CycleRunner(profile, project, null, null, registry);
            var summary = await runner.RunAsync(plan, sequences, [new CycleStation(0, "DUT1", hub0)], new CycleOptions
            {
                Rounds = 1, LogRoot = _temp.FullName, SaveCanLog = true, SaveTdms = true, SettleMs = 0,
                SequencePath = @"D:\Scripts\CEA2.0_CDCU_8676_DV_FCT_14V_261116.xlsx",
                SlotDuts = ["21", "22", "23", "24", "25", "26"],
                LogFormat = TestDataFormat.CcuV17,
            });

            var dir = summary.LogDirectory;
            var stamp = Path.GetFileName(dir)["CEA2.0_CDCU_8676_DV_FCT_14V_261116_".Length..];
            Assert.StartsWith("CEA2.0_CDCU_8676_DV_FCT_14V_261116_", Path.GetFileName(dir));
            Assert.True(File.Exists(Path.Combine(dir, $"CEA2.0_CDCU_8676_DV_FCT_14V_261116_{stamp}_Info.txt")));
            Assert.True(File.Exists(Path.Combine(dir, $"CEA2.0_CDCU_8676_DV_FCT_14V_261116_{stamp}_Fail.csv")));
            var dataPath = Path.Combine(dir, $"CEA2.0_CDCU_8676_DV_FCT_14V_261116_Module1_21_{stamp}_Data.csv");
            Assert.True(File.Exists(dataPath));
            Assert.False(Directory.Exists(Path.Combine(dir, "TDMS_Data")));
            Assert.True(Directory.Exists(Path.Combine(dir, "CANUDSudslog")));

            var data = File.ReadAllLines(dataPath, FigKeyLog.Gbk);
            Assert.Equal(FigKeyLog.CcuHeader, data[0]);
            Assert.Matches(@"^\t\d{2}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}\.\d{3},.*,Module1,21,1,RTC,RTC-R001,", data[1]);
            Assert.Contains(data, l => l.Contains(",LvdsResult,LvdsResult-R008,", StringComparison.Ordinal));
            Assert.Equal(5, data.Length - 1);
            Assert.Contains(data, l => l.EndsWith(",Initial,LIN1,1,1,1,bool,Pass"));
            Assert.EndsWith(",Ethernet,ETH_1000M_P5,0,0,1,%,Pass", Assert.Single(data, l => l.Contains("ETH_1000M_P5")));
            Assert.Contains(data, l => l.Contains(",Ethernet,ETH_1000M_P6,") && l.EndsWith(",Fail"));
            Assert.DoesNotContain(data, l => l.Contains("Wait_100") || l.Contains("GPRF_INIT") || l.Contains("Voltage setpoint") || l.Contains("LvdsStartComp"));

            var info = File.ReadAllText(Path.Combine(dir, $"CEA2.0_CDCU_8676_DV_FCT_14V_261116_{stamp}_Info.txt"), FigKeyLog.Gbk);
            Assert.Contains("Test Name: CEA2.0_CDCU_8676_DV_FCT_14V_261116_", info);
            Assert.Contains("DUT No.: \r\nModule1_21\r\nModule2_22", info);
            Assert.Matches(@"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}-----测试-----1", info);
            Assert.Contains("Test Stop: ", info);

            var errors = File.ReadAllLines(Path.Combine(dir, "Error_Log.txt"), FigKeyLog.Gbk);
            Assert.Equal(2, errors.Length);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}_Module1 LvdsResult ABT_1\[1_1\]_ -37$", errors[0]);
            Assert.EndsWith("_Module1 TSNR2 ETH_1000M_P6_ -1", errors[1]);

            var iperf = Path.Combine(dir, "Module1", "Module1_ETH_1000M_P5", "Module1_2026-12-02_200946_ETH_1000M_P5.txt");
            Assert.Contains("iperf Done.", File.ReadAllText(iperf, FigKeyLog.Gbk));

            var lvdsDir = Path.Combine(dir, "Module1", "Module1_LVDS", "Module1_ABT-LvdsComp_J2_CH2");
            Assert.True(File.Exists(Path.Combine(lvdsDir, imageName)));
        }
        finally { File.Delete(imagePath); }
    }

    [Fact]
    public async Task CcuV17_logs_script_can_and_preserves_received_uds_padding()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { UseSimulation = true };
        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile, ownBench: false, unitIndex: 0);
        var station = new CycleStation(0, "21", hub);
        var started = new DateTime(2026, 12, 4, 17, 0, 0);
        using var log = new FigKeyLog(_temp.FullName, started, [station], TestDataFormat.CcuV17);
        using (log.AttachStations([station]))
        {
            var bus = hub.RequireScriptCan(profile, project);
            var repeated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sends = 0;
            bus.FrameTransferred += (_, tx, frame) =>
            {
                if (tx && frame.Id == 0x241 && Interlocked.Increment(ref sends) >= 3) repeated.TrySetResult();
            };
            bus.Send(1, new CanFrame(0x240, [0x01, 0x02]));
            bus.StartCyclic(1, new CanFrame(0x241, [0x03, 0x04]), 20);
            using var listener = bus.Listen(1, frame => frame.Id == 0x352);
            for (var i = 0; i < 200; i++) bus.Inject(1, new CanFrame(0x555, [0x99]));
            bus.Inject(1, new CanFrame(0x352, [0x05, 0x06]));
            Assert.NotNull(await listener.WaitAsync(200, CancellationToken.None));
            bus.Inject(1, new CanFrame(0x352, [0x07, 0x08]));
            await repeated.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, bus.StopCyclic());

            using var tester = new VirtualCanAdapter();
            using var ecu = new VirtualCanAdapter();
            var config = new CanBusConfig { Channel = Guid.NewGuid().ToString("N") };
            tester.Open(config);
            ecu.Open(config);
            ecu.FrameReceived += _ => ecu.Send(new CanFrame(0x729, [0x02, 0x50, 0x03, 0xA5, 0xCC, 0x00, 0xFF, 0x55], Fd: false));
            await using var uds = new UdsClient(new IsoTpTransport(tester, 0x721, 0x729) { TxDataLength = 8 });
            uds.Exchanged += exchange =>
            {
                exchange.TxCanId = 0x721;
                exchange.RxCanId = 0x729;
                hub.NotifyUdsExchange(exchange);
            };
            Assert.Equal(new byte[] { 0x50, 0x03 }, await uds.RequestAsync([0x10, 0x03]));
            hub.NotifyUdsExchange(new RawExchange { Request = "10 60", Response = "50 60" });
        }
        log.Dispose();

        var can = File.ReadAllLines(Assert.Single(Directory.GetFiles(log.CanLogDirectory)), FigKeyLog.Gbk);
        Assert.Equal(3, can.Length);
        Assert.EndsWith("TX: 0x240:01\t02", can[0]);
        Assert.EndsWith("TX: 0x241:03\t04_CYC_20ms", can[1]);
        Assert.EndsWith("RX: 0x352:05\t06", can[2]);
        var udsLines = File.ReadAllLines(Assert.Single(Directory.GetFiles(log.UdsLogDirectory)), FigKeyLog.Gbk);
        Assert.Contains(udsLines, line => line.EndsWith("RX 0X729 8 02 50 03 A5 CC 00 FF 55 "));
        Assert.Contains(udsLines, line => line.EndsWith("RX 0X7D6 8 02 50 60 CC CC CC CC CC "));
    }

    // ---------------- P1-2: 超时步骤仍在后台运行时，后续步骤不得并发启动 ----------------

    [Fact]
    public async Task TestEngine_blocks_next_step_and_subsequent_runs_while_timed_out_step_is_still_running()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject
        {
            ProductId = profile.Id,
            TestKind = TestKind.EE,
            UseSimulation = true,
            EePolicy = FailPolicy.Skip, // 即使普通失败策略为 Skip，未退出步骤仍必须阻断后续步骤
        };

        var releaseStuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuckEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuckExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextStartCount = 0;

        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.stuck", async (_, result, _, _) =>
        {
            stuckEntered.TrySetResult();
            await releaseStuck.Task;
            result.Status = TestStatus.Pass;
            stuckExited.TrySetResult();
        }));
        registry.Register(new DelegateExecutor("test.next", (_, result, _, _) =>
        {
            Interlocked.Increment(ref nextStartCount);
            result.Status = TestStatus.Pass;
            result.Message = "next ok";
            return Task.CompletedTask;
        }));

        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);

        var engine = new TestEngine(hub, registry) { StepStopGrace = TimeSpan.FromMilliseconds(80) };
        var stuckItem = new TestItemDefinition { Id = "T-STUCK", Name = "Stuck Step", Executor = "test.stuck", Category = TestCategory.EE, TimeoutMs = 60, WarnOnly = true };
        var nextItem = new TestItemDefinition { Id = "T-NEXT", Name = "Next Step", Executor = "test.next", Category = TestCategory.EE, TimeoutMs = 1000 };

        try
        {
            var run1 = await engine.RunAsync(profile, project, [stuckItem, nextItem], RunMode.EeBatch);
            await stuckEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(2, run1.Results.Count);
            Assert.Equal(TestStatus.Warn, run1.Results[0].Status); // WarnOnly 仅影响自身分级，不得放行后续步骤
            Assert.Contains("did not stop", run1.Results[0].Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(TestStatus.Aborted, run1.Results[1].Status);
            Assert.True(run1.Aborted);
            Assert.Equal(0, Volatile.Read(ref nextStartCount));
            Assert.True(hub.HasUnstoppedStep);

            // 旧执行器尚未退出时再次启动新的 RunAsync 或单步调试，均不得并发调用设备执行器
            var run2 = await engine.RunAsync(profile, project, [nextItem], RunMode.Selected);
            Assert.Single(run2.Results);
            Assert.Equal(TestStatus.Error, run2.Results[0].Status);
            Assert.Contains("still running", run2.Results[0].Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, Volatile.Read(ref nextStartCount));

            var debugRes = await ScriptDebugRunner.RunAsync(hub, registry, profile, project, nextItem);
            Assert.Equal(TestStatus.Error, debugRes.Status);
            Assert.Equal(0, Volatile.Read(ref nextStartCount));

            // 共享资源锁在后台步骤退出前保持持有，退出后自动释放
            var disposed = false;
            hub.HoldResourceUntilUnstoppedStepsComplete(new CallbackDisposable(() => disposed = true));
            Assert.False(disposed);

            // 放行卡住的步骤后，锁与设备占有同时释放，下一步恢复执行
            releaseStuck.TrySetResult();
            await stuckExited.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => !hub.HasUnstoppedStep && disposed, TimeSpan.FromSeconds(2));

            var run3 = await engine.RunAsync(profile, project, [nextItem], RunMode.Selected);
            Assert.Single(run3.Results);
            Assert.Equal(TestStatus.Pass, run3.Results[0].Status);
            Assert.Equal(1, Volatile.Read(ref nextStartCount));
        }
        finally
        {
            releaseStuck.TrySetResult();
        }
    }

    // ---------------- P2-1: DMC PWM 归零失败不得被静默吞掉 ----------------

    [Fact]
    public void DmcManualConfig_StopPwmOutputs_attempts_all_channels_and_reports_every_failed_channel()
    {
        var dmc = new DmcManualConfig
        {
            PwmOutputs = new Dictionary<string, DmcPwmOutput>(StringComparer.OrdinalIgnoreCase)
            {
                ["PWM_A"] = new("COM1", 1, 1),
                ["PWM_B"] = new("COM1", 1, 2),
                ["PWM_C"] = new("COM1", 1, 3),
            }
        };

        var attempted = new List<string>();
        var ex = Assert.Throws<InvalidOperationException>(() =>
            dmc.StopPwmOutputs(CancellationToken.None, (name, freq, duty, _) =>
            {
                attempted.Add($"{name}:{freq}:{duty}");
                if (name is "PWM_A" or "PWM_C")
                    throw new IOException($"Port error on {name}");
                return "OK!";
            }));

        Assert.Equal(3, attempted.Count);
        Assert.Contains("PWM_A:0:0", attempted);
        Assert.Contains("PWM_B:0:0", attempted);
        Assert.Contains("PWM_C:0:0", attempted);
        Assert.Contains("PWM_A", ex.Message);
        Assert.Contains("PWM_C", ex.Message);
        Assert.DoesNotContain("PWM_B", ex.Message);
    }

    [Fact]
    public async Task TestEngine_records_error_and_does_not_report_PASS_when_DMC_PWM_zeroing_fails()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE, UseSimulation = false };
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.pass", (_, result, _, _) =>
        {
            result.Status = TestStatus.Pass;
            result.Message = "step passed";
            return Task.CompletedTask;
        }));

        await using var hub = new DeviceHub
        {
            Bench = new BenchConfig
            {
                Stations =
                [
                    new StationBenchConfig
                    {
                        DmcManual = new DmcManualConfig
                        {
                            Port = "COM99",
                            ModuleId = 1,
                            PwmOutputs = new Dictionary<string, DmcPwmOutput>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["PWM_Fan"] = new("", -1, 0), // 无效映射，离线必然报错
                            }
                        }
                    }
                ]
            }
        };

        var logs = new List<LogEntry>();
        var engine = new TestEngine(hub, registry);
        engine.Log += logs.Add;

        var item = new TestItemDefinition { Id = "T-OK", Name = "Pass Step", Executor = "test.pass", TimeoutMs = 1000 };
        var run = await engine.RunAsync(profile, project, [item], RunMode.EeBatch);

        Assert.NotEqual("PASS", run.Overall);
        var cleanup = Assert.Single(run.Results, r => r.ItemId == "pwm.cleanup");
        Assert.Equal(TestStatus.Error, cleanup.Status);
        Assert.Contains("PWM_Fan", cleanup.Message);
        Assert.Contains(logs, l => l.Level == "ERROR" && l.Message.Contains("PWM_Fan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ScriptLabViewExecutor_SLEEP_T_only_switches_IGON_and_leaves_PWM_untouched()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE, UseSimulation = false };
        var registry = new ExecutorRegistry();
        registry.Register(new ScriptLabViewExecutor());

        await using var hub = new DeviceHub
        {
            Bench = new BenchConfig
            {
                Stations =
                [
                    new StationBenchConfig
                    {
                        DmcManual = new DmcManualConfig
                        {
                            Port = "COM99",
                            ModuleId = 1,
                            Kl30Channel = 1,
                            IgnitionChannel = 2,
                            PwmOutputs = new Dictionary<string, DmcPwmOutput>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["PWM_Wake"] = new("", -1, 0), // 无效 PWM 映射
                            }
                        }
                    }
                ]
            }
        };

        var logs = new List<LogEntry>();
        var sleepItem = new TestItemDefinition
        {
            Id = "T-SLEEP",
            Name = "Enter Sleep",
            Executor = ScriptFormat.LabViewExecutor,
            TimeoutMs = 2000,
            Params = new JsonObject
            {
                ["lv_type"] = "ADO",
                ["lv_command"] = "SLEEP-T",
            }
        };

        var res = await ScriptDebugRunner.RunAsync(hub, registry, profile, project, sleepItem, logs.Add);
        // COM99 不存在，IGON_CDCU 断开会失败；但 Sleep-T 不应再去归零 PWM（无效 PWM 映射不得出现在错误里）
        Assert.Equal(TestStatus.Error, res.Status);
        Assert.DoesNotContain("PWM_Wake", res.Message);
        Assert.DoesNotContain(logs, l => l.Message.Contains("PWM_Wake", StringComparison.Ordinal));
    }

    // ---------------- P2-2: 提前生成的 Excel 报告必须与最终入库结果一致 ----------------

    [Fact]
    public async Task TestEngine_regenerates_Excel_report_when_a_step_after_report_generate_fails()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var reportDir = Path.Combine(_temp.FullName, "reports");
        var dbPath = Path.Combine(_temp.FullName, "results.db");
        var store = new ResultStore(dbPath);
        var project = new TestProject
        {
            ProductId = profile.Id,
            TestKind = TestKind.DV,
            UseSimulation = true,
            ReportDirectory = reportDir,
            ReportExcel = true,
            ReportPdf = false,
        };

        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.pass", (_, result, _, _) =>
        {
            result.Status = TestStatus.Pass;
            result.Message = "passed before report";
            return Task.CompletedTask;
        }));
        registry.Register(new DelegateExecutor("test.fail", (_, result, _, _) =>
        {
            result.Status = TestStatus.Fail;
            result.Message = "failed after report";
            return Task.CompletedTask;
        }));

        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        var engine = new TestEngine(hub, registry, store);

        var items = new[]
        {
            new TestItemDefinition { Id = "T-1", Name = "Before Report", Executor = "test.pass", Category = TestCategory.DV, TimeoutMs = 1000 },
            new TestItemDefinition { Id = "DV-RPT-01", Name = "Generate Report", Executor = TestEngine.ReportExecutorKey, Category = TestCategory.DV, TimeoutMs = 1000 },
            new TestItemDefinition { Id = "T-2", Name = "After Report Failure", Executor = "test.fail", Category = TestCategory.DV, TimeoutMs = 1000 },
        };

        var run = await engine.RunAsync(profile, project, items, RunMode.DvPvAuto);

        var saved = store.LoadRun(run.RunId);
        Assert.NotNull(saved);
        Assert.Equal("FAIL", saved!.Overall);
        Assert.Equal(3, saved.Results.Count);

        var xlsxFiles = Directory.GetFiles(reportDir, "*.xlsx");
        var xlsxPath = Assert.Single(xlsxFiles);
        using var wb = new XLWorkbook(xlsxPath);
        var overview = wb.Worksheet("Summary");
        var overallCell = overview.RowsUsed()
            .First(r => string.Equals(r.Cell(1).GetString().Trim(), "Overall Result", StringComparison.Ordinal))
            .Cell(2).GetString();
        Assert.Equal("FAIL", overallCell);

        var resultsSheet = wb.Worksheet("Test Results");
        var itemIds = resultsSheet.RowsUsed().Skip(1).Select(r => r.Cell(2).GetString()).ToList();
        Assert.Contains("T-1", itemIds);
        Assert.Contains("DV-RPT-01", itemIds);
        Assert.Contains("T-2", itemIds);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class DelegateExecutor(string key, Func<TestItemDefinition, TestResult, TestContext, CancellationToken, Task> body) : ITestExecutor
    {
        public string Key => key;
        public Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct) => body(item, result, ctx, ct);
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    private sealed class FailingOffPowerSupply : IPowerSupply
    {
        public bool Connected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SetVoltageAsync(double volts, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOutputAsync(bool on, CancellationToken ct = default)
        {
            if (!on) throw new IOException("Simulated PSU OFF failure");
            return Task.CompletedTask;
        }
        public Task<double?> MeasureOutputCurrentAmpsAsync(CancellationToken ct = default) => Task.FromResult<double?>(0.1);
        public Task<double?> MeasureOutputVoltageAsync(CancellationToken ct = default) => Task.FromResult<double?>(12.0);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
