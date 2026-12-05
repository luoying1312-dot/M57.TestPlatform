using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using M57.Core.Bench;
using M57.Core.Comm.Can;
using M57.Core.Comm.Fengke;
using M57.Core.Comm.Rsu;
using M57.Core.Cycle;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Tests;

/// <summary>
/// LabVIEW 全步骤脚本解析/执行、丰柯 CAN/LIN/Switch/SSH/UDS、LXI RSU/AI/LVDS 的综合验证。
/// </summary>
public sealed class LabViewAndHardwareTests : IAsyncLifetime
{
    [Fact]
    public void Legacy_ccu_rf_uses_documented_ascii_fields_and_refuses_unknown_framing()
    {
        var stop = LegacyCcuRfRequest.Parse("""31 01 C0 CA 03 01<AT+EGMC=1,"NrForcedTx",0""");
        Assert.Equal(ScriptFormat.ParseHex(
            "31 01 C0 CA 03 01 07 41 54 2B 45 47 4D 43 10 31 2C 22 4E 72 46 6F 72 63 65 64 54 78 22 2C 30"), stop);

        var bluetooth = LegacyCcuRfRequest.Parse("31 01 C0 C9 03 0B 01<autobt tx --pattern 0x09");
        Assert.Equal(ScriptFormat.ParseHex(
            "31 01 C0 C9 03 0B 01 18 61 75 74 6F 62 74 20 74 78 20 2D 2D 70 61 74 74 65 72 6E 20 30 78 30 39"), bluetooth);
        var wifiStop = LegacyCcuRfRequest.Parse("31 01 C0 C9 03 03 01 01<-stopT 5,1,0");
        Assert.Equal(ScriptFormat.ParseHex("31 01 C0 C9 03 03 01 01 0C 2D 73 74 6F 70 54 20 35 2C 31 2C 30"), wifiStop);
        var rxStop = LegacyCcuRfRequest.Parse("""31 01 C0 CA 03 01<AT+EGMC51,"RF_EM_DeInit" """);
        Assert.Equal(ScriptFormat.ParseHex("31 01 C0 CA 03 01 18 41 54 2B 45 47 4D 43 35 31 2C 22 52 46 5F 45 4D 5F 44 65 49 6E 69 74 22"), rxStop);
        Assert.Throws<FormatException>(() => LegacyCcuRfRequest.Parse("31 01 C0 C9 03 03 01 02<-stopT 5,1,0"));
        Assert.Throws<FormatException>(() => LegacyCcuRfRequest.Parse("31 01 C0 CA 03 01<AT+ERFTX=1,2,junk,3"));
    }

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "m57-lv-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void Legacy_initial_waits_use_milliseconds_and_preserve_source_text()
    {
        var path = Path.Combine(_tempDir, "initial.xlsx");
        using var workbook = new XLWorkbook();
        var groups = workbook.AddWorksheet("TestGroup");
        groups.Cell("A1").Value = "Part Group";
        groups.Cell("B1").Value = "Sequence";
        groups.Cell("C1").Value = "TEST?";
        groups.Cell("A2").Value = "Initial";
        groups.Cell("B2").Value = 1;
        groups.Cell("C2").Value = "√";
        workbook.AddWorksheet("CAN-Diag").Cell("A1").Value = "CAN Message";
        var steps = workbook.AddWorksheet("Initial");
        steps.Cell("A1").Value = "Function";
        steps.Cell("B1").Value = "Type";
        steps.Cell("C1").Value = "CAN Message";
        var waits = new (string Type, string Command, double Seconds)[]
        {
            ("Wait", "Wait_1000", 1),
            ("Wait", "Wait_10000", 10),
            ("Wait_500", "", 0.5),
            ("Wait", "Delay:250 ms", 0.25),
            ("Wait", "Wait_2s", 2),
            ("Wait", "0.1", 0.1),
        };
        for (var i = 0; i < waits.Length; i++)
        {
            steps.Cell(i + 2, 1).Value = "Initial";
            steps.Cell(i + 2, 2).Value = waits[i].Type;
            steps.Cell(i + 2, 3).Value = waits[i].Command;
        }
        workbook.SaveAs(path);

        var script = ExcelScriptLoader.Load(path, _profiles, BenchConfig.CreateLabViewDefault());
        Assert.Equal(waits.Length, script.Items.Count);
        for (var i = 0; i < waits.Length; i++)
        {
            var item = script.Items[i];
            Assert.Equal(ScriptFormat.WaitExecutor, item.Executor);
            Assert.Equal(waits[i].Seconds, item.Params.GetDouble("seconds", -1));
            Assert.Equal(waits[i].Type, item.Params.GetString("src_type"));
            Assert.Equal(waits[i].Command, item.Params.GetString("src_command"));
        }
    }

    [Fact]
    public void Legacy_power_step_uses_numeric_voltage_and_rejects_invalid_values()
    {
        var path = Path.Combine(_tempDir, "power.xlsx");
        using var workbook = new XLWorkbook();
        var groups = workbook.AddWorksheet("TestGroup");
        groups.Cell("A1").Value = "Part Group";
        groups.Cell("B1").Value = "Sequence";
        groups.Cell("C1").Value = "TEST?";
        groups.Cell("A2").Value = "Initial";
        groups.Cell("B2").Value = 1;
        groups.Cell("C2").Value = "√";
        workbook.AddWorksheet("CAN-Diag").Cell("A1").Value = "CAN Message";
        var steps = workbook.AddWorksheet("Initial");
        steps.Cell("A1").Value = "Function";
        steps.Cell("B1").Value = "Type";
        steps.Cell("C1").Value = "Step No.";
        XLCellValue[] voltages = [14, 13.8, "abc", -1, "NaN", "Infinity", ""];
        for (var i = 0; i < voltages.Length; i++)
        {
            steps.Cell(i + 2, 1).Value = "Initial";
            steps.Cell(i + 2, 2).Value = "Power";
            steps.Cell(i + 2, 3).Value = voltages[i];
        }
        workbook.SaveAs(path);

        var script = ExcelScriptLoader.Load(path, _profiles, BenchConfig.CreateLabViewDefault());
        Assert.Equal(voltages.Length, script.Items.Count);
        Assert.Equal(ScriptFormat.LabViewExecutor, script.Items[0].Executor);
        Assert.Equal("Power", script.Items[0].Params.GetString("lv_type"));
        Assert.Equal("14", script.Items[0].Params.GetString("lv_command"));
        Assert.Equal(ScriptFormat.LabViewExecutor, script.Items[1].Executor);
        Assert.Equal(13.8, ScriptLabViewExecutor.ParsePowerVoltage(script.Items[1].Params.GetString("lv_command")));
        Assert.All(script.Items.Skip(2), item => Assert.True(ExcelScriptLoader.IsUnavailable(item)));
    }

    [Theory]
    [InlineData(14.0, 5.0, true)]
    [InlineData(14.0, 200.0, false)]
    [InlineData(14.0, 0.0, false)]
    [InlineData(double.NaN, 5.0, false)]
    public void Manual_power_configuration_checks_voltage_and_single_station_current(double volts, double limit, bool valid)
    {
        var station = new DmcManualConfig { MaxManualCurrentAmps = 35 };
        if (valid)
            station.ValidateManualPower(volts, limit);
        else
            Assert.Throws<InvalidOperationException>(() => station.ValidateManualPower(volts, limit));
    }

    [Fact]
    public void Manual_power_uses_the_shared_ceiling_on_modules_without_an_override()
    {
        var selected = new DmcManualConfig { PowerAddress = "VISA:Power" };
        var approved = new DmcManualConfig { PowerAddress = "VISA:Power", MaxManualCurrentAmps = 5 };
        var otherSupply = new DmcManualConfig { PowerAddress = "VISA:Other", MaxManualCurrentAmps = 35 };
        DmcManualConfig[] sameBench = [selected, approved, otherSupply];
        selected.ValidateManualPower(14, 5, sameBench);
        Assert.Throws<InvalidOperationException>(() => selected.ValidateManualPower(14, 5.01, sameBench));
        Assert.Throws<InvalidOperationException>(() => selected.ValidateManualPower(14, 0.01, [selected, otherSupply]));
    }

    [Theory]
    [InlineData(false, 0, true)]
    [InlineData(false, 0.5, true)]
    [InlineData(false, 14, false)]
    [InlineData(true, 0, false)]
    [InlineData(true, 14, false)]
    [InlineData(false, double.NaN, false)]
    public void Manual_power_requires_off_readback_and_near_zero_voltage(bool outputOn, double volts, bool verifiedOff)
    {
        Assert.Equal(verifiedOff, new DmcPowerStatus(outputOn, 14, volts, 0).IsVerifiedOff);
    }

    [Theory]
    [InlineData("8676CamSettingJ5_CH1[4_0_1920_1080_30]", 4, 1, "1B000000510201800738041E58002C009400010400050024000168")]
    [InlineData("8676CamSettingJ5_CH2[4_1_1920_1080_30]", 4, 2, "1B000000510202800738041E58002C009400010400050024000167")]
    [InlineData("8676CamSettingJ6_CH1[5_0_1920_1080_30]", 5, 1, "1B000000510201800738041E58002C009400010400050024000168")]
    [InlineData("8676CamSettingJ6_CH2[5_1_1920_1080_30]", 5, 2, "1B000000510202800738041E58002C009400010400050024000167")]
    public void Legacy_camera_para_matches_the_captured_timing_frame(string command, int board, int channel, string frame)
    {
        var timing = LegacyCameraTiming.Parse(command);
        Assert.Equal(board, timing.CardIndex);
        Assert.Equal(channel, timing.Channel);
        Assert.Equal(frame, Convert.ToHexString(timing.BuildSetFrame()));
    }

    [Theory]
    [InlineData("8676CamSettingJ5_CH1[5_0_1920_1080_30]")]
    [InlineData("8676CamSettingJ6_CH2[5_0_1920_1080_30]")]
    [InlineData("8676CamSettingJ5_CH1[4_0_1920_1080_60]")]
    public void Legacy_camera_para_rejects_unverified_board_channel_or_timing(string command) =>
        Assert.Throws<FormatException>(() => LegacyCameraTiming.Parse(command));

    [Theory]
    [InlineData(2, "08000000300C02B9", "09000000300C0201B7", true)]
    [InlineData(3, "08000000300C03B8", "09000100300C0301B5", true)]
    [InlineData(2, "08000000300C02B9", "09000000300C0200B8", false)]
    public void Legacy_lvds_touch_checks_the_board_reply(int channel, string request, string reply, bool expected)
    {
        Assert.Equal(request, Convert.ToHexString(LegacyLvdsBoardProtocol.BuildTouchRequest(channel)));
        Assert.Equal(expected, LegacyLvdsBoardProtocol.ParseTouchReply(Convert.FromHexString(reply), channel));
    }

    [Theory]
    [InlineData("100000005007009B09A3099A097F091D", 2459, 2467, 2458, 2431)]
    [InlineData("10000000500700B709BD09C309BD0980", 2487, 2493, 2499, 2493)]
    [InlineData("10000000500700000000000000000098", 0, 0, 0, 0)]
    public void Legacy_lvds_poc_reads_four_millivolt_values(string reply, ushort first, ushort second, ushort third, ushort fourth)
    {
        Assert.Equal("08000000500700A0", Convert.ToHexString(LegacyLvdsBoardProtocol.BuildPocRequest()));
        Assert.Equal(new[] { first, second, third, fourth }, LegacyLvdsBoardProtocol.ParsePocReply(Convert.FromHexString(reply)));
    }

    [Fact]
    public void Legacy_lvds_rejects_wrong_channel_bad_checksum_and_truncation()
    {
        Assert.Throws<InvalidDataException>(() => LegacyLvdsBoardProtocol.ParseTouchReply(Convert.FromHexString("09000100300C0301B5"), 2));
        Assert.Throws<InvalidDataException>(() => LegacyLvdsBoardProtocol.ParseTouchReply(Convert.FromHexString("09000100300C0301B4"), 3));
        Assert.Throws<InvalidDataException>(() => LegacyLvdsBoardProtocol.ParsePocReply(Convert.FromHexString("100000005007009B09A3099A097F09")));
    }

