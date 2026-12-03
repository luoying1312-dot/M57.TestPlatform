using System.Net;
using System.Net.Sockets;
using ClosedXML.Excel;
using M57.Core.Bench;
using M57.Core.Comm.Instruments;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Tests;

public sealed class InstrumentResourceTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Empty_station_can_slot_never_falls_through_to_the_next_physical_channel(bool useBenchMapping, bool legacyMapping)
    {
        var profile = ProfileFactory.CreateL243();
        var project = new TestProject { UseSimulation = false };
        var binding = project.Uts.GetStationBinding(0)!;
        binding.Can1Channel = "";
        binding.Can2Channel = "FKVCI:1:3";
        var bench = new BenchConfig();
        if (legacyMapping) bench.Stations.Add(new StationBenchConfig { CanChannels = [binding.Can2Channel] });
        if (useBenchMapping) bench.ApplyUtsStationBindings(project.Uts);
        await using var hub = new DeviceHub
        {
            Station = new StationConfig { Index = 0, Name = "Module 1" },
            Bench = useBenchMapping ? bench : null
        };
        try
        {
            var bus = hub.RequireScriptCan(profile, project);
            // The empty channel is rejected before any adapter is opened.
            Assert.Contains("CAN1 has no physical channel assigned",
                Assert.Throws<InvalidOperationException>(() => bus.Adapter(1)).Message);
        }
        finally { ScpiSessions.ClearNiMaxAliases(); }
    }

    [Fact]
    public void Applying_station_can_bindings_preserves_later_channels_and_allows_clearing()
    {
        var uts = new UtsBenchConfig();
        var binding = uts.GetStationBinding(0)!;
        binding.Can1Channel = "";
        binding.Can2Channel = "FKVCI:1:3";
        var bench = new BenchConfig();
        bench.Stations.Add(new StationBenchConfig { CanChannels = ["old1", "old2", "", "CAN4", "", "", "", "CAN8"] });
        try
        {
            bench.ApplyUtsStationBindings(uts, overwriteCanChannels: true);
            Assert.Equal(["", "FKVCI:1:3", "", "CAN4", "", "", "", "CAN8"], bench.Stations[0].CanChannels);
            binding.Can2Channel = "";
            bench.ApplyUtsStationBindings(uts, overwriteCanChannels: true);
            Assert.Equal(["", "", "", "CAN4", "", "", "", "CAN8"], bench.Stations[0].CanChannels);
            Assert.DoesNotContain(nameof(StationInstrumentBinding.Can2Channel), bench.Stations[0].FigKeyResourceBindings.Keys);
        }
        finally { ScpiSessions.ClearNiMaxAliases(); }
    }

    [Fact]
    public async Task NiMax_draft_probe_uses_unsaved_aliases_without_altering_active_aliases()
    {
        const string alias = "DRAFT_TEST_ALIAS";
        ScpiSessions.RegisterNiMaxAliases([new() { Alias = alias, VisaResource = "127.0.0.1:1111" }]);
        try
        {
            var target = new NiMaxInstrumentConfig { VisaResource = "VISA:" + alias };
            var status = await NiMaxInstrumentManager.ProbeInstrumentAsync(target, simulated: true,
                draftAliases: [new() { Alias = alias, VisaResource = "127.0.0.1:2222" }]);
            Assert.Contains("127.0.0.1:2222", status);
            Assert.Equal("127.0.0.1:1111", ScpiSessions.ResolveConfiguredAddress(alias));
        }
        finally { ScpiSessions.ClearNiMaxAliases(); }
    }

    [Theory]
    [InlineData("192.168.1.50:5025", false)]
    [InlineData("instrument.local", false)]
    [InlineData("USB0::0x1234::0x5678::SERIAL::INSTR", true)]
    [InlineData("TCPIP0::instrument.local::INSTR", true)]
    [InlineData("TCPIP0::instrument.local::5025::SOCKET", true)]
    [InlineData("  VISA: DMM_USB  ", true)]
    public void Configured_addresses_select_the_transport_without_opening_an_instrument(string address, bool usesVisa)
    {
        using var session = ScpiSessions.Create(address);

        if (usesVisa) Assert.IsType<VisaScpiSession>(session);
        else Assert.IsType<ScpiTcpClient>(session);
    }

    [Fact]
    public async Task Visa_address_requires_a_resource_when_first_used()
    {
        using var session = ScpiSessions.Create("VISA:");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.QueryAsync("*IDN?"));

        Assert.Contains("VISA:", error.Message);
        Assert.True(ScpiSessions.IsSameResource("USB0::0x1234::0x5678::SERIAL::INSTR",
            " VISA:USB0::0x1234::0x5678::SERIAL::INSTR "));
        Assert.False(ScpiSessions.IsSameResource("VISA:PSU", "VISA:DMM"));
    }

    [Fact]
    public async Task Visa_does_not_reuse_or_retry_an_incomplete_response_and_can_still_send_output_off()
    {
        var timedOut = new StubVisaSession(() => throw new TimeoutException());
        var outputOff = new StubVisaSession(() => throw new InvalidOperationException("Unexpected read"));
        var opened = new Queue<StubVisaSession>([timedOut, outputOff]);
        using var session = new VisaScpiSession("DMM_USB", (resource, _) =>
        {
            Assert.Equal("DMM_USB", resource);
            return opened.Dequeue();
        });

        await Assert.ThrowsAsync<TimeoutException>(() => session.QueryAsync("MEAS:CURR:DC?"));
        Assert.Equal("MEAS:CURR:DC?", timedOut.Command);
        Assert.True(timedOut.IsDisposed);

        var error = await Assert.ThrowsAsync<IOException>(() => session.QueryAsync("*OPC?"));
        Assert.Contains("incomplete previous response", error.Message);
        Assert.Single(opened);

        await session.WriteAsync("OUTP OFF");
        Assert.Equal("OUTP OFF", outputOff.Command);
        Assert.True(outputOff.IsDisposed);
    }

    [Fact]
    public async Task Visa_holds_the_resource_until_a_cancelled_query_has_drained_its_response()
    {
        using var cancellation = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new StubVisaSession(() =>
        {
            reading.SetResult();
            finishRead.Task.WaitAsync(timeout.Token).GetAwaiter().GetResult();
            return "previous";
        });
        var second = new StubVisaSession(() => "current");
        var opened = 0;
        using var session = new VisaScpiSession("DMM_USB", (_, _) =>
            Interlocked.Increment(ref opened) == 1 ? first : second);

        var cancelled = session.QueryAsync("MEAS:CURR:DC?", cancellation.Token);
        Task<string> next;
        try
        {
            await reading.Task.WaitAsync(timeout.Token);
            cancellation.Cancel();
            next = session.QueryAsync("*IDN?", timeout.Token);
            Assert.False(cancelled.IsCompleted);
            Assert.False(next.IsCompleted);
            Assert.False(first.IsDisposed);
            Assert.Equal(1, Volatile.Read(ref opened));
        }
        finally
        {
            finishRead.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal("current", await next);
        Assert.Equal("*IDN?", second.Command);
        Assert.True(first.IsDisposed);
        Assert.True(second.IsDisposed);
    }

    [Fact]
    public async Task Bench_reuses_the_tcp_connection_when_both_roles_have_the_same_address()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var address = $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
            using var reader = new StreamReader(socket.GetStream());
            using var writer = new StreamWriter(socket.GetStream()) { AutoFlush = true };
            Assert.Equal("VOLT 13.8", await reader.ReadLineAsync(timeout.Token));
            Assert.Equal("MEAS:CURR:DC?", await reader.ReadLineAsync(timeout.Token));
            await writer.WriteLineAsync("0.012".AsMemory(), timeout.Token);
            Assert.Equal("MEAS:CURR?", await reader.ReadLineAsync(timeout.Token));
            await writer.WriteLineAsync("NaN".AsMemory(), timeout.Token);
        });
        using var bench = new ScpiBench(new InstrumentConfig
        {
            PowerSupplyAddress = address,
            MeterAddress = $" {address} ",
            PowerSupplySetCommand = "VOLT {0}"
        });

        await bench.SetVoltageAsync(13.8, timeout.Token);
        Assert.Equal(12.0, await bench.MeasureCurrentmAAsync(timeout.Token));
        Assert.Null(await bench.MeasureOutputCurrentAmpsAsync(timeout.Token));
        await server;
    }

    [Fact]
    public async Task NiMax_alias_resolution_maps_custom_aliases_to_tcp_or_visa_and_preserves_direct_resources()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string? receivedRelayCmd = null;

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            using var reader = new StreamReader(client.GetStream());
            receivedRelayCmd = await reader.ReadLineAsync(timeout.Token);
        }, timeout.Token);

        try
        {
            ScpiSessions.RegisterNiMaxAliases(
            [
                new NiMaxInstrumentConfig { Enabled = true, Alias = "RELAY_ALIAS", VisaResource = $"127.0.0.1:{port}" },
                new NiMaxInstrumentConfig { Enabled = true, Alias = "DMM_CUSTOM", VisaResource = "TCPIP0::192.168.10.215::inst0::INSTR" },
                new NiMaxInstrumentConfig { Enabled = false, Alias = "DISABLED_ALIAS", VisaResource = "127.0.0.1:9999" },
            ]);

            Assert.Equal($"127.0.0.1:{port}", ScpiSessions.ResolveConfiguredAddress("RELAY_ALIAS"));
            Assert.Equal($"127.0.0.1:{port}", ScpiSessions.ResolveConfiguredAddress("VISA:RELAY_ALIAS"));
            Assert.Equal("TCPIP0::192.168.10.215::inst0::INSTR", ScpiSessions.ResolveConfiguredAddress("DMM_CUSTOM"));
            Assert.Equal("DISABLED_ALIAS", ScpiSessions.ResolveConfiguredAddress("DISABLED_ALIAS"));
            Assert.Equal("VISA:DMM_USB", ScpiSessions.ResolveConfiguredAddress("VISA:DMM_USB"));
            Assert.Equal("VISA:", ScpiSessions.ResolveConfiguredAddress("VISA:"));
            Assert.True(ScpiSessions.IsSameResource("RELAY_ALIAS", $"127.0.0.1:{port}"));
            Assert.True(ScpiSessions.IsSameResource("DMM_CUSTOM", "VISA:TCPIP0::192.168.10.215::inst0::INSTR"));

            var relayCfg = new PowerBenchConfig { RelayAddress = "RELAY_ALIAS" };
            relayCfg.Lines["IG1"] = new RelayLineConfig { OnCommand = "RLY:IG1 ON", OffCommand = "RLY:IG1 OFF" };
            using var relay = new CommandRelayBoard(relayCfg);
            await relay.SetAsync("IG1", true, timeout.Token);
            await serverTask;

            Assert.Equal("RLY:IG1 ON", receivedRelayCmd);
        }
        finally
        {
            ScpiSessions.ClearNiMaxAliases();
        }
    }

    [Fact]
    public async Task NiMax_instrument_discovery_and_probe_work_in_simulation_and_sync_mirrors()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            using var reader = new StreamReader(client.GetStream());
            using var writer = new StreamWriter(client.GetStream()) { AutoFlush = true };
            var cmd = await reader.ReadLineAsync(timeout.Token);
            if (string.Equals(cmd, "*IDN?", StringComparison.OrdinalIgnoreCase))
                await writer.WriteLineAsync("ITECH,IT6726C,SN2026,1.0");
        }, timeout.Token);

        try
        {
            var uts = new UtsBenchConfig
            {
                PowerIt6726C = $"127.0.0.1:{port}",
                Dsg815Name = "TCPIP0::192.168.1.60::inst0::INSTR",
                Cmw100Name = "TCPIP0::192.168.1.61::inst0::INSTR",
            };
            uts.EnsureStationBts();

            var powerInst = Assert.Single(uts.NiMaxInstruments, i => i.Alias == "IT6726C_PWR");
            Assert.Equal($"127.0.0.1:{port}", powerInst.VisaResource);
            Assert.Contains(uts.NiMaxInstruments, i => i.Alias == "34970A_DMM");

            var tempInst = Assert.Single(uts.NiMaxInstruments, i => i.Alias == "TEMP_CHAMBER");
            tempInst.VisaResource = "COM19";
            uts.SyncMirrorsFromNiMax();
            Assert.Equal("COM19", uts.TempSerial);

            var discovered = NiMaxInstrumentManager.DiscoverResources(uts);
            Assert.Contains($"127.0.0.1:{port}", discovered);
            Assert.Contains("TCPIP0::192.168.1.60::inst0::INSTR", discovered);
            Assert.Equal(discovered.Count, discovered.Distinct(StringComparer.OrdinalIgnoreCase).Count());

            powerInst.Model = "";
            var realStatus = await NiMaxInstrumentManager.ProbeInstrumentAsync(powerInst, simulated: false, timeout.Token);
            await serverTask;
            Assert.StartsWith("Online: ITECH,IT6726C", realStatus);
            Assert.Equal("ITECH IT6726C", powerInst.Model);

            var dmmInst = Assert.Single(uts.NiMaxInstruments, i => i.Alias == "34970A_DMM");
            var simStatus = await NiMaxInstrumentManager.ProbeInstrumentAsync(dmmInst, simulated: true, timeout.Token);
            Assert.StartsWith("Sim Online:", simStatus);
        }
        finally
        {
            ScpiSessions.ClearNiMaxAliases();
        }
    }

    [Fact]
    public async Task Station_instrument_bindings_auto_assign_import_34922A_validate_conflicts_and_sync_to_bench_and_runtime()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "M57NiMaxBind_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var uts = new UtsBenchConfig();
            uts.EnsureStationBts();

            Assert.Equal(TestProject.StationCount, uts.StationBindings.Count);
            Assert.Empty(uts.ValidateStationBindings());

            const string iniSample = """
                [DUT1]
                KL30 = 1001
                KL15 = 1002
                AI3 = 1015
                BankRelay = 1911

                [DUT2]
                KL30 = 1016
                KL15 = 1017
                AI3 = 1030
                BankRelay = 1911

                [DUT3]
                KL30 = 1036
                BankRelay = 1921

                [DUT4]
                KL30 = 1051
                BankRelay = 1921

                [DUT5]
                KL30 = 2001
                BankRelay = 2911

                [DUT6]
                KL30 = 2016
                BankRelay = 2911
                """;
            var imported = uts.ImportStationBindingsFrom34922AIni(iniSample);
            Assert.Equal(6, imported);
            Assert.Equal("1001-1002,1015,1911", uts.StationBindings[0].DmmChannelSpec);
            Assert.Equal("1016-1017,1030,1911", uts.StationBindings[1].DmmChannelSpec);
            Assert.Empty(uts.ValidateStationBindings());

            // 构造故意冲突并校验禁用工位跳过逻辑
            uts.StationBindings[1].Can1Channel = uts.StationBindings[0].Can1Channel;
            uts.StationBindings[1].RsuSlot = uts.StationBindings[0].RsuSlot;
            uts.StationBindings[1].PowerChannel = uts.StationBindings[0].PowerChannel;
            uts.StationBindings[1].DmmChannelSpec = "1001-1020";

            var allConflicts = uts.ValidateStationBindings();
            Assert.True(allConflicts.Count >= 4);
            Assert.Empty(uts.ValidateStationBindings([true, false, true, true, true, true]));

            uts.ResetDefaultStationBindings();
            Assert.Empty(uts.ValidateStationBindings());

            var b2 = uts.GetStationBinding(2)!;
            b2.RsuSlot = 5;
            b2.Can1Channel = "FKVCI:1:4";
            b2.Can2Channel = "FKVCI:1:5";
            b2.LinChannel = "FKVCI:1:1";
            b2.SwitchPortAddress = "10.0.0.88/5";

            var dmmAlias = Assert.Single(uts.NiMaxInstruments, x => x.Alias == "34970A_DMM");
            dmmAlias.VisaResource = "127.0.0.1:5099";

            var bench = BenchConfig.CreateLabViewDefault();
            var profile = ProfileFactory.CreateL243();
            var project = new TestProject
            {
                ProductId = profile.Id,
                UseSimulation = true,
                ReportDirectory = tempDir,
                Uts = uts,
            };
            project.EnsureStations();

            await using var mgr = new StationManager(project.Stations);
            foreach (var s in mgr.Stations) s.Hub.Bench = bench;
            await mgr.PrepareAsync(profile, project);

            Assert.Equal("127.0.0.1:5099", ScpiSessions.ResolveConfiguredAddress("34970A_DMM"));
            Assert.Equal(5, bench.Stations[2].RsuSlot);
            Assert.Equal(["FKVCI:1:4", "FKVCI:1:5"], bench.Stations[2].CanChannels);
            Assert.Equal("FKVCI:1:1", bench.Stations[2].LinChannel);
            Assert.Equal("10.0.0.88/5", bench.Stations[2].SwitchPortAddress);
            Assert.Equal("5", bench.Stations[2].FigKeyResourceBindings[nameof(StationInstrumentBinding.RsuSlot)]);
            Assert.Equal("FKVCI:1:4", bench.Stations[2].FigKeyResourceBindings[nameof(StationInstrumentBinding.Can1Channel)]);
            Assert.Equal("10.0.0.88/5", bench.Stations[2].FigKeyResourceBindings[nameof(StationInstrumentBinding.SwitchPortAddress)]);

            var station2Runtime = mgr.Stations[2];
            var ctx = new TestContext
            {
                Hub = station2Runtime.Hub,
                Profile = profile,
                Project = project,
                Run = new RunRecord(),
                Log = _ => { },
                StationIndex = 2,
            };
            Assert.Equal(4, ScriptLabViewExecutor.ResolveStationSlotIndex(ctx));
            Assert.Equal("10.0.0.88/5", ScriptLabViewExecutor.ResolveSwitchPortAddress(ctx));
        }
        finally
        {
            ScpiSessions.ClearNiMaxAliases();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task FigKey_testKind_parsing_and_manual_setup_dedup_work_cleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "M57FigKeyFix_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var profile = ProfileFactory.CreateL243();

            // 1) JSON 无 testKind 且 currentKind=null 时默认 DV；显式指定 testKind 时按指定值加载
            var defaultJson = Path.Combine(tempDir, "default_dv.json");
            File.WriteAllText(defaultJson, """
                {
                  "name": "Manual Setup Dedup",
                  "setupSteps": [
                    { "id": "init_1", "stepType": "Flow.Log", "parameters": { "message": "init one" } },
                    { "id": "init_2", "stepType": "Flow.Comment" }
                  ],
                  "steps": [
                    { "id": "main_1", "stepType": "Check.Equal", "parameters": { "value": 1, "expected": 1 } }
                  ]
                }
                """);
            var dvScript = ExcelScriptLoader.Load(defaultJson, [profile]);
            Assert.Equal(TestKind.DV, dvScript.TestKind);

            var eeJson = Path.Combine(tempDir, "explicit_ee.json");
            File.WriteAllText(eeJson, """
                {
                  "name": "Explicit EE",
                  "testKind": "EE",
                  "steps": [
                    { "id": "main_1", "stepType": "Flow.Comment" }
                  ]
                }
                """);
            var eeScript = ExcelScriptLoader.Load(eeJson, [profile]);
            Assert.Equal(TestKind.EE, eeScript.TestKind);

            // 2) 工作簿 序列信息 页支持 测试类型 -> TestKind
            var xlsxPath = Path.Combine(tempDir, "figkey_emc.xlsx");
            using (var wb = new XLWorkbook())
            {
                var info = wb.AddWorksheet("序列信息");
                info.Cell(1, 1).Value = "字段";
                info.Cell(1, 2).Value = "值";
                info.Cell(2, 1).Value = "名称";
                info.Cell(2, 2).Value = "EMC 测试";
                info.Cell(3, 1).Value = "测试类型";
                info.Cell(3, 2).Value = "EMC";

                var steps = wb.AddWorksheet("Steps");
                steps.Cell(1, 1).Value = "Phase";
                steps.Cell(1, 2).Value = "Step Type";
                steps.Cell(1, 3).Value = "Id";
                steps.Cell(2, 1).Value = "Main";
                steps.Cell(2, 2).Value = "Flow.Comment";
                steps.Cell(2, 3).Value = "s1";
                wb.SaveAs(xlsxPath);
            }
            var emcScript = ExcelScriptLoader.Load(xlsxPath, [profile]);
            Assert.Equal(TestKind.EMC, emcScript.TestKind);

            // 3) Manual 仅列出 Main；若直接调度 Setup 步骤也不重复执行，且正常触发 afterStep 回调
            var mainSteps = dvScript.GetManualSteps();
            Assert.Single(mainSteps, s => s.Id == "main_1");
            var init2 = Assert.Single(dvScript.AuxSheets["Initial"], s => s.Id == "init_2");
            await using var hub = new DeviceHub();
            await hub.StartSimulationAsync(profile);
            var project = new TestProject { ProductId = profile.Id, UseSimulation = true, ReportDirectory = tempDir };
            var callbackIds = new List<string>();
            var results = await ScriptDebugRunner.RunFigKeySelectionAsync(
                hub, ExecutorRegistry.CreateDefault(), profile, project, [init2],
                afterStep: (item, _, _) => { callbackIds.Add(item.Id); return Task.CompletedTask; });

            Assert.Single(results, r => r.ItemId == "init_1");
            Assert.Single(results, r => r.ItemId == "init_2");
            Assert.Equal(["init_2"], callbackIds);
        }
        finally
        {
            ScpiSessions.ClearNiMaxAliases();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task NiMax_test_panel_command_execution_works_in_simulation_and_real_tcp_loopback()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string? writtenCmd = null;

        var serverTask = Task.Run(async () =>
        {
            using var client1 = await listener.AcceptTcpClientAsync(timeout.Token);
            using (var reader1 = new StreamReader(client1.GetStream()))
            using (var writer1 = new StreamWriter(client1.GetStream()) { AutoFlush = true })
            {
                var cmd1 = await reader1.ReadLineAsync(timeout.Token);
                if (string.Equals(cmd1, "*IDN?", StringComparison.OrdinalIgnoreCase))
                    await writer1.WriteLineAsync("KEYSIGHT,34970A,MY1234,2.1");
            }

            using var client2 = await listener.AcceptTcpClientAsync(timeout.Token);
            using (var reader2 = new StreamReader(client2.GetStream()))
            {
                writtenCmd = await reader2.ReadLineAsync(timeout.Token);
            }
        }, timeout.Token);

        try
        {
            var simItem = new NiMaxInstrumentConfig
            {
                Enabled = true,
                Alias = "SIM_PWR",
                VisaResource = "192.168.1.50:5025",
                Model = "IT6726C",
            };

            var simIdn = await NiMaxInstrumentManager.ExecuteTestCommandAsync(simItem, "*IDN?", isQuery: true, simulated: true, timeout.Token);
            Assert.Equal("M57-SIM,IT6726C,SN0001,1.0.0", simIdn);

            var simVolt = await NiMaxInstrumentManager.ExecuteTestCommandAsync(simItem, "MEAS:VOLT:DC?", isQuery: true, simulated: true, timeout.Token);
            Assert.Equal("13.8002", simVolt);

            var simWrite = await NiMaxInstrumentManager.ExecuteTestCommandAsync(simItem, "*RST", isQuery: false, simulated: true, timeout.Token);
            Assert.Contains("*RST -> OK", simWrite);

            var hwItem = new NiMaxInstrumentConfig
            {
                Enabled = true,
                Alias = "DMM_LOOPBACK",
                VisaResource = $"127.0.0.1:{port}",
            };

            var realIdn = await NiMaxInstrumentManager.ExecuteTestCommandAsync(hwItem, "*IDN?", isQuery: true, simulated: false, timeout.Token);
            Assert.Equal("KEYSIGHT,34970A,MY1234,2.1", realIdn);
            Assert.Equal("KEYSIGHT 34970A", hwItem.Model);

            var writeAck = await NiMaxInstrumentManager.ExecuteTestCommandAsync(hwItem, "*CLS", isQuery: false, simulated: false, timeout.Token);
            Assert.Equal("OK", writeAck);
            await serverTask;
            Assert.Equal("*CLS", writtenCmd);
        }
        finally
        {
            ScpiSessions.ClearNiMaxAliases();
        }
    }

    [Fact]
    public async Task Manual_power_debug_sends_the_edited_step_value_and_reports_measured_voltage()
    {
        using var supply = new ManualPowerScpi();
        var volts = ScriptLabViewExecutor.ParsePowerVoltage("9.5");
        var status = await DmcManualConfig.SetActivePowerVoltageAsync(supply, volts, 0, 0.2, CancellationToken.None);

        Assert.Equal(["VOLT 9.5"], supply.Writes);
        Assert.Equal(new DmcPowerStatus(true, 9.5, 9.49, 2.13), status);
    }

    [Theory]
    [InlineData(false, true, 20)]
    [InlineData(true, false, 20)]
    [InlineData(true, true, 9)]
    public async Task Manual_power_debug_rejects_disabled_output_or_overvoltage(bool output, bool ovp, double protection)
    {
        using var supply = new ManualPowerScpi { OutputOn = output, OvpEnabled = ovp, Protection = protection };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DmcManualConfig.SetActivePowerVoltageAsync(supply, 9.5, 0, 0.2, CancellationToken.None));

        Assert.Empty(supply.Writes);
    }

    [Fact]
    public async Task Manual_power_debug_does_not_pass_on_an_unchanged_voltage_setpoint()
    {
        using var supply = new ManualPowerScpi { AcceptVoltage = false };
        await Assert.ThrowsAsync<IOException>(() =>
            DmcManualConfig.SetActivePowerVoltageAsync(supply, 9.5, 0, 0.2, CancellationToken.None));

        Assert.Equal(["VOLT 9.5"], supply.Writes);
    }

    private sealed class ManualPowerScpi : IScpiSession
    {
        private double _voltage = 14;
        public bool OutputOn { get; init; } = true;
        public bool OvpEnabled { get; init; } = true;
        public bool AcceptVoltage { get; init; } = true;
        public double Protection { get; init; } = 20;
        public List<string> Writes { get; } = [];

        public Task WriteAsync(string command, CancellationToken ct = default)
        {
            Writes.Add(command);
            if (AcceptVoltage && command.StartsWith("VOLT ", StringComparison.Ordinal))
                _voltage = double.Parse(command.AsSpan(5), System.Globalization.CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        }

        public Task<string> QueryAsync(string command, CancellationToken ct = default) => Task.FromResult(command switch
        {
            "*IDN?" => "ITECH Electronics,IT6726C,TEST,1.0",
            "OUTP?" => OutputOn ? "1" : "0",
            "VOLT:PROT:STAT?" => OvpEnabled ? "1" : "0",
            "VOLT:PROT?" => FormattableString.Invariant($"{Protection}"),
            "VOLT?" => FormattableString.Invariant($"{_voltage}"),
            "MEAS:VOLT?" => FormattableString.Invariant($"{_voltage - 0.01:0.00}"),
            "MEAS:CURR?" => "2.13",
            _ => throw new InvalidOperationException($"Unexpected query {command}")
        });

        public void Dispose() { }
    }

    private sealed class StubVisaSession(Func<string> read) : IVisaMessageSession
    {
        public string? Command { get; private set; }
        public bool IsDisposed { get; private set; }

        public void Write(string command, int timeoutMs) => Command = command;
        public string Read(int timeoutMs) => read();
        public void Dispose() => IsDisposed = true;
    }
}
