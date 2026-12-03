using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using M57.Core.Comm.Can;
using M57.Core.Comm.Uds;
using M57.Core.Diagnostics;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Reports;

namespace M57.Core.Tests;

public sealed class SeedKeyTests
{
    [Fact]
    public void Level1_matches_documented_formula()
    {
        // key = ((((seed >> 4) ^ seed) << 3) ^ seed)
        // 手算 seed = 0x12345678：>>4 = 0x01234567；^seed = 0x1317131F；<<3 = 0x98B898F8；^seed = 0x8A8CCE80
        Assert.Equal(0x8A8CCE80u, SeedKey.Level1(0x12345678));
        Assert.Equal(0u, SeedKey.Level1(0));
        // seed = 0xFFFFFFFF：>>4 = 0x0FFFFFFF；^seed = 0xF0000000；<<3 = 0x80000000；^seed = 0x7FFFFFFF
        Assert.Equal(0x7FFFFFFFu, SeedKey.Level1(0xFFFFFFFF));
    }

    [Fact]
    public void Level3_is_deterministic_and_seed_dependent()
    {
        uint[] testKey = { 0x01234567U, 0x89ABCDEFU, 0xFEDCBA98U, 0x76543210U };
        Assert.Equal(SeedKey.Level3(0xA5A5A5A5, testKey), SeedKey.Level3(0xA5A5A5A5, testKey));
        Assert.NotEqual(SeedKey.Level3(1, testKey), SeedKey.Level3(2, testKey));
        Assert.NotEqual(0x11223344u, SeedKey.Level3(0x11223344, testKey));
    }

    /// <summary>与需求文档中的 C 参考实现逐行对照的独立实现，交叉验证 Level3。</summary>
    [Theory]
    [InlineData(0x00000000u)]
    [InlineData(0x12345678u)]
    [InlineData(0xDEADBEEFu)]
    public void Level3_matches_reference_implementation(uint seed)
    {
        uint[] key = { 0x01234567U, 0x89ABCDEFU, 0xFEDCBA98U, 0x76543210U };
        var y = BinaryPrimitives.ReverseEndianness(seed);
        uint z = 0, sum = 0;
        for (var n = 0; n < 64; n++)
        {
            y += (((z << 4) ^ (z >> 5)) + z) ^ (sum + key[sum & 3]);
            sum += 0x8f750a1d;
            z += (((y << 4) ^ (y >> 5)) + y) ^ (sum + key[(sum >> 11) & 3]);
        }
        Assert.Equal(BinaryPrimitives.ReverseEndianness(z), SeedKey.Level3(seed, key));
    }

    [Fact]
    public void Level3_rejects_missing_or_invalid_key_configuration()
    {
        Assert.Throws<ArgumentException>(() => SeedKey.Level3(0x12345678u, new uint[] { 1, 2, 3 }));
        Assert.Throws<InvalidOperationException>(() => SeedKey.ResolveLevel3Key(_ => null));
        Assert.Throws<InvalidOperationException>(() => SeedKey.ResolveLevel3Key(_ => ""));
        Assert.Throws<InvalidOperationException>(() => SeedKey.ResolveLevel3Key(_ => "0x11223344,0x55667788"));
        Assert.Throws<InvalidOperationException>(() => SeedKey.ResolveLevel3Key(_ => "not-hex,2,3,4"));
    }
}

