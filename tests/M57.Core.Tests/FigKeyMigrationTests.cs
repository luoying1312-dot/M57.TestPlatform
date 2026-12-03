using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using M57.Core.Comm.Instruments;
using M57.Core.Comm.Rsu;
using M57.Core.Cycle;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Tests;

public sealed class FigKeyMigrationTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("m57-figkey-");

    [Fact]
    public async Task FigKey_json_runs_setup_children_rsu_can_and_switch_with_shared_variables_and_cleanup()
    {
        File.WriteAllText(Path.Combine(_temp.FullName, "instruments.json"), """
        {"resources":[
          {"resourceId":"can-one","type":"CanAdapter","simulated":true,
           "connection":{"protocol":"FKVCI","simResponses":{"0x120":{"id":"0x220","data":"A5 42"}}}}
        ]}
        """);
        var script = Load("""
        {
          "name":"驱动兼容回归","schemaVersion":1,
          "resources":[{"role":"TestCan","binding":"can-one"}],
          "setupSteps":[
            {"id":"variable","stepType":"Flow.SetVariable","parameters":{"name":"Sequence.TestPort",
             "expression":"\"Test\" + toString((${System.StationId} == \"ST01\") * 1)"}},
            {"id":"can-open","stepType":"Can.Open","parameters":{"resourceId":"TestCan"}}
          ],
          "steps":[
            {"id":"group","stepType":"Flow.ResourceScope","children":[
              {"id":"dio-group","stepType":"Rsu.DioWrite","parameters":{"resourceId":"RSU","position":3,"group":1,"levels":"0x0004"}},
              {"id":"dio-pin","stepType":"Rsu.DioWrite","parameters":{"resourceId":"RSU","position":3,"group":1,"pin":2,"level":"high"}},
              {"id":"read","stepType":"Rsu.DioRead","parameters":{"resourceId":"RSU","position":3,"group":1,"source":"output"},
               "outputMappings":{"mask":"Sequence.LevelMask"}}
            ]},
            {"id":"mask","stepType":"Check.Equal","parameters":{"value":"${Sequence.LevelMask}","expected":6}},
            {"id":"pwm","stepType":"Rsu.PwmOutput","parameters":{"resourceId":"RSU","position":4,"channel":2,"frequencyHz":1000,"dutyPercent":50,"phaseNs":100,"phaseSync":true}},
            {"id":"can","stepType":"Can.Request","parameters":{"resourceId":"TestCan","id":288,"data":"00","responseId":544,
             "length":2,"expectedData":"A0 42","expectedMask":"F0 FF"},"outputMappings":{"dataHex":"Sequence.Frame"}},
            {"id":"data","stepType":"Check.Equal","parameters":{"value":"${Sequence.Frame}","expected":"A542"}},
            {"id":"switch-send","stepType":"NetworkSwitch.Send","parameters":{"ethernet":"ETH1","command":"iperf3 -v"}},
            {"id":"switch-read","stepType":"NetworkSwitch.Receive","parameters":{"ethernet":"ETH1","untilExit":true},"outputMappings":{"completed":"Sequence.SwitchDone"}},
            {"id":"switch-check","stepType":"Check.Equal","parameters":{"value":"${Sequence.SwitchDone}","expected":true}},
            {"id":"station","stepType":"Check.Equal","parameters":{"value":"${Sequence.TestPort}","expected":"Test1"}}
          ],
          "onFailureSteps":[{"id":"evidence","stepType":"Flow.Log","parameters":{"message":"unexpected failure"}}],
          "cleanupSteps":[
            {"id":"close","stepType":"Can.Close","parameters":{"resourceId":"TestCan"}},
            {"id":"stop","stepType":"NetworkSwitch.StopAndClear","parameters":{"ethernet":"ETH1"}}
          ]
        }
        """);
        var run = await RunSimulated(script);
        Assert.Equal(new[] { "variable", "can-open", "group", "mask", "pwm", "can", "data", "switch-send", "switch-read", "switch-check", "station", "close", "stop" },
            run.Results.Select(item => item.ItemId));
        Assert.All(run.Results, item => Assert.True(item.Status == TestStatus.Pass, $"{item.ItemId}: {item.Message}"));
        var pwm = Assert.Single(run.Results.Single(item => item.ItemId == "pwm").Raw);
        Assert.StartsWith("AA 55 D6 04 A0 02 00 16 02 00 0F 42 40 00 07 A1 20 00 00 00 64", pwm.Request);
    }

    [Fact]
    public async Task FigKey_runs_failure_diagnostics_and_cleanup_after_setup_failure()
    {
        var script = Load("""
        {"steps":[{"id":"main","stepType":"Flow.Log","parameters":{"message":"main"}}],
         "setupSteps":[{"id":"bad","stepType":"Check.Equal","onFailureAction":"Continue","parameters":{"value":1,"expected":2}}],
         "onFailureSteps":[{"id":"capture","stepType":"Flow.Log","parameters":{"message":"failure"}}],
         "cleanupSteps":[{"id":"cleanup","stepType":"Flow.Comment"}]}
        """);
        var run = await RunSimulated(script);
        Assert.Collection(run.Results,
            item => { Assert.Equal("bad", item.ItemId); Assert.Equal(TestStatus.Fail, item.Status); },
            item => { Assert.Equal("main", item.ItemId); Assert.Equal(TestStatus.Aborted, item.Status); },
            item => { Assert.Equal("capture", item.ItemId); Assert.Equal(TestStatus.Pass, item.Status); },
            item => { Assert.Equal("cleanup", item.ItemId); Assert.Equal(TestStatus.Pass, item.Status); });
    }

    [Fact]
    public async Task FigKey_operator_stop_cancels_delay_and_executes_cleanup()
    {
        var script = Load("""
        {"steps":[{"id":"wait","stepType":"Flow.Delay","parameters":{"delayMs":10000}}],
         "onFailureSteps":[{"id":"evidence","stepType":"Flow.Comment"}],
         "cleanupSteps":[{"id":"cleanup","stepType":"Flow.Comment"}]}
        """);
        var profile = ProfileFactory.CreateL243();
        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new TestEngine(hub);
        engine.ItemStarted += _ => started.TrySetResult();
        var running = engine.RunAsync(profile, Project(profile), script.Items, RunMode.Selected, cancellationToken: stop.Token);
        await started.Task.WaitAsync(stop.Token);
        await Task.Delay(30, stop.Token);
        stop.Cancel();
        var run = await running.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(run.Aborted);
        Assert.Equal(new[] { "wait", "cleanup" }, run.Results.Select(result => result.ItemId));
        Assert.Equal(TestStatus.Pass, run.Results[1].Status);
    }

    [Fact]
    public async Task FigKey_exported_workbook_uses_phase_and_step_order_and_typed_inputs()
    {
        using var wb = new XLWorkbook();
        var info = wb.AddWorksheet("序列信息");
        AddRow(info, 1, "字段", "值");
        AddRow(info, 2, "名称", "FigKey 测试表");
        AddRow(info, 3, "Fixture Hardware ID", "0");
        var steps = wb.AddWorksheet("Steps");
        AddRow(steps, 1, "Phase", "Step Type", "Order", "Name", "Id", "Enabled");
        AddRow(steps, 2, "Main", "Check.Equal", "2", "check", "check");
        AddRow(steps, 3, "Main", "Flow.Delay", "1", "delay", "delay", "是");
        AddRow(steps, 4, "初始化", "Flow.Comment", "1", "setup", "setup");
        AddRow(steps, 5, "Cleanup", "Flow.Comment", "1", "cleanup", "cleanup");
        var param = wb.AddWorksheet("参数");
        AddRow(param, 1, "步骤Id", "参数键", "值", "类型");
        AddRow(param, 2, "delay", "delayMs", "1", "Number");
        AddRow(param, 3, "check", "value", "${Sequence.Test}", "String");
        AddRow(param, 4, "check", "expected", "2.5", "Number");
        var vars = wb.AddWorksheet("Variables");
        AddRow(vars, 1, "Name", "Value", "Type");
        AddRow(vars, 2, "Test", "2.5", "Number");
        var path = Path.Combine(_temp.FullName, "sequence.xlsx");
        wb.SaveAs(path);
        var profile = ProfileFactory.CreateL243();
        var script = ExcelScriptLoader.Load(path, [profile]);
        var run = await RunSimulated(script);
        Assert.True(script.IsFigKeySequence);
        Assert.Equal(new[] { "setup", "delay", "check", "cleanup" }, run.Results.Select(result => result.ItemId));
        Assert.All(run.Results, result => Assert.Equal(TestStatus.Pass, result.Status));
    }

    [Fact]
    public void FigKey_loader_rejects_unsupported_enabled_cleanup_before_running_any_test()
    {
        var error = Assert.Throws<ScriptFormatException>(() => Load("""
        {"steps":[{"id":"main","stepType":"Flow.Comment"}],
         "cleanupSteps":[{"id":"safety","enabled":true,"stepType":"Unsupported.OutputOff"}]}
        """));
        Assert.Contains("cleanupSteps", error.Message);
        Assert.Contains("Unsupported.OutputOff", error.Message);
    }

    [Fact]
    public async Task FigKey_cycle_keeps_station_variables_through_work_sleep_and_cleanup()
    {
        var script = Load("""
        {
          "setupSteps":[{"id":"setup","stepType":"Flow.SetVariable","parameters":{"name":"phase","value":1}}],
          "steps":[{"id":"work","stepType":"Check.Equal","parameters":{"value":"${Sequence.phase}","expected":1}}],
          "sleepSetupSteps":[{"id":"sleep-setup","stepType":"Flow.SetVariable","parameters":{"name":"phase","value":2}}],
          "sleepSteps":[{"id":"sleep","stepType":"Check.Equal","parameters":{"value":"${Sequence.phase}","expected":2}}],
          "cleanupSteps":[{"id":"cleanup","stepType":"Check.Equal","parameters":{"value":"${Sequence.phase}","expected":2}}]
        }
        """);
        var profile = ProfileFactory.CreateL243();
        await using var hub = new DeviceHub { Station = new StationConfig { Name = "ST01", Index = 0 } };
        await hub.StartSimulationAsync(profile);
        var phases = new PowerCycleGroup { Id = "1" };
        phases.Phases.Add(new PowerCyclePhase { Cycle = "1", Step = "1.1", Voltage = 12, Work = true, Dwell = TimeSpan.FromMilliseconds(200) });
        phases.Phases.Add(new PowerCyclePhase { Cycle = "1", Step = "1.2", Voltage = 12, Work = false, Dwell = TimeSpan.FromMilliseconds(200) });
        var plan = new PowerCyclePlan { Name = "Cycle", Groups = { phases } };
        var runner = new CycleRunner(profile, Project(profile), null, null);
        var results = new List<TestResult>();
        runner.ItemFinished += (_, _, result, _) => results.Add(result);
        var summary = await runner.RunAsync(plan, CycleSequences.Build(script, script.Items, "", ""), [new CycleStation(0, "DUT1", hub)],
            new CycleOptions { LogRoot = _temp.FullName, DefaultIntervalSec = 0.1 });

        Assert.Empty(summary.Error);
        Assert.Equal(1, summary.RoundsCompleted);
        Assert.Equal("setup", results[0].ItemId);
        Assert.Contains(results, result => result.ItemId == "sleep-setup");
        Assert.Contains(results, result => result.ItemId == "sleep");
        Assert.Equal("cleanup", results[^1].ItemId);
        Assert.All(results, result => Assert.Equal(TestStatus.Pass, result.Status));
    }

    [Fact]
    public async Task Critical_cycle_failure_cancels_other_station_and_applies_abort_power_state()
    {
        var script = Load("""{"steps":[{"id":"critical","stepType":"Flow.Comment","isCritical":true}]}""");
        var profile = ProfileFactory.CreateL243();
        await using var first = new DeviceHub { Station = new StationConfig { Name = "ST01", Index = 0 } };
        await using var second = new DeviceHub { Station = new StationConfig { Name = "ST02", Index = 1 } };
        await first.StartSimulationAsync(profile);
        await second.StartSimulationAsync(profile);
        var phases = new PowerCycleGroup { Id = "1" };
        phases.Phases.Add(new PowerCyclePhase { Step = "1.1", Work = true, Dwell = TimeSpan.FromMinutes(1) });
        var plan = new PowerCyclePlan { Name = "Critical station", Groups = { phases } };
        var registry = ExecutorRegistry.CreateDefault();
        var executor = new CriticalStationExecutor();
        registry.Register(executor);
        var power = new RecordingPowerSupply();
        var runner = new CycleRunner(profile, Project(profile), power, null, registry);
        using var operatorStop = new CancellationTokenSource();
        var run = runner.RunAsync(plan, CycleSequences.Build(script, script.Items, "", ""),
            [new CycleStation(0, "DUT1", first), new CycleStation(1, "DUT2", second)],
            new CycleOptions
            {
                LogRoot = _temp.FullName, NormalEnd = new() { PowerOutput = "Keep" }, AbortEnd = new() { PowerOutput = "Off" }
            }, operatorStop.Token);
        CycleSummary summary;
        try { summary = await run.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally
        {
            await operatorStop.CancelAsync();
            await run;
        }

        Assert.True(executor.SiblingCanceled);
        Assert.Contains("Critical fixture failure", summary.Error);
        Assert.Equal("ERROR", summary.Overall);
        Assert.Equal(0, summary.RoundsCompleted);
        Assert.Equal([true, false], power.OutputCommands);
    }

    private sealed class CriticalStationExecutor : ITestExecutor
    {
        private readonly TaskCompletionSource _siblingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Key => FigKeyExecutor.ExecutorKey;
        public bool SiblingCanceled { get; private set; }

        public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
        {
            if (ctx.StationIndex == 1)
            {
                _siblingStarted.SetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { SiblingCanceled = ct.IsCancellationRequested; }
                return;
            }
            await _siblingStarted.Task.WaitAsync(ct);
            result.Status = TestStatus.Fail;
            result.Message = "Critical fixture failure";
        }
    }

    private sealed class RecordingPowerSupply : IPowerSupply
    {
        public List<bool> OutputCommands { get; } = [];
        public Task SetVoltageAsync(double volts, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOutputAsync(bool on, CancellationToken ct = default)
        {
            OutputCommands.Add(on);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task FigKey_two_cycle_stations_can_reserve_independent_pins_on_the_same_rsu_rack()
    {
        File.WriteAllText(Path.Combine(_temp.FullName, "instruments.json"), """
        {"resources":[
          {"resourceId":"RSU","type":"Rsu","connection":{"deviceType":"0xD3","position":5}},
          {"resourceId":"Meter","type":"Dmm","connection":{"protocol":"VISA","address":"DmmAlias"}}
        ]}
        """);
        var script = Load("""
        {
          "setupSteps":[{"id":"setup","stepType":"Flow.SetVariable","parameters":{"name":"pin",
            "expression":"(${System.StationId} == \"ST01\") * 1 + (${System.StationId} == \"ST02\") * 2"}}],
          "steps":[
            {"id":"drive","stepType":"Rsu.DioWrite","parameters":{"resourceId":"RSU","group":1.0,"pin":"${pin}","level":1.0}},
            {"id":"scope","stepType":"Flow.ResourceScope","requiredResources":["RSU","Meter"],
             "children":[{"id":"read","stepType":"Dmm.MeasureVoltage","parameters":{"resourceId":"Meter"}}]}
          ]
        }
        """);
        var profile = ProfileFactory.CreateL243();
        await using var first = new DeviceHub { Station = new StationConfig { Index = 0 } };
        await using var second = new DeviceHub { Station = new StationConfig { Index = 1 } };
        var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var firstRun = FigKeyRun.Attach(script.Items, ScriptDebugRunner.CreateContext(first, profile, Project(profile)))!;
        var secondRun = FigKeyRun.Attach(script.Items, ScriptDebugRunner.CreateContext(second, profile, Project(profile)))!;
        try
        {
            await firstRun.PrepareAsync(bound.Token, shared);
            await secondRun.PrepareAsync(bound.Token, shared);
            Assert.Equal(2, shared.Count);
        }
        finally
        {
            await secondRun.FinishAsync(false, _ => throw new InvalidOperationException("Preflight performs no steps."), (_, _) => { });
            await firstRun.FinishAsync(false, _ => throw new InvalidOperationException("Preflight performs no steps."), (_, _) => { });
        }
    }

    [Fact]
    public async Task FigKey_scoped_rsu_output_stays_reserved_until_turned_off_or_cleaned_up()
    {
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)peer.Client.LocalEndPoint!).Port;
        File.WriteAllText(Path.Combine(_temp.FullName, "instruments.json"), $$$"""
        {"resources":[{"resourceId":"RSU","type":"Rsu","connection":{
          "position":1,"deviceType":"0xC3","subnetPrefix":"127.0.0","localIp":"127.0.0.1","localPort":0,"port":{{{port}}}}}]}
        """);
        var script = Load("""
        {"steps":[
          {"id":"on","stepType":"Flow.ResourceScope","children":[
            {"id":"on-child","stepType":"Rsu.Control","parameters":{"resourceId":"RSU","channel":4,"value":1}}]},
          {"id":"off","stepType":"Flow.ResourceScope","children":[
            {"id":"off-child","stepType":"Rsu.Control","parameters":{"resourceId":"RSU","channel":4,"value":0}}]}
        ]}
        """);
        var profile = ProfileFactory.CreateL243();
        await using var first = new DeviceHub { Station = new StationConfig { Index = 0 } };
        await using var second = new DeviceHub { Station = new StationConfig { Index = 1 } };
        var firstContext = ScriptDebugRunner.CreateContext(first, profile, Project(profile));
        var secondContext = ScriptDebugRunner.CreateContext(second, profile, Project(profile));
        var firstRun = FigKeyRun.Attach(script.Items, firstContext)!;
        var secondRun = FigKeyRun.Attach(script.Items, secondContext)!;
        var registry = ExecutorRegistry.CreateDefault();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var server = Task.Run(async () =>
        {
            foreach (byte value in new byte[] { 1, 0, 1, 0 })
            {
                var packet = await peer.ReceiveAsync(timeout.Token);
                Assert.Equal(4, packet.Buffer[8]);
                Assert.Equal(value, packet.Buffer[9]);
                var reply = packet.Buffer;
                AsReply(reply);
                await peer.SendAsync(reply, packet.RemoteEndPoint, timeout.Token);
            }
        });

        async Task<TestResult> Execute(TestContext ctx, string id) =>
            await ScriptDebugRunner.RunAsync(ctx, registry, script.Items.Single(item => item.Id == id), timeout.Token);

        try
        {
            var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await firstRun.PrepareAsync(timeout.Token, activeKeys);
            await secondRun.PrepareAsync(timeout.Token, activeKeys);
            Assert.Equal(TestStatus.Pass, (await Execute(firstContext, "on")).Status);
            var conflict = await Execute(secondContext, "off");
            Assert.Equal(TestStatus.Error, conflict.Status);
            Assert.Contains("already driven", conflict.Message);
            Assert.Empty(conflict.Raw);
            Assert.Equal(TestStatus.Pass, (await Execute(firstContext, "off")).Status);
            Assert.Equal(TestStatus.Pass, (await Execute(secondContext, "on")).Status);
        }
        finally
        {
            await secondRun.FinishAsync(false, _ => throw new InvalidOperationException(), (_, _) => { });
            await firstRun.FinishAsync(false, _ => throw new InvalidOperationException(), (_, _) => { });
        }
        await server;
    }

    [Fact]
    public async Task FigKey_rsu_cleanup_send_failure_requires_explicit_off_before_reuse()
    {
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)peer.Client.LocalEndPoint!).Port;
        int localPort;
        using (var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            localPort = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        FigKeyRsuSession CreateSession(string id, int sourcePort) => new(new FigKeyResource(id, "Rsu", new JsonObject
        {
            ["subnetPrefix"] = "127.0.0", ["localIp"] = "127.0.0.1", ["localPort"] = sourcePort,
            ["port"] = port, ["waitForReply"] = false
        }, false));
        var owner = CreateSession("first", localPort);
        var next = CreateSession("second", 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<JsonObject> SetOutput(FigKeyRsuSession session, int value) => session.ExecuteAsync("Rsu.Control",
            new JsonObject { ["position"] = 1, ["deviceType"] = "0xC3", ["channel"] = 4, ["value"] = value },
            new TestResult(), timeout.Token);
        async Task ExpectValue(byte value) => Assert.Equal(value, (await peer.ReceiveAsync(timeout.Token)).Buffer[9]);

        await SetOutput(owner, 1);
        await ExpectValue(1);
        using (var blocker = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true })
        {
            blocker.Client.Bind(new IPEndPoint(IPAddress.Loopback, localPort));
            await Assert.ThrowsAsync<AggregateException>(owner.ReleaseAsync);
        }
        var error = await Assert.ThrowsAsync<TestSetupException>(() => SetOutput(next, 1));
        Assert.Contains("requires OFF", error.Message);
        await SetOutput(next, 0);
        await ExpectValue(0);
        await SetOutput(next, 1);
        await ExpectValue(1);
        await next.ReleaseAsync();
        await ExpectValue(0);
    }

    [Fact]
    public async Task FigKey_rsu_udp_rejects_unmatched_reply_and_preserves_other_pins()
    {
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)peer.Client.LocalEndPoint!).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = Task.Run(async () =>
        {
            var read = await peer.ReceiveAsync(timeout.Token);
            Assert.Equal(0xA1, read.Buffer[4]);
            Assert.Equal(0x02, read.Buffer[5]);
            var levels = new byte[15];
            levels[4] = 1;
            var reply = LxiRsuClient.BuildDioWriteDoFrame(1, 0xB1, levels);
            reply[5] = 2;
            var stray = (byte[])reply.Clone();
            stray[8] = 0xB2;
            AsReply(stray);
            await peer.SendAsync(stray, read.RemoteEndPoint, timeout.Token);
            AsReply(reply);
            await peer.SendAsync(reply, read.RemoteEndPoint, timeout.Token);

            var write = await peer.ReceiveAsync(timeout.Token);
            Assert.Equal(1, write.Buffer[9 + 1]);
            Assert.Equal(1, write.Buffer[9 + 4]);
            var acknowledgement = write.Buffer.ToArray();
            AsReply(acknowledgement);
            await peer.SendAsync(acknowledgement, write.RemoteEndPoint, timeout.Token);

            var readForRelease = await peer.ReceiveAsync(timeout.Token);
            Assert.Equal(0x02, readForRelease.Buffer[5]);
            var latestState = acknowledgement.ToArray();
            latestState[5] = 2;
            latestState[9 + 8] = 1;
            AsReply(latestState);
            await peer.SendAsync(latestState, readForRelease.RemoteEndPoint, timeout.Token);

            var restore = await peer.ReceiveAsync(timeout.Token);
            Assert.Equal(0, restore.Buffer[9 + 1]);
            Assert.Equal(1, restore.Buffer[9 + 4]);
            Assert.Equal(1, restore.Buffer[9 + 8]);
        });

        var rsu = new FigKeyRsuSession(new FigKeyResource("loopback", "Rsu", new JsonObject
        {
            ["subnetPrefix"] = "127.0.0", ["localIp"] = "127.0.0.1", ["localPort"] = 0, ["port"] = port
        }, false));
        var result = new TestResult();
        var values = await rsu.ExecuteAsync("Rsu.DioWrite",
            new JsonObject { ["position"] = 1, ["deviceType"] = "0xD3", ["pin"] = 2, ["level"] = true },
            result, timeout.Token);
        await rsu.ReleaseAsync();
        await server;
        Assert.Equal("010010000000000", values.GetString("levelsText"));
        Assert.Equal(2, result.Raw.Count);
    }

    [Theory]
    [InlineData("""{"end":{"sum_received":{"bits_per_second":912000000}}}""", 912)]
    [InlineData("""{"end":{"sum":{"bits_per_second":100000000,"lost_packets":10,"packets":100}}}""", 90)]
    public void FigKey_switch_uses_receive_statistics_even_with_exit_marker(string json, double mbps) =>
        Assert.Equal(mbps, FigKeySwitchSession.Throughput(json + "\n[exit]"), precision: 5);

    private TestScript Load(string json)
    {
        var path = Path.Combine(_temp.FullName, "sequence.json");
        File.WriteAllText(path, json);
        return ExcelScriptLoader.Load(path, [ProfileFactory.CreateL243()]);
    }

    private static async Task<RunRecord> RunSimulated(TestScript script)
    {
        var profile = ProfileFactory.CreateL243();
        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        return await new TestEngine(hub).RunAsync(profile, Project(profile), script.Items, RunMode.Selected);
    }

    private static TestProject Project(ProductProfile profile) => new() { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true };

    private static void AddRow(IXLWorksheet sheet, int row, params string[] values)
    {
        for (var c = 0; c < values.Length; c++) sheet.Cell(row, c + 1).Value = values[c];
    }

    private static void AsReply(byte[] frame)
    {
        frame[0] = 0x55;
        frame[1] = 0xAA;
        frame[^1] = LxiRsuClient.ComputeChecksum(frame.AsSpan(0, frame.Length - 1));
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
