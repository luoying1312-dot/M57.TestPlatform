using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using M57.Core.Bench;
using M57.Core.Comm.Can;
using M57.Core.Cycle;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Tests;

/// <summary>
/// 验证 <c>samples\Testdata</c> 模板数据落盘（Info/Fail/Data/CANLOG/CANUDSIDC_LOG/TDMS_Data）
/// 以及原始工作簿按 <c>TestGroup</c> 顺序和原表列保留规则。
/// </summary>
public sealed class TemplateDataAndManualScriptTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "m57-template-" + Guid.NewGuid().ToString("N"));
    private readonly List<ProductProfile> _profiles = new()
    {
        ProfileFactory.Create(ProfileFactory.Core8M),
        ProfileFactory.Create(ProfileFactory.M57H),
        ProfileFactory.CreateL243(),
    };
    private readonly List<DeviceHub> _hubs = new();

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var hub in _hubs) await hub.DisposeAsync();
        try { Directory.Delete(_tempDir, true); } catch (IOException) { }
    }

    private ProductProfile L243 => _profiles[2];

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "M57TestPlatform.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private static void Rows(IXLWorksheet ws, params string[][] rows)
    {
        for (var r = 0; r < rows.Length; r++)
        {
            for (var c = 0; c < rows[r].Length; c++)
            {
                var text = rows[r][c];
                if (text.Length == 0) continue;
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
                    && n.ToString("R", CultureInfo.InvariantCulture) == text)
                    ws.Cell(r + 1, c + 1).Value = n;
                else
                    ws.Cell(r + 1, c + 1).SetValue(text);
            }
        }
    }

    private static readonly string[] StepHeader =
        { "Function", "Type", "CAN Message", "Limit(Min.)", "Limit(Max.)", "Unit", "TestGroup" };

    private string CreateOriginalWorkbook()
    {
        var path = Path.Combine(_tempDir, $"seq-{Guid.NewGuid():N}.xlsx");
        using var wb = new XLWorkbook();
        Rows(wb.AddWorksheet("TestGroup"),
            new[] { "Part Group", "Sequence", "TEST?" },
            new[] { "G1", "P", "√" },
            new[] { "G2", "P", "√" },
            new[] { "Off", "P", "" });
        Rows(wb.AddWorksheet("CAN-Diag"),
            new[] { "PayloadRateON", "0x120: 01 00 00 00 00 00 00 00", "0x240" },
            new[] { "Request_RTC", "31 01 03 32 03 FD 18 ", "71 01 03 32 " },
            new[] { "Read_RTC", "31 03 03 32 ", "71 03 03 32 01 FD 18" },
            new[] { "S32GWakeUP", "0x112: 55 00 00 00 00 00 00 00", "0x240" });
        Rows(wb.AddWorksheet("G1"), StepHeader,
            new[] { "S32G", "CANFDB1", "PayloadRateON" },
            new[] { "S32G", "Wait", "Wait_1" });
        Rows(wb.AddWorksheet("G2"), StepHeader,
            new[] { "Power", "UDS2", "Request_RTC" },
            new[] { "Power", "UDS2_Jugde_S", "Read_RTC" },
            new[] { "Power", "CAN_CycOff" });
        Rows(wb.AddWorksheet("Off"), StepHeader,
            new[] { "Off", "Wait", "Wait_1" });
        Rows(wb.AddWorksheet("Initial"), StepHeader.Take(6).ToArray(),
            new[] { "Initial", "CAN1_Cyc1", "S32GWakeUP" });
        Rows(wb.AddWorksheet("CAN_Jugde_S"),
            new[] { "CAN Message", "CAN DATA", "Expected Result", "TestGroup" },
            new[] { "Read_RTC", "Byte;4,1", "01" });
        Rows(wb.AddWorksheet("Instruction"),
            new[] { "Type", "Command", "Response", "说明" });
        wb.SaveAs(path);
        return path;
    }

    private string CreateCycleTable(int cycleNo, params (string Step, double Volt, string Work, double Minutes, string Wait)[] phases)
    {
        var path = Path.Combine(_tempDir, $"cycle-{Guid.NewGuid():N}.xlsx");
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("电源");
        var header = new[] { "Cycle", "Cycle No.", "Step", "Voltage", "ACC", "IG1", "VBAT1", "VBAT2", "VBAT3", "VBAT4", "Work", " Time", "", "CurrentQ_Relay", "Interval Time(s)", "Wait(s)" };
        for (var c = 0; c < header.Length; c++)
            if (header[c].Length > 0) ws.Cell(1, c + 1).SetValue(header[c]);
        ws.Cell(2, 12).SetValue("Hour");
        ws.Cell(2, 13).SetValue("Minute");
        ws.Range(1, 12, 1, 13).Merge();
        ws.Cell(3, 1).Value = 1;
        ws.Cell(3, 2).Value = cycleNo;
        for (var i = 0; i < phases.Length; i++)
        {
            var r = i + 3;
            var p = phases[i];
            ws.Cell(r, 3).SetValue(p.Step);
            ws.Cell(r, 4).Value = p.Volt;
            ws.Cell(r, 5).SetValue("ON");
            ws.Cell(r, 6).SetValue("ON");
            for (var c = 7; c <= 10; c++) ws.Cell(r, c).SetValue("ON");
            ws.Cell(r, 11).SetValue(p.Work);
            ws.Cell(r, 12).Value = 0;
            ws.Cell(r, 13).Value = p.Minutes;
            if (p.Wait.Length > 0) ws.Cell(r, 16).Value = double.Parse(p.Wait, CultureInfo.InvariantCulture);
        }
        wb.SaveAs(path);
        return path;
    }

    private BenchConfig CreateBench(bool configured)
    {
        var bench = BenchConfig.CreateTemplate();
        if (!configured) return bench;
        bench.UdsNodes["2"] = new UdsNodeConfig
        {
            Confirmed = true,
            CanChannel = 2,
            RequestId = 0x7A0,
            ResponseId = 0x7A8,
            TxDataLength = 8,
        };
        return bench;
    }

    private sealed class StubPowerSupply : M57.Core.Comm.Instruments.IPowerSupply
    {
        public string Name => "StubPSU";
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SetVoltageAsync(double volts, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetCurrentLimitAsync(double amps, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOutputAsync(bool on, CancellationToken ct = default) => Task.CompletedTask;
        public Task<(double Volts, double Amps)> MeasureAsync(CancellationToken ct = default) => Task.FromResult((12.0, 1.0));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Cycle_with_Template_format_writes_testdata_layout_canlog_udslog_and_tdms()
    {
        var bench = CreateBench(configured: true);
        var workbook = CreateOriginalWorkbook();
        var script = ExcelScriptLoader.Load(workbook, _profiles, bench);
        var cyclePath = CreateCycleTable(1, ("1.1", 12, "ON", 0.05, ""));
        var plan = PowerCycleLoader.Load(cyclePath);

        var stations = new List<CycleStation>();
        for (var i = 0; i < 2; i++)
        {
            var hub = new DeviceHub { Station = new StationConfig { Index = i, Name = $"Station {i + 1}" }, Bench = bench };
            await hub.StartSimulationAsync(L243, ownBench: false, unitIndex: i);
            _hubs.Add(hub);
            stations.Add(new CycleStation(i, i == 0 ? "DUT-A" : "DUT-B", hub));
        }

        var runner = new CycleRunner(L243, new TestProject(), new StubPowerSupply(), new SimulatedRelayBoard());
        var options = new CycleOptions
        {
            Rounds = 1,
            TimeScale = 20,
            DefaultIntervalSec = 1,
            LogRoot = Path.Combine(_tempDir, "TestData"),
            SequencePath = workbook,
            CyclePath = cyclePath,
            SystemVersion = "CCU_V1.7",
            TestName = "TemplateCase",
            SlotDuts = new[] { "DUT-A", "", "DUT-C", "", "", "" },
            Environment = () => new EnvironmentReading(26.5, 52.0, 21.4, 3.2),
        };

        var summary = await runner.RunAsync(plan, CycleSequences.Build(script, script.Items, "", ""), stations, options);
        var dir = summary.LogDirectory;
        var stamp = Path.GetFileName(dir);

        // 根目录：无 _Plan.txt，单下标 Module1_ / Module2_
        var rootFiles = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            new[] { $"{stamp}_Fail.csv", $"{stamp}_Info.txt", $"Module1_{stamp}_Data.csv", $"Module2_{stamp}_Data.csv" },
            rootFiles);
        Assert.False(File.Exists(Path.Combine(dir, $"{stamp}_Plan.txt")));

        // Info.txt：6 个 Module1_..Module6_、每阶段一条日志、Test Stop 无尾随 CRLF
        var infoRaw = FigKeyLog.Gbk.GetString(File.ReadAllBytes(Path.Combine(dir, $"{stamp}_Info.txt")));
        Assert.False(infoRaw.EndsWith("\r\n", StringComparison.Ordinal));
        var infoLines = infoRaw.Split("\r\n");
        Assert.Contains("Module1_DUT-A", infoLines);
        Assert.Contains("Module2_DUT-B", infoLines);
        Assert.Contains("Module3_DUT-C", infoLines);
        Assert.Contains("Module6_", infoLines);
        Assert.Matches(@"^Test Stop: \d{4}/\d{1,2}/\d{1,2} \d{2}:\d{2}:\d{2}$", infoLines[^1]);
        var phaseLines = infoLines.Where(l => l.Contains(",Step:1.1_1,", StringComparison.Ordinal)).ToList();
        Assert.Single(phaseLines);
        Assert.Contains("ACC ON/,CAN ON/,0.050min,Current Cyc:", phaseLines[0]);

        // Module1 Data.csv：含实时温度/湿度/水冷温度/水冷流量
        var dataLines = FigKeyLog.Gbk.GetString(File.ReadAllBytes(Path.Combine(dir, $"Module1_{stamp}_Data.csv"))).Split("\r\n");
        Assert.Equal(FigKeyLog.Header, dataLines[0]);
        var firstCells = dataLines[1].Split(',');
        Assert.Equal("26.5", firstCells[1]);
        Assert.Equal("52", firstCells[2]);
        Assert.Equal("21.4", firstCells[3]);
        Assert.Equal("3.2", firstCells[4]);
        Assert.Equal("Module1", firstCells[5]);
        Assert.Equal("DUT-A", firstCells[6]);

        // CANLOG：Module1 报文文件及 TX/RX 格式
        var canFiles = Directory.GetFiles(Path.Combine(dir, "CANLOG"));
        Assert.NotEmpty(canFiles);
        var canContent = FigKeyLog.Gbk.GetString(File.ReadAllBytes(canFiles[0]));
        Assert.Contains("   TX: 0x", canContent);

        // CANUDSIDC_LOG：LF 换行、尾随空格、8 字节单帧填充
        var udsFiles = Directory.GetFiles(Path.Combine(dir, "CANUDSIDC_LOG")).OrderBy(f => f, StringComparer.Ordinal).ToArray();
        Assert.Equal(2, udsFiles.Length);
        Assert.Contains("device9_channel0_IDC_LOGModule1_", Path.GetFileName(udsFiles[0]));
        var udsBytes = File.ReadAllBytes(udsFiles[0]);
        Assert.DoesNotContain((byte)'\r', udsBytes);
        var udsLines = Encoding.ASCII.GetString(udsBytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(udsLines);
        Assert.All(udsLines, line => Assert.EndsWith(" ", line));
        Assert.Contains(udsLines, line => line.Contains(" TX 0X7A0 8 ", StringComparison.Ordinal));
        Assert.Contains(udsLines, line => line.Contains(" RX 0X7A8 8 ", StringComparison.Ordinal) && line.EndsWith("55 ", StringComparison.Ordinal));

        // TDMS_Data：.tdms + .tdms_index 二进制格式校验
        var tdmsDir = Path.Combine(dir, "TDMS_Data");
        var tdmsPath = Path.Combine(tdmsDir, $"D1_TDMS_{stamp}_Data.tdms");
        var idxPath = Path.Combine(tdmsDir, $"D1_TDMS_{stamp}_Data.tdms_index");
        Assert.True(File.Exists(tdmsPath));
        Assert.True(File.Exists(idxPath));

        var tdmsBytes = File.ReadAllBytes(tdmsPath);
        Assert.Equal("TDSm"u8.ToArray(), tdmsBytes[..4]);
        Assert.Equal("TDSh"u8.ToArray(), File.ReadAllBytes(idxPath)[..4]);
        Assert.Equal(0x0Eu, BinaryPrimitives.ReadUInt32LittleEndian(tdmsBytes.AsSpan(4, 4)));
        Assert.Equal(4713u, BinaryPrimitives.ReadUInt32LittleEndian(tdmsBytes.AsSpan(8, 4)));
        var nextOffset = BinaryPrimitives.ReadUInt64LittleEndian(tdmsBytes.AsSpan(12, 8));
        var metaLen = BinaryPrimitives.ReadUInt64LittleEndian(tdmsBytes.AsSpan(20, 8));
        Assert.True(nextOffset > metaLen);
        var rawLen = nextOffset - metaLen;
        Assert.Equal(0UL, rawLen % 128UL);
        var sampleCount = (int)(rawLen / 128UL);
        Assert.True(sampleCount >= 1);
        var metaText = Encoding.UTF8.GetString(tdmsBytes, 28, (int)metaLen);
        Assert.Contains("/'Temp&Flow'", metaText);
        Assert.Contains("Temp(℃）", metaText);
        Assert.Contains("Humidity(%RH)", metaText);
        Assert.Contains("Module6_CoolingFlow(L/min）", metaText);
        var firstSampleOffset = 28 + (int)metaLen;
        var tempVal = BinaryPrimitives.ReadDoubleLittleEndian(tdmsBytes.AsSpan(firstSampleOffset + 16, 8));
        var humidVal = BinaryPrimitives.ReadDoubleLittleEndian(tdmsBytes.AsSpan(firstSampleOffset + 24, 8));
        Assert.Equal(26.5, tempVal, 6);
        Assert.Equal(52.0, humidVal, 6);
    }

    [Fact]
    public async Task NonCycle_FigKeyLog_writes_round_header_ee_measurements_and_uds_log()
    {
        var bench = CreateBench(configured: false);
        var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" }, Bench = bench };
        await hub.StartSimulationAsync(ProfileFactory.Create(ProfileFactory.Core8M), ownBench: false, unitIndex: 0);
        _hubs.Add(hub);

        var station = new CycleStation(0, "SN-EE-001", hub);
        var started = new DateTime(2026, 11, 16, 10, 0, 0);
        string dir;
        using (var log = new FigKeyLog(Path.Combine(_tempDir, "TestData"), started, new[] { station },
            TestDataFormat.Template, new[] { "SN-EE-001" }, enableCanLog: true, enableTdms: true))
        {
            dir = log.Directory;
            log.WriteInfoHeader("scripts/8M-Core_EE.xlsx", "", "CCU_V1.7", "8M_EE", new[] { station }, 1, started);
            using var sub = log.AttachStations(new[] { station }, 0x756, 0x7D6);
            log.WriteRound(started, 1, 1, "单工位 EE/EMC", TimeSpan.Zero);

            var eeItem = new TestItemDefinition
            {
                Id = "EE-01",
                Name = "Check_Current",
                Group = "Power_Rail",
                Category = TestCategory.EE,
                Executor = "power.measure",
            };
            var eeResult = new TestResult
            {
                ItemId = eeItem.Id,
                Name = eeItem.Name,
                Status = TestStatus.Pass,
                Measurements =
                {
                    new Measurement { Name = "VBAT_Curr", Numeric = 1.42, Value = "1.42", Min = 0.5, Max = 2.0, Unit = "A", Pass = true },
                },
            };
            log.WriteRows(started, new EnvironmentReading(25.1, 48.0, double.NaN, double.NaN), station, 1, eeItem.Group, FigKeyLog.Rows(eeItem, eeResult));

            hub.NotifyUdsExchange(new RawExchange { Channel = "DoIP", Request = "22 F1 90", Response = "62 F1 90 31", Time = started });
            log.WriteTdmsSample(started, new EnvironmentReading(25.1, 48.0, double.NaN, double.NaN));
            log.WriteStop(started.AddSeconds(2));
        }

        var stamp = Path.GetFileName(dir);
        var info = FigKeyLog.Gbk.GetString(File.ReadAllBytes(Path.Combine(dir, $"{stamp}_Info.txt")));
        Assert.Contains("Power Config Path:\r\n", info);
        Assert.Contains("Step:Round_1/1,", info);
        var data = FigKeyLog.Gbk.GetString(File.ReadAllBytes(Path.Combine(dir, $"Module1_{stamp}_Data.csv")));
        Assert.Contains("Power_Rail,VBAT_Curr,1.42,0.5,2,A,Pass", data);
        var udsFiles = Directory.GetFiles(Path.Combine(dir, "CANUDSIDC_LOG"));
        Assert.Single(udsFiles);
        var udsText = Encoding.ASCII.GetString(File.ReadAllBytes(udsFiles[0]));
        Assert.Contains(" TX 0X756 8 03 22 F1 90 00 00 00 00 ", udsText);
        Assert.Contains(" RX 0X7D6 8 04 62 F1 90 31 55 55 55 ", udsText);
    }

    [Fact]
    public void Original_workbook_preserves_TestGroup_order_and_source_columns_even_when_unavailable()
    {
        var unconfigured = CreateBench(configured: false);
        var workbook = CreateOriginalWorkbook();
        var script = ExcelScriptLoader.Load(workbook, _profiles, unconfigured);

        Assert.Equal(new[] { "G1", "G2" }, script.Groups);
        Assert.DoesNotContain(script.Items, i => i.Group is "Initial" or "Off");

        var canItem = script.Items.First(i => i.Group == "G1" && i.Params.GetString("src_command") == "PayloadRateON");
        Assert.Equal("CANFDB1", canItem.Params.GetString("src_type"));
        Assert.Equal("0x120: 01 00 00 00 00 00 00 00", canItem.Params.GetString("src_dict_command"));
        Assert.Equal("0x240", canItem.Params.GetString("src_dict_response"));

        var waitItem = script.Items.First(i => i.Executor == ScriptFormat.WaitExecutor);
        Assert.Equal("Wait", waitItem.Params.GetString("src_type"));
        Assert.Equal("Wait_1", waitItem.Params.GetString("src_command"));
        Assert.Equal("", waitItem.Params.GetString("src_dict_command"));
        Assert.Equal("", waitItem.Params.GetString("src_dict_response"));

        // UDS 节点未配置变成 script.unavailable 时，仍应保留原表 Type / CAN Message / CAN-Diag 指令和响应
        var unavailUds = script.Items.First(i => i.Group == "G2" && i.Params.GetString("src_command") == "Request_RTC");
        Assert.Equal(ScriptFormat.UnavailableExecutor, unavailUds.Executor);
        Assert.Equal("UDS2", unavailUds.Params.GetString("src_type"));
        Assert.Equal("31 01 03 32 03 FD 18", unavailUds.Params.GetString("src_dict_command"));
        Assert.Equal("71 01 03 32", unavailUds.Params.GetString("src_dict_response"));

        var cycOff = script.Items.Last();
        Assert.Equal("CAN_CycOff", cycOff.Params.GetString("src_type"));
        Assert.Equal("", cycOff.Params.GetString("src_dict_command"));

        var repo = FindRepoRoot();
        if (repo is null) return;
        var sgmPath = Path.Combine(repo, "samples", "Test Sequence", "SGM8397-PreDV2-SequenceV3.5-Unstress.xlsx");
        if (!File.Exists(sgmPath)) return;

        var sgm = ExcelScriptLoader.Load(sgmPath, _profiles, unconfigured);
        Assert.Equal("8397_Video_In", sgm.Groups[0]);
        Assert.Equal("S32G_CANResult", sgm.Groups[^1]);
        Assert.Equal("8397_Video_In", sgm.Items[0].Group);
        Assert.Equal("S32G_CANResult", sgm.Items[^1].Group);
        Assert.Equal(367, sgm.Items.Count);
        Assert.DoesNotContain(sgm.Items, i => i.Group is "Initial" or "Ethernet_Switched" or "CLEA" or "S32GSleep");

        // Manual.vi 加载步骤时应自动前置未在 TestGroup 启用的 Initial 初始化步骤
        var initCount = sgm.AuxSheets["Initial"].Count;
        Assert.True(initCount > 0);
        var manualSteps = sgm.GetManualSteps();
        Assert.Equal("Initial", manualSteps[0].Group);
        Assert.Equal(initCount + sgm.Items.Count, manualSteps.Count);
        Assert.Equal("8397_Video_In", manualSteps[initCount].Group);

        // 若主序列已包含 Initial，不应重复前置
        var alreadyWithInit = new TestScript
        {
            Items = manualSteps.ToList(),
            AuxSheets = sgm.AuxSheets,
        };
        Assert.Equal(alreadyWithInit.Items.Count, alreadyWithInit.GetManualSteps().Count);

        // CAN / Wait / DoCAN(node_required) 步骤不应要求连接产品 DoIP ECU；仅 DoIP UDS 步骤才按需连接
        Assert.False(ScriptDebugRunner.RequiresEcuConnection(manualSteps[0]));
        Assert.All(sgm.Items.Where(i => i.Executor == ScriptFormat.CanExecutor),
            i => Assert.False(ScriptDebugRunner.RequiresEcuConnection(i)));
        var doCanStep = new TestItemDefinition
        {
            Id = "UDS2_1",
            Executor = ScriptFormat.UdsExecutor,
            Params = new System.Text.Json.Nodes.JsonObject { ["node_required"] = true, ["node"] = 2 },
        };
        var doIpStep = new TestItemDefinition { Id = "DID_1", Executor = "uds.read_did" };
        Assert.False(ScriptDebugRunner.RequiresEcuConnection(doCanStep));
        Assert.True(ScriptDebugRunner.RequiresEcuConnection(doIpStep));
    }

    [Fact]
    public void GetManualSteps_exposes_original_Sleep_alongside_CurrentQ()
    {
        static TestItemDefinition Step(string id, string group) =>
            new() { Id = id, Name = id, Group = group, Executor = ScriptFormat.WaitExecutor };

        var initSteps = new List<TestItemDefinition> { Step("INIT_1", "Initial"), Step("INIT_2", "Initial") };
        var mainSteps = new List<TestItemDefinition> { Step("G1_1", "G1"), Step("CUR_1", "CurrentQ") };
        var sleepSteps = new List<TestItemDefinition> { Step("SLP_1", "Sleep"), Step("SLP_2", "Sleep") };
        var aux = new Dictionary<string, List<TestItemDefinition>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Initial"] = initSteps,
            ["Sleep"] = sleepSteps,
        };

        // 原有台架工作簿：前置 Initial，追加原 Sleep（保持原有顺序），且不修改自动测试 Items
        var original = new TestScript
        {
            IsOriginalWorkbook = true,
            Items = mainSteps.ToList(),
            AuxSheets = aux,
        };
        var originalManual = original.GetManualSteps();
        Assert.Equal(new[] { "INIT_1", "INIT_2", "G1_1", "CUR_1", "SLP_1", "SLP_2" }, originalManual.Select(s => s.Id));
        Assert.Equal(new[] { "G1_1", "CUR_1" }, original.Items.Select(s => s.Id));

        // 若主 Items 已包含 Sleep，不重复追加
        var withExistingSleep = new TestScript
        {
            IsOriginalWorkbook = true,
            Items = [Step("CUR_1", "CurrentQ"), Step("MAIN_SLP", "Sleep")],
            AuxSheets = aux,
        };
        Assert.Equal(
            new[] { "INIT_1", "INIT_2", "CUR_1", "MAIN_SLP" },
            withExistingSleep.GetManualSteps().Select(s => s.Id));

        var otherOriginal = new TestScript
        {
            IsOriginalWorkbook = true,
            Items = [Step("G1_1", "G1")],
            AuxSheets = aux,
        };
        Assert.Equal(new[] { "INIT_1", "INIT_2", "G1_1" }, otherOriginal.GetManualSteps().Select(s => s.Id));

        // 非原有工作簿：保持旧规则（仅前置 Initial，不追加 Sleep）
        var nonOriginal = new TestScript
        {
            IsOriginalWorkbook = false,
            Items = mainSteps.ToList(),
            AuxSheets = aux,
        };
        Assert.Equal(
            new[] { "INIT_1", "INIT_2", "G1_1", "CUR_1" },
            nonOriginal.GetManualSteps().Select(s => s.Id));

        // FigKey 配置型脚本：保持原行为直接返回 Items
        var figKey = new TestScript
        {
            IsOriginalWorkbook = true,
            IsFigKeySequence = true,
            Items = mainSteps.ToList(),
            AuxSheets = aux,
        };
        Assert.Same(figKey.Items, figKey.GetManualSteps());
    }

    [Fact]
    public void ReportService_unifies_default_and_configured_directories_and_skips_empty_export()
    {
        var explicitDir = Path.Combine(_tempDir, "CustomReportDir");
        Assert.Equal(explicitDir, M57.Core.Reports.ReportService.GetDirectoryPath(explicitDir));
        Assert.Equal(explicitDir, M57.Core.Reports.ReportService.ResolveDirectory($"  {explicitDir}  "));
        Assert.True(Directory.Exists(explicitDir));

        var prev = Environment.GetEnvironmentVariable("M57_DATA_DIR");
        try
        {
            var isoDir = Path.Combine(_tempDir, "IsolatedData");
            Environment.SetEnvironmentVariable("M57_DATA_DIR", isoDir);
            Assert.Equal(Path.Combine(isoDir, "Reports"), M57.Core.Reports.ReportService.GetDirectoryPath(""));

            Environment.SetEnvironmentVariable("M57_DATA_DIR", null);
            var expectedDefault = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "M57TestPlatform", "Reports");
            Assert.Equal(expectedDefault, M57.Core.Reports.ReportService.GetDirectoryPath(null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("M57_DATA_DIR", prev);
        }

        var disabledDir = Path.Combine(_tempDir, "NoExportDir");
        var run = new RunRecord { ProductName = "8M Core", Mode = RunMode.Selected };
        var files = M57.Core.Reports.ReportService.Export(run, disabledDir, pdf: false, excel: false);
        Assert.Empty(files);
        Assert.False(Directory.Exists(disabledDir));
    }
}