public sealed class DidParserTests
{
    private static byte[] Floats(bool bigEndian, params float[] values)
    {
        var buf = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++)
        {
            if (bigEndian) BinaryPrimitives.WriteSingleBigEndian(buf.AsSpan(i * 4), values[i]);
            else BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(i * 4), values[i]);
        }
        return buf;
    }

    [Fact]
    public void Voltages_are_judged_per_rail()
    {
        var rails = new List<RailSpec>
        {
            new() { Name = "IN", Offset = 0, Min = 0.77, Max = 0.84 },
            new() { Name = "OVER", Offset = 4, Min = 0.77, Max = 0.84 },
            new() { Name = "BAT", Offset = 8, Min = 9, Max = 16, Judge = false },
            new() { Name = "RESERVED", Offset = 12, Judge = false, Reserved = true },
            new() { Name = "MISSING", Offset = 16, Min = 1, Max = 2 },
        };
        var list = DidParsers.ParseVoltages(Floats(true, 0.80f, 0.90f, 12.1f), rails, bigEndian: true);

        Assert.Equal(new[] { "IN", "OVER", "BAT", "MISSING" }, list.Select(m => m.Name).ToArray());   // 预留轨数据缺失 → 不产生测量项
        Assert.True(list[0].Pass);
        Assert.False(list[1].Pass);
        Assert.Null(list[2].Pass);                                                                    // 仅记录
        Assert.Equal(12.1, list[2].Numeric!.Value, 3);
        Assert.False(list[3].Pass);                                                                   // 必测轨数据缺失 → FAIL
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Temperatures_respect_byte_order(bool bigEndian)
    {
        var temps = new List<TempSpec>
        {
            new() { Name = "CPU", Offset = 0, Min = -48, Max = 120 },
            new() { Name = "PCB", Offset = 4, Min = -48, Max = 101 },
        };
        var list = DidParsers.ParseTemperatures(Floats(bigEndian, 55.5f, 105f), temps, bigEndian);
        Assert.Equal(55.5, list[0].Numeric!.Value, 3);
        Assert.True(list[0].Pass);
        Assert.False(list[1].Pass);      // PCB 上限 101 ℃
    }

    [Fact]
    public void BootCounters_first_field_is_8_bytes()
    {
        var names = new[] { "boot_okay_cnt", "fail_a", "fail_b" };
        var data = new byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(data, 0x1_0000_0002UL);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), 7);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12), 9);

        var values = DidParsers.ParseBootCounters(data, names);
        Assert.Equal(0x1_0000_0002UL, values["boot_okay_cnt"]);
        Assert.Equal(7UL, values["fail_a"]);
        Assert.Equal(9UL, values["fail_b"]);
        Assert.Throws<InvalidDataException>(() => DidParsers.ParseBootCounters(data.AsSpan(0, 12).ToArray(), names));
    }

    [Fact]
    public void Version_and_identification_dids()
    {
        var f180 = new byte[] { 0x01, 0x26, 0x12, 0x00, 0x01 }.Concat(Encoding.ASCII.GetBytes("PBL")).ToArray();
        Assert.Equal("0126120001PBL", DidParsers.ParseBootloaderVersion(f180));

        var internalVersion = DidParsers.ParseInternalVersion(new byte[] { 0x08, 0x36, 0xFF, 0xFF });
        Assert.Equal(("Feat-R-MAGNA", "2102"), internalVersion[0]);     // V2.1 RC02 → 2102 → 0x0836
        Assert.Equal("N/A", internalVersion[1].Value);

        var mis = Encoding.ASCII.GetBytes("PANEL0001SERIAL002").Concat(new byte[2]).ToArray();
        Assert.Equal(("PANEL0001", "SERIAL002"), DidParsers.ParseMis(mis));

        Assert.Equal("1.26.12", DidParsers.Ascii(Encoding.ASCII.GetBytes("1.26.12\0\0\0")));
    }

    [Fact]
    public void Fault_routine_result_is_split_by_record_size()
    {
        var none = DidParsers.ParseFaultRoutine(new byte[] { 0x10, 0x02 }, 24);
        Assert.Equal(0x02, none.Indication);
        Assert.Empty(none.Faults);

        var two = DidParsers.ParseFaultRoutine(new byte[] { 0x10, 0x01, 1, 2, 3, 4, 5, 6, 7, 8 }, 4);
        Assert.Equal(0x10, two.RoutineInfo);
        Assert.Equal(new[] { "01020304", "05060708" }, two.Faults.ToArray());
    }

    [Fact]
    public void Dtc_catalog_translates_codes()
    {
        Assert.Equal("B122E54", DtcCatalog.ToDisplay(0x922E54));
        Assert.Equal("U147087", DtcCatalog.ToDisplay(0xD47087));
        Assert.Equal(0x922E54, DtcCatalog.ParseCode("0x922E54"));
        Assert.Equal(0x922E54, DtcCatalog.ParseCode(" 922e54 "));
        Assert.Contains("Camera calibration missing", DtcCatalog.Describe(0x922E54));
        Assert.Contains("not in DTC list", DtcCatalog.Describe(0x123456));
        Assert.True(DtcCatalog.Count > 50);
    }
}