    [Fact]
    public void Legacy_workbook_loads_touch_without_instruction_sheet_entry()
    {
        var path = Path.Combine(_tempDir, "legacy-lvds-touch.xlsx");
        using var workbook = new XLWorkbook();
        workbook.AddWorksheet("TestGroup").Cell("A1").InsertData(new[] { new object[] { "Part Group", "Sequence", "TEST?" }, ["LVDS_Test", 1, "√"] });
        workbook.AddWorksheet("CAN-Diag");
        workbook.AddWorksheet("LVDS_Test").Cell("A1").InsertData(new[]
        {
            new object[] { "Function", "Type", "CAN Message", "Limit(Min.)", "Limit(Max.)", "Unit" },
            ["LvdsResult", "LvdsTouch", "ABT-LvdsTouch[1_1]", 1, 1, "bool"],
        });
        workbook.SaveAs(path);

        var item = Assert.Single(ExcelScriptLoader.Load(path, _profiles, BenchConfig.CreateLabViewDefault()).Items);
        Assert.Equal(ScriptFormat.LabViewExecutor, item.Executor);
        Assert.Equal("LvdsTouch", item.Params.GetString("lv_type"));
    }

    [Theory]
    [InlineData("1.000 00kHz", 1000)]
    [InlineData("1000Hz", 1000)]
    [InlineData("1.00E3", 1000)]
    public void Legacy_dsg815_lf_reads_hertz(string response, double expected) =>
        Assert.Equal(expected, RigolDsg815LfStep.ParseFrequency(response));

    [Theory]
    [InlineData("OMS1", "34")]
    [InlineData("OMS2", "33")]
    [InlineData("RESERVE", "30")]
    public void Legacy_io_adc_result_uses_powered_criterion_and_checks_the_echoed_channel(string signal, string channel)
    {
        var path = Path.Combine(_tempDir, $"legacy-adc-{signal}.xlsx");
        var command = $"DCAN(U)::read MCU_{signal}_LED_PWR_12V_ADC";
        using var workbook = new XLWorkbook();
        workbook.AddWorksheet("TestGroup").Cell("A1").InsertData(new[] { new object[] { "Part Group", "Sequence", "TEST?" }, ["IO", 1, "√"] });
        workbook.AddWorksheet("CAN-Diag").Cell("A1").InsertData(new[]
        {
            new[] { $"{command}1_ReSult", "31 03 C1 09", "71 03 C1 09 04 02 01" },
            [$"{command}2_ReSult", "31 03 C1 09", "71 03 C1 09 04 02 01"],
        });
        workbook.AddWorksheet("CAN_Jugde_F").Cell("A1").InsertData(new[]
        {
            new object[] { $"{command}1_ReSult", "Byte;9,2", 0.0061, 0, 0, 0.1, "V" },
            [$"{command}2_ReSult", "Byte;9,2", 0.0061, 0, 8.5, 16.5, "V"],
        });
        workbook.AddWorksheet("IO").Cell("A1").InsertData(new[]
        {
            new[] { "Function", "Type", "CAN Message" },
            ["IO", "UDS_Jugde_F", $"{command}_ReSult"],
        });
        workbook.SaveAs(path);

        var bench = BenchConfig.CreateLabViewDefault();
        bench.Stations[0].LegacyDcan = new UdsNodeConfig
        {
            Confirmed = true, CanChannel = 3, RequestId = 0x756, ResponseId = 0x7D6, TxDataLength = 64,
        };
        var item = Assert.Single(ExcelScriptLoader.Load(path, _profiles, bench).Items);
        Assert.Equal(ScriptFormat.UdsExecutor, item.Executor);
        Assert.Equal("31 03 C1 09", item.Params.GetString("src_dict_command"));
        var expected = BytePattern.Parse(item.Params.GetString("expect"));
        var response = ScriptFormat.ParseHex($"71 03 C1 09 04 02 01 00 {channel} 08 C4");
        Assert.True(expected.Matches(response));
        var judge = Assert.IsType<System.Text.Json.Nodes.JsonObject>(Assert.Single(Assert.IsType<System.Text.Json.Nodes.JsonArray>(item.Params["judges"])));
        var measure = ScriptUdsExecutor.Evaluate(judge, response);
        Assert.True(measure.Pass);
        Assert.Equal(13.6884, measure.Numeric!.Value, 4);
        response[8] = 0xFF;
        Assert.False(expected.Matches(response));
    }

    [Theory]
    [InlineData(1, 1, 17)]
    [InlineData(1, 25, 41)]
    [InlineData(2, 1, 17)]
    [InlineData(2, 25, 41)]
    [InlineData(3, 1, 17)]
    [InlineData(3, 25, 41)]
    public void Manual_relay_commands_only_address_the_selected_board_channels(int board, int kl30, int ign)
    {
        var station = new DmcManualConfig { ModuleId = board, Kl30Channel = kl30, IgnitionChannel = ign };
        var outputs = new string('0', 48).ToCharArray();
        var previousChannel = kl30 == 1 ? 25 : 1;
        outputs[previousChannel - 1] = '1';
        var commands = new List<string>();
        string Send(string command)
        {
            commands.Add(command);
            var channel = int.Parse(command.AsSpan(5, 2));
            outputs[channel - 1] = command[^1];
            return command + ",OK";
        }
        string Read() => new(outputs);
        var ct = CancellationToken.None;

        Assert.Equal((true, false), station.OperateRelays("KL30", true, ct, Read, Send));
        Assert.Equal((true, true), station.OperateRelays("IGON_CDCU", true, ct, Read, Send));
        Assert.Equal((false, true), station.OperateRelays("KL30", false, ct, Read, Send));
        Assert.Equal((false, false), station.OperateRelays("IGON_CDCU", false, ct, Read, Send));
        Assert.Equal((false, false), station.OperateRelays("KL30", false, ct, Read, Send));
        Assert.Equal(new[] { $"M{board:X}DOC{kl30:D2}S1", $"M{board:X}DOC{ign:D2}S1",
            $"M{board:X}DOC{kl30:D2}S0", $"M{board:X}DOC{ign:D2}S0" }, commands);
        Assert.Equal('1', outputs[previousChannel - 1]);
        Assert.Throws<InvalidOperationException>(() => station.OperateRelays("KL30", true, ct, Read, c => c + ",OK"));
    }

    [Fact]
    public void Blcan_relay_updates_only_the_mapped_board_output_and_checks_readback()
    {
        var mapping = new DmcManualConfig { ModuleId = 1, Kl30Channel = 1, IgnitionChannel = 17, CanRelays = new() { ["BLCAN"] = new(1, 3), ["ICAN"] = new(1, 4) } };
        var outputs = new string('0', 48).ToCharArray();
        outputs[0] = outputs[16] = '1';
        string Read() => new(outputs);
        var ct = CancellationToken.None;

        Assert.True(mapping.OperateCanRelay("BLCAN", true, ct, Read, command =>
        {
            Assert.Equal("M1DOC03S1", command);
            outputs[2] = '1';
            return command + ",OK";
        }));
        Assert.True(mapping.OperateCanRelay("BLCAN", null, ct, Read, _ => throw new InvalidOperationException("Read must not write.")));
        Assert.Equal('1', outputs[0]);
        Assert.Equal('1', outputs[16]);
        Assert.Throws<InvalidOperationException>(() =>
            mapping.OperateCanRelay("BLCAN", false, ct, Read, command => command + ",OK"));

        var commands = new List<string>();
        var originals = new Dictionary<int, bool>();
        Assert.True(mapping.OperateCanRelay("ICAN", true, ct, Read, command =>
        {
            commands.Add(command);
            outputs[command.Contains("C03", StringComparison.Ordinal) ? 2 : 3] = command[^1];
            return command + ",OK";
        }, (channel, state) => originals.TryAdd(channel, state)));
        Assert.Equal(["M1DOC03S0", "M1DOC04S1"], commands);
        Assert.True(originals[3]);
        Assert.False(originals[4]);
    }

    [Fact]
    public async Task Legacy_blcan_sends_on_dcan_and_matches_on_main_canfd1()
    {
        var path = Path.Combine(_tempDir, "blcan.xlsx");
        using var workbook = new XLWorkbook();
        var groups = workbook.AddWorksheet("TestGroup");
        groups.Cell("A1").Value = "Part Group";
        groups.Cell("B1").Value = "Sequence";
        groups.Cell("C1").Value = "TEST?";
        groups.Cell("A2").Value = "CAN";
        groups.Cell("B2").Value = 1;
        groups.Cell("C2").Value = "√";
        var dict = workbook.AddWorksheet("CAN-Diag");
        dict.Cell("A1").Value = "CAN Message";
        dict.Cell("B1").Value = "Command";
        dict.Cell("C1").Value = "Respond";
        dict.Cell("A2").Value = "BLCAN";
        dict.Cell("B2").Value = "0x793:02 10 01 AA AA AA AA AA";
        dict.Cell("C2").Value = "0x79B:06 50 01 00 32 00 C8 AA";
        var steps = workbook.AddWorksheet("CAN");
        steps.Cell("A1").Value = "Function";
        steps.Cell("B1").Value = "Type";
        steps.Cell("C1").Value = "CAN Message";
        steps.Cell("A2").Value = "CAN";
        steps.Cell("B2").Value = "CANFD1";
        steps.Cell("C2").Value = "BLCAN";
        workbook.SaveAs(path);

        var hub = await CreateSimHubAsync();
        var script = ExcelScriptLoader.Load(path, _profiles, hub.Bench);
        var item = Assert.Single(script.Items);
        Assert.Equal("BLCAN", item.Params.GetString("legacy_can_forward_relay"));
        Assert.Equal("0x793:02 10 01", item.Params.GetString("src_dict_response"));
        var expected = CanRespond.Parse(item.Params.GetString("respond"));
        Assert.True(expected.Matches(new CanFrame(0x793, [0x02, 0x10, 0x01, 0x55, 0x55, 0x55, 0x55, 0x55])));
        Assert.False(expected.Matches(new CanFrame(0x793, [0x02, 0x10, 0x03, 0x55, 0x55, 0x55, 0x55, 0x55])));
        Assert.False(expected.Matches(new CanFrame(0x79B, [0x06, 0x50, 0x01, 0x00, 0x96, 0x01, 0xF4, 0x55])));
        var frames = new List<(int Channel, bool IsTx, uint Id)>();
        hub.ScriptCanFrame += (channel, isTx, frame) => frames.Add((channel, isTx, frame.Id));
        var result = await ScriptDebugRunner.RunAsync(hub, ExecutorRegistry.CreateDefault(), L243,
            new TestProject { ProductId = L243.Id }, item);

        Assert.Equal(TestStatus.Pass, result.Status);
        Assert.Equal(new[] { (3, true, 0x793u), (1, false, 0x793u) }, frames);
        Assert.Contains("simulated echo", Assert.Single(result.Raw).Response);
    }

