using System.Net;
using System.Net.Sockets;
using M57.Core.Comm.Instruments;
using M57.Core.Data;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;
using M57.Core.Simulation;

namespace M57.Core.Tests;

/// <summary>DV 六工位并行 + 共享程控电源。</summary>
public sealed class StationTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "m57-stations-" + Guid.NewGuid().ToString("N"));
    private readonly ProductProfile _profile = ProfileFactory.Create(ProfileFactory.Core8M);
    private TestProject _project = null!;
    private StationManager _manager = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _project = new TestProject
        {
            TestKind = TestKind.DV,
            ReportDirectory = Path.Combine(_tempDir, "reports"),
            ReportPdf = false,
            MasterFile = { ["F180"] = "0126120001PBL", ["F189"] = SimulatedEcu.SwVersion, ["0322"] = "2612.2612.2612.2612.1100.0280" },
        };
        _project.EnsureStations();
        _manager = new StationManager(_project.Stations, new ResultStore(Path.Combine(_tempDir, "results.db")));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _manager.DisposeAsync();
        try { Directory.Delete(_tempDir, true); } catch (IOException) { }
    }

    private List<TestItemDefinition> DvItems() => _profile.DvSequence.Select(id => _profile.FindItem(id)!).ToList();

    private async Task PrepareFastAsync()
    {
        await _manager.PrepareAsync(_profile, _project);
        foreach (var s in _manager.Stations) s.Hub.SimEcu!.BootDelaySeconds = 0.3;
    }

    [Fact]
    public void Project_always_has_six_named_stations()
    {
        var project = new TestProject { Stations = { new StationConfig { Name = "左上", Enabled = false } } };
        project.EnsureStations();
        Assert.Equal(6, project.Stations.Count);
        Assert.Equal("左上", project.Stations[0].Name);
        Assert.False(project.Stations[0].Enabled);
        Assert.Equal("Station 6", project.Stations[5].Name);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5 }, project.Stations.Select(s => s.Index).ToArray());
    }

    [Fact]
    public async Task Six_stations_run_dv_in_parallel_with_one_shared_power_supply()
    {
        await PrepareFastAsync();
        var finished = new List<int>();
        _manager.StationFinished += (index, _) => { lock (finished) finished.Add(index); };

        var started = DateTime.Now;
        var runs = await _manager.RunDvAsync(_profile, _project, DvItems());
        var elapsed = DateTime.Now - started;

        Assert.Equal(6, runs.Count);
        Assert.All(runs, r => Assert.True(r.Overall == "PASS", $"{r.Station}: " + string.Join("; ", r.Results.Where(x => x.Status != TestStatus.Pass).Select(x => $"{x.ItemId} {x.Status} {x.Message}"))));
        Assert.All(runs, r => Assert.Equal(_profile.DvSequence.Count, r.Results.Count));
        Assert.Equal(new[] { "Station 1", "Station 2", "Station 3", "Station 4", "Station 5", "Station 6" }, runs.Select(r => r.Station).OrderBy(s => s).ToArray());
        Assert.All(runs, r => Assert.Equal("DV", r.TestKind));
        Assert.Equal(6, runs.Select(r => r.Mis).Distinct().Count());             // 每台 DUT 各自的序列号
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5 }, finished.OrderBy(i => i).ToArray());

        // 共享电源：整轮只上电一次、只做一次电流扫描
        Assert.Equal(1, _manager.Bench.PowerCycleCount);
        Assert.Equal(1, _manager.Bench.SweepCount);

        // 电流按“单台规格 × 6 工位”判定总电流
        var current = runs[0].Results.Single(r => r.ItemId == "DV-PC-01");
        Assert.Contains(current.Measurements, m => m.Name == "Stations Powered by Shared Supply" && m.Value == "6");
        var total14 = current.Measurements.First(m => m.Name.Contains("14 V Total Current"));
        Assert.InRange(total14.Numeric!.Value, 6 * 240, 6 * 340);
        Assert.True(total14.Pass);

        // 每个工位各出一份报告，文件名带工位
        var reports = Directory.GetFiles(_project.ReportDirectory, "*.xlsx").Select(Path.GetFileName).ToList();
        Assert.Equal(6, reports.Count);
        Assert.Contains(reports, f => f!.EndsWith("_Station-3.xlsx"));

        // 并行而非串行：6 个工位的总用时应远小于单工位用时的 6 倍
        var single = runs.Max(r => (r.EndTime - r.StartTime).TotalSeconds);
        Assert.True(elapsed.TotalSeconds < single * 2.5, $"总用时 {elapsed.TotalSeconds:0.0}s，单工位最长 {single:0.0}s");
    }

    [Fact]
    public async Task Disabled_stations_are_skipped()
    {
        _project.Stations[1].Enabled = false;
        _project.Stations[4].Enabled = false;
        await PrepareFastAsync();

        var runs = await _manager.RunDvAsync(_profile, _project, DvItems());

        Assert.Equal(new[] { "Station 1", "Station 3", "Station 4", "Station 6" }, runs.Select(r => r.Station).OrderBy(s => s).ToArray());
        Assert.All(runs, r => Assert.Equal("PASS", r.Overall));
        Assert.Null(_manager.Stations[1].LastRun);
        var current = runs[0].Results.Single(r => r.ItemId == "DV-PC-01");
        Assert.Contains(current.Measurements, m => m.Name == "Stations Powered by Shared Supply" && m.Value == "4");
    }

    [Fact]
    public async Task One_failing_station_does_not_block_or_fail_the_others()
    {
        await PrepareFastAsync();
        _manager.Stations[2].Hub.SimEcu!.BootDelaySeconds = 3600;          // 工位3 的 DUT 上电后永远不就绪
        _manager.Stations[4].Hub.SimEcu!.Injection.VoltageRail = "DVDD_3V3";  // 工位5 电压超限
        var items = DvItems();
        items[0] = items[0].Clone();
        items[0].Params["timeout_s"] = 2;

        var runs = await _manager.RunDvAsync(_profile, _project, items);

        var byStation = runs.ToDictionary(r => r.Station);
        Assert.True(byStation["Station 3"].Aborted);                             // Step 1 超时 → 中止
        Assert.Equal(TestStatus.Fail, byStation["Station 3"].Results[0].Status);
        Assert.Equal("FAIL", byStation["Station 5"].Overall);
        Assert.False(byStation["Station 5"].Aborted);                            // 非关键步骤失败，流程走完
        Assert.Equal(TestStatus.Fail, byStation["Station 5"].Results.Single(r => r.ItemId == "DV-PWR-01").Status);
        foreach (var name in new[] { "Station 1", "Station 2", "Station 4", "Station 6" })
            Assert.True(byStation[name].Overall == "PASS", name);
        // 工位3 中止后，其余工位的电流扫描照常进行（没有被它卡住）
        Assert.Equal(1, _manager.Bench.SweepCount);
        Assert.Equal(TestStatus.Pass, byStation["Station 1"].Results.Single(r => r.ItemId == "DV-PC-01").Status);
    }

    [Fact]
    public async Task Stop_aborts_all_stations()
    {
        await PrepareFastAsync();
        foreach (var s in _manager.Stations) s.Hub.SimEcu!.BootDelaySeconds = 3600;
        var task = _manager.RunDvAsync(_profile, _project, DvItems());
        await Task.Delay(800);
        _manager.Stop();
        var runs = await task.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(6, runs.Count);
        Assert.All(runs, r => Assert.True(r.Aborted));
        Assert.False(_manager.IsRunning);
    }

    [Fact]
    public async Task No_enabled_station_is_rejected()
    {
        foreach (var s in _project.Stations) s.Enabled = false;
        await Assert.ThrowsAsync<TestSetupException>(() => _manager.RunDvAsync(_profile, _project, DvItems()));
    }

    [Fact]
    public async Task Empty_dv_sequence_leaves_stations_untouched()
    {
        Assert.Empty(await _manager.RunDvAsync(_profile, _project, []));
        Assert.All(_manager.Stations, station =>
        {
            Assert.Null(station.LastRun);
            Assert.False(station.Hub.Simulated);
        });
    }

    [Fact]
    public async Task Selected_station_item_uses_only_its_hub_and_never_toggles_shared_power()
    {
        var target = _manager.Stations[2];
        var boot = _profile.FindItem("DV-BOOT-01")!;
        var run = await _manager.RunStationItemAsync(_profile, _project, target.Index, boot);

        Assert.Equal("Station 3", run.Station);
        Assert.Equal(RunMode.Selected, run.Mode);
        Assert.Equal("WARN", run.Overall);
        Assert.Equal(TestStatus.Warn, Assert.Single(run.Results).Status);
        Assert.True(target.Hub.EcuConnected);
        Assert.Null(target.Hub.SimAgent);
        Assert.Equal(0, _manager.Bench.PowerCycleCount);
        Assert.All(_manager.Stations.Where(station => station != target), station =>
        {
            Assert.False(station.Hub.Simulated);
            Assert.Null(station.LastRun);
        });

        var current = await _manager.RunStationItemAsync(_profile, _project, target.Index, _profile.FindItem("DV-PC-01")!);
        Assert.Equal("SKIP", current.Overall);
        Assert.Equal(TestStatus.Skipped, Assert.Single(current.Results).Status);
        Assert.Equal(0, _manager.Bench.SweepCount);
        Assert.All(new ResultStore(Path.Combine(_tempDir, "results.db")).ListRuns(), summary =>
        {
            Assert.Equal("Station 3", summary.Station);
            Assert.Equal(nameof(RunMode.Selected), summary.Mode);
        });
    }

    [Fact]
    public async Task Selected_station_items_share_context_and_keep_execution_order()
    {
        var target = _manager.Stations[4];
        var items = new[]
        {
            _profile.FindItem(SequenceConnection.Ecu)!,
            _profile.FindItem("DV-BC-01")!,
            _profile.FindItem("DV-BC-02")!,
        };

        var run = await _manager.RunStationItemsAsync(_profile, _project, target.Index, items);

        Assert.Equal("Station 5", run.Station);
        Assert.Equal(RunMode.Selected, run.Mode);
        Assert.Equal(items.Select(item => item.Id), run.Results.Select(result => result.ItemId));
        Assert.All(run.Results, result => Assert.Equal(TestStatus.Pass, result.Status));
        Assert.Contains(run.Results[^1].Measurements, measurement => measurement.Name.StartsWith("Δ fail_") && measurement.Pass == true);
        Assert.All(_manager.Stations.Where(station => station != target), station => Assert.Null(station.LastRun));
        Assert.Single(new ResultStore(Path.Combine(_tempDir, "results.db")).ListRuns());
    }

    [Fact]
    public async Task Legacy_dv_agent_steps_are_skipped_in_both_execution_paths()
    {
        foreach (var station in _project.Stations.Skip(1)) station.Enabled = false;
        _project.ReportExcel = false;
        var connect = _profile.FindItem(SequenceConnection.Agent)!;
        var can = _profile.FindItem("DV-SIG-01")!;
        var legacyAgent = _profile.FindItem("EE-I2C-01")!;

        var run = Assert.Single(await _manager.RunDvAsync(_profile, _project, [connect, can, legacyAgent]));
        Assert.Equal("SKIP", run.Overall);
        Assert.Equal(3, run.Results.Count);
        Assert.All(run.Results, result => Assert.Equal(TestStatus.Skipped, result.Status));
        var selected = await _manager.RunStationItemAsync(_profile, _project, 0, connect);
        Assert.Equal("SKIP", selected.Overall);
        Assert.False(_manager.Stations[0].Hub.AgentConnected);
        Assert.Null(_manager.Stations[0].Hub.SimAgent);
    }

    [Fact]
    public async Task Batch_cancellation_waits_for_started_shared_power_cycle()
    {
        foreach (var station in _project.Stations.Skip(2)) station.Enabled = false;
        _project.ReportExcel = false;
        var boot = _profile.FindItem("DV-BOOT-01")!.Clone();
        boot.Params["off_ms"] = 1000;
        using var cancellation = new CancellationTokenSource();
        var powerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.Log += (station, entry) =>
        {
            if (station == -1 && entry.Message.StartsWith("Shared power supply: power off"))
                powerStarted.TrySetResult();
        };

        var running = _manager.RunDvAsync(_profile, _project, [boot], cancellation.Token);
        await powerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        var runs = await running.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, runs.Count);
        Assert.All(runs, run => Assert.True(run.Aborted));
        // 下电后批次取消时，不再执行设压和重新上电，保持安全断电态
        Assert.Equal(0, _manager.Bench.PowerCycleCount);
        Assert.All(_manager.Stations.Take(2), s => Assert.False(s.Hub.SimEcu!.Powered));
        Assert.False(_manager.IsRunning);
    }

    /// <summary>记录调用次数的假电源 / 电流表。</summary>
    private sealed class FakeBench : IPowerSupply, ICurrentMeter
    {
        public int OutputOn, OutputOff, Measurements;
        public List<double> Voltages { get; } = new();
        public Task SetVoltageAsync(double volts, CancellationToken ct = default) { lock (Voltages) Voltages.Add(volts); return Task.CompletedTask; }
        public Task SetOutputAsync(bool on, CancellationToken ct = default) { if (on) Interlocked.Increment(ref OutputOn); else Interlocked.Increment(ref OutputOff); return Task.CompletedTask; }
        public Task<double> MeasureCurrentmAAsync(CancellationToken ct = default) { Interlocked.Increment(ref Measurements); return Task.FromResult(1000.0); }
    }

    [Fact]
    public async Task Coordinator_power_cycles_once_and_sweeps_after_all_stations_arrive()
    {
        var bench = new FakeBench();
        var coordinator = new SharedBenchCoordinator(bench, bench);
        coordinator.BeginRun(new[] { 0, 1, 2 });

        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => coordinator.PowerCycleAsync(14, 10, CancellationToken.None)));
        Assert.Equal(1, bench.OutputOn);
        Assert.Equal(1, bench.OutputOff);

        var voltages = new double[] { 14, 14, 9, 16 };
        var first = coordinator.MeasureSweepAsync(0, voltages, 1, 14, CancellationToken.None);
        var second = coordinator.MeasureSweepAsync(1, voltages, 1, 14, CancellationToken.None);
        await Task.Delay(150);
        Assert.False(first.IsCompleted);                 // 工位 2 还没到，不能切换电压
        Assert.Equal(0, bench.Measurements);

        coordinator.Leave(2);                            // 工位 2 中止 → 不再等待
        var result = await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(result, await second);
        Assert.Equal(3, bench.Measurements);             // 14 / 9 / 16 V 各测一次
        Assert.Equal(3, result.PoweredStations);         // 中止的工位仍在同一电源上耗电
        Assert.Equal(new double[] { 14, 14, 9, 16, 14 }, bench.Voltages.ToArray());   // 上电 14 V → 扫描 14/9/16 → 恢复 14
        Assert.Equal(1, coordinator.SweepCount);

        // 新一轮：状态复位
        coordinator.BeginRun(new[] { 0 });
        await coordinator.PowerCycleAsync(14, 1, CancellationToken.None);
        Assert.Equal(2, bench.OutputOn);
    }

    private sealed class DelegateExecutor(string key, Func<TestItemDefinition, TestResult, TestContext, CancellationToken, Task> body) : ITestExecutor
    {
        public string Key => key;
        public Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct) => body(item, result, ctx, ct);
    }

    [Fact]
    public async Task MeasureSweepAsync_fails_fast_when_run_token_is_already_canceled_or_canceled_while_waiting()
    {
        var bench = new FakeBench();
        var coordinator = new SharedBenchCoordinator(bench, bench);

        using var canceledRun = new CancellationTokenSource();
        coordinator.BeginRun([0, 1], canceledRun.Token);
        canceledRun.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator.MeasureSweepAsync(0, [12.0], 0, 14.0, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, bench.Measurements);

        using var activeRun = new CancellationTokenSource();
        coordinator.BeginRun([0, 1], activeRun.Token);
        var waiting = coordinator.MeasureSweepAsync(0, [12.0], 0, 14.0, CancellationToken.None);
        await Task.Delay(30);
        Assert.False(waiting.IsCompleted);
        activeRun.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, bench.Measurements);
    }

    [Fact]
    public async Task Selected_station_sweep_succeeds_after_canceled_parallel_run_and_resets_rounds_across_runs()
    {
        foreach (var station in _project.Stations.Skip(2)) station.Enabled = false;
        _project.ReportExcel = false;
        var boot = _profile.FindItem("DV-BOOT-01")!.Clone();
        boot.Params["off_ms"] = 1000;
        using var cancellation = new CancellationTokenSource();
        var powerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.Log += (station, entry) =>
        {
            if (station == -1 && entry.Message.StartsWith("Shared power supply: power off"))
                powerStarted.TrySetResult();
        };

        var parallelTask = _manager.RunDvAsync(_profile, _project, [boot], cancellation.Token);
        await powerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        var abortedRuns = await parallelTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(abortedRuns, r => Assert.True(r.Aborted));

        const string sweepKey = "test.shared_sweep";
        _manager.Stations[0].Engine.Registry.Register(new DelegateExecutor(sweepKey, async (_, result, ctx, ct) =>
        {
            var sweep = await ctx.Hub.SharedBench!.MeasureSweepAsync(ctx.StationIndex, [12.0], 0, 14.0, ct);
            Assert.True(sweep.TotalmA.ContainsKey(12.0));
            result.Status = TestStatus.Pass;
            result.Message = "Sweep OK";
        }));
        var sweepItem = new TestItemDefinition
        {
            Id = "SEL-SWEEP-01",
            Name = "Selected Station Sweep",
            Category = TestCategory.DV,
            Executor = sweepKey,
            TimeoutMs = 2000,
        };

        var first = await _manager.RunStationItemsAsync(_profile, _project, 0, [sweepItem]).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("PASS", first.Overall);
        Assert.Equal(1, _manager.Bench.SweepCount);

        var second = await _manager.RunStationItemsAsync(_profile, _project, 0, [sweepItem]).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("PASS", second.Overall);
        Assert.Equal(2, _manager.Bench.SweepCount);
    }

    [Fact]
    public async Task Parallel_run_fails_all_stations_and_summary_when_shared_cmw100_close_fails()
    {
        foreach (var station in _project.Stations.Skip(2)) station.Enabled = false;
        _project.UseSimulation = false;
        _project.ReportExcel = true;
        _project.Stations[0].EcuIp = "127.0.0.1";
        _project.Stations[1].EcuIp = "127.0.0.2";

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _project.Uts.NiMaxInstruments.Clear();
        _project.Uts.Cmw100Name = $"127.0.0.1:{port}";

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var reader = new StreamReader(client.GetStream());
            using var writer = new StreamWriter(client.GetStream()) { NewLine = "\n", AutoFlush = true };
            while (await reader.ReadLineAsync(deadline.Token) is { } line)
            {
                if (line.Equals("SYST:ERR?", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("+0,\"No error\"");
                else if (line.EndsWith(":STATe?", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("ON");
                    break;
                }
            }
        }, deadline.Token);

        var cmwItem = new TestItemDefinition
        {
            Id = "CMW-ON-01",
            Name = "CMW100 RF On",
            Category = TestCategory.DV,
            Group = "RF_TX",
            Executor = ScriptFormat.LabViewExecutor,
            Params = new() { ["lv_type"] = "VS_W", ["lv_command"] = "RF on|SOURce:GPRF:GEN1:STATe ON" },
        };
        var summaryLogs = new List<LogEntry>();
        var finishedEvents = new List<(int Index, string Overall)>();
        _manager.Log += (idx, entry) =>
        {
            if (idx == -1 && entry.Message.Contains("Parallel run finished:"))
                lock (summaryLogs) summaryLogs.Add(entry);
        };
        _manager.StationFinished += (idx, rec) => { lock (finishedEvents) finishedEvents.Add((idx, rec.Overall)); };

        var runs = await _manager.RunDvAsync(_profile, _project, [cmwItem], deadline.Token);
        await serverTask;

        Assert.Equal(2, runs.Count);
        Assert.All(runs, run =>
        {
            Assert.Equal("FAIL", run.Overall);
            Assert.Contains(run.Results, r => r.ItemId == "cmw100.cleanup" && r.Status == TestStatus.Error);
        });
        var summary = Assert.Single(summaryLogs);
        Assert.Equal("FAIL", summary.Level);
        Assert.Contains("0 / 2 stations passed", summary.Message);
        Assert.Equal(2, finishedEvents.Count);
        Assert.Equal(new[] { 0, 1 }, finishedEvents.Select(e => e.Index).OrderBy(i => i).ToArray());
        Assert.All(finishedEvents, e => Assert.Equal("FAIL", e.Overall));

        var store = new ResultStore(Path.Combine(_tempDir, "results.db"));
        var stored = store.ListRuns();
        Assert.Equal(2, stored.Count);
        Assert.All(stored, s => Assert.Equal("FAIL", s.Overall));
        Assert.All(runs, run =>
        {
            var loaded = store.LoadRun(run.RunId);
            Assert.NotNull(loaded);
            Assert.Equal("FAIL", loaded!.Overall);
            Assert.Contains(loaded.Results, r => r.ItemId == "cmw100.cleanup" && r.Status == TestStatus.Error);
        });
    }

    [Fact]
    public async Task Selected_station_run_fails_when_shared_cmw100_close_fails()
    {
        foreach (var station in _project.Stations.Skip(1)) station.Enabled = false;
        _project.UseSimulation = false;
        _project.ReportExcel = false;
        _project.Stations[0].EcuIp = "127.0.0.1";

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _project.Uts.NiMaxInstruments.Clear();
        _project.Uts.Cmw100Name = $"127.0.0.1:{port}";

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var reader = new StreamReader(client.GetStream());
            using var writer = new StreamWriter(client.GetStream()) { NewLine = "\n", AutoFlush = true };
            while (await reader.ReadLineAsync(deadline.Token) is { } line)
            {
                if (line.Equals("SYST:ERR?", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("+0,\"No error\"");
                else if (line.EndsWith(":STATe?", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("ON");
                    break;
                }
            }
        }, deadline.Token);

        var cmwItem = new TestItemDefinition
        {
            Id = "CMW-SEL-01",
            Name = "CMW100 RF On",
            Category = TestCategory.DV,
            Group = "RF_TX",
            Executor = ScriptFormat.LabViewExecutor,
            Params = new() { ["lv_type"] = "VS_W", ["lv_command"] = "RF on|SOURce:GPRF:GEN1:STATe ON" },
        };
        var finishedEvents = new List<RunRecord>();
        _manager.StationFinished += (_, rec) => finishedEvents.Add(rec);

        var run = await _manager.RunStationItemAsync(_profile, _project, 0, cmwItem, deadline.Token);
        await serverTask;

        Assert.Equal("FAIL", run.Overall);
        Assert.Contains(run.Results, r => r.ItemId == "cmw100.cleanup" && r.Status == TestStatus.Error);
        var notified = Assert.Single(finishedEvents);
        Assert.Equal("FAIL", notified.Overall);

        var loaded = new ResultStore(Path.Combine(_tempDir, "results.db")).LoadRun(run.RunId);
        Assert.NotNull(loaded);
        Assert.Equal("FAIL", loaded!.Overall);
        Assert.Contains(loaded.Results, r => r.ItemId == "cmw100.cleanup" && r.Status == TestStatus.Error);
    }

    [Fact]
    public async Task Parallel_run_fails_when_shared_sweep_restore_fails_even_if_step_is_warn_only()
    {
        foreach (var station in _project.Stations.Skip(2)) station.Enabled = false;
        _project.UseSimulation = false;
        _project.ReportExcel = false;
        _project.Stations[0].EcuIp = "127.0.0.1";
        _project.Stations[1].EcuIp = "127.0.0.2";

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _project.Tooling.CurrentTool = ToolingConfig.ScpiMeter;
        _project.Instruments.Enabled = true;
        _project.Instruments.PowerSupplyAddress = $"127.0.0.1:{port}";
        _project.Instruments.MeterAddress = $"127.0.0.1:{port}";
        _project.Instruments.PowerSupplyErrorQuery = "SYST:ERR?";
        _project.Instruments.SettleMs = 0;

        var expectedMeasurements = _profile.Currents.Select(c => c.Voltage).Distinct().Count();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            var measureCount = 0;
            var failNextErrorQuery = false;
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var reader = new StreamReader(client.GetStream());
            using var writer = new StreamWriter(client.GetStream()) { NewLine = "\n", AutoFlush = true };
            while (await reader.ReadLineAsync(deadline.Token) is { } line)
            {
                if (line.StartsWith("VOLT", StringComparison.OrdinalIgnoreCase))
                {
                    if (measureCount >= expectedMeasurements) failNextErrorQuery = true;
                }
                else if (line.Equals("*OPC?", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("1");
                }
                else if (line.Equals("SYST:ERR?", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync(failNextErrorQuery ? "-200,\"Restore voltage failed\"" : "+0,\"No error\"");
                    if (failNextErrorQuery) break;
                }
                else if (line.Contains("CURR", StringComparison.OrdinalIgnoreCase))
                {
                    measureCount++;
                    await writer.WriteLineAsync("0.560");
                }
            }
        }, deadline.Token);

        var currentItem = _profile.FindItem("DV-PC-01")!.Clone();
        currentItem.WarnOnly = true;
        var summaryLogs = new List<LogEntry>();
        var finishedEvents = new List<(int Index, string Overall)>();
        _manager.Log += (idx, entry) =>
        {
            if (idx == -1 && entry.Message.Contains("Parallel run finished:"))
                lock (summaryLogs) summaryLogs.Add(entry);
        };
        _manager.StationFinished += (idx, rec) => { lock (finishedEvents) finishedEvents.Add((idx, rec.Overall)); };

        var runs = await _manager.RunDvAsync(_profile, _project, [currentItem], deadline.Token);
        await serverTask;

        Assert.Equal(2, runs.Count);
        Assert.All(runs, run =>
        {
            Assert.Equal("FAIL", run.Overall);
            Assert.Contains(run.Results, r => r.ItemId == "shared_bench.cleanup" && r.Status == TestStatus.Error);
        });
        Assert.Equal(2, finishedEvents.Count);
        Assert.Equal(new[] { 0, 1 }, finishedEvents.Select(e => e.Index).OrderBy(i => i).ToArray());
        Assert.All(finishedEvents, e => Assert.Equal("FAIL", e.Overall));
        var summary = Assert.Single(summaryLogs);
        Assert.Equal("FAIL", summary.Level);
        Assert.Contains("0 / 2 stations passed", summary.Message);
    }

    [Fact]
    public async Task Thrown_station_preserves_its_exception_and_completed_station_records_cleanup()
    {
        foreach (var station in _project.Stations.Skip(2)) station.Enabled = false;
        _project.UseSimulation = true;
        _project.ReportExcel = false;
        _project.ReportPdf = false;

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var reader = new StreamReader(client.GetStream());
            await using var writer = new StreamWriter(client.GetStream()) { NewLine = "\n", AutoFlush = true };
            while (await reader.ReadLineAsync(deadline.Token) is { } line)
            {
                if (line.Equals("SYST:ERR?", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("+0,\"No error\"");
                else if (line.EndsWith(":STATe?", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("ON");
            }
        }, deadline.Token);

        const string key = "test.peer_cmw";
        _manager.Stations[1].Engine.Registry.Register(new DelegateExecutor(key, async (_, result, ctx, ct) =>
        {
            var session = ctx.Hub.SharedBench!.RequireCmw100($"127.0.0.1:{port}");
            await session.WriteCheckedAsync("SOURce:GPRF:GEN1:STATe ON", ct);
            result.Status = TestStatus.Pass;
            result.Message = "CMW commanded";
        }));
        _manager.ItemStarted += (index, _) =>
        {
            if (index == 0) throw new InvalidOperationException("station boom");
        };

        var item = new TestItemDefinition
        {
            Id = "PEER-01",
            Name = "Peer",
            Category = TestCategory.DV,
            Executor = key,
            TimeoutMs = 5000,
        };
        var finished = new List<(int Index, RunRecord Run)>();
        _manager.StationFinished += (index, run) => finished.Add((index, run));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _manager.RunDvAsync(_profile, _project, [item], deadline.Token));
        Assert.Equal("station boom", ex.Message);

        var published = Assert.Single(finished);
        Assert.Equal(1, published.Index);
        Assert.Equal("FAIL", published.Run.Overall);
        Assert.Contains(published.Run.Results, result => result.ItemId == "cmw100.cleanup" && result.Status == TestStatus.Error);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