public sealed class CanTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(8, 8)]
    [InlineData(9, 12)]
    [InlineData(13, 16)]
    [InlineData(33, 48)]
    [InlineData(64, 64)]
    public void CanFd_rounds_up_to_valid_length(int length, int expected)
    {
        Assert.Equal(expected, CanFd.RoundUp(length));
        Assert.Equal(expected, CanFd.DlcToLength(CanFd.LengthToDlc(length)));
    }

    [Fact]
    public void Pcan_channel_names_and_bit_timing()
    {
        Assert.Equal(0x51, PcanAdapter.ParseChannel("PCAN_USBBUS1"));
        Assert.Equal(0x509, PcanAdapter.ParseChannel("pcan_usbbus9"));
        Assert.Throws<ArgumentException>(() => PcanAdapter.ParseChannel("COM3"));

        // 500 kbit/s 仲裁段 + 2 Mbit/s 数据段，80 MHz 时钟：brp × (1 + tseg1 + tseg2) × bitrate = 80 MHz
        var timing = PcanAdapter.BuildBitrateString(500_000, 2_000_000);
        var map = timing.Split(',').Select(p => p.Trim().Split('=')).ToDictionary(p => p[0], p => int.Parse(p[1]));
        Assert.Equal(80_000_000, map["nom_brp"] * (1 + map["nom_tseg1"] + map["nom_tseg2"]) * 500_000);
        Assert.Equal(80_000_000, map["data_brp"] * (1 + map["data_tseg1"] + map["data_tseg2"]) * 2_000_000);
    }

    [Theory]
    [InlineData(8, 3)]       // 经典 CAN 单帧
    [InlineData(8, 200)]     // 经典 CAN 多帧
    [InlineData(64, 40)]     // CAN FD 单帧（转义长度）
    [InlineData(64, 500)]    // CAN FD 多帧
    [InlineData(64, 5000)]   // 长度 > 4095，32 位长度首帧
    public async Task IsoTp_round_trip(int dataLength, int size)
    {
        var bus = "bus-" + Guid.NewGuid().ToString("N");
        using var canA = new VirtualCanAdapter();
        using var canB = new VirtualCanAdapter();
        canA.Open(new CanBusConfig { Channel = bus });
        canB.Open(new CanBusConfig { Channel = bus });
        await using var a = new IsoTpTransport(canA, 0x756, 0x7D6) { TxDataLength = dataLength, StMinMs = 0 };
        await using var b = new IsoTpTransport(canB, 0x7D6, 0x756) { TxDataLength = dataLength, StMinMs = 0 };

        var payload = Enumerable.Range(0, size).Select(i => (byte)(i * 7 + 1)).ToArray();
        await a.SendAsync(payload, false, CancellationToken.None);
        Assert.Equal(payload, await b.ReceiveAsync(5000, CancellationToken.None));

        // 反方向同样可用
        await b.SendAsync(payload, false, CancellationToken.None);
        Assert.Equal(payload, await a.ReceiveAsync(5000, CancellationToken.None));
    }

    [Fact]
    public async Task IsoTp_receive_times_out_without_traffic()
    {
        using var can = new VirtualCanAdapter();
        can.Open(new CanBusConfig { Channel = "bus-" + Guid.NewGuid().ToString("N") });
        await using var tp = new IsoTpTransport(can, 0x756, 0x7D6);
        await Assert.ThrowsAsync<TimeoutException>(() => tp.ReceiveAsync(50, CancellationToken.None));
    }
}

public sealed class ModelTests
{
    [Fact]
    public void Measurement_number_judges_ranges()
    {
        Assert.True(Measurement.Number("v", 0.80, "V", 0.77, 0.84).Pass);
        Assert.False(Measurement.Number("v", 0.90, "V", 0.77, 0.84).Pass);
        Assert.Null(Measurement.Number("v", 0.90, "V", null, null).Pass);
        Assert.Null(Measurement.Number("v", 0.90, "V", 0.77, 0.84, judge: false).Pass);
        Assert.False(Measurement.Number("v", double.NaN, "ms", null, 5).Pass);

        Assert.Equal("0.77 ~ 0.84 V", Measurement.Number("v", 0.8, "V", 0.77, 0.84).ExpectedText);
        Assert.Equal("≥ 80 Mbps", Measurement.Number("t", 90, "Mbps", 80, null).ExpectedText);
        Assert.Equal("≤ 5 ms", Measurement.Number("t", 1, "ms", null, 5).ExpectedText);
    }

    [Fact]
    public void Result_status_follows_measurements()
    {
        var result = new TestResult();
        result.Measurements.Add(Measurement.Number("a", 1, "V", 0, 2));
        result.JudgeFromMeasurements();
        Assert.Equal(TestStatus.Pass, result.Status);

        result.Measurements.Add(Measurement.Number("b", 3, "V", 0, 2));
        result.JudgeFromMeasurements();
        Assert.Equal(TestStatus.Fail, result.Status);
        Assert.Contains("b=3 V", result.Message);
    }

