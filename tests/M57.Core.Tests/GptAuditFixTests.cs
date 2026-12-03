using System.Text.Json.Nodes;
using ClosedXML.Excel;
using M57.Core.Bench;
using M57.Core.Comm.Instruments;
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
    public async Task ScriptLabViewExecutor_SLEEP_T_fails_when_DMC_PWM_zeroing_fails()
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
        Assert.Equal(TestStatus.Error, res.Status);
        Assert.Contains("PWM_Wake", res.Message);
        Assert.Contains(logs, l => l.Level == "ERROR" && l.Message.Contains("PWM_Wake", StringComparison.Ordinal));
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
