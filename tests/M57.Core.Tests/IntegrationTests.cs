using M57.Core.Comm.Can;
using M57.Core.Comm.Uds;
using M57.Core.Data;
using M57.Core.Diagnostics;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Simulation;

namespace M57.Core.Tests;

/// <summary>基于内置仿真器的端到端测试：DoIP / UDS / Agent / 执行引擎 / 报告 / 入库。</summary>
public sealed class IntegrationTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "m57-tests-" + Guid.NewGuid().ToString("N"));
    private readonly DeviceHub _hub = new();
    private ProductProfile _profile = null!;
    private TestProject _project = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        await SetupAsync(ProfileFactory.Core8M);
    }

    private async Task SetupAsync(string productId)
    {
        _profile = ProfileFactory.Create(productId);
        _project = new TestProject
        {
            ProductId = productId,
            ReportDirectory = Path.Combine(_tempDir, "reports"),
            Operator = "tester",
            MasterFile =
            {
                ["F180"] = "0126120001PBL",
                ["F189"] = SimulatedEcu.SwVersion,
                ["0322"] = "2612.2612.2612.2612.1100.0280",
            },
        };
        await _hub.StartSimulationAsync(_profile);
        _hub.SimEcu!.BootDelaySeconds = 0.3;
        _hub.SimAgent!.MaxSimulatedSeconds = 0.3;
        await _hub.ConnectAgentAsync(_profile, _project);
        await _hub.ConnectEcuAsync(_profile, _project);
    }

    public async Task DisposeAsync()
    {
        await _hub.DisposeAsync();
        try { Directory.Delete(_tempDir, true); } catch (IOException) { }
    }

    private List<TestItemDefinition> DvItems() => _profile.DvSequence.Select(id => _profile.FindItem(id)!).ToList();

    private static string Describe(RunRecord run) =>
        string.Join("\n", run.Results.Select(r => $"{r.ItemId} {r.Status} {r.Message}"));

    [Fact]
    public async Task Uds_over_DoIP_session_security_and_dids()
    {
        var uds = _hub.Uds!;
        Assert.True(uds.IsConnected);

        // 默认会话下 27 服务应被拒绝（serviceNotSupportedInActiveSession）
        var ex = await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.SecurityAccessAsync(0x01, SeedKey.Level1));
        Assert.Equal(0x7F, ex.Nrc);

        await uds.SessionControlAsync(0x03);
        // 错误密钥 → invalidKey
        ex = await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.SecurityAccessAsync(0x01, seed => seed + 1));
        Assert.Equal(0x35, ex.Nrc);
        await uds.SecurityAccessAsync(0x01, SeedKey.Level1);
        Assert.True(uds.Unlocked);

        var voltages = DidParsers.ParseVoltages(await uds.ReadDidAsync(0x0367), _profile.Voltages, true);
        Assert.Equal(16, voltages.Count);
        Assert.DoesNotContain(voltages, m => m.Pass == false);

        var temps = DidParsers.ParseTemperatures(await uds.ReadDidAsync(0x0366), _profile.Temperatures, true);
        Assert.Equal(4, temps.Count);
        Assert.All(temps, m => Assert.True(m.Pass));

        var counters = DidParsers.ParseBootCounters(await uds.ReadDidAsync(0x0335), _profile.BootCounters);
        Assert.Equal(20, counters.Count);

        var dtcs = await uds.ReadDtcByStatusMaskAsync(0x09);
        Assert.Single(dtcs);
        Assert.Equal(0x922E54, dtcs[0].Code);

        // 不支持的 DID → requestOutOfRange
        ex = await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.ReadDidAsync(0x1234));
        Assert.Equal(0x31, ex.Nrc);
    }

    [Fact]
    public async Task DvPv_auto_sequence_passes_and_generates_reports()
    {
        var store = new ResultStore(Path.Combine(_tempDir, "results.db"));
        var engine = new TestEngine(_hub, store: store);
        var reports = new List<string>();
        var progress = new List<(int, int)>();
        engine.ReportsGenerated += files => reports.AddRange(files);
        engine.ProgressChanged += (d, t) => progress.Add((d, t));

        var run = await engine.RunAsync(_profile, _project, DvItems(), RunMode.DvPvAuto);

        Assert.True(run.Overall == "PASS", Describe(run));
        Assert.Equal(_profile.DvSequence.Count, run.Results.Count);
        Assert.All(run.Results, r => Assert.True(r.Status == TestStatus.Pass, $"{r.ItemId}: {r.Status} {r.Message}"));
        Assert.Equal("PNL570001-SN5700123", run.Mis);
        Assert.Equal(SimulatedEcu.SwVersion, run.SoftwareVersion);
        Assert.Equal((_profile.DvSequence.Count, _profile.DvSequence.Count), progress[^1]);

        // 报告：PDF + Excel，按 [产品型号]_[MIS]_[日期时间] 命名
        Assert.Equal(2, reports.Count);
        Assert.All(reports, f => Assert.True(new FileInfo(f).Length > 2000, f));
        Assert.All(reports, f => Assert.StartsWith("8M-Core_PNL570001-SN5700123_", Path.GetFileName(f)));

        // Boot Counter 差值：全部 fail_cnt Δ=0
        var bc = run.Results.Single(r => r.ItemId == "DV-BC-02");
        Assert.Equal(20, bc.Measurements.Count(m => m.Name.StartsWith("Δ ")));
        Assert.All(bc.Measurements.Where(m => m.Name.StartsWith("Δ fail_")), m => Assert.True(m.Pass));

        // 电流 6 个工况全部判定通过
        var pc = run.Results.Single(r => r.ItemId == "DV-PC-01");
        Assert.Equal(6, pc.Measurements.Count);

        // UDS 原始数据已记录
        Assert.Contains(run.Results.SelectMany(r => r.Raw), x => x.Request.StartsWith("22 03 67") && x.Response.StartsWith("62 03 67"));

        // 入库并可读回
        var summary = Assert.Single(store.ListRuns());
        Assert.Equal("PASS", summary.Overall);
        var loaded = store.LoadRun(run.RunId);
        Assert.NotNull(loaded);
        Assert.Equal(_profile.DvSequence.Count, loaded!.Results.Count);
        Assert.Equal(run.Mis, loaded.Mis);

        // 执行结束后回到默认会话
        Assert.Equal(0x01, _hub.Uds!.CurrentSession);
    }

    [Fact]
    public async Task DvPv_detects_injected_faults()
    {
        var ecu = _hub.SimEcu!;
        ecu.Injection.UnexpectedDtc = true;
        ecu.Injection.VoltageRail = "DVDD_3V3";
        ecu.Injection.OverTemperature = true;
        ecu.Injection.BootFailure = true;
        ecu.Injection.ActiveFault = true;
        _project.MasterFile["F189"] = "9.99.99";
        _project.ReportPdf = false;

        var run = await new TestEngine(_hub).RunAsync(_profile, _project, DvItems(), RunMode.DvPvAuto);

        TestStatus Status(string id) => run.Results.Single(r => r.ItemId == id).Status;
        Assert.Equal("FAIL", run.Overall);
        Assert.Equal(TestStatus.Fail, Status("DV-VER-01"));
        Assert.Equal(TestStatus.Fail, Status("DV-PWR-01"));
        Assert.Equal(TestStatus.Fail, Status("DV-TEMP-01"));
        Assert.Equal(TestStatus.Fail, Status("DV-DTC-03"));
        Assert.Equal(TestStatus.Fail, Status("DV-DTC-04"));
        Assert.Equal(TestStatus.Warn, Status("DV-BC-02"));      // Δ ≠ 0 仅告警
        Assert.Equal(TestStatus.Pass, Status("DV-BOOT-02"));
        Assert.False(run.Aborted);                               // 非关键步骤失败不中止

        var dtc = run.Results.Single(r => r.ItemId == "DV-DTC-03");
        Assert.Contains(dtc.Measurements, m => m.Name == "DTC 96E617" && m.Pass == false);
        Assert.Contains(dtc.Measurements, m => m.Name == "DTC 922E54" && m.Pass == true);
        var pwr = run.Results.Single(r => r.ItemId == "DV-PWR-01");
        Assert.Single(pwr.Measurements, m => m.Pass == false);
    }

    [Fact]
    public async Task DvPv_aborts_when_doip_never_becomes_ready()
    {
        _hub.SimEcu!.BootDelaySeconds = 3600;       // 上电后永远不就绪
        var items = DvItems();
        items[0] = items[0].Clone();
        items[0].Params["timeout_s"] = 2;
        _project.ReportPdf = false;

        var run = await new TestEngine(_hub).RunAsync(_profile, _project, items, RunMode.DvPvAuto);

        Assert.True(run.Aborted);
        Assert.Equal("FAIL", run.Overall);
        Assert.Equal(TestStatus.Fail, run.Results[0].Status);
        Assert.All(run.Results.Skip(1), r => Assert.Equal(TestStatus.Aborted, r.Status));
        // 中止后仍然生成报告
        Assert.NotEmpty(Directory.GetFiles(_project.ReportDirectory, "*.xlsx"));
    }

    [Theory]
    [InlineData(ProfileFactory.Core8M)]
    [InlineData(ProfileFactory.M57H)]
    public async Task Ee_batch_passes_in_simulation(string productId)
    {
        await SetupAsync(productId);
        var items = _profile.Items.Where(i => i.Category == TestCategory.EE).Select(i => i.Clone()).ToList();
        foreach (var i in items.Where(i => i.Executor == "uds.tempmonitor")) i.Params["duration_s"] = 2;
        foreach (var i in items.Where(i => i.Executor == "ee.powerloss")) i.Params["cycles"] = 2;
        foreach (var i in items.Where(i => i.Executor == "host.iperf")) i.Params["duration_s"] = 1;
        _project.ReportPdf = false;

        var run = await new TestEngine(_hub).RunAsync(_profile, _project, items, RunMode.EeBatch);

        Assert.Equal(items.Count, run.Results.Count);
        var bad = run.Results.Where(r => r.Status != TestStatus.Pass).ToList();
        Assert.True(bad.Count == 0, string.Join("\n", bad.Select(r => $"{r.ItemId} {r.Status} {r.Message}")));
        Assert.Equal(productId == ProfileFactory.M57H, run.Results.Any(r => r.ItemId.StartsWith("EE-USS-")));
    }

    [Fact]
    public async Task Performance_items_pass_in_simulation()
    {
        var items = _profile.Items.Where(i => i.Category == TestCategory.PT).Select(i => i.Clone()).ToList();
        foreach (var i in items.Where(i => i.Executor == "host.iperf")) i.Params["duration_s"] = 1;
        foreach (var i in items.Where(i => i.Executor == "uds.rtt")) i.Params["samples"] = 20;
        _project.ReportPdf = false;
        _project.ReportExcel = false;

        var run = await new TestEngine(_hub).RunAsync(_profile, _project, items, RunMode.PtBatch);

        var bad = run.Results.Where(r => r.Status != TestStatus.Pass).ToList();
        Assert.True(bad.Count == 0, string.Join("\n", bad.Select(r => $"{r.ItemId} {r.Status} {r.Message}")));
        var can = run.Results.Single(r => r.ItemId == "PT-CAN-01");
        Assert.Equal(5, can.Measurements.Count(m => m.Name.Contains("Error Frames")));   // 5 个负载率档位
    }

    [Fact]
    public async Task Emc_can_load_sweep_finishes_all_variants_with_the_default_step_timeout()
    {
        _project.TestKind = TestKind.EMC;
        _project.ReportPdf = false;
        _project.ReportExcel = false;
        _hub.SimAgent!.MaxSimulatedSeconds = 1.25; // The complete sweep exceeds the legacy 5-second step limit.
        var item = _profile.FindItem("PT-CAN-01")!.Clone();
        Assert.Equal(TestItemDefinition.DefaultTimeoutMs, item.TimeoutMs);
        var engine = new TestEngine(_hub);

        var run = await engine.RunAsync(_profile, _project, [item], RunMode.EeBatch);

        var result = Assert.Single(run.Results);
        Assert.True(result.Status == TestStatus.Pass, result.Message);
        Assert.Equal(5, result.Raw.Count(exchange => exchange.Channel == "Agent"));

        item.TimeoutMs = 200;
        run = await engine.RunAsync(_profile, _project, [item], RunMode.EeBatch);
        result = Assert.Single(run.Results);
        Assert.Equal(TestStatus.Fail, result.Status);
        Assert.Contains("200 ms", result.Message);
    }

    [Fact]
    public async Task Abort_policy_stops_ee_batch_on_first_failure()
    {
        _hub.SimAgent!.FailCommands.Add("ee_i2c_scan");
        _project.EePolicy = FailPolicy.Abort;
        _project.ReportPdf = false;
        _project.ReportExcel = false;
        var items = _profile.Items.Where(i => i.Id is "EE-P-01" or "EE-I2C-01" or "EE-I2C-02" or "EE-CAN-01").ToList();

        var run = await new TestEngine(_hub).RunAsync(_profile, _project, items, RunMode.Selected);

        Assert.Equal(new[] { TestStatus.Pass, TestStatus.Fail, TestStatus.Aborted, TestStatus.Aborted },
            run.Results.Select(r => r.Status).ToArray());

        // 失败继续策略：后续项照常执行
        _project.EePolicy = FailPolicy.Skip;
        run = await new TestEngine(_hub).RunAsync(_profile, _project, items, RunMode.Selected);
        Assert.Equal(new[] { TestStatus.Pass, TestStatus.Fail, TestStatus.Pass, TestStatus.Pass },
            run.Results.Select(r => r.Status).ToArray());
    }

    [Fact]
    public async Task Engine_stop_marks_remaining_items_aborted()
    {
        _hub.SimAgent!.MaxSimulatedSeconds = 5;
        var items = _profile.Items.Where(i => i.Id is "PT-CPU-01" or "PT-DDR-01" or "PT-QSPI-01").ToList();
        _project.ReportPdf = false;
        _project.ReportExcel = false;
        var engine = new TestEngine(_hub);
        engine.ItemStarted += async _ => { await Task.Delay(400); engine.Stop(); };

        var run = await engine.RunAsync(_profile, _project, items, RunMode.Selected);

        Assert.True(run.Aborted);
        Assert.All(run.Results, r => Assert.Equal(TestStatus.Aborted, r.Status));
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task Batch_cancellation_releases_paused_engine_without_executing_next_item()
    {
        var engine = new TestEngine(_hub);
        var items = new[]
        {
            new TestItemDefinition { Id = "wait-1", Executor = "script.wait" },
            new TestItemDefinition { Id = "wait-2", Executor = "script.wait" },
        };
        using var cancellation = new CancellationTokenSource();
        engine.ItemFinished += (item, _) =>
        {
            if (item.Id == "wait-1") Assert.True(engine.Pause());
        };

        var running = engine.RunAsync(_profile, _project, items, RunMode.Selected, cancellationToken: cancellation.Token);
        Assert.True(engine.IsPaused);
        Assert.False(running.IsCompleted);
        cancellation.Cancel();
        var run = await running.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(run.Aborted);
        Assert.Equal(new[] { TestStatus.Pass, TestStatus.Aborted }, run.Results.Select(result => result.Status));
        Assert.False(engine.IsPaused);
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task Tests_report_setup_error_when_not_connected()
    {
        await _hub.DisconnectEcuAsync();
        await _hub.DisconnectAgentAsync();
        _project.ReportPdf = false;
        _project.ReportExcel = false;
        var items = _profile.Items.Where(i => i.Id is "EE-PWR-01" or "EE-I2C-01").ToList();

        var run = await new TestEngine(_hub).RunAsync(_profile, _project, items, RunMode.Selected);

        Assert.All(run.Results, r => Assert.Equal(TestStatus.Error, r.Status));
        Assert.Contains("disconnected", run.Results[0].Message);
    }

    [Fact]
    public async Task Agent_version_and_restart()
    {
        Assert.Equal("1.0.0-sim", _hub.Agent.Version);
        var resp = await _hub.Agent.SendAsync("agent_restart");
        Assert.True(resp.IsOk);
        for (var i = 0; i < 50 && _hub.Agent.IsConnected; i++) await Task.Delay(50);
        Assert.False(_hub.Agent.IsConnected);            // Agent 重启后连接断开
        Assert.Empty(_hub.Agent.Version);
        await _hub.ConnectAgentAsync(_profile, _project);
        Assert.True(_hub.Agent.IsConnected);

        var unknown = await _hub.Agent.SendAsync("no_such_command");
        Assert.False(unknown.IsOk);
        Assert.Contains("Unknown command", unknown.ErrorMsg);
    }

    [Fact]
    public async Task Uds_over_DoCAN_with_virtual_bus()
    {
        var bus = "bus-" + Guid.NewGuid().ToString("N");
        using var testerCan = new VirtualCanAdapter();
        using var ecuCan = new VirtualCanAdapter();
        testerCan.Open(new CanBusConfig { Channel = bus });
        ecuCan.Open(new CanBusConfig { Channel = bus });
        await using var testerTp = new IsoTpTransport(testerCan, 0x756, 0x7D6) { StMinMs = 0 };
        await using var ecuTp = new IsoTpTransport(ecuCan, 0x7D6, 0x756) { StMinMs = 0 };

        var ecu = new SimulatedEcu(_profile);
        using var cts = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                byte[] req;
                try { req = await ecuTp.ReceiveAsync(200, cts.Token); }
                catch (TimeoutException) { continue; }
                catch (OperationCanceledException) { break; }
                var resp = ecu.Handle(req);
                if (resp is not null) await ecuTp.SendAsync(resp, false, cts.Token);
            }
        });

        var uds = new UdsClient(testerTp);
        await uds.SessionControlAsync(0x03);
        await uds.SecurityAccessAsync(0x01, SeedKey.Level1);
        Assert.True(uds.Unlocked);
        var data = await uds.ReadDidAsync(0x0367);                  // 67 字节响应 → 多帧
        Assert.Equal(64, data.Length);
        var counters = await uds.ReadDidAsync(0x0335);              // 87 字节响应 → 多帧
        Assert.Equal(84, counters.Length);
        var routine = await uds.RoutineControlAsync(0x03, 0x0A42);
        Assert.Equal(new byte[] { 0x10, 0x02 }, routine);

        cts.Cancel();
        await server;
    }
}
