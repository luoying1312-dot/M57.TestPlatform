using System.Text.Json.Nodes;
using ClosedXML.Excel;
using M57.Core.Bench;
using M57.Core.Comm.Instruments;
using M57.Core.Cycle;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Tests;

/// <summary>针对循环关断容错、首遍完整性、原台架漏步、共享屏障暂停、连接身份及两路 VBAT 的回归测试。</summary>
public sealed class CycleAndBenchSafetyTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "m57-cycle-safety-" + Guid.NewGuid().ToString("N"));

    public CycleAndBenchSafetyTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch (IOException) { }
    }

    private sealed class FaultyEndStateRelayBoard : IRelayBoard
    {
        public HashSet<string> FailOffLines { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Line, bool On)> Calls { get; } = new();

        public Task SetAsync(string line, bool on, CancellationToken ct = default)
        {
            lock (Calls) Calls.Add((line, on));
            if (!on && FailOffLines.Contains(line))
                throw new IOException($"Relay {line} OFF failed");
            return Task.CompletedTask;
        }
    }

    private sealed class FaultyEndStatePsu : IPowerSupply
    {
        public bool Output { get; private set; }
        public bool FailOff { get; set; }
        public List<string> Calls { get; } = new();

        public Task SetVoltageAsync(double volts, CancellationToken ct = default)
        {
            lock (Calls) Calls.Add($"VOLT {volts:0.###}");
            return Task.CompletedTask;
        }

        public Task SetOutputAsync(bool on, CancellationToken ct = default)
        {
            lock (Calls) Calls.Add(on ? "OUTP ON" : "OUTP OFF");
            if (!on && FailOff) throw new IOException("PSU OFF failed");
            Output = on;
            return Task.CompletedTask;
        }
    }

    private string CreateCycleWorkbook(string name, bool includeVbat34 = true, double dwellMinutes = 0.0005)
    {
        var path = Path.Combine(_tempDir, name);
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("PowerCycle");
        ws.Cell(1, 1).Value = "Cycle";
        ws.Cell(1, 2).Value = "Cycle No.";
        ws.Cell(1, 3).Value = "Step";
        ws.Cell(1, 4).Value = "Voltage";
        ws.Cell(1, 5).Value = "Work";
        ws.Cell(1, 6).Value = "Time";
        ws.Cell(2, 6).Value = "Hour";
        ws.Cell(2, 7).Value = "Minute";
        ws.Cell(1, 8).Value = "ACC";
        ws.Cell(1, 9).Value = "IG1";
        ws.Cell(1, 10).Value = "VBAT1";
        ws.Cell(1, 11).Value = "VBAT2";
        if (includeVbat34)
        {
            ws.Cell(1, 12).Value = "VBAT3";
            ws.Cell(1, 13).Value = "VBAT4";
        }

        ws.Cell(3, 1).Value = "1";
        ws.Cell(3, 2).Value = 1;
        ws.Cell(3, 3).Value = "1.1";
        ws.Cell(3, 4).Value = 12.0;
        ws.Cell(3, 5).Value = "ON";
        ws.Cell(3, 6).Value = 0;
        ws.Cell(3, 7).Value = dwellMinutes;
        ws.Cell(3, 8).Value = "ON";
        ws.Cell(3, 9).Value = "ON";
        ws.Cell(3, 10).Value = "ON";
        ws.Cell(3, 11).Value = "ON";
        if (includeVbat34)
        {
            ws.Cell(3, 12).Value = "OFF";
            ws.Cell(3, 13).Value = "OFF";
        }
        wb.SaveAs(path);
        return path;
    }

    private static TestItemDefinition MakeWaitItem(string id, double seconds) => new()
    {
        Id = id,
        Name = id,
        Group = "Main",
        Category = TestCategory.DV,
        Executor = ScriptFormat.WaitExecutor,
        Params = new JsonObject { ["seconds"] = seconds },
    };

    [Fact]
    public async Task CycleRunner_end_state_does_not_short_circuit_on_relay_failure_and_records_error()
    {
        var cyclePath = CreateCycleWorkbook("endstate.xlsx", includeVbat34: false, dwellMinutes: 0.0002);
        var plan = PowerCycleLoader.Load(cyclePath);
        var profile = ProfileFactory.CreateL243();
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true, ReportDirectory = Path.Combine(_tempDir, "reports") };
        var script = new TestScript { Name = "Seq", ProductId = profile.Id, TestKind = TestKind.DV };
        var sequences = CycleSequences.Build(script, [MakeWaitItem("W1", 0.001)], "", "");

        var relays = new FaultyEndStateRelayBoard();
        relays.FailOffLines.Add("ACC");
        var psu = new FaultyEndStatePsu();

        await using var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" } };
        await hub.StartSimulationAsync(profile, ownBench: false, unitIndex: 0);

        var runner = new CycleRunner(profile, project, psu, relays);
        var options = new CycleOptions
        {
            Rounds = 1,
            LogRoot = Path.Combine(_tempDir, "TestLog"),
            SequencePath = "seq.xlsx",
            CyclePath = cyclePath,
            DefaultIntervalSec = 0,
            SettleMs = 0,
            NormalEnd = new OutputEndState { PowerOutput = "Off", Relays = "Off" },
        };

        var summary = await runner.RunAsync(plan, sequences, [new CycleStation(0, "DUT1", hub)], options);

        // ACC 失败后，IG1/VBAT1/VBAT2 和 PSU OFF 仍必须尝试，且不写未声明的 VBAT3/VBAT4
        Assert.Contains(("IG1", false), relays.Calls);
        Assert.Contains(("VBAT1", false), relays.Calls);
        Assert.Contains(("VBAT2", false), relays.Calls);
        Assert.DoesNotContain(relays.Calls, c => c.Line is "VBAT3" or "VBAT4");
        Assert.False(psu.Output);
        Assert.Contains("OUTP OFF", psu.Calls);
        Assert.Equal("ERROR", summary.Overall);
        Assert.Contains("ACC", summary.Error);
    }

    [Fact]
    public async Task CycleRunner_reports_partial_when_first_pass_incomplete_and_pass_when_only_extra_repeat_truncated()
    {
        var profile = ProfileFactory.CreateL243();
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true, ReportDirectory = Path.Combine(_tempDir, "reports") };
        var script = new TestScript { Name = "Seq", ProductId = profile.Id, TestKind = TestKind.DV };

        await using var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" } };
        await hub.StartSimulationAsync(profile, ownBench: false, unitIndex: 0);
        var psu = new RecordingPowerSupply();
        var relays = new SimulatedRelayBoard();
        var runner = new CycleRunner(profile, project, psu, relays);

        // 边界 1：两步中第一步耗时超过驻留(60ms)，第二步从未运行 -> Overall=PARTIAL
        var shortPath = CreateCycleWorkbook("short.xlsx", includeVbat34: false, dwellMinutes: 0.001); // 60ms
        var shortPlan = PowerCycleLoader.Load(shortPath);
        var incompleteSeq = CycleSequences.Build(script, [MakeWaitItem("W1", 0.12), MakeWaitItem("W2", 0.01)], "", "");
        var partialSummary = await runner.RunAsync(shortPlan, incompleteSeq, [new CycleStation(0, "DUT1", hub)], new CycleOptions
        {
            Rounds = 1,
            LogRoot = Path.Combine(_tempDir, "TestLog1"),
            SequencePath = "seq.xlsx",
            CyclePath = shortPath,
            DefaultIntervalSec = 0,
            SettleMs = 0,
        });

        Assert.Equal("PARTIAL", partialSummary.Overall);
        Assert.True(partialSummary.IncompletePhases > 0);
        Assert.Equal(0, partialSummary.Phases[0].Passes[0]);

        // 边界 2：首遍两步均完整跑完，第二遍超时截断 -> 照常 PASS
        var longPath = CreateCycleWorkbook("long.xlsx", includeVbat34: false, dwellMinutes: 0.0025); // 150ms
        var longPlan = PowerCycleLoader.Load(longPath);
        var completeSeq = CycleSequences.Build(script, [MakeWaitItem("W1", 0.04), MakeWaitItem("W2", 0.04)], "", "");
        var passSummary = await runner.RunAsync(longPlan, completeSeq, [new CycleStation(0, "DUT1", hub)], new CycleOptions
        {
            Rounds = 1,
            LogRoot = Path.Combine(_tempDir, "TestLog2"),
            SequencePath = "seq.xlsx",
            CyclePath = longPath,
            DefaultIntervalSec = 0,
            SettleMs = 0,
        });

        Assert.Equal("PASS", passSummary.Overall);
        Assert.Equal(0, passSummary.IncompletePhases);
        Assert.True(passSummary.Phases[0].Passes[0] >= 1);
    }

    [Fact]
    public void OriginalWorkbook_keeps_rows_missing_type_when_command_present_and_skips_blank_or_comment()
    {
        var wbPath = Path.Combine(_tempDir, "orig.xlsx");
        using (var wb = new XLWorkbook())
        {
            var tg = wb.Worksheets.Add("TestGroup");
            tg.Cell(1, 1).Value = "Part Group";
            tg.Cell(1, 2).Value = "Sequence";
            tg.Cell(1, 3).Value = "TEST?";
            tg.Cell(2, 1).Value = "Main";
            tg.Cell(2, 2).Value = 1;
            tg.Cell(2, 3).Value = "√";

            var diag = wb.Worksheets.Add("CAN-Diag");
            diag.Cell(1, 1).Value = "Name";
            diag.Cell(1, 2).Value = "CAN Message";

            var main = wb.Worksheets.Add("Main");
            main.Cell(1, 1).Value = "Function";
            main.Cell(1, 2).Value = "Type";
            main.Cell(1, 3).Value = "Command";
            // Row 2: 正常 Wait
            main.Cell(2, 1).Value = "WaitStep";
            main.Cell(2, 2).Value = "Wait_ms";
            main.Cell(2, 3).Value = "10";
            // Row 3: Type 空但 Command 有内容 -> 保留为 UnavailableExecutor/Workbook
            main.Cell(3, 1).Value = "MissingTypeFn";
            main.Cell(3, 2).Value = "";
            main.Cell(3, 3).Value = "DoSomething";
            // Row 4: 真正空行 -> 跳过
            // Row 5: # 注释行 -> 跳过
            main.Cell(5, 1).Value = "# Comment";
            main.Cell(5, 2).Value = "";
            main.Cell(5, 3).Value = "IgnoredCmd";

            wb.SaveAs(wbPath);
        }

        var script = ExcelScriptLoader.Load(wbPath, [ProfileFactory.CreateL243()]);
        Assert.Equal(2, script.Items.Count);
        var missingType = script.Items[1];
        Assert.Equal(ScriptFormat.UnavailableExecutor, missingType.Executor);
        Assert.False(missingType.DefaultSelected);
        Assert.Equal(StepNeed.Workbook, missingType.Params.GetString("need"));
        Assert.Equal(3, missingType.Params.GetInt("src_row", 0));
    }

    [Fact]
    public void TwoVbatCyclePlan_only_validates_declared_supply_lines()
    {
        var path = CreateCycleWorkbook("2vbat.xlsx", includeVbat34: false);
        var plan = PowerCycleLoader.Load(path);
        Assert.Equal(new[] { "ACC", "IG1", "VBAT1", "VBAT2" }, plan.DeclaredLines);

        var bench = BenchConfig.CreateTemplate();
        bench.Power.Confirmed = true;
        bench.Power.RelayAddress = "127.0.0.1:5000";
        foreach (var line in new[] { "ACC", "IG1", "VBAT1", "VBAT2" })
            bench.Power.Lines[line] = new RelayLineConfig { OnCommand = $"{line}_ON", OffCommand = $"{line}_OFF" };

        // 两路 VBAT 不要求 VBAT3/VBAT4
        Assert.Empty(bench.PowerProblems(hasPowerSupply: true, plan.DeclaredLines));
        // 全六路默认仍要求 VBAT3/VBAT4
        Assert.NotEmpty(bench.PowerProblems(hasPowerSupply: true));
    }

    [Fact]
    public async Task StationManager_PauseStationForDebug_waits_for_step_exit_before_leaving_shared_barrier()
    {
        await using var mgr = new StationManager([
            new StationConfig { Index = 0, Name = "S1", Enabled = true },
            new StationConfig { Index = 1, Name = "S2", Enabled = true },
        ]);
        var profile = ProfileFactory.CreateL243();
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true, ReportDirectory = Path.Combine(_tempDir, "reports") };
        await mgr.PrepareAsync(profile, project);

        // 模拟两工位在共享屏障运行，工位 0 正在执行慢步骤，工位 1 等待扫描
        mgr.Bench.BeginRun([0, 1]);
        var stepStarted = new TaskCompletionSource();
        var allowStepExit = new TaskCompletionSource();
        var slowStep = new TestItemDefinition
        {
            Id = "SLOW",
            Name = "Slow",
            Executor = "test.slow",
        };
        mgr.Stations[0].Engine.Registry.Register(new DelegateExecutor("test.slow", async (_, _, _, _) =>
        {
            stepStarted.TrySetResult();
            await allowStepExit.Task;
        }));

        var run0 = mgr.Stations[0].Engine.RunAsync(profile, project, [slowStep, MakeWaitItem("AFTER", 0.01)], RunMode.DvPvAuto, mgr.Stations[0].Config);
        await stepStarted.Task;

        var sweepTask = mgr.Bench.MeasureSweepAsync(1, [9.0], 0, 12.0, CancellationToken.None);
        var pauseTask = mgr.PauseStationForDebugAsync(0);

        await Task.Delay(60);
        // 工位 0 慢步骤尚未退出前，绝对不能先 Bench.Leave 让工位 1 提前 9V 扫描
        Assert.False(sweepTask.IsCompleted);
        Assert.Equal(0, mgr.Bench.SweepCount);

        allowStepExit.SetResult();
        var paused = await pauseTask;
        Assert.True(paused);
        await sweepTask;
        Assert.Equal(1, mgr.Bench.SweepCount);

        // 已有暂停时再请求 PauseForDebugAsync 返回 false（不错误接管他人暂停）
        Assert.False(await mgr.Stations[0].Engine.PauseForDebugAsync());

        mgr.ResumeStationFromDebug(0);
        await run0;
    }

    [Fact]
    public async Task DeviceHub_IsConnectedTo_detects_target_ip_change_without_ui_strings()
    {
        await using var hub = new DeviceHub();
        var profile = ProfileFactory.CreateL243();
        profile.Diag.Transport = "DoIP";
        profile.Diag.EcuIp = "127.0.0.1";
        var p1 = new TestProject { EcuIp = "127.0.0.1", UseSimulation = false };
        var p2 = new TestProject { EcuIp = "127.0.0.2", UseSimulation = false };

        var t1 = hub.ResolveEcuTarget(profile, p1);
        var t2 = hub.ResolveEcuTarget(profile, p2);
        Assert.NotEqual(t1, t2);
        Assert.False(hub.IsConnectedTo(profile, p1));
    }

    [Fact]
    public async Task CycleRunner_partial_phase_lines_only_writes_specified_keys_and_log_throw_does_not_block_end_state()
    {
        var profile = ProfileFactory.CreateL243();
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true, ReportDirectory = Path.Combine(_tempDir, "reports") };
        var script = new TestScript { Name = "Seq", ProductId = profile.Id, TestKind = TestKind.DV };
        var sequences = CycleSequences.Build(script, [MakeWaitItem("W1", 0.001)], "", "");
        var plan = new PowerCyclePlan { Name = "Programmatic" };
        var group = new PowerCycleGroup { Id = "1" };
        group.Phases.Add(new PowerCyclePhase
        {
            Row = 3,
            Cycle = "1",
            Step = "1.1",
            Voltage = 12.0,
            Work = true,
            Dwell = TimeSpan.FromMilliseconds(150),
            Lines = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["ACC"] = true },
        });
        plan.Groups.Add(group);

        var relays = new FaultyEndStateRelayBoard();
        relays.FailOffLines.Add("ACC");
        var psu = new FaultyEndStatePsu();
        await using var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" } };
        await hub.StartSimulationAsync(profile, ownBench: false, unitIndex: 0);

        var runner = new CycleRunner(profile, project, psu, relays);
        runner.Log += (e, _) =>
        {
            if (e.Level == "ERROR") throw new InvalidOperationException("Log sink failed");
        };
        var summary = await runner.RunAsync(plan, sequences, [new CycleStation(0, "DUT1", hub)], new CycleOptions
        {
            Rounds = 1,
            LogRoot = Path.Combine(_tempDir, "TestLogPartial"),
            SequencePath = "seq.xlsx",
            CyclePath = "prog.xlsx",
            DefaultIntervalSec = 0,
            SettleMs = 0,
            NormalEnd = new OutputEndState { PowerOutput = "Off", Relays = "Off" },
        });

        // ApplySupplyAsync 只应写阶段实际给出的 ACC=ON，不应补写未给出的 IG1/VBAT*
        Assert.Equal(new[] { ("ACC", true), ("ACC", false) }, relays.Calls.Take(2));
        // EndState 即使日志回调抛异常，仍应完成其余继电器与 PSU 关断并记录错误
        Assert.Contains(("IG1", false), relays.Calls);
        Assert.Contains("OUTP OFF", psu.Calls);
        Assert.False(psu.Output);
        Assert.Contains("ACC", summary.Error);
    }

    [Fact]
    public async Task TestEngine_PauseForDebugAsync_cancel_rollback_only_clears_its_own_gate()
    {
        await using var hub = new DeviceHub();
        var profile = ProfileFactory.CreateL243();
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE, UseSimulation = true, ReportDirectory = Path.Combine(_tempDir, "reports") };
        await hub.StartSimulationAsync(profile);

        var engine = new TestEngine(hub);
        var stepStarted = new TaskCompletionSource();
        var allowStepExit = new TaskCompletionSource();
        engine.Registry.Register(new DelegateExecutor("test.hold", async (_, _, _, _) =>
        {
            stepStarted.TrySetResult();
            await allowStepExit.Task;
        }));

        var items = new List<TestItemDefinition>
        {
            new() { Id = "S1", Name = "S1", Executor = "test.hold" },
            MakeWaitItem("S2", 0.01),
        };
        var runTask = engine.RunAsync(profile, project, items, RunMode.Selected);
        await stepStarted.Task;

        using var cts = new CancellationTokenSource();
        var debugPauseTask = engine.PauseForDebugAsync(cts.Token);
        await Task.Delay(30);

        // 在调试暂停等待期间：先恢复，再由普通暂停重新占住；随后取消调试暂停请求不能把普通暂停冲掉
        engine.Resume();
        Assert.True(engine.Pause());
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => debugPauseTask);
        Assert.True(engine.IsPaused);

        allowStepExit.SetResult();
        await Task.Delay(50);
        Assert.False(runTask.IsCompleted);

        engine.Resume();
        var record = await runTask;
        Assert.Equal("PASS", record.Overall);
    }

    [Fact]
    public async Task BenchConfig_templates_default_uds_nodes_unconfirmed_and_RequireNodeUds_strictly_checks_IsUsable()
    {
        var tmpl = BenchConfig.CreateTemplate();
        var lv = BenchConfig.CreateLabViewDefault();
        Assert.All(tmpl.UdsNodes.Values, n => Assert.False(n.IsUsable));
        Assert.All(lv.UdsNodes.Values, n => Assert.False(n.IsUsable));

        await using var hub = new DeviceHub { Bench = lv };
        var profile = ProfileFactory.CreateL243();
        var project = new TestProject { ProductId = profile.Id, UseSimulation = false };
        Assert.Throws<TestSetupException>(() => hub.RequireNodeUds(2, profile, project));
    }

    [Fact]
    public async Task DeviceHub_RequireScriptLin_in_hardware_mode_does_not_fallback_to_simulation()
    {
        await using var hub = new DeviceHub();
        var project = new TestProject { UseSimulation = false };
        project.Tooling.CanAdapter = ToolingConfig.Pcan;
        Assert.Throws<TestSetupException>(() => hub.RequireScriptLin(1, project));
    }

    [Fact]
    public async Task StationManager_initializes_shared_rsu_in_hardware_mode_and_isolates_simulated_rsu()
    {
        var bench = BenchConfig.CreateLabViewDefault();
        bench.Rsu.Enabled = true;
        await using var mgr = new StationManager([
            new StationConfig { Index = 0, Name = "S1", Enabled = true },
            new StationConfig { Index = 1, Name = "S2", Enabled = true },
        ]);
        foreach (var s in mgr.Stations) s.Hub.Bench = bench;

        var profile = ProfileFactory.CreateL243();
        var simProject = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true };
        await mgr.PrepareAsync(profile, simProject);
        Assert.Null(mgr.SharedRsu);
        Assert.True(mgr.Stations[0].Hub.Rsu.Simulated);
        Assert.True(mgr.Stations[1].Hub.Rsu.Simulated);
        Assert.NotSame(mgr.Stations[0].Hub.Rsu, mgr.Stations[1].Hub.Rsu);

        var hwProject = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = false };
        await mgr.PrepareAsync(profile, hwProject);
        Assert.NotNull(mgr.SharedRsu);
        Assert.False(mgr.SharedRsu!.Simulated);
        Assert.Same(mgr.SharedRsu, mgr.Stations[0].Hub.Rsu);
        Assert.Same(mgr.SharedRsu, mgr.Stations[1].Hub.Rsu);
    }

    private sealed class DelegateExecutor : ITestExecutor
    {
        private readonly Func<TestItemDefinition, TestResult, TestContext, CancellationToken, Task> _run;
        public DelegateExecutor(string key, Func<TestItemDefinition, TestResult, TestContext, CancellationToken, Task> run)
        {
            Key = key;
            _run = run;
        }
        public string Key { get; }
        public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
        {
            await _run(item, result, ctx, ct);
            result.Status = TestStatus.Pass;
        }
    }
}
