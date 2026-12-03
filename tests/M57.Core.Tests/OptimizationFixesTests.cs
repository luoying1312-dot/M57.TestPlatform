using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using M57.Core.Bench;
using M57.Core.Comm.Agent;
using M57.Core.Comm.Can;
using M57.Core.Comm.DoIp;
using M57.Core.Comm.Instruments;
using M57.Core.Comm.Uds;
using M57.Core.Cycle;
using M57.Core.Data;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Reports;
using M57.Core.Scripts;
using Microsoft.Data.Sqlite;

namespace M57.Core.Tests;

/// <summary>针对通信栈可靠性、数据库并发、DBC 多路复用、脚本直建与UI隔离模型的回归测试。</summary>
public sealed class OptimizationFixesTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "m57-fixes-" + Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(_tempDir, true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task DoIpClient_receives_diagnostic_nack_immediately_and_closes_cleanly()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var (reqType, _) = await DoIpFrame.ReadAsync(stream, CancellationToken.None);
            Assert.Equal(DoIpPayloadType.RoutingActivationRequest, reqType);
            await stream.WriteAsync(DoIpFrame.Build(0x02, DoIpPayloadType.RoutingActivationResponse,
                new byte[] { 0x0E, 0x80, 0x07, 0x56, 0x10 }));

            var (diagType, _) = await DoIpFrame.ReadAsync(stream, CancellationToken.None);
            Assert.Equal(DoIpPayloadType.DiagnosticMessage, diagType);
            await stream.WriteAsync(DoIpFrame.Build(0x02, DoIpPayloadType.DiagnosticNack,
                new byte[] { 0x07, 0x56, 0x0E, 0x80, 0x03 }));
            await Task.Delay(300);
        });

        await using var doip = new DoIpClient();
        await doip.ConnectAsync("127.0.0.1", port);
        Assert.True(doip.IsConnected);

        await doip.SendAsync(new byte[] { 0x22, 0xF1, 0x90 }, false, CancellationToken.None);
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<DoIpException>(() => doip.ReceiveAsync(10_000, CancellationToken.None));
        sw.Stop();

        Assert.Contains("0x03", ex.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Diagnostic NACK waited too long: {sw.Elapsed}");

        await doip.CloseAsync();
        Assert.False(doip.IsConnected);
        await serverTask;
    }

    [Fact]
    public async Task AgentClient_handles_string_id_and_ignores_malformed_lines()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            var line = await reader.ReadLineAsync();
            Assert.NotNull(line);
            var req = JsonNode.Parse(line!)!.AsObject();
            var id = req["id"]!.GetValue<long>();

            await writer.WriteLineAsync("{not-valid-json");
            await writer.WriteLineAsync("{\"event\":\"telemetry\",\"data\":{\"temp\":45}}");
            await writer.WriteLineAsync($"{{\"id\":\"{id}\",\"status\":\"ok\",\"result\":{{\"v\":42}}}}");
            await Task.Delay(200);
        });

        await using var agent = new AgentClient();
        AgentEvent? receivedEvent = null;
        agent.EventReceived += ev => receivedEvent = ev;

        await agent.ConnectAsync("127.0.0.1", port);
        var resp = await agent.SendAsync("ping");

        Assert.True(resp.IsOk);
        Assert.Equal(42, resp.Result!["v"]!.GetValue<int>());
        Assert.NotNull(receivedEvent);
        Assert.Equal("telemetry", receivedEvent!.Name);

        await agent.CloseAsync();
        await serverTask;
    }

    private sealed class FailingSweepBench : IPowerSupply, ICurrentMeter
    {
        public int OutputOn { get; private set; }
        public List<double> Voltages { get; } = new();
        public bool FailOnRestore { get; set; }
        public bool FailMeter { get; set; }

        public Task SetVoltageAsync(double volts, CancellationToken ct = default)
        {
            lock (Voltages)
            {
                Voltages.Add(volts);
                if (FailOnRestore && Voltages.Count >= 2)
                    throw new IOException("psu restore failed");
            }
            return Task.CompletedTask;
        }

        public Task SetOutputAsync(bool on, CancellationToken ct = default)
        {
            if (on) OutputOn++;
            return Task.CompletedTask;
        }

        public Task<double> MeasureCurrentmAAsync(CancellationToken ct = default)
        {
            if (FailMeter) throw new InvalidOperationException("meter failed");
            return Task.FromResult(123.4);
        }
    }

    [Fact]
    public async Task SharedBenchCoordinator_supports_multi_round_power_cycles_and_preserves_original_exception()
    {
        var bench = new FailingSweepBench();
        var coordinator = new SharedBenchCoordinator(bench, bench);
        coordinator.BeginRun(new[] { 0, 1 });

        // 同一次运行内两轮上电循环均应按轮次准确执行一次
        await Task.WhenAll(
            coordinator.PowerCycleAsync(0, 14, 1, CancellationToken.None),
            coordinator.PowerCycleAsync(1, 14, 1, CancellationToken.None));
        Assert.Equal(1, bench.OutputOn);

        await Task.WhenAll(
            coordinator.PowerCycleAsync(0, 14, 1, CancellationToken.None),
            coordinator.PowerCycleAsync(1, 14, 1, CancellationToken.None));
        Assert.Equal(2, bench.OutputOn);

        // 两轮扫描也能依次放行
        var r1 = await Task.WhenAll(
            coordinator.MeasureSweepAsync(0, new[] { 12.0 }, 0, 14.0, CancellationToken.None),
            coordinator.MeasureSweepAsync(1, new[] { 12.0 }, 0, 14.0, CancellationToken.None));
        Assert.Equal(2, r1[0].PoweredStations);

        var r2 = await Task.WhenAll(
            coordinator.MeasureSweepAsync(0, new[] { 13.5 }, 0, 14.0, CancellationToken.None),
            coordinator.MeasureSweepAsync(1, new[] { 13.5 }, 0, 14.0, CancellationToken.None));
        Assert.Equal(2, r2[0].PoweredStations);

        // 测量和恢复电压都失败时，两边的异常都要保留
        bench.Voltages.Clear();
        bench.FailMeter = true;
        bench.FailOnRestore = true;
        coordinator.BeginRun(new[] { 0 });
        var ex = await Assert.ThrowsAsync<AggregateException>(() =>
            coordinator.MeasureSweepAsync(0, new[] { 14.0 }, 0, 14.0, CancellationToken.None));
        Assert.Contains(ex.InnerExceptions, e => e is InvalidOperationException && e.Message == "meter failed");
        Assert.Contains(ex.InnerExceptions, e => e is IOException && e.Message == "psu restore failed");
    }

    [Fact]
    public async Task ScpiTcpClient_reuses_connection_reconnects_after_drop_and_RelayBoard_disposes()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptedCount = 0;

        var serverTask = Task.Run(async () =>
        {
            using (var c1 = await listener.AcceptTcpClientAsync())
            {
                acceptedCount++;
                await using var s1 = c1.GetStream();
                using var r1 = new StreamReader(s1, Encoding.ASCII, leaveOpen: true);
                await using var w1 = new StreamWriter(s1, Encoding.ASCII, leaveOpen: true) { AutoFlush = true };
                Assert.Equal("*IDN?", await r1.ReadLineAsync());
                await w1.WriteLineAsync("PSU-FIRST");
                Assert.Equal("VOLT 14", await r1.ReadLineAsync());
                Assert.Equal("*OPC?", await r1.ReadLineAsync());
                await w1.WriteLineAsync("1");
            }

            // 第二次连接在断线重连后建立
            using var c2 = await listener.AcceptTcpClientAsync();
            acceptedCount++;
            await using var s2 = c2.GetStream();
            using var r2 = new StreamReader(s2, Encoding.ASCII, leaveOpen: true);
            await using var w2 = new StreamWriter(s2, Encoding.ASCII, leaveOpen: true) { AutoFlush = true };
            Assert.Equal("*IDN?", await r2.ReadLineAsync());
            await w2.WriteLineAsync("PSU-RECONNECTED");
        });

        using (var scpi = new ScpiTcpClient($"127.0.0.1:{port}"))
        {
            Assert.Equal("PSU-FIRST", await scpi.QueryAsync("*IDN?"));
            await scpi.WriteAsync("VOLT 14");
            Assert.Equal("1", await scpi.QueryAsync("*OPC?"));
            // 给对端关闭第一条连接的时机，随后自动重连成功
            await Task.Delay(50);
            Assert.Equal("PSU-RECONNECTED", await scpi.QueryAsync("*IDN?"));
        }
        await serverTask;
        Assert.Equal(2, acceptedCount);

        var cfg = new PowerBenchConfig { RelayAddress = $"127.0.0.1:{port}" };
        cfg.Lines["ACC"] = new RelayLineConfig { OnCommand = "ACC ON", OffCommand = "ACC OFF" };
        var board = new CommandRelayBoard(cfg);
        board.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => board.SetAsync("ACC", true));
    }

    [Fact]
    public async Task ResultStore_uses_wal_avoids_duplicate_json_reads_legacy_and_handles_concurrent_writes()
    {
        var dbPath = Path.Combine(_tempDir, "wal-test.db");
        var store = new ResultStore(dbPath);

        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", pragma.ExecuteScalar()?.ToString()?.ToLowerInvariant());
        }

        var run = new RunRecord
        {
            RunId = "run-slim-1",
            ProductId = ProfileFactory.Core8M,
            ProductName = "M57 8M",
            Mode = RunMode.EeBatch,
            TestKind = "EE",
            Results =
            {
                new TestResult { ItemId = "UNIQUE_MARKER_A", Name = "Step A", Status = TestStatus.Pass },
                new TestResult { ItemId = "UNIQUE_MARKER_B", Name = "Step B", Status = TestStatus.Warn },
                new TestResult { ItemId = "UNIQUE_MARKER_C", Name = "Step C", Status = TestStatus.Fail },
            },
        };
        store.SaveRun(run);

        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT json FROM runs WHERE run_id = 'run-slim-1'";
            var rawJson = cmd.ExecuteScalar() as string ?? "";
            Assert.DoesNotContain("UNIQUE_MARKER_A", rawJson);
        }

        var loaded = store.LoadRun("run-slim-1");
        Assert.NotNull(loaded);
        Assert.Equal(new[] { "UNIQUE_MARKER_A", "UNIQUE_MARKER_B", "UNIQUE_MARKER_C" },
            loaded!.Results.Select(r => r.ItemId).ToArray());

        // 验证旧格式（runs.json 内嵌 Results、results 表为空）仍可兼容读取
        var legacyRun = new RunRecord
        {
            RunId = "run-legacy-1",
            ProductId = ProfileFactory.Core8M,
            ProductName = "M57 8M",
            Mode = RunMode.EeBatch,
            Results = { new TestResult { ItemId = "LEGACY_ITEM", Name = "Legacy", Status = TestStatus.Pass } },
        };
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO runs (run_id, product, mode, mis, sw_version, start_time, end_time, overall, pass_count, fail_count, total, simulated, operator, json)
                VALUES ('run-legacy-1', 'M57 8M', 'EeBatch', '', '', '2026-01-01T00:00:00', '2026-01-01T00:00:01', 'PASS', 1, 0, 1, 1, '', $json)
                """;
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(legacyRun, ConfigStore.JsonOptions));
            cmd.ExecuteNonQuery();
        }
        var legacyLoaded = store.LoadRun("run-legacy-1");
        Assert.NotNull(legacyLoaded);
        Assert.Single(legacyLoaded!.Results);
        Assert.Equal("LEGACY_ITEM", legacyLoaded.Results[0].ItemId);

        // 并发多工位写入不应出现 SQLITE_BUSY
        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() =>
        {
            store.SaveRun(new RunRecord
            {
                RunId = $"concurrent-{i}",
                ProductId = ProfileFactory.Core8M,
                ProductName = "M57 8M",
                Station = $"Station {i + 1}",
                Results = { new TestResult { ItemId = $"C-{i}", Status = TestStatus.Pass } },
            });
        })));
        Assert.True(store.ListRuns().Count >= 8);
    }

    [Fact]
    public void FileLogger_writes_concurrent_entries_and_flushes_on_dispose()
    {
        var logDir = Path.Combine(_tempDir, "logs");
        var now = new DateTime(2026, 11, 14, 12, 0, 0);
        using (var logger = new FileLogger(logDir))
        {
            Parallel.For(0, 200, i =>
                logger.Write(new LogEntry(now, $"ITEM-{i}", "INFO", $"msg-{i}")));
            logger.Flush();

            for (var i = 0; i < 10; i++)
                logger.Write(new LogEntry(now, $"TAIL-{i}", "INFO", $"tail-{i}"));
        }

        var logFile = Path.Combine(logDir, "20261114.log");
        Assert.True(File.Exists(logFile));
        var lines = File.ReadAllLines(logFile, Encoding.UTF8);
        Assert.Equal(210, lines.Length);
    }

    [Fact]
    public void DbcFile_supports_utf8_gbk_extended_id_collision_and_multiplexed_signals()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var dbcText = """
            BO_ 512 StdFrame: 8 Vector__XXX
             SG_ TempSignal : 0|8@1+ (1,-40) [-40|215] "温度℃" Vector__XXX

            BO_ 2147484160 ExtFrame: 8 Vector__XXX
             SG_ MuxSel M : 0|8@1+ (1,0) [0|255] "" Vector__XXX
             SG_ AlwaysOn : 8|8@1+ (1,0) [0|255] "" Vector__XXX
             SG_ BranchZero m0 : 16|8@1+ (1,0) [0|255] "" Vector__XXX
             SG_ BranchOne m1 : 16|8@1+ (2,0) [0|510] "" Vector__XXX
            """;

        var utf8Path = Path.Combine(_tempDir, "utf8.dbc");
        File.WriteAllText(utf8Path, dbcText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var gbkPath = Path.Combine(_tempDir, "gbk.dbc");
        File.WriteAllBytes(gbkPath, Encoding.GetEncoding(936).GetBytes(dbcText));

        var utf8Dbc = DbcFile.Load(utf8Path);
        var gbkDbc = DbcFile.Load(gbkPath);

        Assert.Equal("温度℃", utf8Dbc.FindMessage(0x200, extended: false)!.Signals["TempSignal"].Unit);
        Assert.Equal("温度℃", gbkDbc.FindMessage(0x200, extended: false)!.Signals["TempSignal"].Unit);

        var std = utf8Dbc.FindMessage(0x200, extended: false);
        var ext = utf8Dbc.FindMessage(0x200, extended: true);
        Assert.NotNull(std);
        Assert.NotNull(ext);
        Assert.Equal("StdFrame", std!.Name);
        Assert.Equal("ExtFrame", ext!.Name);

        var mux0Data = new byte[] { 0x00, 0x0A, 0x15, 0, 0, 0, 0, 0 };
        var active0 = ext.DecodeActive(mux0Data);
        Assert.True(active0.ContainsKey("MuxSel"));
        Assert.True(active0.ContainsKey("AlwaysOn"));
        Assert.True(active0.ContainsKey("BranchZero"));
        Assert.False(active0.ContainsKey("BranchOne"));
        Assert.Equal(21.0, active0["BranchZero"]);
        Assert.False(ext.TryDecodeSignal("BranchOne", mux0Data, out _));

        var mux1Data = new byte[] { 0x01, 0x0A, 0x15, 0, 0, 0, 0, 0 };
        var active1 = ext.DecodeActive(mux1Data);
        Assert.False(active1.ContainsKey("BranchZero"));
        Assert.Equal(42.0, active1["BranchOne"]);
    }

    private sealed class FailOnSecondSendCanAdapter : ICanAdapter
    {
        private int _sent;
        public string Name => "Mock";
        public bool IsOpen { get; private set; }
#pragma warning disable CS0067
        public event Action<CanFrame>? FrameReceived;
#pragma warning restore CS0067
        public void Open(CanBusConfig config) => IsOpen = true;
        public void Close() => IsOpen = false;
        public void Dispose() => Close();

        public void Send(CanFrame frame)
        {
            if (Interlocked.Increment(ref _sent) >= 2)
                throw new IOException("CAN adapter unplugged");
        }
    }

    [Fact]
    public async Task ScriptCanBus_raises_CyclicError_on_send_failure()
    {
        using var bus = new ScriptCanBus(_ => (new FailOnSecondSendCanAdapter(), new CanBusConfig()));
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.CyclicError += msg => tcs.TrySetResult(msg);

        bus.StartCyclic(1, new CanFrame(0x123, new byte[] { 1, 2, 3, 4 }), 15);
        var error = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Contains("CAN1 cyclic message 0x123 stopped", error);
        Assert.Contains("unplugged", bus.LastCyclicError);
    }

    [Fact]
    public void CycleSummary_counts_warn_and_skip_without_corrupting_fail_or_pass()
    {
        var passWithWarn = new CycleSummary { PassSteps = 2, WarnSteps = 1, SkipSteps = 1, FailSteps = 0, NotExecutedSteps = 0 };
        Assert.Equal("PASS", passWithWarn.Overall);

        var partialWithWarn = new CycleSummary { PassSteps = 2, WarnSteps = 1, SkipSteps = 1, FailSteps = 0, NotExecutedSteps = 1 };
        Assert.Equal("PARTIAL", partialWithWarn.Overall);

        var warnOnly = new CycleSummary { PassSteps = 0, WarnSteps = 2, FailSteps = 0 };
        Assert.Equal("WARN", warnOnly.Overall);

        var failed = new CycleSummary { PassSteps = 5, WarnSteps = 1, FailSteps = 1 };
        Assert.Equal("FAIL", failed.Overall);
    }

    [Fact]
    public void ExcelScriptLoader_BuildStep_from_ScriptDocument_matches_file_based_BuildStep()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var profiles = new[] { profile };
        var path = Path.Combine(_tempDir, "template.xlsx");
        ScriptTemplateWriter.Write(profile, TestKind.EE, path);

        var doc = ScriptDocument.Load(path);
        var step = doc.Sheets
            .Where(s => s.IsStepSheet)
            .SelectMany(s =>
            {
                var fnIdx = s.ColumnIndex("Function");
                var typeIdx = s.ColumnIndex("Type");
                var cmdIdx = s.ColumnIndex("Command");
                return s.Rows
                    .Where(r => r.Count > Math.Max(typeIdx, cmdIdx) && r[typeIdx] is ScriptFormat.TypeUds or ScriptFormat.TypeUdsF or ScriptFormat.TypeUdsS)
                    .Select(r => new ScriptStep(fnIdx >= 0 ? r[fnIdx] : "", r[typeIdx], r[cmdIdx]));
            })
            .First();

        var fromFile = ExcelScriptLoader.BuildStep(path, profiles, profile, step);
        var fromDoc = ExcelScriptLoader.BuildStep(doc, profiles, profile, step);

        Assert.Equal(fromFile.Executor, fromDoc.Executor);
        Assert.Equal(fromFile.TimeoutMs, fromDoc.TimeoutMs);
        Assert.Equal(fromFile.Params.ToJsonString(), fromDoc.Params.ToJsonString());
    }

    [Fact]
    public void TestProject_Clone_creates_isolated_deep_copy()
    {
        var original = new TestProject
        {
            ProductId = ProfileFactory.Core8M,
            Operator = "alice",
            UseSimulation = false,
            MasterFile = { ["F180"] = "ORIG" },
            AllowedDtcs = { "0x112233" },
            SelectedItems = { "EE-01" },
            ParamOverrides = { ["EE-01"] = new JsonObject { ["timeout"] = 500 } },
        };
        original.EnsureStations();
        original.Stations[0].EcuIp = "192.168.1.10";
        original.Instruments.PowerSupplyAddress = "10.0.0.1:5025";
        original.Tooling.CanAdapter = ToolingConfig.Pcan;

        var copy = original.Clone();

        original.Operator = "bob";
        original.Stations[0].Enabled = false;
        original.Stations[0].EcuIp = "192.168.1.99";
        original.Instruments.PowerSupplyAddress = "10.0.0.2:5025";
        original.Tooling.CanAdapter = ToolingConfig.FkVci;
        original.MasterFile["F180"] = "CHANGED";
        original.AllowedDtcs.Add("0x445566");
        original.SelectedItems.Clear();
        original.ParamOverrides["EE-01"]!["timeout"] = 9999;

        Assert.Equal("alice", copy.Operator);
        Assert.True(copy.Stations[0].Enabled);
        Assert.Equal("192.168.1.10", copy.Stations[0].EcuIp);
        Assert.Equal("10.0.0.1:5025", copy.Instruments.PowerSupplyAddress);
        Assert.Equal(ToolingConfig.Pcan, copy.Tooling.CanAdapter);
        Assert.Equal("ORIG", copy.MasterFile["F180"]);
        Assert.Single(copy.AllowedDtcs);
        Assert.Equal(new[] { "EE-01" }, copy.SelectedItems);
        Assert.Equal(500, copy.ParamOverrides["EE-01"]!["timeout"]!.GetValue<int>());
    }

    [Fact]
    public void ReportService_Export_renders_cjk_pdf_and_xlsx_repeatedly()
    {
        var run = new RunRecord
        {
            ProductId = ProfileFactory.Core8M,
            ProductName = "M57 8M 核心板",
            TestKind = "EE",
            Mis = "SN001",
            Operator = "测试员",
            Simulated = true,
            Results =
            {
                new TestResult
                {
                    ItemId = "EE-01",
                    Name = "电源稳定性测试_正常工况与边界压降验证模块_PhaseA",
                    Category = TestCategory.EE,
                    Group = "供电测试",
                    Status = TestStatus.Pass,
                    Message = "连续中文描述用于验证自动换行不逐字打断及字体缓存复用",
                    Section = "voltage",
                    Measurements = { Measurement.Number("主供电电压_正常输出", 12.1, "V", 11.0, 13.5) },
                },
            },
        };

        var dir1 = Path.Combine(_tempDir, "rep1");
        var dir2 = Path.Combine(_tempDir, "rep2");
        var files1 = ReportService.Export(run, dir1, pdf: true, excel: true);
        var files2 = ReportService.Export(run, dir2, pdf: true, excel: true);

        Assert.Equal(2, files1.Count);
        Assert.Equal(2, files2.Count);
        Assert.All(files1.Concat(files2), f =>
        {
            Assert.True(File.Exists(f));
            Assert.True(new FileInfo(f).Length > 0);
        });
    }

    [Fact]
    public void TestResult_SummarizeValue_handles_pass_fail_warn_dtc_and_ranges()
    {
        var voltages = new TestResult
        {
            Status = TestStatus.Pass,
            Measurements =
            {
                Measurement.Number("VDD_0V8", 0.80, "V", 0.75, 0.85),
                Measurement.Number("VDD_3V3", 3.31, "V", 3.15, 3.45),
                Measurement.Number("KL30", 12.1, "V", 11.0, 13.5),
            },
        };
        Assert.Equal("0.8~12.1V", voltages.SummarizeValue());

        var voltageFail = new TestResult
        {
            Status = TestStatus.Fail,
            Measurements =
            {
                Measurement.Number("VDD_0V8", 0.80, "V", 0.75, 0.85),
                Measurement.Number("DVDD_3V3", 3.92, "V", 3.15, 3.45),
            },
        };
        Assert.Equal("3V3:3.92V", voltageFail.SummarizeValue());

        var versionWarn = new TestResult
        {
            Status = TestStatus.Warn,
            Measurements =
            {
                Measurement.Text("F180 Boot Version", "0126120001P", "Master File is unconfigured", pass: null),
                Measurement.Text("F189 App Version", "0126120002P", "Master File is unconfigured", pass: null),
            },
        };
        Assert.Equal("2 Unconfigured", versionWarn.SummarizeValue());

        var dtc = new TestResult
        {
            Status = TestStatus.Pass,
            Measurements =
            {
                Measurement.Text("Clear DTCs (14 FF FF FF)", "54", pass: true),
                Measurement.Text("DTC Count", "0", expected: "0", pass: true),
            },
        };
        Assert.Equal("0 DTC", dtc.SummarizeValue());

        var fault = new TestResult
        {
            Status = TestStatus.Pass,
            Measurements =
            {
                Measurement.Text("StartRoutine 0x0514", "10", pass: true),
                Measurement.Text("Fault Count", "0", expected: "0", pass: true),
            },
        };
        Assert.Equal("0 Faults", fault.SummarizeValue());

        var unlocked = new TestResult
        {
            Status = TestStatus.Pass,
            Measurements =
            {
                Measurement.Text("Extended Session (10 03)", "OK", pass: true),
                Measurement.Text("Security Access Level 1 (27 01/02)", "Unlocked", pass: true),
            },
        };
        Assert.Equal("Unlocked", unlocked.SummarizeValue());

        var notRun = new TestResult { Status = TestStatus.NotRun, DurationMs = 500 };
        Assert.Equal("", notRun.SummarizeValue());
    }

    [Fact]
    public void Measurement_environmental_and_cooling_telemetry_bounds_evaluate_correctly()
    {
        var chamberTemp = Measurement.Number("ChamberTemp", 40.0, "℃", -40.0, 85.0);
        var humidity = Measurement.Number("Humidity", 60.0, "%RH", 10.0, 95.0);
        var coolingTemp = Measurement.Number("CoolingTemp", 25.2, "℃", 5.0, 65.0);
        var coolingFlow = Measurement.Number("CoolingFlow", 8.5, "L/min", 3.0, 15.0);
        var coolingFlowLow = Measurement.Number("CoolingFlow", 1.2, "L/min", 3.0, 15.0);

        Assert.True(chamberTemp.Pass);
        Assert.True(humidity.Pass);
        Assert.True(coolingTemp.Pass);
        Assert.True(coolingFlow.Pass);
        Assert.False(coolingFlowLow.Pass);
        Assert.Equal("40", chamberTemp.Value);
        Assert.Equal("%RH", humidity.Unit);
        Assert.Equal("L/min", coolingFlow.Unit);
    }

    [Fact]
    public async Task ManualDebug_shared_bench_meter_and_uds_direct_requests_work_in_simulation()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE };

        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile, ownBench: true);

        var bench = new SharedBenchCoordinator(hub.PowerSupply, hub.CurrentMeter);
        Assert.NotNull(bench.CurrentMeter);
        Assert.Same(hub.CurrentMeter, bench.CurrentMeter);

        await hub.ConnectEcuAsync(profile, project);
        Assert.True(hub.EcuConnected);

        var observed = new List<RawExchange>();
        hub.UdsExchanged += observed.Add;

        var extSession = await hub.Uds!.RequestAsync(UdsClient.ParseHex("10 03"));
        Assert.Equal(0x50, extSession[0]);

        var readVer = await hub.Uds!.RequestAsync(UdsClient.ParseHex("22 F1 89"));
        Assert.Equal(0x62, readVer[0]);
        Assert.True(observed.Count >= 2);

        hub.Uds!.StartTesterPresent();
        await Task.Delay(50);
        hub.Uds!.StopTesterPresent();

        var canMsg = CanMessage.Parse("0x501:01 00 00 00 00 00 00 00");
        Assert.Equal(0x501u, canMsg.Id);
        Assert.Equal(8, canMsg.Data.Length);

        var bus = hub.RequireScriptCan(profile, project);
        bus.StartCyclic(1, new CanFrame(canMsg.Id, canMsg.Data, canMsg.Extended), 100);
        Assert.Equal(1, bus.CyclicCount);
        Assert.Equal(1, bus.StopCyclic(0));
    }

    [Fact]
    public void UtsBenchConfig_persists_with_project_supports_legacy_json_and_deep_clones()
    {
        var project = new TestProject
        {
            ProductId = ProfileFactory.Core8M,
            TestKind = TestKind.DV,
        };
        project.EnsureStations();
        project.Uts.PlatformType = "GWM V3.5";
        project.Uts.TestCaseName = "CEA2_CDCU_DV";
        project.Uts.DutInfos[0] = "SN_MOD1_001";
        project.Uts.DmmNplc = "10";
        project.Uts.OcpAmps = 12.5;
        project.Uts.FmFreqMHz = 101.7;
        project.Uts.FmDevKHz = 50.0;
        project.Uts.FmExternalSource = true;
        project.Uts.BackupBattVoltThresh1 = 5.45;
        project.Uts.TxIpEndP7[0] = "239";
        project.Uts.UdsChannels[0].ReqId = "731";
        project.Uts.StationBts[0].BtName = "M57_MOD1_BT";
        project.Uts.StationBts[2].BtMac1 = "11:22:33:44:55:66";

        var cloned = project.Clone();
        cloned.Uts.PlatformType = "GAC AVNT";
        cloned.Uts.StationBts[0].BtName = "MUTATED_BT";
        cloned.Uts.UdsChannels[0].ReqId = "799";
        Assert.Equal("GWM V3.5", project.Uts.PlatformType);
        Assert.Equal("M57_MOD1_BT", project.Uts.StationBts[0].BtName);
        Assert.Equal("731", project.Uts.UdsChannels[0].ReqId);
        Assert.Equal(6, cloned.Uts.StationBts.Count);
        Assert.Equal(3, cloned.Uts.UdsChannels.Count);

        var json = JsonSerializer.Serialize(project, ConfigStore.JsonOptions);
        var loaded = JsonSerializer.Deserialize<TestProject>(json, ConfigStore.JsonOptions)!;
        loaded.EnsureStations();
        Assert.Equal("GWM V3.5", loaded.Uts.PlatformType);
        Assert.Equal("10", loaded.Uts.DmmNplc);
        Assert.Equal(12.5, loaded.Uts.OcpAmps);
        Assert.Equal(101.7, loaded.Uts.FmFreqMHz);
        Assert.Equal(50.0, loaded.Uts.FmDevKHz);
        Assert.True(loaded.Uts.FmExternalSource);
        Assert.Equal(5.45, loaded.Uts.BackupBattVoltThresh1);
        Assert.Equal("239", loaded.Uts.TxIpEndP7[0]);
        Assert.Equal("731", loaded.Uts.UdsChannels[0].ReqId);
        Assert.Equal("11:22:33:44:55:66", loaded.Uts.StationBts[2].BtMac1);

        // 旧工程 JSON 不含 "uts" 字段时应自动补全默认值与 6 工位 BT / 3 通道 UDS 配置
        var legacy = JsonSerializer.Deserialize<TestProject>("{\"name\":\"Legacy\",\"productId\":\"8M_CORE\"}", ConfigStore.JsonOptions)!;
        legacy.EnsureStations();
        Assert.NotNull(legacy.Uts);
        Assert.Equal(6, legacy.Uts.StationBts.Count);
        Assert.Equal("Module 1", legacy.Uts.StationBts[0].Station);
        Assert.Equal("Module 6", legacy.Uts.StationBts[5].Station);
        Assert.Equal(6, legacy.Uts.DutInfos.Count);
        Assert.Equal(6, legacy.Uts.TxIpEndP7.Count);
        Assert.Equal(3, legacy.Uts.UdsChannels.Count);
        Assert.Equal("721", legacy.Uts.UdsChannels[0].ReqId);
        Assert.Equal("CAN FD+BRS", legacy.Uts.UdsChannels[0].UdsType);
        Assert.Equal("CEA2_CDCU_DV", loaded.Uts.TestCaseName);
        Assert.Equal("SN_MOD1_001", loaded.Uts.DutInfos[0]);
    }

    [Fact]
    public async Task Station_can_pause_for_debug_without_blocking_other_stations_and_resume()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "m57_pause_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var profile = ProfileFactory.Create(ProfileFactory.Core8M);
            var project = new TestProject
            {
                ProductId = profile.Id,
                TestKind = TestKind.DV,
                UseSimulation = true,
                ReportDirectory = Path.Combine(tempDir, "reports"),
            };
            project.EnsureStations();
            for (var i = 0; i < project.Stations.Count; i++)
                project.Stations[i].Enabled = i < 2;

            await using var manager = new StationManager(project.Stations);
            await manager.PrepareAsync(profile, project);
            foreach (var s in manager.Stations) s.Hub.SimEcu!.BootDelaySeconds = 0.2;

            var items = profile.DvSequence.Select(id => profile.FindItem(id)!).ToList();
            var station0FirstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var station1StepsDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var station1Steps = 0;
            var publishedStations = 0;

            manager.ItemFinished += (idx, _, _) =>
            {
                if (idx == 0) station0FirstDone.TrySetResult();
                if (idx == 1 && Interlocked.Increment(ref station1Steps) >= items.Count)
                    station1StepsDone.TrySetResult();
            };
            manager.StationFinished += (_, _) => Interlocked.Increment(ref publishedStations);

            var runTask = manager.RunDvAsync(profile, project, items);

            // 等 Station 0 跑完第一步后单独暂停 Station 0 进入 Debug
            await station0FirstDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var paused = await manager.PauseStationForDebugAsync(0);
            Assert.True(paused);
            Assert.True(manager.IsStationPaused(0));

            // Station 1 必须能独自跑完整个并行序列（含 CurrentSweep），不被暂停中的 Station 0 卡住。
            // 最终工位结果要等共享收尾后才发布，所以这里还不能出现 StationFinished。
            await station1StepsDone.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(manager.IsStationPaused(0));
            Assert.Equal(0, Volatile.Read(ref publishedStations));

            // 在 Station 0 暂停状态下通过 DebugLock 安全连接并执行单步调试（温度或 DTC 检查）
            var didItem = profile.FindItem("DV-TEMP-01")!.Clone();
            var st0 = manager.GetStation(0)!;
            var debugRes = await st0.Engine.RunUnderDebugLockAsync(async () =>
            {
                if (!st0.Hub.EcuConnected)
                    await st0.Hub.ConnectEcuAsync(profile, project);
                return await ScriptDebugRunner.RunAsync(st0.Hub, st0.Engine.Registry, profile, project, didItem);
            });
            Assert.True(debugRes.Status == TestStatus.Pass, $"Debug step status={debugRes.Status}, msg={debugRes.Message}");

            // 恢复 Station 0 后整批任务应顺利完成且两个工位均为 PASS
            manager.ResumeStationFromDebug(0);
            var runs = await runTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(2, runs.Count);
            Assert.All(runs, r => Assert.Equal("PASS", r.Overall));
            Assert.Equal(2, Volatile.Read(ref publishedStations));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void PowerCycleLoader_supports_two_vbat_columns_blank_minute_subcycle_blocks_and_footer_dot()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "m57_pwr_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1) 2-VBAT 布局（类似 5P-HT.xlsx / VTC.xlsx）+ Minute 留空仅填 Hour
            var twoVbatPath = Path.Combine(tempDir, "TwoVbat.xlsx");
            using (var wb = new XLWorkbook())
            {
                var ws = wb.AddWorksheet("电源");
                var h1 = new[] { "Cycle", "Cycle No.", "Step", "Voltage", "ACC", "IG1", "VBAT1", "VBAT2", "Work", "Time", "", "CurrentQ_Relay", "Interval Time(s)", "Wait(s)" };
                for (var c = 0; c < h1.Length; c++) ws.Cell(1, c + 1).Value = h1[c];
                ws.Range(1, 10, 1, 11).Merge();
                ws.Cell(2, 10).Value = "Hour";
                ws.Cell(2, 11).Value = "Minute";
                ws.Cell(3, 1).Value = 1; ws.Cell(3, 2).Value = 5; ws.Cell(3, 3).Value = "1.1"; ws.Cell(3, 4).Value = 14;
                ws.Cell(3, 5).Value = "OFF"; ws.Cell(3, 6).Value = "OFF"; ws.Cell(3, 7).Value = "ON"; ws.Cell(3, 8).Value = "ON"; ws.Cell(3, 9).Value = "ON";
                ws.Cell(3, 10).Value = 2; ws.Cell(3, 11).Value = ""; // Hour=2, Minute empty
                ws.Cell(4, 3).Value = "1.2"; ws.Cell(4, 4).Value = 0;
                ws.Cell(4, 5).Value = "OFF"; ws.Cell(4, 6).Value = "OFF"; ws.Cell(4, 7).Value = "OFF"; ws.Cell(4, 8).Value = "OFF"; ws.Cell(4, 9).Value = "OFF";
                ws.Cell(4, 10).Value = 0; ws.Cell(4, 11).Value = 3;
                ws.Cell(6, 2).Value = "·";
                wb.SaveAs(twoVbatPath);
            }
            var twoPlan = PowerCycleLoader.Load(twoVbatPath);
            Assert.Equal(5, twoPlan.TableRounds);
            var twoPhases = twoPlan.PhasesPerRound();
            Assert.Equal(2, twoPhases.Count);
            Assert.Equal(TimeSpan.FromHours(2), twoPhases[0].Dwell);
            Assert.False(twoPhases[0].Lines["VBAT3"]);
            Assert.False(twoPhases[0].Lines["VBAT4"]);

            // 2) 多子循环块 Cycle No. 合并在同一个 Cycle=1 内（类似 HTD.xlsx / MNOT.xlsx）+ 尾行 "·"
            var multiRatePath = Path.Combine(tempDir, "MultiRate.xlsx");
            using (var wb = new XLWorkbook())
            {
                var ws = wb.AddWorksheet("电源");
                var h1 = new[] { "Cycle", "Cycle No.", "Step", "Voltage", "ACC", "IG1", "VBAT1", "VBAT2", "VBAT3", "VBAT4", "Work", "Time", "" };
                for (var c = 0; c < h1.Length; c++) ws.Cell(1, c + 1).Value = h1[c];
                ws.Range(1, 12, 1, 13).Merge();
                ws.Cell(2, 12).Value = "Hour";
                ws.Cell(2, 13).Value = "Minute";
                void WritePhase(int r, string step, double v, string work, int h, double m)
                {
                    ws.Cell(r, 3).Value = step; ws.Cell(r, 4).Value = v;
                    ws.Cell(r, 5).Value = "OFF"; ws.Cell(r, 6).Value = "OFF";
                    ws.Cell(r, 7).Value = "ON"; ws.Cell(r, 8).Value = "ON"; ws.Cell(r, 9).Value = "ON"; ws.Cell(r, 10).Value = "ON";
                    ws.Cell(r, 11).Value = work; ws.Cell(r, 12).Value = h; ws.Cell(r, 13).Value = m;
                }
                ws.Cell(3, 1).Value = 1; ws.Cell(3, 2).Value = 1; WritePhase(3, "1.1", 12, "OFF", 0, 5);
                ws.Cell(4, 2).Value = 3; WritePhase(4, "1.2", 14.8, "ON", 0, 10);
                WritePhase(5, "1.3", 12, "OFF", 0, 5);
                ws.Cell(6, 2).Value = 2; WritePhase(6, "1.4", 16.3, "ON", 0, 2);
                ws.Cell(8, 16).Value = "·";
                wb.SaveAs(multiRatePath);
            }
            var mrPlan = PowerCycleLoader.Load(multiRatePath);
            Assert.Equal(3, mrPlan.Groups.Count);
            Assert.Equal(1, mrPlan.TableRounds);
            Assert.Equal(new[] { "1.1", "1.2", "1.3", "1.4" }, mrPlan.AllPhases.Select(p => p.Step));
            // 1*1 + 3*2 + 2*1 = 9 phases expanded per round
            Assert.Equal(9, mrPlan.PhasesPerRound().Count);
        }
        finally { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task CycleRunner_respects_start_round_to_resume_multi_cycle_power_script()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "m57_startrnd_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var cyclePath = Path.Combine(tempDir, "Cycle3.xlsx");
            using (var wb = new XLWorkbook())
            {
                var ws = wb.AddWorksheet("电源");
                var h1 = new[] { "Cycle", "Cycle No.", "Step", "Voltage", "ACC", "IG1", "VBAT1", "VBAT2", "VBAT3", "VBAT4", "Work", "Time", "" };
                for (var c = 0; c < h1.Length; c++) ws.Cell(1, c + 1).Value = h1[c];
                ws.Range(1, 12, 1, 13).Merge();
                ws.Cell(2, 12).Value = "Hour"; ws.Cell(2, 13).Value = "Minute";
                ws.Cell(3, 1).Value = 1; ws.Cell(3, 2).Value = 3; ws.Cell(3, 3).Value = "1.1"; ws.Cell(3, 4).Value = 13.5;
                ws.Cell(3, 5).Value = "OFF"; ws.Cell(3, 6).Value = "OFF";
                ws.Cell(3, 7).Value = "ON"; ws.Cell(3, 8).Value = "ON"; ws.Cell(3, 9).Value = "ON"; ws.Cell(3, 10).Value = "ON";
                ws.Cell(3, 11).Value = "ON"; ws.Cell(3, 12).Value = 0; ws.Cell(3, 13).Value = 0.05;
                wb.SaveAs(cyclePath);
            }

            var plan = PowerCycleLoader.Load(cyclePath);
            var profile = ProfileFactory.CreateL243();
            var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true };
            var bench = BenchConfig.CreateTemplate();
            var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" }, Bench = bench };
            await hub.StartSimulationAsync(profile, ownBench: false, unitIndex: 0);
            try
            {
                var seq = new CycleSequences
                {
                    Steps = new List<CyclePlanStep>
                    {
                        new(CycleStage.Work, new TestItemDefinition { Id = "W1", Name = "Wait_10ms", Executor = ScriptFormat.WaitExecutor, Params = new JsonObject { ["seconds"] = 0.01 } })
                    }
                };
                var scriptDummy = Path.Combine(tempDir, "seq.xlsx");
                File.WriteAllBytes(scriptDummy, Array.Empty<byte>());
                var runner = new CycleRunner(profile, project, null, new SimulatedRelayBoard());
                var options = new CycleOptions
                {
                    Rounds = 3,
                    StartRound = 2,
                    TimeScale = 10,
                    DefaultIntervalSec = 0.01,
                    LogRoot = Path.Combine(tempDir, "TestLog"),
                    SequencePath = scriptDummy,
                    CyclePath = cyclePath,
                    SystemVersion = "Test",
                };
                var summary = await runner.RunAsync(plan, seq, new[] { new CycleStation(0, "DUT1", hub) }, options);
                Assert.Equal(2, summary.RoundsPlanned);
                Assert.Equal(2, summary.RoundsCompleted);
                Assert.Equal(new[] { 2, 3 }, summary.Phases.Select(p => p.Round));
            }
            finally
            {
                await hub.DisposeAsync();
            }
        }
        finally { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Original_workbook_with_empty_test_group_loads_unchecked_step_sheets_for_debug()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "m57_emptygrp_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var path = Path.Combine(tempDir, "debug_empty.xlsx");
            using (var wb = new XLWorkbook())
            {
                var tg = wb.AddWorksheet("TestGroup");
                tg.Cell(1, 1).Value = "Part Group"; tg.Cell(1, 2).Value = "Sequence"; tg.Cell(1, 3).Value = "TEST?";
                var diag = wb.AddWorksheet("CAN-Diag");
                diag.Cell(1, 1).Value = "CAN Message"; diag.Cell(1, 2).Value = "Command"; diag.Cell(1, 3).Value = "Respond";
                var step = wb.AddWorksheet("Initial");
                step.Cell(1, 1).Value = "Function"; step.Cell(1, 2).Value = "Type"; step.Cell(1, 3).Value = "CAN Message";
                step.Cell(2, 1).Value = "Initial"; step.Cell(2, 2).Value = "Wait"; step.Cell(2, 3).Value = "Wait_10";
                wb.SaveAs(path);
            }
            var loaded = ExcelScriptLoader.Load(path, new[] { ProfileFactory.CreateL243() }, BenchConfig.CreateTemplate());
            Assert.True(loaded.IsOriginalWorkbook);
            Assert.Contains("Initial", loaded.Groups);
            var item = Assert.Single(loaded.Items);
            Assert.False(item.DefaultSelected);
        }
        finally { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Script_switching_across_core8m_and_l243_workbooks_succeeds_and_power_file_throws_ScriptFormatException()
    {
        var profiles = new[]
        {
            ProfileFactory.Create(ProfileFactory.Core8M),
            ProfileFactory.Create(ProfileFactory.M57H),
            ProfileFactory.CreateL243(),
        };
        var bench = BenchConfig.CreateTemplate();
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var seqDir = Path.Combine(repoRoot, "src", "M57.App", "scripts", "Test Sequence");
        var pwrDir = Path.Combine(repoRoot, "src", "M57.App", "scripts", "Test Power");
        var tempDir = Path.Combine(Path.GetTempPath(), "m57_seqswitch_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var generatedDv = Path.Combine(tempDir, ScriptTemplateWriter.DefaultFileName(profiles[0], TestKind.DV));
            ScriptTemplateWriter.Write(profiles[0], TestKind.DV, generatedDv);

            var candidateSeqs = new[]
            {
                generatedDv,
                Path.Combine(seqDir, "debug (3).xlsx"),
                Path.Combine(seqDir, "SGM8397-PreDV2-SequenceV3.5.xlsx"),
                generatedDv,
            };
            foreach (var path in candidateSeqs)
            {
                Assert.True(File.Exists(path), $"Expected script at {path}");
                var loaded = ExcelScriptLoader.Load(path, profiles, bench);
                Assert.NotEmpty(loaded.Groups);
            }

            // 全部 Test Sequence/*.xlsx 与 Test Power/*.xlsx 分别通过对应解析器
            foreach (var path in Directory.EnumerateFiles(seqDir, "*.xlsx"))
            {
                var loaded = ExcelScriptLoader.Load(path, profiles, bench);
                Assert.NotEmpty(loaded.Groups);
            }
            foreach (var path in Directory.EnumerateFiles(pwrDir, "*.xlsx"))
            {
                var plan = PowerCycleLoader.Load(path);
                Assert.NotEmpty(plan.AllPhases);
                Assert.Throws<ScriptFormatException>(() => ExcelScriptLoader.Load(path, profiles, bench));
            }
        }
        finally { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task L243_DebugTemplate_AutoTest_loads_cleanly_and_passes_simulation_cycle()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var seqDir = Path.Combine(repoRoot, "src", "M57.App", "scripts", "Test Sequence");
        var pwrDir = Path.Combine(repoRoot, "src", "M57.App", "scripts", "Test Power");
        var benchPath = Path.Combine(repoRoot, "src", "M57.App", "bench", "L243.bench.json");
        var autoSeqPath = Path.Combine(seqDir, "L243-DebugTemplate-AutoTest.xlsx");
        var debugTemplatePath = Path.Combine(seqDir, "debug (3).xlsx");
        var powerPath = Path.Combine(pwrDir, "5P-8397.xlsx");

        var profile = ProfileFactory.CreateL243();
        var profiles = new[] { profile };
        var bench = BenchConfig.LoadOrCreate(benchPath);

        // 1. debug (3).xlsx 模板 TestGroup 为空，默认无勾选步骤
        var templateScript = ExcelScriptLoader.Load(debugTemplatePath, profiles, bench);
        Assert.DoesNotContain(templateScript.Items, i => i.DefaultSelected);

        // 2. 基于 debug (3).xlsx 制作的可执行脚本零警告、零阻塞且全选启用
        var loaded = ExcelScriptLoader.Load(autoSeqPath, profiles, bench);
        Assert.True(loaded.IsOriginalWorkbook);
        Assert.Empty(loaded.Warnings);
        Assert.Equal(5, loaded.Groups.Count);
        Assert.Equal(45, loaded.Items.Count);
        Assert.All(loaded.Items, i => Assert.True(i.DefaultSelected));
        Assert.DoesNotContain(loaded.Items, i => i.Executor == ScriptFormat.UnavailableExecutor);

        // 3. 在仿真模式下与电源脚本联跑 1 轮应完整 PASS
        var selected = loaded.Items.Where(i => i.DefaultSelected).ToList();
        var sequences = CycleSequences.Build(loaded, selected, "Initial", "Sleep");
        Assert.True(sequences.Executable(CycleStage.Prepare).Count > 0);
        Assert.True(sequences.Executable(CycleStage.Work).Count > 0);
        Assert.True(sequences.Executable(CycleStage.SleepEnter).Count > 0);

        var tempDir = Path.Combine(Path.GetTempPath(), "m57_debugtpl_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.DV, UseSimulation = true };
            var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" }, Bench = bench };
            await hub.StartSimulationAsync(profile, ownBench: false, unitIndex: 0);
            try
            {
                var plan = PowerCycleLoader.Load(powerPath);
                var runner = new CycleRunner(profile, project, null, new SimulatedRelayBoard());
                var options = new CycleOptions
                {
                    Rounds = 1,
                    StartRound = 1,
                    TimeScale = 10000,
                    DefaultIntervalSec = 0.01,
                    LogRoot = Path.Combine(tempDir, "TestLog"),
                    SequencePath = autoSeqPath,
                    CyclePath = powerPath,
                    SystemVersion = "Test",
                };
                var summary = await runner.RunAsync(plan, sequences, new[] { new CycleStation(0, "DUT1", hub) }, options);
                Assert.False(summary.Aborted);
                Assert.Equal("PASS", summary.Overall);
                Assert.True(summary.PassSteps > 0);
                Assert.Equal(0, summary.FailSteps);
                Assert.Equal(0, summary.NotExecutedSteps);
            }
            finally
            {
                await hub.DisposeAsync();
            }
        }
        finally { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void PowerCyclePhase_enabled_flag_filters_PhasesPerRound_and_RoundDwell()
    {
        var p1 = new PowerCyclePhase { Row = 3, Cycle = "1", Step = "1.1", Voltage = 13.5, Work = true, Dwell = TimeSpan.FromMinutes(10) };
        var p2 = new PowerCyclePhase { Row = 4, Cycle = "1", Step = "1.2", Voltage = 12.0, Work = false, Dwell = TimeSpan.FromMinutes(3) };
        var plan = new PowerCyclePlan();
        var grp = new PowerCycleGroup { Id = "1", Repeat = 1 };
        grp.Phases.Add(p1);
        grp.Phases.Add(p2);
        plan.Groups.Add(grp);

        Assert.Equal(2, plan.PhasesPerRound().Count);
        Assert.Equal(TimeSpan.FromMinutes(13), plan.RoundDwell);

        p2.Enabled = false;
        Assert.Single(plan.PhasesPerRound());
        Assert.Equal("1.1", plan.PhasesPerRound()[0].Step);
        Assert.Equal(TimeSpan.FromMinutes(10), plan.RoundDwell);
    }

    [Fact]
    public async Task SimulatedBench_MeasureOutputCurrentAmpsAsync_reads_active_and_off_current()
    {
        var profile = ProfileFactory.CreateL243();
        var ecu = new M57.Core.Simulation.SimulatedEcu(profile);
        var bench = new M57.Core.Simulation.SharedSimulatedBench();
        bench.SetUnits(new[] { ecu });
        await bench.SetVoltageAsync(13.8);
        await bench.SetOutputAsync(true);
        var activeAmps = await ((M57.Core.Comm.Instruments.IPowerSupply)bench).MeasureOutputCurrentAmpsAsync();
        Assert.NotNull(activeAmps);
        Assert.True(activeAmps > 0.1, $"Expected positive current when PSU ON, got {activeAmps}");

        await bench.SetOutputAsync(false);
        var offAmps = await ((M57.Core.Comm.Instruments.IPowerSupply)bench).MeasureOutputCurrentAmpsAsync();
        Assert.Equal(0.0, offAmps);

        // 0 V 相（休眠等电源输出为 0V）下即使 Powered=true，也不应估算成 23.4A
        await bench.SetOutputAsync(true);
        await bench.SetVoltageAsync(0.0);
        var zeroVoltAmps = await ((M57.Core.Comm.Instruments.IPowerSupply)bench).MeasureOutputCurrentAmpsAsync();
        Assert.Equal(0.0, zeroVoltAmps);

        var singleBench = new M57.Core.Simulation.SimulatedBench(new M57.Core.Simulation.SimulatedEcu(profile));
        await singleBench.SetOutputAsync(true);
        await singleBench.SetVoltageAsync(0.0);
        Assert.Equal(0.0, await ((M57.Core.Comm.Instruments.IPowerSupply)singleBench).MeasureOutputCurrentAmpsAsync());
    }
}