    [Theory]
    [InlineData(ProfileFactory.Core8M)]
    [InlineData(ProfileFactory.M57H)]
    public void Default_profiles_are_consistent(string productId)
    {
        var profile = ProfileFactory.Create(productId);
        Assert.Equal(profile.Items.Count, profile.Items.Select(i => i.Id).Distinct().Count());
        Assert.Equal(11, profile.DvSequence.Count);
        Assert.Equal(new[] { "DV-BOOT-01", "DV-BOOT-02" }, profile.DvSequence.Take(2));
        Assert.DoesNotContain(SequenceConnection.Agent, profile.DvSequence);
        Assert.All(profile.DvSequence, id => Assert.NotNull(profile.FindItem(id)));
        Assert.Equal(16, profile.Voltages.Count);
        Assert.Equal(16, profile.Voltages.Select(r => r.Offset).Distinct().Count());
        Assert.Equal(20, profile.BootCounters.Count);                               // 8 + 19 × 4 = 84 字节

        var registry = ExecutorRegistry.CreateDefault();
        Assert.All(profile.Items, i => Assert.True(i.Executor == TestEngine.ReportExecutorKey || registry.Find(i.Executor) is not null, i.Id));
        Assert.All(profile.Items.Where(i => i.Executor == "agent"), i => Assert.False(string.IsNullOrEmpty(i.Command), i.Id));

        var isM57H = productId == ProfileFactory.M57H;
        Assert.Equal(isM57H, profile.Items.Any(i => i.Id.StartsWith("EE-USS-")));   // 8M Core 无 USS
        Assert.Equal(isM57H, profile.Items.Any(i => i.Id.StartsWith("EE-eMMC-")));  // 8M Core 无 eMMC
        Assert.Equal(isM57H, profile.Items.Any(i => i.Id == "PT-ETH-04"));          // 1000BASE-T1 双向打流
    }