    [Fact]
    public void Legacy_io_fault_start_uses_the_observed_ack_and_keeps_results_strict()
    {
        var path = Path.Combine(_tempDir, "io-fault-start.xlsx");
        using var workbook = new XLWorkbook();
        var groups = workbook.AddWorksheet("TestGroup");
        groups.Cell("A1").InsertData(new[] { new object[] { "Part Group", "Sequence", "TEST?" }, ["IO", 1, "√"] });

        const string oms = "DCAN(U)::MCU_OMS_LED_PWR_FAULTN";
        const string dms = "DCAN(U)::MCU_DMS_LED_PWR_FAULTN";
        const string read = "DCAN(U)::MCU_DMS_LED_PWR_FAULTN_ReSult";
        const string other = "DCAN(U)::AnotherRoutine";
        var dictionary = workbook.AddWorksheet("CAN-Diag");
        dictionary.Cell("A1").InsertData(new[]
        {
            new[] { "CAN Message", "Command", "Respond" },
            [oms, "31 01 C1 00 02 01 15 00", "71 01 C1 00 02 01 15"],
            [dms, "31 01 C1 00 02 01 0F 0C", "71 01 C1 00 02 0F 0C"],
            [read, "31 03 C1 00", "71 03 C1 00 04 02 01 0F 0C FF"],
            [other, "31 01 C1 00 02 01 0F 0C", "71 01 C1 00 02 0F 0C"],
        });
        var steps = workbook.AddWorksheet("IO");
        steps.Cell("A1").InsertData(new[]
        {
            new[] { "Function", "Type", "CAN Message" },
            ["IO", "UDS", oms], ["IO", "UDS", dms], ["IO", "UDS", read], ["IO", "UDS", other],
        });
        workbook.SaveAs(path);

        var bench = BenchConfig.CreateLabViewDefault();
        bench.Stations[0].LegacyDcan = new UdsNodeConfig
        {
            Confirmed = true, CanChannel = 3, RequestId = 0x756, ResponseId = 0x7D6, TxDataLength = 64,
        };
        var items = ExcelScriptLoader.Load(path, _profiles, bench).Items;
        Assert.Equal(4, items.Count);

        foreach (var item in items.Take(2))
        {
            Assert.Equal(ScriptFormat.UdsExecutor, item.Executor);
            Assert.Equal("71 01 C1 00", item.Params.GetString("src_dict_response"));
            var ack = BytePattern.Parse(item.Params.GetString("expect"));
            Assert.True(ack.Matches([0x71, 0x01, 0xC1, 0x00]));
            Assert.True(ack.Matches([0x71, 0x01, 0xC1, 0x00, 0x00]));
            Assert.False(ack.Matches([0x71, 0x01, 0xC1]));
            Assert.False(ack.Matches([0x71, 0x03, 0xC1, 0x00]));
            Assert.False(ack.Matches([0x71, 0x01, 0xC1, 0x01]));
            Assert.False(ack.Matches([0x7F, 0x31, 0x22]));
        }

        var readResult = BytePattern.Parse(items[2].Params.GetString("expect"));
        Assert.False(readResult.Matches([0x71, 0x03, 0xC1, 0x00]));
        Assert.False(readResult.Matches([0x71, 0x03, 0xC1, 0x00, 0x04, 0x02, 0x01, 0x0F, 0x0C, 0x00]));
        Assert.True(readResult.Matches([0x71, 0x03, 0xC1, 0x00, 0x04, 0x02, 0x01, 0x0F, 0x0C, 0xFF]));
        Assert.Equal("71 01 C1 00 02 0F 0C", items[3].Params.GetString("expect"));
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "M57TestPlatform.sln")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing M57TestPlatform.sln.");
    }

    private async Task<DeviceHub> CreateSimHubAsync(BenchConfig? bench = null)
    {
        var hub = new DeviceHub
        {
            Station = new StationConfig { Index = 0, Name = "Station 1" },
            Bench = bench ?? BenchConfig.CreateLabViewDefault()
        };
        await hub.StartSimulationAsync(L243, ownBench: false, unitIndex: 0);
        _hubs.Add(hub);
        return hub;
    }

    private string CreateFastCycleWorkbook()
    {
        var path = Path.Combine(_tempDir, $"cycle-{Guid.NewGuid():N}.xlsx");
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("电源");
        var header = new[]
        {
            "Cycle", "Cycle No.", "Step", "Voltage", "ACC", "IG1",
            "VBAT1", "VBAT2", "VBAT3", "VBAT4", "Work", " Time", "",
            "CurrentQ_Relay", "Interval Time(s)", "Wait(s)"
        };
        for (var c = 0; c < header.Length; c++)
            if (header[c].Length > 0) ws.Cell(1, c + 1).SetValue(header[c]);
        ws.Cell(2, 12).SetValue("Hour");
        ws.Cell(2, 13).SetValue("Minute");
        ws.Range(1, 12, 1, 13).Merge();
        ws.Cell(3, 1).Value = 1;
        ws.Cell(3, 2).Value = 1;
        ws.Cell(3, 3).SetValue("1.1");
        ws.Cell(3, 4).Value = 13.8;
        ws.Cell(3, 5).SetValue("OFF");
        ws.Cell(3, 6).SetValue("ON");
        for (var c = 7; c <= 10; c++) ws.Cell(3, c).SetValue("ON");
        ws.Cell(3, 11).SetValue("ON");
        ws.Cell(3, 12).Value = 0;
        ws.Cell(3, 13).Value = 40;
        wb.SaveAs(path);
        return path;
    }

    // ============================ 1. LXI RSU 机箱与通道矩阵 ============================

    [Fact]
    public void Rsu_frames_checksum_and_validation_match_protocol()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        Assert.True(IPAddress.TryParse(rsu.ResolveCardIp(0), out _));
        Assert.True(IPAddress.TryParse(rsu.ResolveCardIp(6), out _));
        Assert.NotEqual(rsu.ResolveCardIp(0), rsu.ResolveCardIp(6));

        var frames = new[]
        {
            LxiRsuClient.BuildRsuFrame(LxiCardType.M32X4, 2, 0x01, 0x02, 5, 1),
            LxiRsuClient.BuildBroadcastQueryFrame(),
            LxiRsuClient.BuildHardwareResetFrame(LxiCardType.M32X4, 2),
            LxiRsuClient.BuildReplyControlFrame(LxiCardType.M32X4, 2, enableReply: true),
            LxiRsuClient.BuildReleaseAllFrame(LxiCardType.M32X4, 2),
            LxiRsuClient.BuildMatrixSwitchFrame(2, channel: 5, bus: 1),
            LxiRsuClient.BuildMatrixBusResistorFrame(2, busMask: 0x0F),
            LxiRsuClient.BuildLoadSwitchFrame(LxiCardType.L2402, 0, channel: 3, LxiLoadMode.Load1OnPwrNc),
            LxiRsuClient.BuildDioReadDiFrame(3, group: 0xB1),
            LxiRsuClient.BuildDioWriteDoFrame(3, group: 0xB1, new byte[] { 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1 }),
            LxiRsuClient.BuildDioReadDoFrame(3, group: 0xB1),
            LxiRsuClient.BuildPwmiReadFrame(4, channel: 1),
            LxiRsuClient.BuildPwmoWriteFrame(5, channel: 1, frequencyHz: 200, dutyPercent: 50, phaseDeg: 0, enable: true),
            LxiRsuClient.BuildPwmoClearAllFrame(5),
            LxiRsuClient.BuildAiReadSingleFrame(6, channel: 1),
            LxiRsuClient.BuildAoWriteFrame(7, channel: 1, volts: 5.0),
        };

        foreach (var frame in frames)
        {
            Assert.True(frame.Length >= 8);
            byte expectedCs = LxiRsuClient.ComputeChecksum(frame.AsSpan(0, frame.Length - 1));
            Assert.Equal(expectedCs, frame[^1]);
        }

        // 有效应答可通过校验（应答帧头为 0x55 0xAA）；篡改校验和或卡类型不匹配必须抛出异常
        var validRsp = LxiRsuClient.BuildMatrixSwitchFrame(2, channel: 5, bus: 1);
        validRsp[0] = 0x55;
        validRsp[1] = 0xAA;
        validRsp[^1] = LxiRsuClient.ComputeChecksum(validRsp.AsSpan(0, validRsp.Length - 1));
        LxiRsuClient.ValidateResponse(validRsp, LxiCardType.M32X4, validRsp.Length);

        var badChecksum = (byte[])validRsp.Clone();
        badChecksum[^1] ^= 0x55;
        Assert.ThrowsAny<Exception>(() => LxiRsuClient.ValidateResponse(badChecksum, LxiCardType.M32X4, badChecksum.Length));
        Assert.ThrowsAny<Exception>(() => LxiRsuClient.ValidateResponse(validRsp, LxiCardType.DIO45, validRsp.Length));
        Assert.ThrowsAny<Exception>(() => LxiRsuClient.ValidateResponse(validRsp.AsSpan(0, 4), LxiCardType.M32X4, validRsp.Length));
    }

    [Fact]
    public async Task Rsu_simulated_matrix_load_dio_pwm_ai_ao_and_named_switches_work_end_to_end()
    {
        using var rsu = new LxiRsuClient(simulated: true);

        await rsu.SetMatrixChannelAsync(2, channel: 5, bus: 1);
        Assert.Equal((byte)1, rsu.GetMatrixChannelBus(2, 5));
        await rsu.SetMatrixBusResistorAsync(2, 0x05);

        await rsu.SetLoadChannelAsync(LxiCardType.L2402, 0, channel: 3, LxiLoadMode.Load1OnPwrNc);
        Assert.Equal(LxiLoadMode.Load1OnPwrNc, rsu.GetLoadChannelMode(LxiCardType.L2402, 0, 3));

        await rsu.SetDioOutputPinAsync(3, pin: 1, high: true);
        Assert.True(rsu.GetDioOutputPin(3, 1));
        var di = await rsu.ReadDioInputGroupAsync(3, group: 0xB1);
        Assert.Equal(15, di.Length);

        await rsu.SetPwmOutputAsync(5, channel: 2, frequencyHz: 250, dutyPercent: 40, enable: true);
        var pwm = await rsu.ReadPwmInputAsync(4, channel: 2);
        Assert.Equal(250, pwm.FrequencyHz, 1);
        Assert.Equal(40, pwm.DutyPercent, 1);

        await rsu.SetAoVoltageAsync(7, channel: 1, volts: 4.5);
        double aiVolts = await rsu.ReadAiVoltageAsync(6, channel: 1);
        Assert.False(double.IsNaN(aiVolts));

        var swText = await rsu.ExecuteNamedSwitchAsync("ActiveH", slotIndex: 0);
        Assert.Contains("ActiveH", swText, StringComparison.OrdinalIgnoreCase);
        Assert.True(rsu.GetNamedRelayStates()["ActiveH"]);

        var btText = await rsu.ExecuteNamedSwitchAsync("BT", slotIndex: 0);
        Assert.Contains("BT", btText, StringComparison.OrdinalIgnoreCase);

        await rsu.ReleaseAllRelaysAsync(LxiCardType.M32X4, 2);
        Assert.Equal((byte)0, rsu.GetMatrixChannelBus(2, 5));
        Assert.NotEmpty(rsu.SentFrames);

        Assert.Equal(100, LxiAiNativeClient.GenerateSineWave(1.0, 1000, 10000, 100).Length);
        Assert.Equal(1.0, LxiAiNativeClient.ComputeRms(LxiAiNativeClient.GenerateSineWave(1.0, 1000, 10000, 1000)), 2);
    }

    // ============================ 2. 丰柯 CAN / LIN / Switch / UDS / SSH ============================

    [Fact]
    public async Task Fengke_lin_adapter_uds_switch_can_and_ssh_work_in_simulation_and_native_layouts_match()
    {
        // fkvcimessage.h: #pragma pack(4) _FkVciLinDataType (8B + 4B + 4B + 8B = 24B)
        Assert.Equal(24, Marshal.SizeOf<FkNative.VciLinData>());
        Assert.Equal(16, (int)Marshal.OffsetOf<FkNative.VciLinData>(nameof(FkNative.VciLinData.Data)));
        // vci_uds_def.h: 4 ints/uints (16B) + 4 bytes (4B) = 20B
        Assert.Equal(20, Marshal.SizeOf<FkNative.VciUdsRequestStatus>());

        Assert.Equal((byte)0x80, FkVciLinAdapter.ComputePid(0x00));
        Assert.Equal((byte)0x3C, FkVciLinAdapter.ComputePid(0x3C));
        Assert.Equal((byte)0x7D, FkVciLinAdapter.ComputePid(0x3D));

        byte[] payload = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
        // 0x3C 诊断帧按 LIN 2.x 规范强制使用 Classic 校验，不受 enhanced 参数影响
        Assert.Equal(
            FkVciLinAdapter.ComputeChecksum(0x3C, payload, enhanced: false),
            FkVciLinAdapter.ComputeChecksum(0x3C, payload, enhanced: true));
        Assert.NotEqual(
            FkVciLinAdapter.ComputeChecksum(0x20, payload, enhanced: false),
            FkVciLinAdapter.ComputeChecksum(0x20, payload, enhanced: true));

        var linFrame = new LinFrame(0x20, payload, EnhancedChecksum: true);
        var native = FkVciLinAdapter.ToNative(linFrame);
        var roundTrip = FkVciLinAdapter.FromNative(in native);
        Assert.Equal(linFrame.LinId, roundTrip.LinId);
        Assert.Equal(linFrame.Dlc, roundTrip.Dlc);
        Assert.Equal(linFrame.Data, roundTrip.Data);
        Assert.True(roundTrip.EnhancedChecksum);

        using var lin = new FkVciLinAdapter { Simulated = true };
        lin.Open(0, 0, 19200, master: true);
        Assert.True(lin.IsConnected);
        var rxLin = lin.Transmit(linFrame);
        Assert.Equal(payload, rxLin.Data);
        Assert.True(lin.StartSchedule([(linFrame, 20u)]));
        Assert.True(lin.StopSchedule());
        Assert.Empty(lin.Receive());
        lin.Close();

        await using var uds = new FkVciUdsTransport(0, 0, 0x7E0, 0x7E8) { Simulated = true };
        Assert.True(uds.IsConnected);
        await uds.SendAsync([0x22, 0xF1, 0x90], functional: false, CancellationToken.None);
        var rsp = await uds.ReceiveAsync(1000, CancellationToken.None);
        Assert.Equal((byte)0x62, rsp[0]);
        Assert.True(uds.StartTesterPresent());
        Assert.True(uds.StopTesterPresent());

        using var ssh = new FkSshClient { Simulated = true };
        Assert.True(ssh.Connect("192.168.1.120", 22, "root"));
        Assert.True(ssh.IsConnected);
        Assert.Contains("iperf3", ssh.ExecuteCommand("iperf3 -v"), StringComparison.Ordinal);
        Assert.True(ssh.StartAsyncCommand("iperf3 -s"));
        ssh.StopAsyncCommand();
        ssh.Close();

        using var sw = new FkSwitchClient();
        Assert.False(sw.IsConnected);
        Assert.False(sw.DownloadFile("/tmp/test.log", Path.Combine(_tempDir, "test.log")));
        Assert.False(sw.ConfigureNetwork(Path.Combine(_tempDir, "missing.json"), ""));
        Assert.False(sw.SyncNetwork(Path.Combine(_tempDir, "sync.json"), ""));
        Assert.False(sw.SetupAutostart(""));
        Assert.False(sw.ConfigureSystem("--invalid-option", "192.168.1.120"));
    }

    [Fact]
    [Trait("Category", "Hardware")]
    public void Fengke_native_sdk_and_device_scan_hardware_check()
    {
        using var sw = new FkSwitchClient();
        Assert.Equal(FkNative.IsAvailable(FkNative.SwitchLib), sw.ConfigureSystem("--iperf3cpu 1", "192.168.1.120"));
        Assert.NotNull(FkVciCanAdapter.ScanDevices());
    }

    // ============================ 3. LabVIEW 有符号 I8@ / rx_only / 占位符 ============================

    [Fact]
    public async Task LabView_signed_I8_judge_rx_only_can_and_placeholder_expansion_work()
    {
        var wbPath = Path.Combine(_tempDir, $"lv-features-{Guid.NewGuid():N}.xlsx");
        using (var wb = new XLWorkbook())
        {
            static void Fill(IXLWorksheet ws, params string[][] rows)
            {
                for (var r = 0; r < rows.Length; r++)
                    for (var c = 0; c < rows[r].Length; c++)
                    {
                        var text = rows[r][c];
                        if (text.Length == 0) continue;
                        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
                            n.ToString("R", CultureInfo.InvariantCulture) == text)
                            ws.Cell(r + 1, c + 1).Value = n;
                        else
                            ws.Cell(r + 1, c + 1).SetValue(text);
                    }
            }

            Fill(wb.AddWorksheet("TestGroup"),
                new[] { "Part Group", "Sequence", "TEST?" },
                new[] { "Diag", "P", "√" });

            Fill(wb.AddWorksheet("CAN-Diag"),
                new[] { "Read_Temp", "22 F1 01", "62 F1 01" },
                new[] { "Rx_Status", "", "0x332: 01 02 03 04 00 00 00 00" },
                new[] { "Write_BT_Data", "31 01 03 32 03 FE 20 %17S 00", "71 01 03 32" });

            Fill(wb.AddWorksheet("CAN_Jugde_F"),
                new[] { "CAN Message", "CAN DATA", "Factor", "Offset", "Min.", "Max.", "Unit", "TestGroup" },
                new[] { "I8@Read_Temp", "Byte;4,1", "1", "0", "-40", "108", "C", "" });

            Fill(wb.AddWorksheet("Diag"),
                new[] { "Function", "Type", "CAN Message", "Limit(Min.)", "Limit(Max.)", "Unit", "TestGroup" },
                new[] { "Temp", "UDS2_Jugde_F", "Read_Temp", "-40", "108", "C", "" },
                new[] { "Rx", "CANFDB2", "Rx_Status" },
                new[] { "BT", "UDS2BT1", "Write_BT_Data" });

            wb.SaveAs(wbPath);
        }

        var bench = BenchConfig.CreateLabViewDefault();
        bench.UdsNodes["2"] = new UdsNodeConfig
        {
            Confirmed = true, CanChannel = 2, RequestId = 0x756, ResponseId = 0x7D6, FunctionalId = 0x7DF,
            TxDataLength = 64, Padding = 0x55, Description = "Confirmed UDS2 for test",
        };
        var script = ExcelScriptLoader.Load(wbPath, _profiles, bench);
        Assert.All(script.Items, i => Assert.False(ExcelScriptLoader.IsUnavailable(i)));

        // 1) I8@ 有符号判定编译出 signed = true，且 0-based Byte;4,1 映射至 1-based Byte;5,1（下标 4）
        var tempItem = script.Items.Single(i => i.Name == "Read_Temp");
        var judge = tempItem.Params["judges"]!.AsArray()[0]!.AsObject();
        Assert.True(judge["signed"]?.GetValue<bool>());

        var pat = BytePattern.Parse("62 F1 01");
        var simTemp = SimulatedData.Build(pat, tempItem.Params["judges"] as JsonArray, 0, violate: false);
        var simFail = SimulatedData.Build(pat, tempItem.Params["judges"] as JsonArray, 0, violate: true);
        Assert.True((sbyte)simTemp[4] >= -40 && (sbyte)simTemp[4] <= 108);
        Assert.False((sbyte)simFail[4] >= -40 && (sbyte)simFail[4] <= 108);

        // 验证负温度 0xE0 (-32℃) 按有符号解码并判 Pass，0x80 (-128℃) 超限判 Fail
        var negOk = ScriptUdsExecutor.Evaluate(judge, [0x62, 0xF1, 0x01, 0x00, 0xE0]);
        Assert.True(negOk.Pass == true);
        Assert.Equal("-32 C", negOk.ValueText);
        var negFail = ScriptUdsExecutor.Evaluate(judge, [0x62, 0xF1, 0x01, 0x00, 0x80]);
        Assert.True(negFail.Pass == false);
        Assert.Equal("-128 C", negFail.ValueText);

        // 2) 空 Request + CAN Expect 编译为 rx_only CAN 步骤；%17S 占位符不再因缺少配置报错
        var rxItem = script.Items.Single(i => i.Name == "Rx_Status");
        Assert.True(rxItem.Params.GetBool("rx_only", false));
        var btItem = script.Items.Single(i => i.Name == "Write_BT_Data");
        Assert.Equal(ScriptFormat.UdsExecutor, btItem.Executor);

        var project = new TestProject { ReportDirectory = Path.Combine(_tempDir, "reports") };
        var hub = await CreateSimHubAsync(bench);
        var registry = ExecutorRegistry.CreateDefault();
        foreach (var item in script.Items)
        {
            var res = await ScriptDebugRunner.RunAsync(hub, registry, L243, project, item, _ => { }, CancellationToken.None);
            Assert.Equal(TestStatus.Pass, res.Status);
        }

        // 3) 含 %17S 合成占位符的步骤在实机模式下必须被拒绝
        await using var realHub = new DeviceHub { Bench = bench };
        var realBtRes = await ScriptDebugRunner.RunAsync(realHub, registry, L243, new TestProject { UseSimulation = false }, btItem, _ => { }, CancellationToken.None);
        Assert.Equal(TestStatus.Error, realBtRes.Status);
    }

    // ============================ 4. 真实 SGM8397 工作簿全量加载、循环运行与故障注入 ============================

    [Fact]
    public async Task Sgm8397_workbooks_run_supported_simulation_and_report_missing_bench_data()
    {
        var root = FindRepoRoot();
        var preDv2Path = Path.Combine(root, "src", "M57.App", "scripts", "Test Sequence", "SGM8397-PreDV2-SequenceV3.5-Unstress.xlsx");
        var dvStressPath = Path.Combine(root, "src", "M57.App", "scripts", "Test Sequence", "SGM8397-Official-DV_SequenceV1.0-stress.xlsx");
        Assert.True(File.Exists(preDv2Path), $"Missing workbook: {preDv2Path}");
        Assert.True(File.Exists(dvStressPath), $"Missing workbook: {dvStressPath}");

        var bench = BenchConfig.CreateLabViewDefault();
        bench.UdsNodes["2"] = new UdsNodeConfig { Confirmed = true, CanChannel = 2, RequestId = 0x756, ResponseId = 0x7D6, FunctionalId = 0x7DF, TxDataLength = 64, Padding = 0x55 };
        bench.UdsNodes["3"] = new UdsNodeConfig { Confirmed = true, CanChannel = 3, RequestId = 0x766, ResponseId = 0x7E6, FunctionalId = 0x7DF, TxDataLength = 64, Padding = 0x55 };
        bench.UdsNodes["4"] = new UdsNodeConfig { Confirmed = true, CanChannel = 4, RequestId = 0x767, ResponseId = 0x7E7, FunctionalId = 0x7DF, TxDataLength = 64, Padding = 0x55 };

        var preDv2 = ExcelScriptLoader.Load(preDv2Path, _profiles, bench);
        var dvStress = ExcelScriptLoader.Load(dvStressPath, _profiles, bench);

        // 源样本若缺 DBC / 字典 / 判据，必须可追溯为 Unavailable（含表名、行号、原因），而非编造通过
        var allUnavailable = preDv2.Items.Concat(preDv2.AuxSheets.Values.SelectMany(x => x))
            .Concat(dvStress.Items).Concat(dvStress.AuxSheets.Values.SelectMany(x => x))
            .Where(ExcelScriptLoader.IsUnavailable)
            .ToList();
        foreach (var item in allUnavailable)
        {
            Assert.False(string.IsNullOrWhiteSpace(item.Params.GetString("need")));
            Assert.False(string.IsNullOrWhiteSpace(item.Params.GetString("reason")));
            Assert.False(string.IsNullOrWhiteSpace(item.Params.GetString("src_sheet")));
            Assert.True(item.Params.GetInt("src_row", 0) > 0);
        }

        // 1) 在 CycleRunner 仿真模式下完整执行 1 轮 PreDV2 序列（TimeScale = 1000 快速完成 Wait）
        var hub = await CreateSimHubAsync(bench);
        var project = new TestProject { ReportDirectory = Path.Combine(_tempDir, "reports") };
        var cyclePath = CreateFastCycleWorkbook();
        var plan = PowerCycleLoader.Load(cyclePath);
        var sequences = CycleSequences.Build(preDv2, preDv2.Items, "Initial", "Sleep");
        var runner = new CycleRunner(L243, project, new RecordingPowerSupply(), new SimulatedRelayBoard());
        var options = new CycleOptions
        {
            Rounds = 1,
            TimeScale = 1000,
            DefaultIntervalSec = 1,
            LogRoot = Path.Combine(_tempDir, "TestLog"),
            SequencePath = preDv2Path,
            CyclePath = cyclePath,
            SystemVersion = "M57TestPlatform_Vtest",
            LogFormat = TestDataFormat.FigKey,
            SaveCanLog = false,
            SaveTdms = false,
        };

        var observedFailures = new List<string>();
        runner.ItemFinished += (_, item, result, _) => {
            if (result.Status is TestStatus.Fail or TestStatus.Error)
                observedFailures.Add($"{item.Id} {item.Params.GetString("src_type")} {item.Params.GetString("src_command")}: {result.Status} {result.Message}");
        };
        var summary = await runner.RunAsync(plan, sequences, new[] { new CycleStation(0, "DUT1", hub) }, options);
        Assert.True(summary.FailSteps == 0, string.Join(Environment.NewLine, observedFailures.Distinct()));
        Assert.Equal(0, summary.IncompletePhases);
        Assert.True(summary.PassSteps > 300);
        Assert.Equal(sequences.NotExecuted.Count, summary.NotExecutedSteps);
        Assert.Equal(summary.NotExecutedSteps > 0 ? "PARTIAL" : "PASS", summary.Overall);
        var dataCsv = Path.Combine(summary.LogDirectory, $"Module1_1_{Path.GetFileName(summary.LogDirectory)}_Data.csv");
        Assert.True(File.Exists(dataCsv));
        Assert.True(FigKeyLog.Gbk.GetString(File.ReadAllBytes(dataCsv)).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length > 10);

        // 2) 验证各类 LabVIEW 步骤（LXI_AI / LvdsGet / Current_N / Current_Q / PWM / LIN2 / ADO / Relay / Eth1 / ETH_Result / SSH）与 FigKeyLog.Rows + 故障注入
        var allPreDv2Steps = preDv2.Items.Concat(preDv2.AuxSheets.Values.SelectMany(x => x)).ToList();
        var registry = ExecutorRegistry.CreateDefault();
        var selectedSamples = new List<TestItemDefinition>();
        foreach (var lvType in new[] { "LXI_AI", "LvdsGet", "Current_N2", "Current_Q", "PWM", "LIN2", "ADO", "Eth1", "ETH_Result" })
        {
            var match = allPreDv2Steps.FirstOrDefault(i =>
                i.Params.GetString("src_type").Equals(lvType, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(match);
            selectedSamples.Add(match!);
        }

        // 补充 Relay（PreDV2 的 Relay 位于 Ethernet_Switched）与 SSH1_Init / SSH1_W / SSH1_Stop 合成步骤
        selectedSamples.AddRange(new[]
        {
            MakeLabViewStep("relay-test", "Relay", "ETH0-T"),
            MakeLabViewStep("ssh-init", "SSH1_Init", "192.168.1.120"),
            MakeLabViewStep("ssh-write", "SSH1_W", "iperf3 -v"),
            MakeLabViewStep("ssh-stop", "SSH1_Stop", "stop"),
        });

        foreach (var step in selectedSamples)
        {
            var res = await ScriptDebugRunner.RunAsync(hub, registry, L243, project, step, _ => { }, CancellationToken.None);
            Assert.True(res.Status == TestStatus.Pass, $"{step.Id}: {step.Params.GetString("src_type")} {step.Name}: {res.Status} {res.Message}");
            Assert.NotEmpty(FigKeyLog.Rows(step, res));
        }

        // 故障注入 -> Current_N2 / ETH_Result 等数值判据步骤应返回 FAIL
        var judgedStep = allPreDv2Steps.First(i => i.Params.GetString("src_type").Equals("Current_N2", StringComparison.OrdinalIgnoreCase));
        hub.SimulateFailure = _ => true;
        try
        {
            var failRes = await ScriptDebugRunner.RunAsync(hub, registry, L243, project, judgedStep, _ => { }, CancellationToken.None);
            Assert.Equal(TestStatus.Fail, failRes.Status);
        }
        finally
        {
            hub.SimulateFailure = null;
        }
    }

    private static TestItemDefinition MakeLabViewStep(string id, string lvType, string command) => new()
    {
        Id = id,
        Group = "Synthetic",
        Name = command,
        Executor = ScriptFormat.LabViewExecutor,
        Params = new JsonObject
        {
            ["lv_type"] = lvType,
            ["lv_command"] = command,
            ["src_type"] = lvType,
        },
    };

    [Fact]
    public async Task Real_mode_without_hardware_never_passes_for_labview_or_unknown_steps()
    {
        await using var hub = new DeviceHub { Bench = BenchConfig.CreateLabViewDefault() };
        var project = new TestProject { UseSimulation = false, ReportDirectory = Path.Combine(_tempDir, "reports") };
        var registry = ExecutorRegistry.CreateDefault();

        foreach (var lvType in new[] { "Current_N2", "Voltage", "PWM", "LXI_AI", "DMM_AC", "LvdsGet", "SavePicture", "ETH_Result", "TSNR1", "SSH1_W", "LIN2", "Unknown_Step_XYZ" })
        {
            var step = MakeLabViewStep($"real-{lvType}", lvType, "CMD");
            var res = await ScriptDebugRunner.RunAsync(hub, registry, L243, project, step, _ => { }, CancellationToken.None);
            Assert.NotEqual(TestStatus.Pass, res.Status);
            Assert.Equal(TestStatus.Error, res.Status);
        }
    }

    [Fact]
    public void OriginalWorkbook_missing_dict_judge_dbc_or_unknown_type_are_unavailable_and_valid_steps_preserved()
    {
        var wbPath = Path.Combine(_tempDir, $"orig-strict-{Guid.NewGuid():N}.xlsx");
        using (var wb = new XLWorkbook())
        {
            var tg = wb.AddWorksheet("TestGroup");
            tg.Cell(1, 1).Value = "Part Group";
            tg.Cell(1, 2).Value = "Sequence";
            tg.Cell(1, 3).Value = "TEST?";
            tg.Cell(2, 1).Value = "Main";
            tg.Cell(2, 2).Value = 1;
            tg.Cell(2, 3).Value = "√";

            var diag = wb.AddWorksheet("CAN-Diag");
            diag.Cell(1, 1).Value = "Keep";
            diag.Cell(1, 2).Value = "Keep";
            diag.Cell(2, 1).Value = "Rx_Only";
            diag.Cell(2, 2).Value = "";
            diag.Cell(2, 3).Value = "0x332: 01 02 03 04 00 00 00 00";

            var main = wb.AddWorksheet("Main");
            main.Cell(1, 1).Value = "Function";
            main.Cell(1, 2).Value = "Type";
            main.Cell(1, 3).Value = "CAN Message";
            // 有效步骤：Keep、直写帧、只接收、合法 Wait
            main.Cell(2, 1).Value = "Keep"; main.Cell(2, 2).Value = "CAN1"; main.Cell(2, 3).Value = "Keep";
            main.Cell(3, 1).Value = "Direct"; main.Cell(3, 2).Value = "CAN1"; main.Cell(3, 3).Value = "0x123: 11 22";
            main.Cell(4, 1).Value = "Rx"; main.Cell(4, 2).Value = "CANFDB2"; main.Cell(4, 3).Value = "Rx_Only";
            main.Cell(5, 1).Value = "Wait"; main.Cell(5, 2).Value = "Wait"; main.Cell(5, 3).Value = "0.1";
            // 缺资料/未知步骤：缺字典 UDS、缺 Judge、缺 DBC、未知 Type
            main.Cell(6, 1).Value = "NoDict"; main.Cell(6, 2).Value = "UDS2"; main.Cell(6, 3).Value = "Unknown_Uds_Cmd";
            main.Cell(7, 1).Value = "NoJudge"; main.Cell(7, 2).Value = "CAN1_Judge_F"; main.Cell(7, 3).Value = "0x123: 11 22";
            main.Cell(8, 1).Value = "NoDbc"; main.Cell(8, 2).Value = "CANDBC"; main.Cell(8, 3).Value = "0x229:SigA";
            main.Cell(9, 1).Value = "UnknownT"; main.Cell(9, 2).Value = "MysteryType_99"; main.Cell(9, 3).Value = "Foo";

            wb.SaveAs(wbPath);
        }

        var bench = BenchConfig.CreateLabViewDefault();
        var script = ExcelScriptLoader.Load(wbPath, _profiles, bench);
        Assert.Equal(8, script.Items.Count);
        Assert.All(script.Items.Take(4), i => Assert.False(ExcelScriptLoader.IsUnavailable(i)));
        foreach (var bad in script.Items.Skip(4))
        {
            Assert.True(ExcelScriptLoader.IsUnavailable(bad));
            Assert.Equal("Main", bad.Params.GetString("src_sheet"));
            Assert.True(bad.Params.GetInt("src_row", 0) >= 6);
        }
    }

    [Fact]
    public async Task Simulated_rsu_records_unmapped_named_switches_instead_of_failing()
    {
        using var rsu = new LxiRsuClient(simulated: true);
        var on = await rsu.ExecuteNamedSwitchAsync("RF-T", slotIndex: 2);
        Assert.Contains("RF", on, StringComparison.Ordinal);
        Assert.True(rsu.GetNamedRelayStates()["RF"]);

        await rsu.ExecuteNamedSwitchAsync("Extern_TBox_Mute_IN-F", slotIndex: 0);
        Assert.False(rsu.GetNamedRelayStates()["Extern_TBox_Mute_IN"]);
    }

    [Fact]
    public async Task Real_rsu_blocks_unmapped_commands_rejects_out_of_range_slot_and_imports_ini()
    {
        using var rsu = new LxiRsuClient(simulated: false) { TimeoutMs = 50 };
        Assert.Empty(rsu.CardPositions);
        Assert.Empty(rsu.MatrixMap);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rsu.ExecuteNamedSwitchAsync("UnknownCmd", 0));
        Assert.Empty(rsu.SentFrames);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rsu.ExecuteNamedSwitchAsync("Current_N+", -1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rsu.ExecuteNamedSwitchAsync("Current_N+", 6));

        var cardIniPath = Path.Combine(_tempDir, "5U.ini");
        File.WriteAllText(cardIniPath, "[5U]\nM32X4-1=2\n");
        rsu.LoadCardPositionsFromIni(cardIniPath);

        var duplicateMatrixPath = Path.Combine(_tempDir, "Configure.ini");
        File.WriteAllText(duplicateMatrixPath, "Slot=1\nCurrent_N+=1C1\nCurrent_N+=2C1\n");
        Assert.Throws<InvalidDataException>(() =>
            rsu.LoadMatrixMapFromIni(duplicateMatrixPath));

        var matrixPath = Path.Combine(_tempDir, "confirmed-matrix.ini");
        File.WriteAllText(matrixPath, "Slot=1\nCurrent_N+=1C1\nSlot=2\nCurrent_N+=3C1\n");
        rsu.LoadMatrixMapFromIni(matrixPath);
        Assert.Equal((byte)3, rsu.MatrixMap[(2, "Current_N+")].Bus);

        var dmmIniPath = Path.Combine(_tempDir, "34922A.ini");
        File.WriteAllText(dmmIniPath, "[DUT1]\nVoltage=\"1001\"\n");
        rsu.LoadDmmChannelMapFromIni(dmmIniPath);
        Assert.Equal((byte)2, rsu.CardPositions["M32X4-1"]);
        Assert.True(rsu.MatrixMap.ContainsKey((1, "Current_N+")));
        Assert.True(rsu.DmmChannelMap.ContainsKey((1, "Voltage")));

        // 实机 DIO 写入超时失败时不得提前更新缓存
        rsu.SubnetPrefix = "127.0.0";
        rsu.Port = 1;
        await Assert.ThrowsAnyAsync<Exception>(() => rsu.SetDioOutputPinAsync(3, 1, high: true));
        Assert.False(rsu.GetDioOutputPin(3, 1));
    }

    [Fact]
    public void LabView_original_sheet_stops_at_first_blank_row_and_parses_3uds_asc_bool_and_soctemp()
    {
        var wbPath = Path.Combine(_tempDir, "lv-parity.xlsx");
        using (var wb = new XLWorkbook())
        {
            var tg = wb.AddWorksheet("TestGroup");
            tg.Cell("A1").InsertData(new object[][]
            {
                ["Part Group", "Sequence", "TEST?"],
                ["DAB", "P", "√"],
                ["SIM", "P", "√"],
            });

            var diag = wb.AddWorksheet("CAN-Diag");
            diag.Cell("A1").InsertData(new object[][]
            {
                ["DCAN(U)::DAB_Close", "31 01 C0 1F 00 01", "71 01 C0 1F"],
                ["DCAN(U)::read IMIE_ReSult", "31 03 C0 CD", "71 03 C0 CD 04 01 02"],
                ["DCAN(U)::CarPlay ID_ReS", "31 01 C0 13 01 03", "71 03 C0 13 04 01 03"],
            });

            var judgeS = wb.AddWorksheet("CAN_Jugde_S");
            judgeS.Cell("A1").InsertData(new object[][]
            {
                ["CAN Message", "CAN DATA", "Expected Result", "TestGroup", ""],
                ["ASC@DCAN(U)::read IMIE_ReSult", "Byte;9,21", "", "", "bool"],
                ["DCAN(U)::CarPlay ID_ReS", "Byte;7,8", "", "", "bool"],
            });

            var dab = wb.AddWorksheet("DAB");
            dab.Cell("A1").InsertData(new object[][]
            {
                ["Function", "Type", "Step Name", "Limit(Min.)", "Limit(Max.)", "Unit", "TestGroup", ""],
                ["DAB_Test", "UDS", "DCAN(U)::DAB_Close", "", "", "", "", ""],
                ["", "", "", "", "", "", "", ""],
                ["DAB_Test", "Wait", "Wait_500", "", "", "", "", ""],
            });

            var sim = wb.AddWorksheet("SIM");
            sim.Cell("A1").InsertData(new object[][]
            {
                ["Function", "Type", "Step Name", "Limit(Min.)", "Limit(Max.)", "Unit", "TestGroup", ""],
                ["SIM", "UDS_Jugde_S", "DCAN(U)::read IMIE_ReSult", "", "", "", 3, 0.1],
                ["Temp", "CANDBC", "0x302:SocTemp", -40, 120, "℃", "", ""],
                ["Carplay", "UDS_Jugde_S", "DCAN(U)::CarPlay ID_ReS", "", "", "", "3|UDS", 0.5],
                ["", "", "", "", "", "", "", ""],
                ["BUB", "UDS", "DCAN(U)::DAB_Close", "", "", "", "", ""],
            });
            wb.SaveAs(wbPath);
        }

        var bench = BenchConfig.CreateLabViewDefault();
        bench.Stations[0].LegacyDcan = new UdsNodeConfig
        {
            Confirmed = true, CanChannel = 3, RequestId = 0x756, ResponseId = 0x7D6, TxDataLength = 64,
        };
        var script = ExcelScriptLoader.Load(wbPath, _profiles, bench);

        var dabItems = script.Items.Where(i => i.Group == "DAB").ToList();
        Assert.Single(dabItems);
        Assert.Equal("DCAN(U)::DAB_Close", dabItems[0].Name);

        var simItems = script.Items.Where(i => i.Group == "SIM").ToList();
        Assert.Equal(3, simItems.Count);
        Assert.All(simItems, i => Assert.False(ExcelScriptLoader.IsUnavailable(i)));

        // SIM-R002: ASC@ Byte;9,21 clamped on 22-byte IMEI response
        var imeiItem = simItems[0];
        Assert.Equal(3, imeiItem.Params.GetInt("retry_count", 0));
        Assert.Equal(100, imeiItem.Params.GetInt("retry_delay_ms", 0));
        var imeiJudge = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(imeiItem.Params["judges"])));
        var imeiResp = ScriptFormat.ParseHex("71 03 C0 CD 04 01 02 38 36 38 39 32 39 30 38 31 35 38 38 33 32 30");
        var imeiMeas = ScriptUdsExecutor.Evaluate(imeiJudge, imeiResp);
        Assert.True(imeiMeas.Pass);
        Assert.Equal("8929081588320", imeiMeas.Value);

        // SIM-R003: 0x302:SocTemp decoded without external DBC
        var tempItem = simItems[1];
        Assert.Equal(ScriptFormat.DbcExecutor, tempItem.Executor);
        var sigObj = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(tempItem.Params["signals"])));
        var socSig = new DbcSignal(sigObj.GetString("name"), sigObj.GetInt("start", 0), sigObj.GetInt("length", 8),
            sigObj.GetBool("le", true), sigObj.GetBool("signed", false), sigObj.GetDouble("factor", 1), sigObj.GetDouble("offset", 0), "℃");
        Assert.True(socSig.TryDecode(ScriptFormat.ParseHex("00 00 60 28 32 00 00 00 00 00 00 00 00 00 00 00"), out var tempC));
        Assert.Equal(56.0, tempC);

        // SIM-R004: 3|UDS CarPlay ID_ReS
        var carplayItem = simItems[2];
        Assert.True(carplayItem.Params.GetBool("uds_start_then_result", false));
        Assert.Equal("31 03 C0 13", carplayItem.Params.GetString("result_request"));
        Assert.Equal("71 01 C0 13", carplayItem.Params.GetString("start_expect"));
        Assert.Equal(3, carplayItem.Params.GetInt("retry_count", 0));
        Assert.Equal(500, carplayItem.Params.GetInt("retry_delay_ms", 0));
        var cpJudge = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(carplayItem.Params["judges"])));
        var cpMeas = ScriptUdsExecutor.Evaluate(cpJudge, ScriptFormat.ParseHex("71 03 C0 13 04 01 03 30 30 30 30 30 33 30 30"));
        Assert.True(cpMeas.Pass);
    }

    [Fact]
    public void LabView_tagged_uds_judges_decode_imu_gnss_cn_rf_ascii_and_v2x_rssi()
    {
        // 1. I16_F@ IMU fixed-point (real log.csv L321..L331)
        var imuResp = ScriptFormat.ParseHex("71 03 C1 F2 04 23 07 00 00 00 08 00 00 00 08 FF F7 00 00 00 00 00 03 00 00 00 18 00 00 00 11 00 20");
        var xAcc = ScriptUdsExecutor.Evaluate(new JsonObject { ["kind"] = "F", ["data"] = "Byte;8,4", ["tag"] = "I16_F", ["factor"] = 1, ["offset"] = 0, ["min"] = -32768, ["max"] = 32767 }, imuResp);
        var zAcc = ScriptUdsExecutor.Evaluate(new JsonObject { ["kind"] = "F", ["data"] = "Byte;16,4", ["tag"] = "I16_F", ["factor"] = 1, ["offset"] = 0, ["min"] = -32768, ["max"] = 32767 }, imuResp);
        Assert.True(xAcc.Pass);
        Assert.Equal(0.08, xAcc.Numeric!.Value, 4);
        Assert.True(zAcc.Pass);
        Assert.Equal(-9.0, zAcc.Numeric!.Value, 4);

        var smiResp = ScriptFormat.ParseHex("71 03 C0 13 04 01 05 00 00 FF EB 00 00 FF FC 00 0A 00 00");
        var smiX = ScriptUdsExecutor.Evaluate(new JsonObject { ["kind"] = "F", ["data"] = "Byte;8,4", ["tag"] = "I16_F", ["factor"] = 1, ["offset"] = 0, ["min"] = -32768, ["max"] = 32767 }, smiResp);
        Assert.Equal(655.15, smiX.Numeric!.Value, 4);

        // 2. CN|28|18@ GNSSInfo_ReS_CN (real log.csv L307 -> PRN 28 = 44 dB)
        var gnssResp = ScriptFormat.ParseHex("71 03 C1 F2 04 23 09 01 01 02 01 0A 03 1A 1C 20 10 1B 1D 1F 2A 2B 27 2F 2C 2D 2C 1F 29 2E 2B 2B");
        var cn = ScriptUdsExecutor.Evaluate(new JsonObject { ["kind"] = "F", ["data"] = "Hex;12,40", ["tag"] = "CN|28|18", ["factor"] = 1, ["offset"] = 0, ["min"] = 30, ["max"] = 50 }, gnssResp);
        Assert.True(cn.Pass);
        Assert.Equal(44.0, cn.Numeric!.Value, 4);

        // 3. ASC|1@ and ASC|2@ WCDMA/LTE RSSI (real log.csv L1054/1055 -> -59 / -60 dB)
        var rfPrefix = ScriptFormat.ParseHex("71 03 C0 CA 04 03 01 1D 0D");
        var rfResp = rfPrefix.Concat(System.Text.Encoding.ASCII.GetBytes("\n+ERSSI: 2,-472,-480\r\n\r\nOK\r\n")).ToArray();
        var prx = ScriptUdsExecutor.Evaluate(new JsonObject { ["kind"] = "F", ["data"] = "Ascii;10,100", ["tag"] = "ASC|1", ["factor"] = 0.125, ["offset"] = 0, ["min"] = -67, ["max"] = -53 }, rfResp);
        var drx = ScriptUdsExecutor.Evaluate(new JsonObject { ["kind"] = "F", ["data"] = "Ascii;10,100", ["tag"] = "ASC|2", ["factor"] = 0.125, ["offset"] = 0, ["min"] = -67, ["max"] = -53 }, rfResp);
        Assert.True(prx.Pass);
        Assert.Equal(-59.0, prx.Numeric!.Value, 4);
        Assert.True(drx.Pass);
        Assert.Equal(-60.0, drx.Numeric!.Value, 4);

        // 4. M|0@ and M|1@ V2X Min/Max RSSI average (real log.csv L1126/1127 -> -60 / -56.5 dBm)
        var v2xResp = rfPrefix.Concat(System.Text.Encoding.ASCII.GetBytes("02.11 Min RSSI:\t -61.0\t -58.0\n802.11 Max RSSI:\t -59.0\t -55.0\n")).ToArray();
        var v2x0 = ScriptUdsExecutor.Evaluate(new JsonObject { ["kind"] = "F", ["data"] = "Ascii;10,100", ["tag"] = "M|0", ["factor"] = 1, ["offset"] = 0, ["min"] = -67, ["max"] = -54 }, v2xResp);
        var v2x1 = ScriptUdsExecutor.Evaluate(new JsonObject { ["kind"] = "F", ["data"] = "Ascii;10,100", ["tag"] = "M|1", ["factor"] = 1, ["offset"] = 0, ["min"] = -67, ["max"] = -54 }, v2xResp);
        Assert.True(v2x0.Pass);
        Assert.Equal(-60.0, v2x0.Numeric!.Value, 4);
        Assert.True(v2x1.Pass);
        Assert.Equal(-56.5, v2x1.Numeric!.Value, 4);
    }

    [Theory]
    [InlineData(0.407)]
    [InlineData(0.75)]
    [InlineData(0.01)]
    public void AnalyzePps_measures_exact_period_and_duty_across_partial_1_5_period_windows(double startPhase)
    {
        const double rateHz = 100_000.0;
        const int totalSamples = 150_000; // 1.5 seconds of a 1 Hz 50% duty PPS wave
        var samples = new float[totalSamples];
        for (var i = 0; i < totalSamples; i++)
        {
            var phase = (startPhase + i / rateHz) % 1.0;
            var noise = (i % 3 - 1) * 0.03f;
            samples[i] = (phase < 0.5 ? 3.3f : 0.0f) + noise;
        }

        var (periodUs, dutyPct) = LxiAiNativeClient.AnalyzePps(samples, rateHz);
        Assert.InRange(periodUs, 999_995.0, 1_000_005.0);
        Assert.InRange(dutyPct, 49.9, 50.1);
    }

    [Fact]
    public async Task Legacy_a2b_udp_protocol_and_lvds_comp_result_poc_and_teststop_work()
    {
        // 1. Verify LvdsStartComp 10-field parser
        var fid = ScriptLabViewExecutor.ParseLegacyLvdsStartComp("FID-LvdsComp[0_0_2000_101_1500_101_400_00FF00_0_1000]");
        Assert.Equal((0, 1, 2000, 101u, 1500u, 101u, 400u, 0x00FF00u, 0u, 1000u),
            (fid.CardIndex, fid.Channel, fid.IntervalMs, fid.StartX, fid.EndX, fid.StartY, fid.EndY, fid.StatisticsPixelRgb, fid.IgnoredPixelRgb, fid.ErrorPixelThreshold));

        var abt = ScriptLabViewExecutor.ParseLegacyLvdsStartComp("ABT-LvdsComp[1_1_7000_901_2900_281_1280_FE0000_EB1414_1000]");
        Assert.Equal((1, 2, 7000, 901u, 2900u, 281u, 1280u, 0xFE0000u, 0xEB1414u, 1000u),
            (abt.CardIndex, abt.Channel, abt.IntervalMs, abt.StartX, abt.EndX, abt.StartY, abt.EndY, abt.StatisticsPixelRgb, abt.IgnoredPixelRgb, abt.ErrorPixelThreshold));

        // 2. Verify real local UDP loopback for A2B protocol (link? -> linkpass, switch1# -> Ok, start -> 48kHz stereo BE int32 PCM, reset)
        using var server = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var gotReset = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            while (true)
            {
                var req = await server.ReceiveAsync();
                var text = System.Text.Encoding.ASCII.GetString(req.Buffer);
                if (text == "link?")
                    await server.SendAsync(System.Text.Encoding.ASCII.GetBytes("linkpass"), req.RemoteEndPoint);
                else if (text == "switch1#")
                    await server.SendAsync(System.Text.Encoding.ASCII.GetBytes("Ok"), req.RemoteEndPoint);
                else if (text == "start")
                {
                    const int totalFrames = 4096;
                    const int pktFrames = 128;
                    for (var offset = 0; offset < totalFrames; offset += pktFrames)
                    {
                        var buf = new byte[pktFrames * 8]; // stereo interleaved [CH1, CH2]
                        for (var i = 0; i < pktFrames; i++)
                        {
                            var v = Math.Sin(2.0 * Math.PI * 1000.0 * (offset + i) / 48_000.0);
                            var s32 = (int)Math.Clamp(Math.Round(v * int.MaxValue), int.MinValue, int.MaxValue);
                            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(i * 8, 4), s32);
                            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(i * 8 + 4, 4), 0);
                        }
                        await server.SendAsync(buf, req.RemoteEndPoint);
                    }
                }
                else if (text == "reset")
                {
                    gotReset.TrySetResult(true);
                    break;
                }
            }
        });

        var a2bProfile = new LegacyA2bProfile("A2B1", "127.0.0.1", "127.0.0.1", "1", "1", 10, ["F", "RMS", "SINAD", "THD"], "A2B1");
        var samples = await ScriptLabViewExecutor.AcquireA2bSamplesAsync(a2bProfile, CancellationToken.None, port, localPort: 0);
        await Task.WhenAny(gotReset.Task, Task.Delay(2000));
        Assert.True(gotReset.Task.IsCompletedSuccessfully);
        var (freqHz, rms, sinadDb, thdPct) = LxiAiNativeClient.AnalyzeAudio(samples, 48_000.0);
        Assert.InRange(freqHz, 995.0, 1005.0);
        Assert.InRange(rms, 0.68, 0.73);
        Assert.True(sinadDb > 70.0, $"Expected SINAD > 70 dB, got {sinadDb}");
        Assert.True(thdPct < 0.009, $"Expected THD < 0.009%, got {thdPct}");

        // 3. Verify workbook loading & simulated execution of A2B, LvdsStartComp, LvdsResult, LvdsGetPocVolt1/2, TestStop
        var wbPath = Path.Combine(_tempDir, "a2b-lvds-stop.xlsx");
        using (var wb = new XLWorkbook())
        {
            wb.AddWorksheet("TestGroup").Cell("A1").InsertData(new object[][]
            {
                ["Part Group", "Sequence", "TEST?"],
                ["Main", "P", "√"],
            });
            wb.AddWorksheet("CAN-Diag").Cell("A1").Value = "CAN Message";
            wb.AddWorksheet("AI_Jugde_F").Cell("A1").InsertData(new object[][]
            {
                ["Signal", "AI Index", "Factor", "Offset", "Min.", "Max.", "Unit"],
                ["FID_1_J1_CH1|rgb_cnt_pixel|width|height|fps", 0, 1, 0, "400000|1920|480|55", "440000|1920|480|65", "pixel|pixel|pixel|fps"],
            });
            wb.AddWorksheet("Main").Cell("A1").InsertData(new object[][]
            {
                ["Function", "Type", "Step Name", "Limit(Min.)", "Limit(Max.)", "Unit", "TestGroup", ""],
                ["A2B_Test", "A2B", "A2B1", "995|0.5|70|0", "1005|0.8|200|0.009", "Hz|Vrms|dB|%", "", ""],
                ["LVDS_Test", "LvdsStartComp", "FID-LvdsComp[0_0_2000_101_1500_101_400_00FF00_0_1000]", 1, 1, "bool", 3, 1],
                ["LvdsResult", "LvdsResult", "FID_1[0_0]", "", "", "", 3, 2],
                ["LvdsResult", "LvdsGetPocVolt1", "", 2000, 3000, "mV", "", ""],
                ["LvdsResult", "LvdsGetPocVolt2", "", 2000, 3000, "mV", "", ""],
                ["Sleep", "TestStop", "", "", "", "", "", ""],
            });
            wb.SaveAs(wbPath);
        }

        var script = ExcelScriptLoader.Load(wbPath, _profiles, BenchConfig.CreateLabViewDefault());
        Assert.Equal(6, script.Items.Count);
        Assert.All(script.Items, i => Assert.False(ExcelScriptLoader.IsUnavailable(i)));
        Assert.Equal(3, script.Items[2].Params.GetInt("retry_count", 0));
        Assert.Equal(2000, script.Items[2].Params.GetInt("retry_delay_ms", 0));
        Assert.Single(Assert.IsType<JsonArray>(script.Items[2].Params["ai_judges"]));

        var hub = await CreateSimHubAsync();
        var project = new TestProject { Name = "Sim", ProductId = L243.Id, TestKind = TestKind.DV };
        var registry = ExecutorRegistry.CreateDefault();
        foreach (var item in script.Items)
        {
            var res = await ScriptDebugRunner.RunAsync(hub, registry, L243, project, item);
            Assert.True(res.Status == TestStatus.Pass, $"{item.Name} ({res.Status}): {res.Message} | " + string.Join("; ", res.Measurements.Select(m => $"{m.Name}={m.Value}[{m.Min}..{m.Max}] pass={m.Pass}")));
        }
        await serverTask;
    }

    [Fact]
    public void Patch13_judge_precedence_deputy_isolation_rf_sp6t_and_multihomed_ping_candidates_work()
    {
        // 1. CAN_Jugde_F per-metric limits and units take precedence over step row limits; Deputy rows stay isolated
        var wbPath = Path.Combine(_tempDir, "judge-precedence.xlsx");
        using (var wb = new XLWorkbook())
        {
            wb.AddWorksheet("TestGroup").Cell("A1").InsertData(new object[][]
            {
                ["Part Group", "Sequence", "TEST?"],
                ["RF", "P", "√"],
            });
            wb.AddWorksheet("CAN-Diag").Cell("A1").InsertData(new object[][]
            {
                ["DCAN(U)::BT2_CH39_RSSI", "31 03 C0 C9", "71 03 C0 C9"],
                ["DCAN(U)::WIFI_CH001_RSSI", "31 03 C0 C9", "71 03 C0 C9"],
                ["DCAN(U)::LTE_B1_DL", "31 03 C0 CA", "71 03 C0 CA"],
            });
            wb.AddWorksheet("CAN_Jugde_F").Cell("A1").InsertData(new object[][]
            {
                ["CAN Message", "CAN DATA", "Factor", "Offset", "Limit(Min.)", "Limit(Max.)", "Unit"],
                ["CC|0@DCAN(U)::BT2_CH39_RSSI", "Byte;7,100", 1, 0, -33, -20, "dbm"],
                ["CC|1@DCAN(U)::WIFI_CH001_RSSI_POW", "Byte;7,100", 1, 0, -32, -20, "db"],
                ["CC|2@DCAN(U)::WIFI_CH001_RSSI_PER", "Byte;7,100", 1, 0, 0, 10, "%"],
                ["ASC|1@DCAN(U)::LTE_B1_DL_PRX", "Ascii;10,100", 0.125, 0, -67, -53, "dBm"],
                ["ASC|1@DCAN(U)::LTE_B1_DL_Deputy_PRX", "Ascii;10,100", 0.125, 0, -70, -50, "dBm"],
            });
            wb.AddWorksheet("RF").Cell("A1").InsertData(new object[][]
            {
                ["Function", "Type", "Step Name", "Limit(Min.)", "Limit(Max.)", "Unit"],
                ["BT2_RX", "UDS_Jugde_F", "DCAN(U)::BT2_CH39_RSSI", 9, 14, "dbm"],
                ["WIFI", "UDS_Jugde_F", "DCAN(U)::WIFI_CH001_RSSI", -32, -20, "dbm"],
                ["LTE", "UDS_Jugde_F", "DCAN(U)::LTE_B1_DL", "", "", ""],
            });
            wb.SaveAs(wbPath);
        }

        var bench = BenchConfig.CreateLabViewDefault();
        bench.Stations[0].LegacyDcan = new UdsNodeConfig
        {
            Confirmed = true, CanChannel = 3, RequestId = 0x756, ResponseId = 0x7D6, TxDataLength = 64,
        };
        var script = ExcelScriptLoader.Load(wbPath, _profiles, bench);
        Assert.Equal(3, script.Items.Count);

        var btJudge = Assert.IsType<JsonObject>(Assert.Single(Assert.IsType<JsonArray>(script.Items[0].Params["judges"])));
        Assert.Equal(-33.0, btJudge["min"]!.GetValue<double>());
        Assert.Equal(-20.0, btJudge["max"]!.GetValue<double>());

        var wifiJudges = Assert.IsType<JsonArray>(script.Items[1].Params["judges"]);
        Assert.Equal(2, wifiJudges.Count);
        var perJudge = wifiJudges.OfType<JsonObject>().Single(j => j.GetString("name").EndsWith("_PER", StringComparison.Ordinal));
        Assert.Equal(0.0, perJudge["min"]!.GetValue<double>());
        Assert.Equal(10.0, perJudge["max"]!.GetValue<double>());
        Assert.Equal("%", perJudge.GetString("unit"));

        var lteJudges = Assert.IsType<JsonArray>(script.Items[2].Params["judges"]);
        Assert.Single(lteJudges);
        Assert.DoesNotContain("Deputy", ((JsonObject)lteJudges[0]!).GetString("name"));

        // 2. DMC RF SP6T remote relay group verification
        var bits = new char[48];
        Array.Fill(bits, '0');
        bits[0] = '1'; // SP6T1/A starts wrong (1 instead of 0)
        var sent = new List<string>();
        var ops = new List<DmcRemoteRelayOp>
        {
            new("SP6T1/A", "COM26", 0, 1, false),
            new("SP6T1/B", "COM26", 0, 2, true),
            new("SP6T1/C", "COM26", 0, 3, false),
        };
        var count = DmcManualConfig.OperateRemoteRelayGroup(0, ops, CancellationToken.None,
            () => new string(bits),
            cmd =>
            {
                sent.Add(cmd);
                var ch = int.Parse(cmd[5..7], CultureInfo.InvariantCulture);
                bits[ch - 1] = cmd[^1];
                return cmd + ",OK";
            });
        Assert.Equal(3, count);
        Assert.Equal(["M0DOC01S0", "M0DOC02S1"], sent);
        Assert.Equal('0', bits[0]);
        Assert.Equal('1', bits[1]);
        Assert.Equal('0', bits[2]);

        // 3. Multi-homed EthP7 / EthP8 ping source candidate ordering for pc-134 NICs
        string[] pc134Ips = ["172.20.20.236", "172.20.20.241", "172.20.20.231", "172.20.20.232", "192.168.201.199"];
        var p7Dut1 = ScriptLabViewExecutor.ResolvePingSourceCandidates("EthP7", "172.20.20.33", 0, pc134Ips);
        Assert.Equal("172.20.20.231", p7Dut1[0]);
        var p7Dut2 = ScriptLabViewExecutor.ResolvePingSourceCandidates("EthP7", "172.20.20.33", 1, pc134Ips);
        Assert.Equal("172.20.20.232", p7Dut2[0]);
        var p8Dut1 = ScriptLabViewExecutor.ResolvePingSourceCandidates("EthP8", "172.20.20.33", 0, pc134Ips);
        Assert.Equal("172.20.20.241", p8Dut1[0]);
    }

    [Fact]
    public async Task Patch14_lvds_threshold30_a2b_ch2_cmw_opc_and_camera_close_sleep_helpers_work()
    {
        // 1. LVDS start comparison uses LabVIEW default --threshold 30 (0x1E in Lvds Start Comparison.vi)
        var args = ScriptLabViewExecutor.BuildLvdsStartParams("C:/Temp/M57LvdsCompare/M1_C0_CH3", 3, 2000, 2000);
        Assert.Contains("--threshold 30", args);
        Assert.DoesNotContain("\"", args);

        // 2. CMW100 ARB:FILE requires *OPC? synchronization
        Assert.True(M57.Core.Comm.Instruments.Cmw100Session.RequiresOpcSync(
            "SOURce:GPRF:GEN:ARB:FILE \"@WAVEFORM/KV113_WLAN_11ac_VHT_BW80_MCS9_LEN1024.wv\""));
        Assert.False(M57.Core.Comm.Instruments.Cmw100Session.RequiresOpcSync(
            "SOURce:GPRF:GEN1:RFSettings:FREQuency 5775000000"));

        // 3. Camera close & Sleep default-session UDS detection
        Assert.True(ScriptUdsExecutor.IsLegacyCameraCloseRequest([0x31, 0x01, 0xC0, 0x0C, 0x01, 0x05, 0x00]));
        Assert.True(ScriptUdsExecutor.IsLegacyCameraCloseRequest([0x31, 0x01, 0xC0, 0x0C, 0x01, 0x09, 0x00]));
        Assert.False(ScriptUdsExecutor.IsLegacyCameraCloseRequest([0x31, 0x01, 0xC0, 0x0C, 0x01, 0x05, 0x01]));
        var sleepItem = new TestItemDefinition { Group = "CurrentQ", Name = "DCAN(U)::Sleep" };
        var normalItem = new TestItemDefinition { Group = "CAN", Name = "DCAN(U)::Default" };
        Assert.True(ScriptUdsExecutor.IsLegacySleepDefaultSessionRequest([0x10, 0x01], sleepItem));
        Assert.False(ScriptUdsExecutor.IsLegacySleepDefaultSessionRequest([0x10, 0x01], normalItem));

        // 4. A2B switch candidate order ("switch1#" primary, "switch#1" fallback) and CH2 de-interleaving
        Assert.Equal(["switch1#", "switch#1"], ScriptLabViewExecutor.BuildA2bSwitchCandidates("1"));
        using var server = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var serverTask = Task.Run(async () =>
        {
            while (true)
            {
                var req = await server.ReceiveAsync();
                var text = System.Text.Encoding.ASCII.GetString(req.Buffer);
                if (text == "link?")
                    await server.SendAsync(System.Text.Encoding.ASCII.GetBytes("linkpass"), req.RemoteEndPoint);
                else if (text == "switch2#")
                    await server.SendAsync(System.Text.Encoding.ASCII.GetBytes("Ok"), req.RemoteEndPoint);
                else if (text == "start")
                {
                    for (var offset = 0; offset < 4096; offset += 128)
                    {
                        var buf = new byte[128 * 8];
                        for (var i = 0; i < 128; i++)
                        {
                            var v = Math.Sin(2.0 * Math.PI * 1000.0 * (offset + i) / 48_000.0);
                            var s32 = (int)Math.Clamp(Math.Round(v * int.MaxValue), int.MinValue, int.MaxValue);
                            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(i * 8, 4), 0);
                            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(i * 8 + 4, 4), s32);
                        }
                        await server.SendAsync(buf, req.RemoteEndPoint);
                    }
                }
                else if (text == "reset") break;
            }
        });
        var profile = new LegacyA2bProfile("A2B2", "127.0.0.1", "127.0.0.1", "2", "2", 10, ["F", "RMS"], "A2B2");
        var samples = await ScriptLabViewExecutor.AcquireA2bSamplesAsync(profile, CancellationToken.None, port, localPort: 0, switchSettleMs: 10);
        await serverTask;
        var (freqHz, rms, _, _) = LxiAiNativeClient.AnalyzeAudio(samples, 48_000.0);
        Assert.InRange(freqHz, 995.0, 1005.0);
        Assert.InRange(rms, 0.68, 0.73);
    }

    [Fact]
    public async Task Patch16_rtc_rollover_a2b_length_prefix_and_can_cycoff_teardown_work()
    {
        // 1. RTC_S (MM SS at Byte;14,2): minute rollover 00:58 -> 01:01 = 3 s, hour rollover 59:59 -> 00:01 = 2 s
        var rtcJudge = new JsonObject
        {
            ["kind"] = "F",
            ["data"] = "Byte;14,2",
            ["tag"] = "RTC_S",
            ["min"] = 0,
            ["max"] = 3600,
            ["unit"] = "S",
            ["name"] = "DCAN(U)::RTC_TIME_ReS",
        };
        var r1 = ScriptUdsExecutor.Evaluate(rtcJudge, ScriptFormat.ParseHex("71 03 C0 30 04 01 02 07 EA 07 01 08 0C 00 3A"));
        var r2 = ScriptUdsExecutor.Evaluate(rtcJudge, ScriptFormat.ParseHex("71 03 C0 30 04 01 02 07 EA 07 01 08 0C 01 01"));
        var t1 = double.Parse(r1.Value, CultureInfo.InvariantCulture);
        var t2 = double.Parse(r2.Value, CultureInfo.InvariantCulture);
        Assert.Equal(58.0, t1);
        Assert.Equal(61.0, t2);
        Assert.Equal(3.0, t2 - t1);

        var r59 = ScriptUdsExecutor.Evaluate(rtcJudge, ScriptFormat.ParseHex("71 03 C0 30 04 01 02 07 EA 07 01 08 0C 3B 3B"));
        var r00 = ScriptUdsExecutor.Evaluate(rtcJudge, ScriptFormat.ParseHex("71 03 C0 30 04 01 02 07 EA 07 01 08 0C 00 01"));
        var hourDelta = double.Parse(r00.Value, CultureInfo.InvariantCulture) - double.Parse(r59.Value, CultureInfo.InvariantCulture);
        if (hourDelta < 0) hourDelta += 3600.0;
        Assert.Equal(2.0, hourDelta);

        // 2. A2B 548-byte LabVIEW flattened UDP packets (4-byte BE I32 length prefix 136 + 136 BE I32 samples = 68 stereo frames)
        using var server = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var serverTask = Task.Run(async () =>
        {
            while (true)
            {
                var req = await server.ReceiveAsync();
                var text = System.Text.Encoding.ASCII.GetString(req.Buffer);
                if (text == "link?")
                    await server.SendAsync(System.Text.Encoding.ASCII.GetBytes("linkpass"), req.RemoteEndPoint);
                else if (text == "switch1#")
                    await server.SendAsync(System.Text.Encoding.ASCII.GetBytes("Ok"), req.RemoteEndPoint);
                else if (text == "start")
                {
                    var sampleIdx = 0;
                    for (var pkt = 0; pkt < 64; pkt++)
                    {
                        var buf = new byte[548];
                        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), 136);
                        for (var f = 0; f < 68; f++)
                        {
                            var v = 0.9 * Math.Sin(2.0 * Math.PI * 1000.0 * sampleIdx++ / 48_000.0);
                            var s32 = (int)Math.Clamp(Math.Round(v * int.MaxValue), int.MinValue, int.MaxValue);
                            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(4 + f * 8, 4), s32);
                            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(4 + f * 8 + 4, 4), 0);
                        }
                        await server.SendAsync(buf, req.RemoteEndPoint);
                    }
                }
                else if (text == "reset") break;
            }
        });
        var profile = new LegacyA2bProfile("A2B1", "127.0.0.1", "127.0.0.1", "1", "1", 10, ["F", "RMS", "SINAD", "THD"], "A2B1");
        var samples = await ScriptLabViewExecutor.AcquireA2bSamplesAsync(profile, CancellationToken.None, port, localPort: 0, switchSettleMs: 50);
        await serverTask;
        var (freqHz, rms, sinadDb, thdPct) = LxiAiNativeClient.AnalyzeAudio(samples, 48_000.0);
        Assert.InRange(freqHz, 995.0, 1005.0);
        Assert.InRange(rms, 0.5, 0.8);
        Assert.True(sinadDb > 70.0, $"Expected SINAD > 70 dB, got {sinadDb}");
        Assert.True(thdPct < 0.009, $"Expected THD < 0.009%, got {thdPct}");

        // 3. CAN_CycOff (channel == 0) closes ScriptCan + UDS + ECU, while CAN_CycOff3 (channel == 3) keeps ScriptCan open
        await using var hub = new DeviceHub();
        var project = new TestProject();
        await hub.StartSimulationAsync(L243);
        _ = hub.RequireScriptCan(L243, project);
        Assert.NotNull(hub.ScriptCan);
        var ctx = ScriptDebugRunner.CreateContext(hub, L243, project);
        var canOffExec = new ScriptCanOffExecutor();
        var res3 = new TestResult();
        await canOffExec.ExecuteAsync(new TestItemDefinition { Params = new JsonObject { ["channel"] = 3 } }, res3, ctx, CancellationToken.None);
        Assert.Equal(TestStatus.Pass, res3.Status);
        Assert.NotNull(hub.ScriptCan);
        var res0 = new TestResult();
        await canOffExec.ExecuteAsync(new TestItemDefinition { Params = new JsonObject { ["channel"] = 0 } }, res0, ctx, CancellationToken.None);
        Assert.Equal(TestStatus.Pass, res0.Status);
        Assert.Null(hub.ScriptCan);
    }

    [Fact]
    public async Task Original_sleep_sheet_skips_extra_uds_hooks_while_currentq_bub_and_untagged_keep_them()
    {
        var path = Path.Combine(_tempDir, "sleep-regression.xlsx");
        using (var wb = new XLWorkbook())
        {
            wb.AddWorksheet("TestGroup").Cell("A1").InsertData(new object[][]
            {
                ["Part Group", "Sequence", "TEST?"],
                ["CurrentQ", 1, "√"],
            });
            wb.AddWorksheet("CAN-Diag").Cell("A1").InsertData(new object[][]
            {
                ["CAN Message", "Command", "Respond"],
                ["DCAN(U)::CamClose", "31 01 C0 0C 01 05 00", "71 01 C0 0C"],
                ["DCAN(U)::Sleep", "10 01", "50 01"],
                ["DCAN(U)::BUB_Sleep_1", "10 01", "50 01"],
            });
            wb.AddWorksheet("CurrentQ").Cell("A1").InsertData(new object[][]
            {
                ["Function", "Type", "CAN Message"],
                ["CurrentQ", "UDS", "DCAN(U)::Sleep"],
                ["BUB", "UDS", "DCAN(U)::BUB_Sleep_1"],
            });
            wb.AddWorksheet("Sleep").Cell("A1").InsertData(new object[][]
            {
                ["Function", "Type", "CAN Message"],
                ["Sleep", "UDS", "DCAN(U)::CamClose"],
                ["Sleep", "UDS", "DCAN(U)::Sleep"],
                ["Sleep", "CAN_CycOff3", ""],
                ["Sleep", "CAN_CycOff", ""],
            });
            wb.SaveAs(path);
        }

        var bench = BenchConfig.CreateLabViewDefault();
        bench.Stations[0].LegacyDcan = new UdsNodeConfig
        {
            Confirmed = true, CanChannel = 3, RequestId = 0x756, ResponseId = 0x7D6, TxDataLength = 64,
        };
        var script = ExcelScriptLoader.Load(path, _profiles, bench);
        var sleepSheet = script.AuxSheets["Sleep"];
        var sleepCam = sleepSheet[0];
        var sleep1001 = sleepSheet[1];
        var cycOff3 = sleepSheet[2];
        var cycOff = sleepSheet[3];

        Assert.True(ScriptUdsExecutor.IsOriginalSleepWorkbookUds(sleepCam));
        Assert.True(ScriptUdsExecutor.IsOriginalSleepWorkbookUds(sleep1001));
        Assert.False(ScriptUdsExecutor.IsOriginalSleepWorkbookUds(script.Items[0])); // CurrentQ
        Assert.False(ScriptUdsExecutor.IsOriginalSleepWorkbookUds(script.Items[1])); // BUB_Sleep_*
        Assert.True(ScriptUdsExecutor.IsLegacySleepDefaultSessionRequest([0x10, 0x01], script.Items[0]));
        Assert.True(ScriptUdsExecutor.IsLegacySleepDefaultSessionRequest([0x10, 0x01], script.Items[1]));

        var nameCollisionWithoutMetadata = new TestItemDefinition { Group = "Sleep", Name = "DCAN(U)::Sleep" };
        Assert.False(ScriptUdsExecutor.IsOriginalSleepWorkbookUds(nameCollisionWithoutMetadata));
        Assert.True(ScriptUdsExecutor.IsLegacySleepDefaultSessionRequest([0x10, 0x01], nameCollisionWithoutMetadata));

        Assert.Equal(ScriptFormat.CanOffExecutor, cycOff3.Executor);
        Assert.Equal(3, cycOff3.Params.GetInt("channel", -1));
        Assert.Equal(ScriptFormat.CanOffExecutor, cycOff.Executor);
        Assert.Equal(0, cycOff.Params.GetInt("channel", -1));

        var hub = await CreateSimHubAsync(bench);
        var registry = ExecutorRegistry.CreateDefault();
        var project = new TestProject { ProductId = L243.Id, TestKind = TestKind.DV };
        Assert.Equal(TestStatus.Pass, (await ScriptDebugRunner.RunAsync(hub, registry, L243, project, sleepCam)).Status);
        Assert.Equal(TestStatus.Pass, (await ScriptDebugRunner.RunAsync(hub, registry, L243, project, sleep1001)).Status);

        _ = hub.RequireScriptCan(L243, project);
        var ctx = ScriptDebugRunner.CreateContext(hub, L243, project);
        var canOffExec = new ScriptCanOffExecutor();
        var off3Res = new TestResult();
        await canOffExec.ExecuteAsync(cycOff3, off3Res, ctx, CancellationToken.None);
        Assert.Equal(TestStatus.Pass, off3Res.Status);
        Assert.NotNull(hub.ScriptCan);
        var off0Res = new TestResult();
        await canOffExec.ExecuteAsync(cycOff, off0Res, ctx, CancellationToken.None);
        Assert.Equal(TestStatus.Pass, off0Res.Status);
        Assert.Null(hub.ScriptCan);
    }

    [Fact]
    public async Task A2b_acquires_1024byte_little_endian_24in32_pcm_packets()
    {
        using var server = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var port = ((System.Net.IPEndPoint)server.Client.LocalEndPoint!).Port;
        var serverTask = Task.Run(async () =>
        {
            var sampleIdx = 0;
            while (true)
            {
                var req = await server.ReceiveAsync();
                var text = System.Text.Encoding.ASCII.GetString(req.Buffer);
                if (text == "link?")
                    await server.SendAsync(System.Text.Encoding.ASCII.GetBytes("linkpass"), req.RemoteEndPoint);
                else if (text == "switch1#")
                    await server.SendAsync(System.Text.Encoding.ASCII.GetBytes("switch1Ok"), req.RemoteEndPoint);
                else if (text == "start")
                {
                    for (var pkt = 0; pkt < 40; pkt++)
                    {
                        var buf = new byte[1024];
                        for (var f = 0; f < 128; f++)
                        {
                            var v = 0.99 * Math.Sin(2.0 * Math.PI * 1000.0 * sampleIdx++ / 48_000.0);
                            var s32 = ((int)Math.Clamp(Math.Round(v * int.MaxValue), int.MinValue, int.MaxValue)) & unchecked((int)0xFFFFFF00);
                            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(f * 8, 4), s32);
                            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(f * 8 + 4, 4), s32);
                        }
                        await server.SendAsync(buf, req.RemoteEndPoint);
                    }
                }
                else if (text == "reset") break;
            }
        });

        var profile = new LegacyA2bProfile("A2B1", "127.0.0.1", "127.0.0.1", "1", "1", 10, ["F", "RMS", "SINAD", "THD"], "A2B1");
        var samples = await ScriptLabViewExecutor.AcquireA2bSamplesAsync(profile, CancellationToken.None, port, localPort: 0, switchSettleMs: 10);
        await serverTask;
        var (freqHz, rms, sinadDb, thdPct) = LxiAiNativeClient.AnalyzeAudio(samples, 48_000.0);
        Assert.InRange(freqHz, 995.0, 1005.0);
        Assert.InRange(rms, 0.65, 0.75);
        Assert.True(sinadDb > 70.0, $"Expected SINAD > 70 dB, got {sinadDb}");
        Assert.True(thdPct < 0.009, $"Expected THD < 0.009%, got {thdPct}");
    }
}
