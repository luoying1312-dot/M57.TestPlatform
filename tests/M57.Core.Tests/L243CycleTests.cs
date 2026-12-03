using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using M57.Core.Bench;
using M57.Core.Cycle;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Tests;

/// <summary>
/// L243 DV 适配：直接读取原有台架工作簿、循环表调度、FigKey 格式日志。
/// 用结构相同的合成表格验证规则；设置环境变量 M57_L243_WORKBOOK / M57_L243_CYCLE / M57_FIGKEY_SAMPLE 后，
/// 另外用原始工作簿、原始循环表和 FigKey 样例目录核对（文件不在的机器上这几项直接返回）。
/// </summary>
public sealed class L243CycleTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "m57-l243-" + Guid.NewGuid().ToString("N"));
    private readonly List<ProductProfile> _profiles = new()
    {
        ProfileFactory.Create(ProfileFactory.Core8M), ProfileFactory.Create(ProfileFactory.M57H), ProfileFactory.CreateL243(),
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

    // ============================ 合成表格 ============================

    private static void Rows(IXLWorksheet ws, params string[][] rows)
    {
        for (var r = 0; r < rows.Length; r++)
            for (var c = 0; c < rows[r].Length; c++)
            {
                var text = rows[r][c];
                if (text.Length == 0) continue;
                // 上下限在原始工作簿里是数字单元格
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n.ToString("R", CultureInfo.InvariantCulture) == text) ws.Cell(r + 1, c + 1).Value = n;
                else ws.Cell(r + 1, c + 1).SetValue(text);
            }
    }

    private static readonly string[] StepHeader = { "Function", "Type", "CAN Message", "Limit(Min.)", "Limit(Max.)", "Unit", "TestGroup" };

    /// <summary>结构与 L243 原始工作簿相同的小表：没有 Config 表，指令字典没有表头，取数从 0 开始数。</summary>
    private string OriginalWorkbook()
    {
        var path = Path.Combine(_tempDir, $"L243-mini-{Guid.NewGuid():N}.xlsx");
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
            new[] { "Read_Volt", "31 03 03 32 ", "71 03 03 32 01 DD 02" },
            new[] { "Keep", "3E 80 AA AA AA AA AA" },
            new[] { "BT", "31 01 03 32 03 FE 20 %17S 00 %6S", "71 01 03 32 " },
            new[] { "S32GWakeUP", "0x112: 55 00 00 00 00 00 00 00", "0x240" },
            new[] { "S32GSleep", "0x111: 55 00 00 00 00 00 00 00", "0x240" });
        Rows(wb.AddWorksheet("G1"), StepHeader,
            new[] { "S32G", "CANFDB1", "PayloadRateON" },
            new[] { "S32G", "Wait", "Wait_2" },
            new[] { "S32G", "CANDBC", "0x229:RateA&RateB", "70", "100" },
            new[] { "S32G", "Current_N2", "Measure S32G Current", "3", "10", "A" },
            new[] { "S32G", "Wait", "#Wait_60" },
            new[] { "S32G", "CANFDB1", "Missing_Cmd" },
            new[] { "S32G", "BCANFDB", "PayloadRateON" });
        Rows(wb.AddWorksheet("G2"), StepHeader,
            new[] { "Power", "UDS2", "Request_RTC" },
            new[] { "Power", "UDS2_Jugde_S", "Read_RTC" },
            new[] { "Power", "UDS2_Jugde_F", "Read_Volt" },
            new[] { "Power", "UDS2", "BT" },
            new[] { "Power", "UDS2BT1", "BT" },
            new[] { "Power", "UDS2_Jugde_F", "Read_RTC" },
            new[] { "Power", "CANFDB2_Cyc2", "Keep" });
        Rows(wb.AddWorksheet("Off"), StepHeader, new[] { "Off", "Wait", "Wait_1" });
        Rows(wb.AddWorksheet("Initial"), StepHeader.Take(6).ToArray(),
            new[] { "Initial", "CAN1_Cyc1", "S32GWakeUP" },
            new[] { "Initial", "Wait", "Wait_1" },
            new[] { "Initial", "UDS2EOL", "Request_RTC" });
        Rows(wb.AddWorksheet("Sleep"), StepHeader,
            new[] { "Sleep", "CANFDB1", "S32GSleep" },
            new[] { "Sleep", "CAN_CycOff" },
            new[] { "Sleep", "Wait", "Wait_1" },
            new[] { "Sleep", "Current_Q", "Measure IDC Current", "0", "0.001", "A" },
            new[] { "Sleep", "Wait", "Wait_1" });
        Rows(wb.AddWorksheet("CAN_Jugde_F"),
            new[] { "CAN Message", "CAN DATA", "Factor", "Offset", "Min.", "Max.", "Unit", "TestGroup" },
            new[] { "Read_Volt", "Byte;7,2", "0.001", "", "8", "17", "V" },
            new[] { "F@Read_Volt for CPU", "Byte;9,4", "1", "", "50", "100", "%" });
        Rows(wb.AddWorksheet("CAN_Jugde_S"),
            new[] { "CAN Message", "CAN DATA", "Expected Result", "TestGroup" },
            new[] { "Read_RTC", "Byte;4,1", "01" });
        Rows(wb.AddWorksheet("Instruction"), new[] { "Type", "Command", "Response", "说明" });
        wb.SaveAs(path);
        return path;
    }

    private BenchConfig Bench(bool configured)
    {
        var bench = BenchConfig.CreateTemplate();
        if (!configured) return bench;
        var dbc = Path.Combine(_tempDir, "mini.dbc");
        File.WriteAllLines(dbc, new[]
        {
            "VERSION \"\"", "",
            "BO_ 553 PayloadRate: 8 S32G",
            " SG_ RateA : 0|8@1+ (1,0) [0|255] \"%\" Vector__XXX",
            " SG_ RateB : 15|8@0+ (1,0) [0|255] \"%\" Vector__XXX",
        });
        bench.Dbc.Path = dbc;
        bench.UdsNodes["2"] = new UdsNodeConfig { Confirmed = true, CanChannel = 2, RequestId = 0x7A0, ResponseId = 0x7A8, TxDataLength = 8 };
        return bench;
    }

    /// <summary>布局与 5P-8397 相同的循环表：两行表头、合并的 Cycle / Cycle No.、文本格式的阶段编号。</summary>
    private string CycleTable(int cycleNo, params (string Step, double Volt, string Work, double Minutes, string Wait)[] phases)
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
            ws.Cell(r, 5).SetValue("OFF");
            ws.Cell(r, 6).SetValue("OFF");
            for (var c = 7; c <= 10; c++) ws.Cell(r, c).SetValue("ON");
            ws.Cell(r, 11).SetValue(p.Work);
            ws.Cell(r, 12).Value = 0;
            ws.Cell(r, 13).Value = p.Minutes;
            if (p.Wait.Length > 0) ws.Cell(r, 16).Value = double.Parse(p.Wait, CultureInfo.InvariantCulture);
        }
        ws.Range(3, 1, phases.Length + 2, 1).Merge();
        ws.Range(3, 2, phases.Length + 2, 2).Merge();
        wb.SaveAs(path);
        return path;
    }

    private async Task<List<CycleStation>> SimulatedStations(int count, BenchConfig bench)
    {
        var stations = new List<CycleStation>();
        for (var i = 0; i < count; i++)
        {
            var hub = new DeviceHub { Station = new StationConfig { Index = i, Name = $"Station {i + 1}" }, Bench = bench };
            await hub.StartSimulationAsync(L243, ownBench: false, unitIndex: i);
            _hubs.Add(hub);
            stations.Add(new CycleStation(i, bench.DutName(i), hub));
        }
        return stations;
    }

    private CycleOptions Options(string sequence, string cycle, int rounds, double scale = 20) => new()
    {
        Rounds = rounds, TimeScale = scale, DefaultIntervalSec = 1, LogRoot = Path.Combine(_tempDir, "TestLog"),
        SequencePath = sequence, CyclePath = cycle, SystemVersion = "M57TestPlatform_Vtest",
        LogFormat = TestDataFormat.FigKey, SaveCanLog = false, SaveTdms = false,
    };

    private static string[] GbkLines(string path) =>
        FigKeyLog.Gbk.GetString(File.ReadAllBytes(path)).Split("\r\n");

    // ============================ 原有工作簿加载 ============================

    [Fact]
    public void Original_workbook_loads_enabled_groups_in_order_and_keeps_the_source_of_every_step()
    {
        var script = ExcelScriptLoader.Load(OriginalWorkbook(), _profiles, Bench(configured: true));

        Assert.True(script.IsOriginalWorkbook);
        Assert.Equal(ProfileFactory.L243, script.ProductId);
        Assert.Equal(TestKind.DV, script.TestKind);
        Assert.Equal(new[] { "G1", "G2" }, script.Groups);
        // 注释行（#Wait_60）不算步骤；其余每一步都在，顺序与表格一致
        Assert.Equal(new[] { "G1-R002", "G1-R003", "G1-R004", "G1-R005", "G1-R007", "G1-R008",
            "G2-R002", "G2-R003", "G2-R004", "G2-R005", "G2-R006", "G2-R007", "G2-R008" }, script.Items.Select(i => i.Id));

        var dbc = script.Items.Single(i => i.Id == "G1-R004");
        Assert.Equal("0x229:RateA&RateB", dbc.Name);
        Assert.Equal("G1", dbc.Params.GetString("src_sheet"));
        Assert.Equal(4, dbc.Params.GetInt("src_row", 0));
        Assert.Equal("S32G", dbc.Params.GetString("src_function"));
        Assert.Equal("CANDBC", dbc.Params.GetString("src_type"));
        Assert.Equal("70", dbc.Params.GetString("src_min"));
        Assert.Equal("100", dbc.Params.GetString("src_max"));
        var current = script.Items.Single(i => i.Id == "G1-R005");
        Assert.Equal("Measure S32G Current", current.Name);
        Assert.Equal("A", current.Params.GetString("src_unit"));
        Assert.Equal(("G1", 5), script.Sources["G1-R005"]);

        // 没有在 TestGroup 启用的表只读进来备用，不进入序列
        Assert.Equal(new[] { "Initial", "Off", "Sleep" }, script.AuxSheets.Keys.OrderBy(k => k));
        Assert.DoesNotContain(script.Items, i => i.Group is "Initial" or "Sleep" or "Off");
    }

    [Fact]
    public void Steps_without_bench_data_are_listed_with_the_reason_and_never_selected_by_default()
    {
        var script = ExcelScriptLoader.Load(OriginalWorkbook(), _profiles, Bench(configured: true));
        string Need(string id) => script.Items.Single(i => i.Id == id).Params.GetString("need");
        string Reason(string id) => script.Items.Single(i => i.Id == id).Params.GetString("reason");

        var executable = script.Items.Where(i => !ExcelScriptLoader.IsUnavailable(i)).Select(i => i.Id).ToList();
        Assert.Equal(new[] { "G1-R002", "G1-R003", "G1-R004", "G2-R002", "G2-R003", "G2-R004" }, executable);
        Assert.All(script.Items.Where(ExcelScriptLoader.IsUnavailable), i => Assert.False(i.DefaultSelected));

        Assert.Equal(StepNeed.Device, Need("G1-R005"));
        Assert.Contains("current measurement channel", Reason("G1-R005"));
        Assert.Equal(StepNeed.Workbook, Need("G1-R007"));
        Assert.Contains("CAN-Diag has no entry named 'Missing_Cmd'", Reason("G1-R007"));
        Assert.Equal(StepNeed.Unknown, Need("G1-R008"));
        Assert.Equal(StepNeed.Workbook, Need("G2-R005"));
        Assert.Contains("placeholders", Reason("G2-R005"));
        Assert.Equal(StepNeed.TypeSemantics, Need("G2-R006"));
        Assert.Equal(StepNeed.Workbook, Need("G2-R007"));
        Assert.Contains("CAN_Jugde_F has no row for 'Read_RTC'", Reason("G2-R007"));
        Assert.Equal(StepNeed.Workbook, Need("G2-R008"));
        Assert.Contains("no CAN ID", Reason("G2-R008"));
        Assert.Contains(script.Warnings, w => w.Contains("7 of 13 steps lack bench data"));
    }

    [Fact]
    public void Without_bench_configuration_UDS_and_DBC_steps_name_the_data_they_need()
    {
        var script = ExcelScriptLoader.Load(OriginalWorkbook(), _profiles, Bench(configured: false));

        var dbc = script.Items.Single(i => i.Id == "G1-R004");
        Assert.Equal(StepNeed.Dbc, dbc.Params.GetString("need"));
        Assert.Contains("message 0x229, signals RateA, RateB", dbc.Params.GetString("reason"));
        foreach (var id in new[] { "G2-R002", "G2-R003", "G2-R004" })
        {
            var uds = script.Items.Single(i => i.Id == id);
            Assert.Equal(StepNeed.UdsNode, uds.Params.GetString("need"));
            Assert.Contains("request ID, response ID", uds.Params.GetString("reason"));
        }
        // 只剩延时和 CAN 收发可以直接执行
        Assert.Equal(new[] { "G1-R002", "G1-R003" }, script.Items.Where(i => !ExcelScriptLoader.IsUnavailable(i)).Select(i => i.Id));
    }

    [Fact]
    public async Task A_step_without_bench_data_reports_an_error_with_its_source_row_when_it_is_run()
    {
        var bench = Bench(configured: false);
        var script = ExcelScriptLoader.Load(OriginalWorkbook(), _profiles, bench);
        var station = (await SimulatedStations(1, bench))[0];
        var item = script.Items.Single(i => i.Id == "G1-R005");

        var result = await ScriptDebugRunner.RunAsync(station.Hub, ExecutorRegistry.CreateDefault(), L243, new TestProject(), item);

        Assert.Equal(TestStatus.Error, result.Status);
        Assert.Contains("G1 row 5", result.Message);
        Assert.Contains("Current_N2", result.Message);
        Assert.Equal("Fail", FigKeyLog.Rows(item, result).Single().Result);
    }

    [Fact]
    public async Task Judge_offsets_in_the_original_workbook_count_bytes_from_zero()
    {
        var bench = Bench(configured: true);
        var script = ExcelScriptLoader.Load(OriginalWorkbook(), _profiles, bench);
        var station = (await SimulatedStations(1, bench))[0];
        var registry = ExecutorRegistry.CreateDefault();

        // Read_RTC：响应 71 03 03 32 01 FD 18，“Byte;4,1” 期望 01 —— 从 0 数第 4 个字节正是 01
        var rtc = script.Items.Single(i => i.Id == "G2-R003");
        var rtcResult = await ScriptDebugRunner.RunAsync(station.Hub, registry, L243, new TestProject(), rtc);
        Assert.Equal(TestStatus.Pass, rtcResult.Status);
        var rtcJudge = Assert.Single(rtcResult.Measurements.Skip(1));
        Assert.Equal("01", rtcJudge.Value);
        Assert.True(rtcJudge.Pass);

        // Read_Volt：“Byte;7,2” 紧跟在 7 个字节的响应头之后；F@ 开头的判定行按浮点数解析
        var volt = script.Items.Single(i => i.Id == "G2-R004");
        var voltResult = await ScriptDebugRunner.RunAsync(station.Hub, registry, L243, new TestProject(), volt);
        Assert.Equal(TestStatus.Pass, voltResult.Status);
        var judges = voltResult.Measurements.Skip(1).ToList();
        Assert.Equal(2, judges.Count);
        Assert.Equal(12.5, judges[0].Numeric!.Value, 3);
        Assert.Equal("V", judges[0].Unit);
        Assert.Equal("CPU", judges[1].Name);
        Assert.Equal(75, judges[1].Numeric!.Value, 3);

        // 日志行：每个判定项一行，带实测值、上下限和单位
        var rows = FigKeyLog.Rows(volt, voltResult);
        Assert.Equal(2, rows.Count);
        Assert.Equal(new FigKeyRow("Read_Volt", "12.5", "8", "17", "V", "Pass"), rows[0]);
        Assert.Equal("CAN_Jugde_F row 2 Byte;7,2", ((System.Text.Json.Nodes.JsonArray)volt.Params["judges"]!)[0]!["src"]!.ToString());
        var rtcRow = Assert.Single(FigKeyLog.Rows(rtc, rtcResult));
        Assert.Equal(("01", "01", "01", "Pass"), (rtcRow.Data, rtcRow.Min, rtcRow.Max, rtcRow.Result));
    }

    [Fact]
    public async Task CANDBC_step_decodes_the_signals_named_in_the_workbook()
    {
        var bench = Bench(configured: true);
        var script = ExcelScriptLoader.Load(OriginalWorkbook(), _profiles, bench);
        var station = (await SimulatedStations(1, bench))[0];
        var item = script.Items.Single(i => i.Id == "G1-R004");

        var result = await ScriptDebugRunner.RunAsync(station.Hub, ExecutorRegistry.CreateDefault(), L243, new TestProject(), item);

        Assert.Equal(TestStatus.Pass, result.Status);
        Assert.Equal(new[] { "RateA", "RateB" }, result.Measurements.Select(m => m.Name));
        Assert.All(result.Measurements, m => Assert.Equal(85, m.Numeric!.Value, 3));
        var rows = FigKeyLog.Rows(item, result);
        Assert.Equal(new FigKeyRow("RateA", "85", "70", "100", "%", "Pass"), rows[0]);

        // 让被测件给出超限的值：判 FAIL，日志行标 Fail
        station.Hub.SimulateFailure = i => i.Id == item.Id;
        var failed = await ScriptDebugRunner.RunAsync(station.Hub, ExecutorRegistry.CreateDefault(), L243, new TestProject(), item);
        Assert.Equal(TestStatus.Fail, failed.Status);
        Assert.All(FigKeyLog.Rows(item, failed), r => Assert.Equal("Fail", r.Result));
    }

    [Fact]
    public void DBC_signals_decode_in_both_byte_orders()
    {
        var dbc = DbcFile.Parse(new[]
        {
            "BO_ 2147484160 Ext: 8 ECU",
            " SG_ Intel16 : 8|16@1+ (0.1,-40) [0|0] \"degC\" X",
            " SG_ Moto12 : 7|12@0+ (1,0) [0|0] \"\" X",
            " SG_ Signed8 : 56|8@1- (1,0) [0|0] \"\" X",
        });
        var message = dbc.Messages[0x200];
        Assert.True(message.Extended);
        var data = new byte[] { 0xAB, 0xC4, 0x09, 0, 0, 0, 0, 0xFE };

        Assert.True(message.Signals["Intel16"].TryDecode(data, out var intel));
        Assert.Equal(0x09C4 * 0.1 - 40, intel, 6);
        Assert.True(message.Signals["Moto12"].TryDecode(data, out var moto));
        Assert.Equal(0xABC, moto);
        Assert.True(message.Signals["Signed8"].TryDecode(data, out var signed));
        Assert.Equal(-2, signed);

        var encoded = new byte[8];
        message.Signals["Moto12"].Encode(encoded, 0xABC);
        message.Signals["Intel16"].Encode(encoded, 210);
        Assert.Equal(new byte[] { 0xAB, 0xC4, 0x09 }, encoded.Take(3));
    }

    // ============================ 循环表 ============================

    [Fact]
    public void Cycle_table_keeps_step_text_and_reads_merged_cycle_cells()
    {
        var plan = PowerCycleLoader.Load(CycleTable(3,
            ("1.1", 12, "OFF", 67, ""), ("1.2", 10, "ON", 25, ""), ("1.5", 12, "OFF", 46, "15"), ("1.10", 16.3, "ON", 25, "")));

        var group = Assert.Single(plan.Groups);
        Assert.Equal("1", group.Id);
        Assert.Equal(3, group.Repeat);
        Assert.Equal(3, plan.TableRounds);
        Assert.Equal(new[] { "1.1", "1.2", "1.5", "1.10" }, group.Phases.Select(p => p.Step));
        Assert.Equal(new[] { false, true, false, true }, group.Phases.Select(p => p.Work));
        Assert.Equal(16.3, group.Phases[3].Voltage);
        Assert.Equal(TimeSpan.FromMinutes(163), plan.RoundDwell);
        Assert.Equal(15, group.Phases[2].WaitSec);
        Assert.Null(group.Phases[2].IntervalSec);
        Assert.All(group.Phases, phase => Assert.False(phase.RunOnce));
        // Work=OFF 的行同样带着自己的电压和供电线路
        Assert.Equal("ACC=OFF IG1=OFF VBAT1=ON VBAT2=ON VBAT3=ON VBAT4=ON", group.Phases[0].LinesText);
    }

    [Fact]
    public void Cycle_table_problems_are_reported_with_their_cells()
    {
        var path = CycleTable(1, ("1.1", 12, "OFF", 5, ""), ("1.2", 10, "ON", 5, ""));
        using (var wb = new XLWorkbook(path))
        {
            var ws = wb.Worksheet(1);
            ws.Cell(3, 11).SetValue("MAYBE");
            ws.Cell(4, 4).SetValue("ten");
            ws.Cell(4, 16).Value = 600;
            wb.Save();
        }

        var e = Assert.Throws<ScriptFormatException>(() => PowerCycleLoader.Load(path));
        Assert.Contains("K3: Work must be ON or OFF", e.Message);
        Assert.Contains("D4: Voltage must be a nonnegative number", e.Message);
        Assert.Contains("P4: Wait(s) 600 is not shorter than the dwell time", e.Message);
    }

    // ============================ 循环调度（隔离仿真，缩短时长） ============================

    [Fact]
    public async Task Cycle_runs_phases_in_order_for_every_round_and_writes_FigKey_logs()
    {
        var bench = Bench(configured: true);
        var workbook = OriginalWorkbook();
        var script = ExcelScriptLoader.Load(workbook, _profiles, bench);
        var cyclePath = CycleTable(2, ("1.1", 12, "OFF", 0.1, ""), ("1.2", 10, "ON", 0.2, "2"), ("1.10", 16.3, "ON", 0.2, ""));
        var plan = PowerCycleLoader.Load(cyclePath);
        var sequences = CycleSequences.Build(script, script.Items, "Initial", "Sleep");
        var stations = await SimulatedStations(2, bench);
        var psu = new RecordingPowerSupply();
        var relays = new SimulatedRelayBoard();
        var runner = new CycleRunner(L243, new TestProject(), psu, relays);
        var states = new List<CyclePhaseState>();
        runner.PhaseChanged += s => { lock (states) states.Add(s); };
        var options = Options(workbook, cyclePath, plan.TableRounds);

        var summary = await runner.RunAsync(plan, sequences, stations, options);

        Assert.Equal("PARTIAL", summary.Overall);       // 有步骤缺资料没有执行，不报 PASS
        Assert.Equal(0, summary.FailSteps);
        Assert.Equal(2, summary.RoundsCompleted);
        Assert.Equal(new[] { "1.1", "1.2", "1.10", "1.1", "1.2", "1.10" }, summary.Phases.Select(p => p.Step));
        Assert.Equal(new[] { 1, 1, 1, 2, 2, 2 }, summary.Phases.Select(p => p.Round));
        Assert.Equal(new[] { (1, 3), (2, 3), (3, 3), (1, 3), (2, 3), (3, 3) }, states.Select(s => (s.PhaseIndex, s.PhaseCount)));
        // 每个阶段至少驻留到表内时长（按倍率缩短），阶段之间不重叠
        for (var i = 0; i < summary.Phases.Count; i++)
        {
            var p = summary.Phases[i];
            Assert.True((p.Ended - p.Started).TotalSeconds >= p.PlannedDwell.TotalSeconds / options.TimeScale - 0.05, $"phase {p.Step} ended early");
            if (i > 0) Assert.True(p.Started >= summary.Phases[i - 1].Ended.AddMilliseconds(-20));
        }
        // Work=ON 的阶段在驻留期间重复执行；两个工位都参与
        Assert.All(summary.Phases.Where(p => p.Work), p => Assert.All(new[] { 0, 1 }, s => Assert.True(p.Passes[s] >= 2, $"phase {p.Step} station {s} ran {p.Passes[s]} passes")));

        // 电压逐阶段设置，Work=OFF 的阶段也不例外；结束后关闭输出、断开线路
        Assert.Equal(new[] { "VOLT 12", "OUTP ON", "VOLT 10", "VOLT 16.3", "VOLT 12", "VOLT 10", "VOLT 16.3", "OUTP OFF" }, psu.History.Select(h => h.Action));
        Assert.Equal(new[] { ("ACC", false), ("IG1", false), ("VBAT1", true), ("VBAT2", true), ("VBAT3", true), ("VBAT4", true) }, relays.History.Take(6).Select(h => (h.Line, h.On)));
        Assert.All(BenchConfig.SupplyLines, line => Assert.False(relays.State[line]));
        Assert.False(psu.Output);

        // ---- 日志目录：一次启动一个时间戳目录，各轮各工位都在里面 ----
        var dir = summary.LogDirectory;
        var stamp = Path.GetFileName(dir);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}_\d{6}$", stamp);
        Assert.Equal(Path.Combine(_tempDir, "TestLog"), Path.GetDirectoryName(dir));
        Assert.Equal(new[] { $"{stamp}_Fail.csv", $"{stamp}_Info.txt", $"{stamp}_Plan.txt", $"Module1_1_{stamp}_Data.csv", $"Module2_2_{stamp}_Data.csv" },
            Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal));

        var info = GbkLines(Path.Combine(dir, $"{stamp}_Info.txt"));
        Assert.Equal($"Test Config Path:{workbook}", info[0]);
        Assert.Equal($"Power Config Path:{cyclePath}", info[1]);
        Assert.Equal("", info[2]);
        Assert.Equal("Sys.Version:M57TestPlatform_Vtest", info[3]);
        Assert.StartsWith("Test Name: ", info[4]);
        Assert.Equal("DUT No.: DUT1 DUT2", info[5]);
        Assert.Equal(new[] { "Module1_1,DUT:DUT1", "Module2_2,DUT:DUT2", "_", "Test Total Cycle NO.: 2", "" }, info[6..11]);
        Assert.Matches(@"^Test Start: \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", info[11]);
        Assert.Equal(new[] { "", "" }, info[12..14]);
        var phaseLines = info[14..26];
        Assert.All(phaseLines, l => Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2},Current Cyc:[12],Module[12],DUT[12],Step:Phase [123]/3,1\.\d+ Work=(ON|OFF) [\d.]+V,\d+\.\d{3}min$", l));
        Assert.Contains("Current Cyc:2,Module2,DUT2,Step:Phase 3/3,1.10 Work=ON 16.3V,0.200min", phaseLines[11]);
        Assert.Equal(new[] { "", "", "" }, info[26..29]);
        Assert.Matches(@"^Test Stop: \d{4}/\d{1,2}/\d{1,2} \d{2}:\d{2}:\d{2}$", info[29]);
        Assert.Equal("", info[30]);
        Assert.Equal(31, info.Length);

        Assert.Equal(new[] { FigKeyLog.Header, "" }, GbkLines(Path.Combine(dir, $"{stamp}_Fail.csv")));
        foreach (var station in stations)
        {
            var lines = GbkLines(Path.Combine(dir, $"Module{station.Index + 1}_{station.Index + 1}_{stamp}_Data.csv"));
            Assert.Equal(FigKeyLog.Header, lines[0]);
            Assert.Equal("", lines[^1]);
            var rows = lines[1..^1].Select(l => l.Split(',')).ToList();
            Assert.All(rows, r => Assert.Equal(15, r.Length));
            Assert.All(rows, r => Assert.Matches(@"^\d{2}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}$", r[0]));
            Assert.All(rows, r => Assert.Equal(new[] { "NaN", "NaN", "NaN", "NaN", $"Module{station.Index + 1}", $"DUT{station.Index + 1}" }, r[1..7]));
            Assert.All(rows, r => Assert.Equal("Pass", r[14]));
            Assert.Equal(new[] { "1", "2" }, rows.Select(r => r[7]).Distinct());
            Assert.Equal(new[] { "Initial", "Main", "Sleep" }, rows.Select(r => r[8]).Distinct().OrderBy(f => f));
            // 第一个阶段是 Work=OFF：先执行休眠步骤；准备步骤在每个 Work=ON 阶段开头执行
            Assert.Equal("Sleep", rows[0][8]);
            Assert.Equal("S32GSleep", rows[0][9]);
            Assert.Equal("0x240: 00 00 00 00 00 00 00 00", rows[0][10][..30]);
            Assert.Equal(4, rows.Count(r => r[8] == "Initial" && r[9] == "S32GWakeUP"));
            // 休眠入口每个 OFF 阶段只执行一次，之后重复的是静态电流部分（这里只剩其中可执行的延时）
            Assert.Equal(2, rows.Count(r => r[9] == "S32GSleep"));
            Assert.True(rows.Count(r => r[8] == "Sleep" && r[9] == "Wait_1") > 4);
            // 判定项按样例的列写入
            Assert.Contains(rows, r => r[9] == "RateA" && r[10] == "85" && r[11] == "70" && r[12] == "100" && r[13] == "%");
            Assert.Contains(rows, r => r[9] == "Read_RTC" && r[10] == "01" && r[11] == "01" && r[12] == "01");
        }

        var planText = string.Join("\n", GbkLines(Path.Combine(dir, $"{stamp}_Plan.txt")));
        Assert.Contains("Rounds: 2 (source: cycle table", planText);
        Assert.Contains("NOT RUN\tG1\t5\tS32G\tCurrent_N2\tMeasure S32G Current\t3\t10\tA\t[Device]", planText);
        Assert.Contains("NOT RUN\tSleep\t5\tSleep\tCurrent_Q\tMeasure IDC Current", planText);
        Assert.Contains("1.10\t16.3\tON", planText);
    }

    [Fact]
    public async Task Run_once_power_phase_finishes_one_pass_and_turns_off_power()
    {
        var bench = Bench(configured: true);
        var workbook = OriginalWorkbook();
        var script = ExcelScriptLoader.Load(workbook, _profiles, bench);
        var cyclePath = CycleTable(1, ("1.1", 14, "ON", 25, ""));
        using (var wb = new XLWorkbook(cyclePath))
        {
            wb.Worksheet(1).Cell("Q1").SetValue("Run Once");
            wb.Worksheet(1).Cell("Q3").SetValue("ON");
            wb.Save();
        }

        var plan = PowerCycleLoader.Load(cyclePath);
        Assert.True(Assert.Single(plan.PhasesPerRound()).RunOnce);
        var stations = await SimulatedStations(2, bench);
        var supply = new RecordingPowerSupply();
        var relays = new SimulatedRelayBoard();
        var runner = new CycleRunner(L243, new TestProject(), supply, relays);
        var work = script.Items.Where(item => item.Id == "G1-R002");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var summary = await runner.RunAsync(plan, CycleSequences.Build(script, work, "", ""),
            stations, Options(workbook, cyclePath, 1, scale: 1), timeout.Token);

        Assert.False(summary.Aborted);
        Assert.Equal(1, summary.RoundsCompleted);
        Assert.Equal(new[] { 1, 1 }, Assert.Single(summary.Phases).Passes.OrderBy(kv => kv.Key).Select(kv => kv.Value));
        Assert.Equal(new[] { "VOLT 14", "OUTP ON", "OUTP OFF" }, supply.History.Select(h => h.Action));
        Assert.All(relays.State.Values, value => Assert.False(value));
    }

    [Fact]
    public async Task Soak_duration_finishes_the_current_round_and_reports_per_station_totals()
    {
        var bench = Bench(configured: true);
        var workbook = OriginalWorkbook();
        var script = ExcelScriptLoader.Load(workbook, _profiles, bench);
        var cyclePath = CycleTable(5, ("1.1", 12, "ON", 0.1, ""), ("1.2", 10, "ON", 0.1, ""));
        var plan = PowerCycleLoader.Load(cyclePath);
        var items = script.Items.Where(item => item.Id == "G1-R002");
        var stations = await SimulatedStations(2, bench);
        var supply = new RecordingPowerSupply();
        var runner = new CycleRunner(L243, new TestProject(), supply, new SimulatedRelayBoard());
        var options = Options(workbook, cyclePath, 5);
        options.DurationLimit = TimeSpan.FromMilliseconds(1);

        var summary = await runner.RunAsync(plan, CycleSequences.Build(script, items, "", ""), stations, options);

        Assert.True(summary.DurationLimitReached);
        Assert.False(summary.Aborted);
        Assert.Equal(1, summary.RoundsCompleted);
        Assert.Equal(2, summary.TotalPhasesExecuted);
        Assert.Equal(2, summary.Stations.Count);
        Assert.All(summary.Stations, station => Assert.True(station.Pass >= 2));
        Assert.Equal(summary.PassSteps, summary.Stations.Sum(station => station.Pass));
        Assert.True(summary.DataRows >= summary.PassSteps);
        Assert.Equal(0, summary.FailRows);
        Assert.False(supply.Output);
    }

    [Fact]
    public async Task Bus_log_write_failure_sets_error_and_uses_abort_power_state()
    {
        var bench = Bench(configured: true);
        var workbook = OriginalWorkbook();
        var script = ExcelScriptLoader.Load(workbook, _profiles, bench);
        var cyclePath = CycleTable(1, ("1.1", 12, "ON", 0.2, ""),
            ("1.2", 12, "OFF", 0.1, ""));
        var plan = PowerCycleLoader.Load(cyclePath);
        var items = script.Items.Where(item => item.Id == "G1-R002");
        var stations = await SimulatedStations(1, bench);
        var supply = new RecordingPowerSupply();
        var runner = new CycleRunner(L243, new TestProject(), supply, new SimulatedRelayBoard());
        var options = Options(workbook, cyclePath, 1);
        options.LogFormat = TestDataFormat.Template;
        options.SaveCanLog = true;
        options.NormalEnd = new OutputEndState { PowerOutput = "Keep", Relays = "Keep" };
        runner.PhaseChanged += phase =>
        {
            if (phase.PhaseIndex != 1) return;
            var directory = Assert.Single(Directory.GetDirectories(options.LogRoot));
            var stamp = Path.GetFileName(directory).Replace("-", "").Replace("_", "");
            stamp = stamp.Insert(8, "_");
            var path = Path.Combine(directory, "CANUDSIDC_LOG", $"device9_channel0_IDC_LOGModule1_{stamp}_1.log");
            Directory.CreateDirectory(path);
            stations[0].Hub.NotifyUdsExchange(new RawExchange { Request = "22 F1 90", Response = "62 F1 90 31" });
        };

        var summary = await runner.RunAsync(plan, CycleSequences.Build(script, items, "", ""), stations, options);

        Assert.Equal(1, summary.BusLogWriteFailures);
        Assert.Equal("ERROR", summary.Overall);
        Assert.False(supply.Output);
    }

    [Fact]
    public async Task Failed_steps_are_collected_in_the_fail_file()
    {
        var bench = Bench(configured: true);
        var workbook = OriginalWorkbook();
        var script = ExcelScriptLoader.Load(workbook, _profiles, bench);
        var cyclePath = CycleTable(1, ("1.2", 10, "ON", 0.1, ""));
        var plan = PowerCycleLoader.Load(cyclePath);
        var stations = await SimulatedStations(2, bench);
        stations[1].Hub.SimulateFailure = item => item.Name == "Read_Volt";
        var runner = new CycleRunner(L243, new TestProject(), new RecordingPowerSupply(), new SimulatedRelayBoard());

        var summary = await runner.RunAsync(plan, CycleSequences.Build(script, script.Items, "", ""), stations, Options(workbook, cyclePath, 1));

        Assert.Equal("FAIL", summary.Overall);
        var stamp = Path.GetFileName(summary.LogDirectory);
        var fail = GbkLines(Path.Combine(summary.LogDirectory, $"{stamp}_Fail.csv"));
        Assert.Equal(FigKeyLog.Header, fail[0]);
        var rows = fail[1..^1].Select(l => l.Split(',')).ToList();
        Assert.NotEmpty(rows);
        // 只有注入故障的工位、只有超限的那一项进失败汇总；同一行也在该工位的数据文件里
        Assert.All(rows, r => Assert.Equal(("Module2", "DUT2", "Main", "Read_Volt", "8", "17", "V", "Fail"), (r[5], r[6], r[8], r[9], r[11], r[12], r[13], r[14])));
        var data2 = GbkLines(Path.Combine(summary.LogDirectory, $"Module2_2_{stamp}_Data.csv"));
        Assert.All(fail[1..^1], line => Assert.Contains(line, data2));
        Assert.DoesNotContain(GbkLines(Path.Combine(summary.LogDirectory, $"Module1_1_{stamp}_Data.csv")), l => l.EndsWith(",Fail"));
    }

    [Fact]
    public async Task When_the_dwell_time_ends_the_current_step_finishes_and_the_rest_of_the_pass_is_dropped()
    {
        var bench = Bench(configured: true);
        var workbook = OriginalWorkbook();
        var script = ExcelScriptLoader.Load(workbook, _profiles, bench);
        var cyclePath = CycleTable(1, ("1.2", 10, "ON", 0.05, ""), ("1.3", 12, "OFF", 0.05, ""));
        var plan = PowerCycleLoader.Load(cyclePath);
        // 一遍 = 报文 → 延时 2 s（按倍率 0.4 s）→ DBC。阶段只有 0.6 s：第二遍的延时跨过阶段终点
        var work = script.Items.Where(i => i.Id is "G1-R002" or "G1-R003" or "G1-R004").ToList();
        var stations = await SimulatedStations(1, bench);
        var psu = new RecordingPowerSupply();
        var runner = new CycleRunner(L243, new TestProject(), psu, new SimulatedRelayBoard());
        var options = Options(workbook, cyclePath, 1, scale: 5);
        options.DefaultIntervalSec = 0;

        var summary = await runner.RunAsync(plan, CycleSequences.Build(script, work, "", ""), stations, options);

        var on = summary.Phases[0];
        var actual = (on.Ended - on.Started).TotalSeconds;
        Assert.InRange(actual, 0.75, 1.5);             // 表内 0.6 s，等延时步骤完成后才切换
        Assert.Equal(1, on.Passes[0]);
        var stamp = Path.GetFileName(summary.LogDirectory);
        var steps = GbkLines(Path.Combine(summary.LogDirectory, $"Module1_1_{stamp}_Data.csv"))[1..^1].Select(l => l.Split(',')[9]).ToList();
        // 第二遍在延时之后停下：没有第二次 DBC 解析
        Assert.Equal(new[] { "PayloadRateON", "Wait_2", "RateA", "RateB", "PayloadRateON", "Wait_2" }, steps);
        // 切换发生在延时步骤结束之后
        var switched = psu.History.Single(h => h.Action == "VOLT 12").Time;
        Assert.True((switched - on.Started).TotalSeconds >= 0.75);
    }

    [Fact]
    public async Task Operator_abort_stops_the_cycle_and_applies_the_abort_output_state()
    {
        var bench = Bench(configured: true);
        var workbook = OriginalWorkbook();
        var script = ExcelScriptLoader.Load(workbook, _profiles, bench);
        var cyclePath = CycleTable(1, ("1.1", 12, "OFF", 1, ""), ("1.2", 10, "ON", 1, ""));
        var plan = PowerCycleLoader.Load(cyclePath);
        var stations = await SimulatedStations(2, bench);
        var psu = new RecordingPowerSupply();
        var relays = new SimulatedRelayBoard();
        var runner = new CycleRunner(L243, new TestProject(), psu, relays);
        var options = Options(workbook, cyclePath, 3, scale: 10);
        options.NormalEnd = new OutputEndState { PowerOutput = "Keep", Relays = "Keep" };
        options.AbortEnd = new OutputEndState { PowerOutput = "Off", Relays = "Off" };
        using var cts = new CancellationTokenSource();

        var run = runner.RunAsync(plan, CycleSequences.Build(script, script.Items, "Initial", "Sleep"), stations, options, cts.Token);
        await Task.Delay(700);
        var requested = DateTime.Now;
        cts.Cancel();
        var summary = await run;

        Assert.True(summary.Aborted);
        Assert.Equal("ABORT", summary.Overall);
        Assert.Equal(0, summary.RoundsCompleted);
        Assert.True((summary.Stopped - requested).TotalSeconds < 2, "abort took too long");
        Assert.Single(summary.Phases);                  // 还在第一个阶段
        Assert.False(psu.Output);
        Assert.Equal("OUTP OFF", psu.History[^1].Action);
        Assert.All(BenchConfig.SupplyLines, line => Assert.False(relays.State[line]));
        Assert.All(stations, s => Assert.Null(s.Hub.ScriptCan));       // 周期报文停止，CAN 通道已关闭
        var stamp = Path.GetFileName(summary.LogDirectory);
        var info = GbkLines(Path.Combine(summary.LogDirectory, $"{stamp}_Info.txt"));
        Assert.Matches(@"^Test Stop: \d{4}/\d{1,2}/\d{1,2} \d{2}:\d{2}:\d{2}$", info[^2]);
    }

    [Fact]
    public async Task Shortened_time_scale_is_refused_outside_simulation()
    {
        var bench = Bench(configured: true);
        var workbook = OriginalWorkbook();
        var script = ExcelScriptLoader.Load(workbook, _profiles, bench);
        var cyclePath = CycleTable(1, ("1.2", 10, "ON", 1, ""));
        var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" }, Bench = bench };
        _hubs.Add(hub);
        var runner = new CycleRunner(L243, new TestProject(), new RecordingPowerSupply(), new SimulatedRelayBoard());

        var e = await Assert.ThrowsAsync<TestSetupException>(() => runner.RunAsync(PowerCycleLoader.Load(cyclePath),
            CycleSequences.Build(script, script.Items, "", ""), new[] { new CycleStation(0, "DUT1", hub) }, Options(workbook, cyclePath, 1)));
        Assert.Contains("only allowed in simulation", e.Message);
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "TestLog")));
    }

    [Fact]
    public void Bench_power_check_lists_everything_that_blocks_a_hardware_run()
    {
        var bench = BenchConfig.CreateTemplate();
        var problems = bench.PowerProblems(hasPowerSupply: false);
        Assert.Contains(problems, p => p.Contains("power supply is not configured"));
        Assert.Contains(problems, p => p.Contains("relay board address"));
        Assert.Equal(6, problems.Count(p => p.Contains("has no relay on/off command")));
        Assert.Contains(problems, p => p.Contains("has not been confirmed"));

        bench.Power.RelayAddress = "192.168.1.60:5025";
        foreach (var line in BenchConfig.SupplyLines) bench.Power.Lines[line] = new RelayLineConfig { OnCommand = $"ROUT:CLOS (@{line})", OffCommand = $"ROUT:OPEN (@{line})" };
        bench.Power.Confirmed = true;
        Assert.Empty(bench.PowerProblems(hasPowerSupply: true));
    }

    [Fact]
    public void Log_header_matches_the_FigKey_sample_bytes()
    {
        // 样例 Fail.csv 开头的 16 个字节：“Time,Temp(” + GBK 的 ℃ 和全角右括号 + “,H”
        var expected = Convert.FromHexString("54696D652C54656D7028A1E6A3A92C48");
        Assert.Equal(expected, FigKeyLog.Gbk.GetBytes(FigKeyLog.Header).Take(16));
        Assert.Equal(15, FigKeyLog.Header.Split(',').Length);
    }

    // ============================ 原始输入（存在时核对） ============================

    private static string? Input(string variable)
    {
        var path = Environment.GetEnvironmentVariable(variable);
        return !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)) ? path : null;
    }

    [Fact]
    public void Real_L243_workbook_loads_all_enabled_groups()
    {
        if (Input("M57_L243_WORKBOOK") is not { } path) return;
        var before = (File.GetLastWriteTimeUtc(path), new FileInfo(path).Length);

        var script = ExcelScriptLoader.Load(path, _profiles, BenchConfig.CreateTemplate());

        Assert.Equal(new[] { "S32G", "S32G_CANResult", "BMC", "Ethernet", "8775_Power", "8775_LIN", "8775_Audio", "8775_WiFi", "8775_Bluetooth", "CAN", "8775_Video_In" }, script.Groups);
        Assert.Equal(218, script.Items.Count);
        Assert.Equal(new[] { 88, 29, 9, 18, 22, 2, 18, 9, 15, 2, 6 }, script.Groups.Select(g => script.Items.Count(i => i.Group == g)));
        var executable = script.Items.Where(i => !ExcelScriptLoader.IsUnavailable(i)).ToList();
        Assert.Equal(66, executable.Count);
        Assert.Equal(33, executable.Count(i => i.Executor == ScriptFormat.WaitExecutor));
        Assert.Equal(33, executable.Count(i => i.Executor == ScriptFormat.CanExecutor));
        var needs = script.Items.Where(ExcelScriptLoader.IsUnavailable).GroupBy(i => i.Params.GetString("need")).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(48, needs[StepNeed.UdsNode]);
        Assert.Equal(45, needs[StepNeed.Dbc]);
        Assert.Equal(31, needs[StepNeed.Device]);
        Assert.Equal(21, needs[StepNeed.Workbook]);
        Assert.Equal(3, needs[StepNeed.TypeSemantics]);
        Assert.Equal(4, needs[StepNeed.Unknown]);
        // 每一步都带着来源
        Assert.All(script.Items, i => Assert.True(i.Params.GetInt("src_row", 0) >= 2 && i.Params.GetString("src_sheet") == i.Group && i.Params.GetString("src_type").Length > 0));
        Assert.True(script.AuxSheets.ContainsKey("Initial") && script.AuxSheets.ContainsKey("Sleep"));
        Assert.Equal(35, script.AuxSheets["Initial"].Count);
        Assert.Equal(18, script.AuxSheets["Sleep"].Count);
        // 只读输入：加载不改动文件
        Assert.Equal(before, (File.GetLastWriteTimeUtc(path), new FileInfo(path).Length));
    }

    [Fact]
    public void Real_cycle_table_has_eleven_phases_and_five_hours_ten_minutes()
    {
        if (Input("M57_L243_CYCLE") is not { } path) return;

        var plan = PowerCycleLoader.Load(path);

        var phases = plan.PhasesPerRound();
        Assert.Equal(new[] { "1.1", "1.2", "1.3", "1.4", "1.5", "1.6", "1.7", "1.8", "1.9", "1.10", "1.11" }, phases.Select(p => p.Step));
        Assert.Equal(new TimeSpan(5, 10, 0), plan.RoundDwell);
        Assert.Equal(new[] { 12, 10, 12, 16.3, 12, 14.8, 12, 10, 12, 16.3, 12 }, phases.Select(p => p.Voltage));
        Assert.Equal(new[] { false, true, false, true, false, true, false, true, false, true, false }, phases.Select(p => p.Work));
        Assert.Equal(1, plan.TableRounds);
        Assert.Equal(15, phases[4].WaitSec);
        Assert.All(phases.Where((_, i) => i != 4), p => Assert.Equal(0, p.WaitSec));
        Assert.All(phases, p => Assert.Null(p.IntervalSec));
        Assert.All(phases, p => Assert.Equal("ACC=OFF IG1=OFF VBAT1=ON VBAT2=ON VBAT3=ON VBAT4=ON", p.LinesText));
    }

    [Fact]
    public void Log_files_match_the_FigKey_sample_directory()
    {
        if (Input("M57_FIGKEY_SAMPLE") is not { } dir) return;
        var stamp = Path.GetFileName(dir.TrimEnd('\\', '/'));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}_\d{6}$", stamp);

        // 表头逐字节一致
        var sampleFail = File.ReadAllBytes(Path.Combine(dir, $"{stamp}_Fail.csv"));
        Assert.Equal(sampleFail, FigKeyLog.Gbk.GetBytes(FigKeyLog.Header + "\r\n"));
        var sampleData = GbkLines(Path.Combine(dir, $"Module1_1_{stamp}_Data.csv"));
        Assert.Equal(FigKeyLog.Header, sampleData[0]);

        // 用样例的工位和时间重写 Info 的固定部分，逐行比对
        var sampleInfo = GbkLines(Path.Combine(dir, $"{stamp}_Info.txt"));
        var stations = Enumerable.Range(0, 6).Select(i => new CycleStation(i, $"DUT{i + 1}", new DeviceHub())).ToList();
        var started = DateTime.ParseExact(stamp, FigKeyLog.StampFormat, CultureInfo.InvariantCulture);
        string[] ours;
        using (var log = new FigKeyLog(Path.Combine(_tempDir, "TestLog"), started, stations, TestDataFormat.FigKey, enableCanLog: false, enableTdms: false))
        {
            log.WriteInfoHeader("sequences/Demo_DV_L243_Main.json", "", "FigKey_V1.2.21", sampleInfo[4]["Test Name: ".Length..], stations, 5, started);
            log.WriteStop(DateTime.ParseExact(sampleInfo[^2]["Test Stop: ".Length..], "yyyy/M/d HH:mm:ss", CultureInfo.InvariantCulture));
            Assert.Equal($"Module1_1_{stamp}_Data.csv", Path.GetFileName(log.DataPath(stations[0])));
            Assert.Equal(Path.GetFileName(dir.TrimEnd('\\', '/')), Path.GetFileName(log.Directory));
            log.Dispose();
            ours = GbkLines(log.InfoPath);
        }
        Assert.Equal(sampleInfo[..18], ours[..18]);                 // 路径、版本、DUT、轮数、开始时间及其后的两个空行
        Assert.Equal(sampleInfo[^5..], ours[^5..]);                 // 三个空行、结束时间、文件末尾的换行

        // 数据行：样例里每一行的时间、环境量和结果列都符合我们写入时使用的格式
        foreach (var line in sampleData[1..^1].Take(500))
        {
            var cells = line.Split(',');
            Assert.Equal(15, cells.Length);
            Assert.True(DateTime.TryParseExact(cells[0], "yy'/'MM'/'dd HH':'mm':'ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
            Assert.Equal("NaN", cells[3]);
            Assert.Equal("Pass", cells[14]);
        }
        Assert.Equal(sampleData[1].Split(',')[1], FigKeyLog.Value(25.3));
        Assert.Equal("NaN", FigKeyLog.Value(double.NaN));
    }
}