    [Fact]
    public void Profile_and_project_round_trip_through_json()
    {
        var dir = Path.Combine(Path.GetTempPath(), "m57-cfg-" + Guid.NewGuid().ToString("N"));
        try
        {
            ProfileFactory.EnsureDefaultProfiles(dir);
            var profiles = ConfigStore.LoadProfiles(dir);
            Assert.Equal(3, profiles.Count);       // 8M Core、M57H 5V，以及测试项全部来自原有工作簿的 L243
            Assert.Empty(profiles.Single(p => p.Id == ProfileFactory.L243).Items);
            var core = profiles.Single(p => p.Id == ProfileFactory.Core8M);
            Assert.Equal(ProfileFactory.Create(ProfileFactory.Core8M).Items.Count, core.Items.Count);
            Assert.Equal(0x0756, core.Diag.EcuAddress);
            Assert.Equal(0x0A42, core.Diag.FaultRoutineId);
            Assert.Contains("\"0x0756\"", File.ReadAllText(Path.Combine(dir, "8M_CORE.profile.json")));
            Assert.Equal(4, (core.FindItem("EE-I2C-01")!.Params["each"] as JsonArray)!.Count);

            var project = new TestProject { ProductId = ProfileFactory.M57H, SelectedItems = { "EE-P-01", "DV-BOOT-01" }, EePolicy = FailPolicy.Abort };
            project.MasterFile["F189"] = "1.26.12";
            project.ParamOverrides["EE-ETH-03"] = new JsonObject { ["count"] = 3 };
            var file = Path.Combine(dir, "demo" + ConfigStore.ProjectExtension);
            ConfigStore.SaveProject(project, file);
            var loaded = ConfigStore.LoadProject(file);
            Assert.Equal(project.SelectedItems, loaded.SelectedItems);
            Assert.Equal("1.26.12", loaded.MasterFile["F189"]);
            Assert.Equal(FailPolicy.Abort, loaded.EePolicy);
            Assert.Equal(3, loaded.ParamOverrides["EE-ETH-03"].GetInt("count", 0));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Param_helpers_parse_hex_and_paths()
    {
        var p = new JsonObject { ["rid"] = "0x0A42", ["n"] = 5, ["f"] = 2.5, ["flag"] = true, ["nested"] = new JsonObject { ["x"] = 7 } };
        Assert.Equal(0x0A42, p.GetInt("rid", 0));
        Assert.Equal(5, p.GetInt("n", 0));
        Assert.Equal(2.5, p.GetDouble("f", 0));
        Assert.True(p.GetBool("flag", false));
        Assert.Equal(9, p.GetInt("missing", 9));
        Assert.Equal(7, p.GetPath("nested.x")!.GetValue<int>());
        Assert.Null(p.GetPath("nested.y.z"));
    }
}

public sealed class ExecutorHelperTests
{
    [Fact]
    public void Agent_limits_are_evaluated()
    {
        var data = new JsonObject { ["ok"] = true, ["speed"] = 92.5, ["mode"] = "HS400", ["stats"] = new JsonObject { ["errors"] = 2 } };

        Assert.True(AgentExecutor.Evaluate(new Criterion { Field = "ok", Expect = "true" }, data).Pass);
        Assert.False(AgentExecutor.Evaluate(new Criterion { Field = "mode", Expect = "HS200" }, data).Pass);
        Assert.True(AgentExecutor.Evaluate(new Criterion { Field = "speed", Min = 80, Unit = "Mbps" }, data).Pass);
        Assert.False(AgentExecutor.Evaluate(new Criterion { Field = "stats.errors", Max = 0 }, data).Pass);
        Assert.Null(AgentExecutor.Evaluate(new Criterion { Field = "speed", Min = 100, Judge = false }, data).Pass);
        Assert.False(AgentExecutor.Evaluate(new Criterion { Field = "absent", Max = 0 }, data).Pass);          // 缺失字段且需判定 → FAIL
        Assert.Null(AgentExecutor.Evaluate(new Criterion { Field = "absent", Judge = false }, data).Pass);
    }

    [Fact]
    public void Iperf_json_is_parsed()
    {
        var (mbps, _) = HostIperfExecutor.ParseIperf("""{"end":{"sum_received":{"bits_per_second":9.4e7}}}""", "tcp_up");
        Assert.Equal(94, mbps, 3);

        var bidir = HostIperfExecutor.ParseIperf(
            """{"end":{"sum_received":{"bits_per_second":8e8},"sum_received_bidir_reverse":{"bits_per_second":7.5e8}}}""", "bidir");
        Assert.Equal(1550, bidir.Mbps, 3);

        var udp = HostIperfExecutor.ParseIperf("""{"end":{"sum":{"bits_per_second":1e8,"lost_percent":0.005}}}""", "udp");
        Assert.Equal(100, udp.Mbps, 3);
        Assert.Equal(0.005, udp.LossPercent, 6);

        Assert.Throws<InvalidOperationException>(() => HostIperfExecutor.ParseIperf("""{"error":"unable to connect"}""", "tcp_up"));
    }

    [Fact]
    public void Uds_hex_helpers()
    {
        Assert.Equal("22 03 67", UdsClient.Hex(new byte[] { 0x22, 0x03, 0x67 }));
        Assert.Equal(new byte[] { 0x14, 0xFF, 0xFF, 0xFF }, UdsClient.ParseHex("14 FF ff-FF"));
        Assert.Contains("requestOutOfRange", new UdsNegativeResponseException(0x22, 0x31).Message);
    }

    [Fact]
    public void Report_file_name_follows_convention()
    {
        var run = new RunRecord { ProductName = "M57H 5V", Mis = "PNL/01-SN:9", StartTime = new DateTime(2026, 11, 11, 8, 5, 9) };
        Assert.Equal("M57H-5V_PNL01-SN9_20261111_080509", ReportService.BuildFileName(run));
        run.Mis = "";
        Assert.Equal("M57H-5V_NOMIS_20261111_080509", ReportService.BuildFileName(run));
    }

    [Fact]
    public void Reports_are_written_with_fail_rows()
    {
        var dir = Path.Combine(Path.GetTempPath(), "m57-rpt-" + Guid.NewGuid().ToString("N"));
        try
        {
            var run = new RunRecord { ProductName = "8M Core", Mis = "PNL-SN", Mode = RunMode.DvPvAuto };
            var fail = new TestResult { ItemId = "DV-PWR-01", Name = "Voltage Diagnostics", Section = "voltage", Category = TestCategory.DV };
            fail.Measurements.Add(Measurement.Number("DVDD_3V3", 3.8, "V", 3.135, 3.456));
            fail.Raw.Add(new RawExchange { Channel = "DoIP", Request = "22 03 67", Response = "62 03 67 00" });
            fail.JudgeFromMeasurements();
            run.Results.Add(fail);

            var files = ReportService.Export(run, dir);
            Assert.Equal(2, files.Count);
            Assert.All(files, f => Assert.True(new FileInfo(f).Length > 1500, f));
            Assert.Equal("FAIL", run.Overall);

            using var wb = new ClosedXML.Excel.XLWorkbook(files.Single(f => f.EndsWith(".xlsx")));
            Assert.Contains(wb.Worksheets, w => w.Name == "Voltage Diagnostics");
            Assert.Equal("FAIL", wb.Worksheet("Test Results").Cell(2, 7).GetString());
            Assert.Equal("22 03 67", wb.Worksheet("Raw Data").Cell(2, 4).GetString());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
