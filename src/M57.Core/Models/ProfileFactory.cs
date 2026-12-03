using System.Text.Json.Nodes;

namespace M57.Core.Models;

/// <summary>
/// 默认产品配置生成器。首次运行时把 M57H 5V 与 8M Core 两份配置写入 profiles 目录，
/// 之后程序只读取 JSON 文件——测试项、判定限值、诊断参数的调整都不需要改代码。
/// 数据来源：《M57硬件测试工具平台软件开发需求规格书》V1.0、8M 诊断调查表 FSCV_1.0（PI26.12）、
/// interface 2_DoIPCANEth_V1_review 1、8MP_CORE EE_DV monitoring。
/// </summary>
public static class ProfileFactory
{
    public const string M57H = "M57H_5V";
    public const string Core8M = "8M_CORE";

    private const TestCategory EE = TestCategory.EE;
    private const TestCategory PT = TestCategory.PT;
    private const TestCategory DV = TestCategory.DV;

    /// <summary>L243 DV：测试项全部来自原有台架工作簿，产品配置里不带测试项。</summary>
    public const string L243 = "L243";

    /// <summary>
    /// L243 的产品配置。序列直接读取原有工作簿，这里只提供产品名称和 CAN 位速率；
    /// UDS 节点的 DoCAN 参数、DBC 和接线映射在台架配置（L243.bench.json）里。
    /// </summary>
    public static ProductProfile CreateL243() => new()
    {
        Id = L243,
        DisplayName = "L243 DV",
        Description = "L243 domain controller DV cycling (S32G gateway, SA8775 IDC, SA8650 ADAS). The sequence comes from the original bench workbook.",
        CanChannelCount = 3,
        Diag = new DiagConfig { Transport = "DoCAN" },
    };

    public static void EnsureDefaultProfiles(string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (var profile in new[] { Create(Core8M), Create(M57H), CreateL243() })
        {
            var file = Path.Combine(directory, profile.Id + ".profile.json");
            if (!File.Exists(file)) ConfigStore.SaveProfile(profile, file);
        }
    }

    public static ProductProfile Create(string productId)
    {
        var h = productId == M57H;
        var profile = new ProductProfile
        {
            Id = h ? M57H : Core8M,
            DisplayName = h ? "M57H 5V" : "8M Core",
            Description = h
                ? "M57H 5V full-featured domain controller board: M57A, 1000BASE-T1, 6+ CAN FD channels, 12 USS DSI3 channels, and 8 GB eMMC"
                : "8M Core compact controller board: M57B ASIL-B with Safety Domain, 100BASE-T1, 6 CAN FD channels, QSPI NAND, and no USS or eMMC",
            CanChannelCount = 6,
            Voltages = Rails(),
            Temperatures = new List<TempSpec>
            {
                new() { Name = "A55 CPU Temperature", Offset = 0, Min = -48, Max = 120 },
                new() { Name = "NPU Temperature", Offset = 4, Min = -48, Max = 120 },
                new() { Name = "PCB Temperature", Offset = 8, Min = -48, Max = 101 },
                new() { Name = "Sensor Temperature", Offset = 12, Min = -48, Max = 120 },
            },
            BootCounters = new List<string>
            {
                "boot_okay_cnt", "fail_cnt_partition_init", "fail_cnt_hsw_fw_init", "fail_cnt_rollback_check",
                "fail_cnt_img_read", "fail_cnt_header_check", "fail_cnt_config_remap", "fail_cnt_dma_memcpy",
                "fail_cnt_secure_boot", "fail_cnt_gzipd", "fail_cnt_img_check", "fail_cnt_spl_load_image",
                "fail_cnt_spl_illegal_image", "fail_cnt_spl_init_failure", "fail_cnt_atf_init_failure",
                "fail_cnt_optee_init_failure", "fail_cnt_uboot_load_image", "fail_cnt_uboot_illegal_image",
                "fail_cnt_uboot_init_failure", "fail_cnt_kernel_init_failure",
            },
            Currents = new List<CurrentSpec>
            {
                new() { Label = "UBNOM Condition 1", Voltage = 14, MinmA = 240, MaxmA = 340 },
                new() { Label = "UBNOM Condition 2", Voltage = 14, MinmA = 206, MaxmA = 306 },
                new() { Label = "UBNOM Condition 3", Voltage = 14, MinmA = 206, MaxmA = 306 },
                new() { Label = "UBMIN Condition 1", Voltage = 9, MinmA = 400, MaxmA = 500 },
                new() { Label = "UBMIN Condition 2", Voltage = 9, MinmA = 348, MaxmA = 448 },
                new() { Label = "UBMAX", Voltage = 16, MinmA = 173, MaxmA = 273 },
            },
            AllowedDtcs = new List<string> { "922E54" },     // 摄像头未标定
        };
        profile.Agent.ExpectedVersion = "";
        profile.Items.AddRange(EeItems(h));
        profile.Items.AddRange(PtItems(h));
        profile.Items.AddRange(DvItems());
        profile.DvSequence = new List<string>
        {
            "DV-BOOT-01", "DV-BOOT-02", "DV-VER-01", "DV-BC-01", "DV-PWR-01",
            "DV-TEMP-01", "DV-DTC-03", "DV-DTC-04", "DV-PC-01", "DV-BC-02", "DV-RPT-01",
        };
        return profile;
    }

    /// <summary>DID 0x0367（64 字节，16 路 Float32）。Byte 40-63 为 B2 板新增 / 预留，读取到则记录。</summary>
    private static List<RailSpec> Rails() => new()
    {
        new() { Name = "VDDCORE_0V8", Offset = 0, Nominal = 0.80, Min = 0.77, Max = 0.84 },
        new() { Name = "NN_VDD_0V8", Offset = 4, Nominal = 0.80, Min = 0.77, Max = 0.84 },
        new() { Name = "DVDD_1V8", Offset = 8, Nominal = 1.80, Min = 1.700, Max = 1.950 },
        new() { Name = "DVDD_3V3", Offset = 12, Nominal = 3.30, Min = 3.135, Max = 3.456 },
        new() { Name = "DDRV_1V1", Offset = 16, Nominal = 1.10, Min = 1.060, Max = 1.170 },
        new() { Name = "CAM_DOVDD_1V8", Offset = 20, Nominal = 1.80, Min = 1.620, Max = 1.980 },
        new() { Name = "Battery Voltage", Offset = 24, Nominal = 12.0, Min = 9, Max = 16, Judge = false },
        new() { Name = "CAM_DVDD_1V1", Offset = 28, Nominal = 1.10, Min = 1.060, Max = 1.170 },
        new() { Name = "DDRV_0V6", Offset = 32, Nominal = 0.60, Min = 0.570, Max = 0.650 },
        new() { Name = "CAM_AVDD_3V3", Offset = 36, Nominal = 3.30, Min = 3.150, Max = 3.450 },
        new() { Name = "LED_OUT", Offset = 40, Nominal = 0, Judge = false, Reserved = true },
        new() { Name = "HTR_OUT", Offset = 44, Nominal = 0, Judge = false, Reserved = true },
        new() { Name = "DES_1V2", Offset = 48, Nominal = 1.20, Judge = false, Reserved = true },
        new() { Name = "DES_1V8", Offset = 52, Nominal = 1.80, Judge = false, Reserved = true },
        new() { Name = "POC_12V0", Offset = 56, Nominal = 12.0, Judge = false, Reserved = true },
        new() { Name = "Battery Voltage_2nd", Offset = 60, Nominal = 12.0, Min = 9, Max = 16, Judge = false, Reserved = true },
    };

    // ---------- 构造辅助 ----------

    private static JsonObject Obj(params (string Key, JsonNode? Value)[] pairs)
    {
        var o = new JsonObject();
        foreach (var (k, v) in pairs) o[k] = v;
        return o;
    }

    private static JsonArray Arr(params JsonNode?[] nodes) => new(nodes);

    private static Criterion Eq(string field, string expect, string? label = null) => new() { Field = field, Expect = expect, Label = label };
    private static Criterion Max(string field, double max, string? unit = null, string? label = null) => new() { Field = field, Max = max, Unit = unit, Label = label };
    private static Criterion Min(string field, double min, string? unit = null, string? label = null) => new() { Field = field, Min = min, Unit = unit, Label = label };
    private static Criterion Range(string field, double min, double max, string? unit = null, string? label = null) => new() { Field = field, Min = min, Max = max, Unit = unit, Label = label };
    private static Criterion Rec(string field, string? unit = null, string? label = null) => new() { Field = field, Unit = unit, Label = label, Judge = false };

    private static TestItemDefinition Agent(string id, string name, TestCategory category, string group, string command,
        string acceptance, JsonObject? p = null, params Criterion[] limits) => new()
    {
        Id = id, Name = name, Category = category, Group = group, Executor = "agent", Command = command,
        Acceptance = acceptance, Description = $"Agent command {command}", Params = p ?? new JsonObject(), Limits = limits.ToList(),
    };

    private static TestItemDefinition Host(string id, string name, TestCategory category, string group, string executor,
        string acceptance, string description, JsonObject? p = null) => new()
    {
        Id = id, Name = name, Category = category, Group = group, Executor = executor,
        Acceptance = acceptance, Description = description, Params = p ?? new JsonObject(),
    };

    private static TestItemDefinition With(this TestItemDefinition item, Action<TestItemDefinition> configure)
    {
        configure(item);
        return item;
    }

    private static JsonArray CanEach(int count = 6)
    {
        var arr = new JsonArray();
        for (var i = 0; i < count; i++) arr.Add(Obj(("can_iface", $"can{i}")));
        return arr;
    }

    // ---------- EE TEST ----------

    private static IEnumerable<TestItemDefinition> EeItems(bool h)
    {
        const string gP = "Power Sequencing", gV = "Power Rail Voltages", gI = "I²C Interface", gS = "SPI / QSPI Interface", gC = "CAN / CAN FD Interface",
            gE = "Ethernet Interface", gG = "MIPI CSI / GMSL Link", gM = "eMMC Storage", gU = "UART / USB Debug Interface", gUss = "USS Ultrasonic Sensors (DSI3)", gT = "Temperature Sensors";
        var link = h ? 1000 : 100;

        yield return Agent("EE-P-01", "Normal Power-On Sequence", EE, gP, "ee_power_seq_check",
            "Each rail stabilizes within its specified timing window and the Agent reports Boot-OK", Obj(("mode", "power_on")),
            Eq("boot_ok", "true", "Boot-OK"), Eq("rails_in_window", "true", "Power Rail Timing Window"), Rec("sequence_ms", "ms", "Power-On Sequence Duration"))
            .With(i => i.Priority = "P0");
        yield return Agent("EE-P-02", "Normal Power-Off Sequence", EE, gP, "ee_power_seq_check",
            "All peripherals shut down before completion, and no dirty data is written to storage", Obj(("mode", "power_off")),
            Eq("peripherals_closed", "true", "Peripherals Shut Down"), Eq("clean_shutdown", "true", "No Dirty Data Written"))
            .With(i => { i.DefaultSelected = false; i.Description += ". On hardware, this test powers off the DUT. Restore power before continuing. This test is unchecked by default."; });
        yield return Host("EE-P-03", "Unexpected Power Loss Recovery (5 Cycles)", EE, gP, "ee.powerloss",
            "Repeat five power cycles. Verify Agent connectivity and file system integrity after each cycle.",
            "Use the programmable power supply to cut and restore power. Run ee_fs_check once the Agent reconnects. A configured power supply is required.",
            Obj(("cycles", 5), ("off_ms", 1000), ("boot_timeout_s", 80)))
            .With(i => { i.TimeoutMs = 600_000; i.DefaultSelected = false; });
        yield return Agent("EE-P-04", "Power-On Inrush Current (Software Reading)", EE, gP, "ee_power_inrush",
            "Read VBAT current through the SoC ADC at 12 V. Record only until hardware limits are confirmed.", null,
            Rec("supported", null, "Hardware Support"), Rec("vbat_current_ma", "mA", "VBAT Current"));

        yield return Host("EE-PWR-01", "Power Rail Voltage Monitor", EE, gV, "uds.floats",
            "All rail voltages returned by UDS 0x22 0x03 0x67 are within specification (Float32)",
            "Read and evaluate each rail from DID 0x0367 (64 bytes). Record Battery Voltage only.", Obj(("source", "voltages")))
            .With(i => i.Priority = "P0");

        yield return Agent("EE-I2C-01", "I²C Bus Scan", EE, gI, "ee_i2c_scan",
            "All expected device addresses on I²C 0/1/2/3 respond. Verify the expected addresses against the schematic.",
            Obj(("each", h
                ? Arr(Obj(("bus_id", 0), ("expected", Arr("0x27", "0x28"))), Obj(("bus_id", 1), ("expected", Arr("0x74"))),
                      Obj(("bus_id", 2), ("expected", Arr("0x69"))), Obj(("bus_id", 3), ("expected", Arr())))
                : Arr(Obj(("bus_id", 0), ("expected", Arr("0x28", "0x40"))), Obj(("bus_id", 1), ("expected", Arr("0x36"))),
                      Obj(("bus_id", 2), ("expected", Arr())), Obj(("bus_id", 3), ("expected", Arr()))))),
            Max("missing_count", 0, "devices", "Unresponsive Devices"), Rec("found", null, "Responding Addresses"))
            .With(i => i.Priority = "P0");
        yield return Agent("EE-I2C-02", "Read GMSL Device IDs", EE, gI, "ee_i2c_read",
            h ? "MAX96724 DEV_ID = 0xA0 and MAX96716A DEV_ID matches the data sheet" : "MAX96714 DEV_ID(0x0D) = 0xC9, MAX96717 DEV_ID(0x0D) = 0xB7",
            Obj(("reg_addr", "0x0D"), ("len", 1), ("each", h
                ? Arr(Obj(("device", "MAX96724"), ("bus_id", 0), ("dev_addr", "0x27"), ("expect_value", "0xA0")),
                      Obj(("device", "MAX96716A"), ("bus_id", 0), ("dev_addr", "0x28"), ("expect_value", "0xBE")))
                : Arr(Obj(("device", "MAX96714"), ("bus_id", 0), ("dev_addr", "0x28"), ("expect_value", "0xC9")),
                      Obj(("device", "MAX96717"), ("bus_id", 0), ("dev_addr", "0x40"), ("expect_value", "0xB7"))))),
            Eq("match", "true", "Device ID Match"), Rec("value", null, "Readback Value"));
        yield return Agent("EE-I2C-03", "IO Expander Read/Write (TCA9539-Q1)", EE, gI, "ee_i2c_write",
            "The direction register readback matches the written value", Obj(("bus_id", 1), ("dev_addr", "0x74"), ("reg_addr", "0x06"), ("data", "0xFF"), ("verify", true)),
            Eq("match", "true", "Readback Match"), Rec("readback", null, "Readback Value"));
        yield return Agent("EE-I2C-04", "PMIC / Power IC Status", EE, gI, "ee_pmic_status",
            "MPQ7920 / MPQ70032 status registers report no overcurrent or undervoltage",
            Obj(("each", Arr(Obj(("device", "MPQ7920")), Obj(("device", "MPQ70032"))))),
            Eq("fault", "false", "Fault Flags"), Eq("ocp", "false", "Overcurrent"), Eq("uvp", "false", "Undervoltage"));
        yield return Agent("EE-I2C-05", "Bus Clock Stretching and Timeout", EE, gI, "ee_i2c_stretch_test",
            "Simulate slave clock stretching and verify the host handles the timeout correctly", Obj(("bus_id", 0), ("stretch_ms", 40)),
            Eq("timeout_handled", "true", "Timeout Handling"));

        if (h)
        {
            yield return Agent("EE-SPI-01", "USS SPI Read/Write (E521.44)", EE, gS, "ee_spi_reg_rw",
                "Readback matches the written value", Obj(("device", "E521.44"), ("spi_dev", "/dev/spidev1.0"), ("speed_hz", 1_000_000)), Eq("match", "true", "Readback Match"));
            yield return Agent("EE-SPI-02", "CAN PHY SPI Configuration (TCAN1145-Q1)", EE, gS, "ee_spi_reg_rw",
                "PHY register read/write and initialization succeed", Obj(("device", "TCAN1145"), ("spi_dev", "/dev/spidev2.0"), ("speed_hz", 1_000_000)), Eq("match", "true", "Readback Match"));
        }
        yield return Agent("EE-SPI-03", h ? "Read NOR Flash JEDEC ID" : "Read QSPI NAND Flash ID", EE, gS, "ee_flash_jedec",
            h ? "GD25F64FW2GR JEDEC ID = 0xC8 0x60 0x17" : "GD5F8GM8REY2G manufacturer ID = 0xC8. Verify the device ID in the data sheet and enter it in expect_id.",
            Obj(("mtd", "/dev/mtd0"), ("expect_id", h ? "C86017" : "C8")),
            h ? Eq("jedec_id", "C86017", "JEDEC ID") : Rec("jedec_id", null, "Flash ID"));
        yield return Agent("EE-SPI-04", "Flash Read/Write", EE, gS, "ee_flash_rw",
            "Readback matches 100% after writing to a noncritical sector", Obj(("mtd", "/dev/mtd_test"), ("size_kb", 64)), Range("match_percent", 100, 100, "%", "Match Rate"));
        yield return Agent("EE-SPI-05", "SPI Clock Frequency Check", EE, gS, "ee_spi_loopback",
            "SPI read/write works at both 1 MHz and 50 MHz",
            Obj(("spi_dev", "/dev/spidev0.0"), ("each", Arr(Obj(("speed_hz", 1_000_000)), Obj(("speed_hz", 50_000_000))))),
            Eq("match", "true", "Read/Write OK"));
        yield return Agent("EE-SPI-06", "PMIC SPI Read/Write (MPQ70388)", EE, gS, "ee_spi_reg_rw",
            "Readback matches the written value", Obj(("device", "MPQ70388"), ("spi_dev", "/dev/spidev3.0"), ("speed_hz", 1_000_000)), Eq("match", "true", "Readback Match"));

        yield return Agent("EE-CAN-01", "CAN Bus Loopback (All Channels)", EE, gC, "ee_can_loopback",
            "Each CAN channel receives its own transmitted frames without errors", Obj(("bitrate", 500_000), ("fd_mode", false), ("each", CanEach())),
            Max("error_frames", 0, "frames", "Error Frames"), Rec("rx", "frames", "Received Frames"))
            .With(i => i.Priority = "P0");
        yield return Agent("EE-CAN-02", "CAN FD Frame Format Test", EE, gC, "ee_can_fd_test",
            "Transmit and receive 64-byte CAN FD frames with BRS=1 and no errors",
            Obj(("payload", 64), ("brs", true), ("bitrate", 500_000), ("dbitrate", 2_000_000), ("each", CanEach())),
            Eq("rx_ok", "true", "TX/RX OK"), Max("error_frames", 0, "frames", "Error Frames"));
        yield return Agent("EE-CAN-03", "Cross-Channel CAN Test", EE, gC, "ee_can_cross",
            "CAN1 transmits to CAN2 and vice versa with matching data. A jumper or a PC CAN adapter is required.", Obj(("tx_iface", "can0"), ("rx_iface", "can1")),
            Eq("match", "true", "Data Match"));
        yield return Agent("EE-CAN-04", "Bus Error Status Check", EE, gC, "ee_can_bus_error",
            "No error frames are reported and the error counter is zero", Obj(("each", CanEach())),
            Max("bus_error", 0, null, "bus_error"), Max("tx_err_cnt", 0, null, "TEC"), Max("rx_err_cnt", 0, null, "REC"));
        yield return Agent("EE-CAN-05", "PHY Sleep and Wake (INH/Wake)", EE, gC, "ee_can_wake",
            "The PHY sleeps when INH goes low and receives frames after waking", Obj(("can_iface", "can1"), ("phy", h ? "TCAN1043" : "TCAN1473")),
            Eq("sleep_ok", "true", "Entered Sleep"), Eq("wake_ok", "true", "Communication Restored After Wake"));

        yield return Agent("EE-ETH-01", "PHY Initialization and Link Establishment", EE, gE, "ee_eth_phy",
            $"{(h ? "DP83TG720S" : "DP83TC813 / DP83TG720S")} link up at {link} Mbps",
            Obj(("iface", "eth0"), ("expect_speed", link)), Eq("link_up", "true", "Link Up"), Min("speed_mbps", link, "Mbps", "Negotiated Speed"));
        yield return Agent("EE-ETH-02", "MAC Address Check", EE, gE, "ee_eth_mac",
            "The NIC MAC address matches the hardware OUI", Obj(("iface", "eth0"), ("oui", "02:4C:50")),
            Eq("oui_match", "true", "OUI Match"), Rec("mac", null, "MAC Address"));
        yield return Host("EE-ETH-03", "Ping Connectivity Test", EE, gE, "host.ping",
            "RTT < 5 ms and packet loss = 0%", "Send ICMP Echo from the PC to the DUT. Leave target_ip blank to use the Agent address.",
            Obj(("target_ip", ""), ("count", 10), ("max_rtt_ms", 5)))
            .With(i => { i.Priority = "P0"; i.TimeoutMs = 30_000; });
        yield return Host("EE-ETH-04", "Basic Throughput Test (EE)", EE, gE, "host.iperf",
            $"One-way TCP iperf3 for 10 s at ≥ {(h ? 800 : 80)} Mbps", "The Agent starts an iperf3 server and the PC runs the iperf3 client. Install iperf3.exe on the PC.",
            Obj(("mode", "tcp_up"), ("duration_s", 10), ("min_mbps", h ? 800 : 80), ("link_mbps", link), ("iperf_path", "iperf3.exe")))
            .With(i => i.TimeoutMs = 60_000);
        yield return Host("EE-ETH-05", "DoIP Connectivity Test", EE, gE, "doip.activation",
            "DoIP routing activation succeeds for DV/PV testing", "Reconnect via DoIP TCP and send a routing activation request")
            .With(i => i.TimeoutMs = 10_000);

        yield return Agent("EE-GMSL-01", "GMSL2 Deserializer I²C Initialization", EE, gG, "ee_i2c_read",
            h ? "MAX96724 DEVICE_ID = 0xA0" : "MAX96714 DEVICE_ID = 0xC9",
            Obj(("bus_id", 0), ("dev_addr", h ? "0x27" : "0x28"), ("reg_addr", "0x0D"), ("len", 1), ("expect_value", h ? "0xA0" : "0xC9")),
            Eq("match", "true", "DEVICE_ID Match"), Rec("value", null, "Readback Value"));
        yield return Agent("EE-GMSL-02", "GMSL2 Link Lock", EE, gG, "ee_gmsl_lock_check",
            "LOCK = 1 within 5 s", Obj(("des_i2c_bus", 0), ("des_addr", h ? "0x27" : "0x28"), ("timeout_ms", 5000)),
            Eq("locked", "true", "LOCK"), Max("lock_time_ms", 5000, "ms", "Time to Lock"))
            .With(i => i.TimeoutMs = 10_000);
        yield return Agent("EE-GMSL-03", "MIPI CSI RX Stream Check", EE, gG, "ee_csi_stream",
            "Receive nonzero camera frames at ≥ 25 fps", Obj(("channel", 0), ("duration_s", 5)),
            Min("fps", 25, "fps", "Frame Rate"), Eq("non_zero", "true", "Nonzero Data"))
            .With(i => i.TimeoutMs = 20_000);
        yield return Agent("EE-GMSL-04", "GMSL Serializer (MAX96717) Output Test", EE, gG, "ee_gmsl_lock_check",
            "Output LOCK status is normal", Obj(("role", "serializer"), ("device", "MAX96717"), ("des_i2c_bus", 0), ("des_addr", "0x40"), ("timeout_ms", 5000)),
            Eq("locked", "true", "LOCK"))
            .With(i => i.TimeoutMs = 10_000);
        yield return Agent("EE-GMSL-05", "12 V PoC Supply Status (MAX20087/89)", EE, gG, "ee_poc_status",
            "Overcurrent protection is normal with no Fault register warnings. Record PoC voltage.", Obj(("device", "MAX20087")),
            Eq("fault", "false", "Fault Flag"), Rec("voltage_v", "V", "PoC Voltage"));

        if (h)
        {
            yield return Agent("EE-eMMC-01", "eMMC Identification", EE, gM, "ee_emmc_info",
                "ISSI IS22EF08G, 8 GB, HS400 interface", null,
                Range("capacity_gb", 7.0, 8.1, "GB", "Capacity"), Eq("mode", "HS400", "Interface Mode"), Rec("cid", null, "CID"));
            yield return Agent("EE-eMMC-02", "Basic eMMC Read/Write", EE, gM, "ee_emmc_rw_test",
                "Write 128 MB of random data and verify a 100% MD5 match after readback", Obj(("partition", "/dev/mmcblk0p8"), ("size_mb", 128)),
                Eq("md5_match", "true", "MD5 Match"), Range("match_percent", 100, 100, "%", "Match Rate"))
                .With(i => i.TimeoutMs = 120_000);
            yield return Agent("EE-eMMC-03", "File System Mount Check", EE, gM, "ee_fs_mount",
                "The /data partition is mounted as ext4 with read/write access", Obj(("mount", "/data")), Eq("fstype", "ext4", "File System"), Eq("rw", "true", "Read/Write Access"));
            yield return Agent("EE-eMMC-04", "Bad Block Detection", EE, gM, "ee_emmc_badblocks",
                "The badblocks scan finds zero bad blocks", Obj(("partition", "/dev/mmcblk0p8")), Max("bad_blocks", 0, "devices", "Bad Block Count"))
                .With(i => i.TimeoutMs = 600_000);
            yield return Agent("EE-eMMC-05", "Enhanced Mode Check (Optional)", EE, gM, "ee_emmc_enhanced",
                "pSLC enhanced mode is configured correctly", null, Eq("pslc", "true", "pSLC"))
                .With(i => i.DefaultSelected = false);
        }

        yield return Host("EE-UART-01", "UART0/1 Loopback Test", EE, gU, "host.uart",
            "Send a test string from the PC through the FT234XD. Verify the Agent echoes it unchanged.", "Set com_port to the PC serial port, such as COM5",
            Obj(("com_port", ""), ("uart_dev", "/dev/ttyS0"), ("bauds", Arr(115200))))
            .With(i => i.TimeoutMs = 10_000);
        yield return Host("EE-UART-02", "UART Baud Rate Check", EE, gU, "host.uart",
            "Transmit and receive correctly at 115200 and 921600 bps", "Set com_port to the PC serial port, such as COM5",
            Obj(("com_port", ""), ("uart_dev", "/dev/ttyS0"), ("bauds", Arr(115200, 921600))))
            .With(i => i.TimeoutMs = 10_000);
        yield return Host("EE-USB-01", "USB Device Enumeration", EE, gU, "host.usb",
            "The PC identifies the FT234XD without driver errors", "Check whether the virtual serial port specified by com_port appears", Obj(("com_port", "")));
        yield return Host("EE-USB-02", "USB Reconnection Stability", EE, gU, "host.usb",
            "The PC recognizes the device after each of 10 reconnects", "Manually disconnect and reconnect the USB debug cable. This test is unchecked by default.", Obj(("com_port", ""), ("replug_cycles", 10)))
            .With(i => { i.TimeoutMs = 120_000; i.DefaultSelected = false; });

        if (h)
        {
            yield return Agent("EE-USS-01", "DSI3 Bus Initialization", EE, gUss, "ee_uss_init", "GPIO triggers the DSI3 initialization sequence and the E521.44 responds", Obj(("bus", 0)), Eq("ack", "true", "E521.44 Response"));
            yield return Agent("EE-USS-02", "E521.44 Register Read/Write", EE, gUss, "ee_uss_devid", "Read the E521.44 device ID and verify the returned value", Obj(("bus", 0)), Eq("match", "true", "Device ID Match"), Rec("device_id", null, "Device ID"));
            yield return Agent("EE-USS-03", "12-Channel Ultrasonic Address Assignment", EE, gUss, "ee_uss_addr", "All 12 ultrasonic sensors respond", null, Range("responding", 12, 12, "channels", "Responding Sensors"));
            yield return Agent("EE-USS-04", "Read Distance Data", EE, gUss, "ee_uss_range", "Verify the echo distance data is valid and neither all zero nor all FF. Connect the sensors before running.", null, Eq("valid", "true", "Valid Data"))
                .With(i => i.DefaultSelected = false);
        }

        string[] temps = { "A55 CPU Temperature", "NPU Temperature", "PCB Temperature", "Sensor Temperature" };
        string[] ranges = { "-48 ~ +120 ℃", "-48 ~ +120 ℃", "-48 ~ +101 ℃", "-48 ~ +120 ℃" };
        for (var t = 0; t < temps.Length; t++)
        {
            yield return Host($"EE-TEMP-0{t + 1}", temps[t], EE, gT, "uds.floats",
                $"UDS 0x22 0x03 0x66 bytes {t * 4}–{t * 4 + 3}, range {ranges[t]}", "Read DID 0x0366 and decode the corresponding Float32",
                Obj(("source", "temperatures"), ("names", Arr(temps[t]))));
        }
        yield return Host("EE-TEMP-05", "Live Temperature Refresh", EE, gT, "uds.tempmonitor",
            "Read continuously at 1 Hz without interruption", "Read DID 0x0366 continuously. Record the failure count and maximum refresh interval. See Live Monitor for the chart.",
            Obj(("duration_s", 10)))
            .With(i => i.TimeoutMs = 60_000);
    }

    // ---------- 性能测试 ----------

    private static IEnumerable<TestItemDefinition> PtItems(bool h)
    {
        const string gCpu = "CPU / NPU / DDR Stress", gEth = "Ethernet Traffic", gCan = "CAN Bus Load", gIo = "Storage I/O Performance";

        yield return Agent("PT-CPU-01", "CPU Stress Test (All A55 Cores)", PT, gCpu, "perf_cpu_stress",
            "Run stress-ng --cpu 8 --cpu-method all for 30 min. Monitor CPU usage, frequency, and temperature.",
            Obj(("cores", 8), ("method", "all"), ("duration_s", 1800)),
            Rec("cpu_usage_avg", "%", "Average CPU Usage"), Max("cpu_temp_max", 120, "℃", "Peak CPU Temperature"), Max("errors", 0, null, "Error Count"));
        yield return Host("PT-CPU-02", "Read Processor Load (UDS)", PT, gCpu, "uds.load",
            "Record DID 0x0326 load (A cores CPU0–3 and NPU) and DID 0x0327 load (R cores CPU0–1)", "Read processor load over DoIP and record it");
        yield return Agent("PT-NPU-01", "NPU Inference Throughput", PT, gCpu, "perf_npu_benchmark",
            "Repeat the NPU inference demo (ResNet-50) for 15 min. Record FPS, NPU temperature, and power consumption.",
            Obj(("model", "resnet50"), ("duration_s", 900)),
            Rec("fps", "FPS", "Inference Frame Rate"), Max("npu_temp_max", 120, "℃", "Peak NPU Temperature"), Rec("power_w", "W", "Power Consumption"));
        yield return Agent("PT-DDR-01", "DDR Read/Write Bandwidth Stress Test", PT, gCpu, "perf_ddr_bandwidth",
            "Run mbw or stream for 10 min to measure read, write, and copy bandwidth", Obj(("duration_s", 600)),
            Rec("read_gbps", "GB/s", "Read Bandwidth"), Rec("write_gbps", "GB/s", "Write Bandwidth"), Rec("copy_gbps", "GB/s", "Copy Bandwidth"), Rec("latency_ns", "ns", "Latency"));
        yield return Agent("PT-DDR-02", "DDR Stability Check", PT, gCpu, "perf_ddr_memtest",
            "Run memtester across all memory for 60 min. Memory error count must be zero.", Obj(("duration_s", 3600)), Max("errors", 0, null, "Memory Error Count"));
        yield return Agent("PT-SYS-01", "Combined CPU, NPU, and DDR Stress Test", PT, gCpu, "perf_sys_stress",
            "Stress the CPU, NPU, and DDR simultaneously for 30 min. Temperatures must stay within limits.", Obj(("duration_s", 1800)),
            Max("temp_max", 120, "℃", "Peak Temperature"), Rec("power_w_est", "W", "Estimated System Power"), Max("errors", 0, null, "Error Count"));

        JsonObject Iperf(string mode, int link, double? min = null, double? loss = null)
        {
            var o = Obj(("mode", mode), ("duration_s", 60), ("link_mbps", link), ("iperf_path", "iperf3.exe"));
            if (min is not null) o["min_mbps"] = min;
            if (loss is not null) { o["max_loss_percent"] = loss; o["bandwidth"] = "100M"; }
            return o;
        }
        const string iperfNote = "The Agent starts an iperf3 server and the PC runs the iperf3 client. Install iperf3.exe on the PC.";
        if (!h)
        {
            yield return Host("PT-ETH-01", "100BASE-T1 TCP Uplink Throughput", PT, gEth, "host.iperf", "iperf3 -c [host] -t 60, ≥ 80 Mbps", iperfNote, Iperf("tcp_up", 100, 80)).With(i => i.TimeoutMs = 120_000);
            yield return Host("PT-ETH-02", "100BASE-T1 TCP Downlink Throughput", PT, gEth, "host.iperf", "iperf3 -c [host] -R -t 60, ≥ 80 Mbps", iperfNote, Iperf("tcp_down", 100, 80)).With(i => i.TimeoutMs = 120_000);
        }
        else
        {
            yield return Host("PT-ETH-03", "1000BASE-T1 TCP Uplink Throughput", PT, gEth, "host.iperf", "iperf3 -c [host] -t 60, ≥ 800 Mbps", iperfNote, Iperf("tcp_up", 1000, 800)).With(i => i.TimeoutMs = 120_000);
            yield return Host("PT-ETH-04", "1000BASE-T1 Bidirectional Traffic", PT, gEth, "host.iperf", "Run iperf3 --bidir -t 60. Combined uplink and downlink throughput must be ≥ 1.5 Gbps.", iperfNote, Iperf("bidir", 1000, 1500)).With(i => i.TimeoutMs = 120_000);
        }
        yield return Host("PT-ETH-05", "UDP Packet Loss Test", PT, gEth, "host.iperf", "Run iperf3 -u -b 100M -t 60. Packet loss must be ≤ 0.01%.", iperfNote, Iperf("udp", h ? 1000 : 100, null, 0.01)).With(i => i.TimeoutMs = 120_000);
        yield return Host("PT-ETH-06", "DoIP Latency", PT, gEth, "uds.rtt",
            "Sample 100 UDS request/response round trips after 80 s of power-on time. Average RTT must be ≤ 50 ms.", "Read DID 0xF186 repeatedly to measure round-trip latency",
            Obj(("samples", 100), ("max_avg_ms", 50), ("did", "0xF186")))
            .With(i => i.TimeoutMs = 300_000);

        yield return Agent("PT-CAN-01", "Single-Channel CAN FD Load Sweep", PT, gCan, "perf_can_load",
            "Run at 10%, 30%, 50%, 80%, and 100% load for 5 min each. Error frame count must be zero.",
            Obj(("can_iface", "can0"), ("duration_s", 300), ("each", Arr(Obj(("load_percent", 10)), Obj(("load_percent", 30)),
                Obj(("load_percent", 50)), Obj(("load_percent", 80)), Obj(("load_percent", 100))))),
            Max("error_frames", 0, "frames", "Error Frames"), Rec("actual_load", "%", "Actual Bus Load"));
        yield return Agent("PT-CAN-02", "Concurrent CAN Transmission", PT, gCan, "perf_can_multi",
            "Transmit on six CAN channels at 50% load each with no interference and zero error frames in total",
            Obj(("ifaces", Arr("can0", "can1", "can2", "can3", "can4", "can5")), ("load_percent", 50), ("duration_s", 300)),
            Max("error_frames_total", 0, "frames", "Total Error Frames"));
        yield return Agent("PT-CAN-03", "CAN FD Payload Length Sweep", PT, gCan, "perf_can_dlc_sweep",
            "Send 1,000 frames at each payload length (0/8/12/16/20/24/32/48/64 bytes) with no receive errors",
            Obj(("can_iface", "can0"), ("frames_each", 1000), ("payloads", Arr(0, 8, 12, 16, 20, 24, 32, 48, 64))),
            Max("rx_errors", 0, null, "Receive Errors"), Max("lost", 0, "frames", "Dropped Frames"))
            .With(i => i.TimeoutMs = 120_000);
        yield return Agent("PT-CAN-04", "CAN Bus Load Monitoring", PT, gCan, "mon_snapshot",
            "View real-time CAN bus utilization (%) for each channel in Live Monitor", null, Rec("can_load", "%", "Load by Channel"));
        yield return Agent("PT-CAN-05", "CAN INH Wake Load Test", PT, gCan, "perf_can_wake_load",
            "Verify communication at high load immediately after INH wake, with no lost messages", Obj(("can_iface", "can1"), ("load_percent", 80)),
            Eq("wake_ok", "true", "Wake Successful"), Max("lost", 0, "frames", "Dropped Frames"));

        if (h)
        {
            yield return Agent("PT-EMMC-01", "eMMC Sequential Write Speed", PT, gIo, "perf_emmc_fio", "fio --bs=1M --rw=write, ≥ 45 MB/s (HS400)",
                Obj(("bs", "1M"), ("rw", "write"), ("size_mb", 512), ("duration_s", 30)), Min("throughput_mbs", 45, "MB/s", "Sequential Write"));
            yield return Agent("PT-EMMC-02", "eMMC Sequential Read Speed", PT, gIo, "perf_emmc_fio", "fio --bs=1M --rw=read, ≥ 200 MB/s (HS400)",
                Obj(("bs", "1M"), ("rw", "read"), ("size_mb", 512), ("duration_s", 30)), Min("throughput_mbs", 200, "MB/s", "Sequential Read"));
            yield return Agent("PT-EMMC-03", "eMMC Random 4K Read/Write IOPS", PT, gIo, "perf_emmc_fio", "Run fio --bs=4k --rw=randrw and record baseline IOPS",
                Obj(("bs", "4k"), ("rw", "randrw"), ("size_mb", 256), ("duration_s", 30)), Rec("iops", "IOPS", "Random Read/Write IOPS"), Rec("throughput_mbs", "MB/s", "Throughput"));
        }
        yield return Agent("PT-QSPI-01", "QSPI Flash Read Speed", PT, gIo, "perf_qspi_read", "Read the Flash MTD partition with fio or dd and record the baseline rate",
            Obj(("mtd", "/dev/mtd0"), ("size_mb", 4)), Rec("throughput_mbs", "MB/s", "Read Speed"))
            .With(i => i.TimeoutMs = 60_000);
    }

    // ---------- DV / PV ----------

    private static IEnumerable<TestItemDefinition> DvItems()
    {
        const string g = "Automatic DV/PV Sequence", g2 = "Individual DV/PV Tests";

        yield return Host("DV-BOOT-01", "Step 1: Power On and Wait for DoIP", DV, g, "dv.poweron",
            "DoIP routing activation must succeed within 80 s. On timeout, mark FAIL and abort.", "Enable the programmable power supply if configured, then retry DoIP routing activation until connected",
            Obj(("voltage", 14), ("timeout_s", 80), ("off_ms", 1000), ("power_cycle", true)))
            .With(i => { i.AbortOnFail = true; i.TimeoutMs = 100_000; i.Priority = "P0"; });
        yield return Host("DV-SIG-01", "Step 2: Set CAN Preconditions", DV, g, "dv.cansignals",
            "CAN frames must transmit successfully. Log a warning and continue on failure.", "$290_BCM_ON2CRelaySts = 0x1 (enable DTC reporting) and $182_IBC_VehicleSpeed < 3 km/h (enable Service 31)",
            Obj(("signals", Arr(
                Obj(("name", "BCM_ON2CRelaySts"), ("can_id", "0x290"), ("value", 1)),
                Obj(("name", "IBC_VehicleSpeed"), ("can_id", "0x182"), ("value", 0))))))
            .With(i => i.WarnOnly = true);
        yield return Host("DV-BOOT-02", "Step 3: Extended Session and Security Access L1", DV, g, "uds.unlock",
            "0x10 0x03 and 0x27 0x01/0x02 must receive positive responses. Abort on failure.", "Enter the extended session, unlock security access, then send 3E 80 every 2 s")
            .With(i => { i.AbortOnFail = true; i.Priority = "P0"; });
        yield return Host("DV-VER-01", "Step 4: Verify SW/HW Versions", DV, g, "uds.versions",
            "F180, F189, and 0322 must match the Master File. Record 0330, 0331, and 0337 only.", "Set the expected Master File values in Project Settings",
            Obj(("dids", Arr(
                Obj(("did", "0xF180"), ("name", "Primary Bootloader SW Part Number"), ("type", "bootloader"), ("judge", true)),
                Obj(("did", "0xF189"), ("name", "ECU SW Version"), ("type", "ascii"), ("judge", true)),
                Obj(("did", "0x0322"), ("name", "Internal SW Version"), ("type", "internalVersion"), ("judge", true)),
                Obj(("did", "0x0330"), ("name", "Magna Main PCBA Number"), ("type", "ascii"), ("judge", false)),
                Obj(("did", "0x0331"), ("name", "Magna Top Assy Number"), ("type", "ascii"), ("judge", false)),
                Obj(("did", "0x0337"), ("name", "MIS Number"), ("type", "mis"), ("judge", false))))));
        yield return Host("DV-BC-01", "Step 5: Read Initial Boot Counters", DV, g, "uds.bootcounter",
            "Read DID 0x0335 (84 bytes) and save the values", "boot_okay_cnt (8 bytes) and 19 fail_cnt_xxx counters (4 bytes each)", Obj(("mode", "start")));
        yield return Host("DV-PWR-01", "Step 6: Voltage Diagnostics", DV, g, "uds.floats",
            "All power rails returned by 0x22 0x03 0x67 must be within specification. Mark FAIL if any rail is out of range.", "Decode DID 0x0367 and evaluate each rail", Obj(("source", "voltages")));
        yield return Host("DV-TEMP-01", "Step 7: Temperature Diagnostics", DV, g, "uds.floats",
            "All temperatures returned by 0x22 0x03 0x66 must be within specification. Mark FAIL if any reading is out of range.", "Decode DID 0x0366 and evaluate each reading", Obj(("source", "temperatures")));
        yield return Host("DV-DTC-03", "Step 8: Clear and Verify DTCs", DV, g, "uds.dtc.clear",
            "0x14 FF FF FF must receive a positive response. Only allowed DTCs may remain after clearing.", "Read DTCs with 0x19 0x02 after clearing and compare with the allowed DTC list", Obj(("settle_ms", 500)));
        yield return Host("DV-DTC-04", "Step 9: Read Active Faults", DV, g, "uds.faults",
            "The routine must receive a positive response. Zero active faults or known faults only.", "0x31 0x01 / 0x31 0x03 with RID (default 0x0A42, which supersedes 0x0A10)",
            Obj(("rid", "0x0A42"), ("record_size", 24), ("allowed_faults", Arr())));
        yield return Host("DV-PC-01", "Step 10: Log System Current Consumption", DV, g, "instrument.current",
            "Current must be within specification at each supply voltage. Mark FAIL if any reading is out of range.", "Set the programmable power supply to 14 V, 9 V, and 16 V, and record the ammeter readings", Obj(("restore_voltage", 14)))
            .With(i => i.TimeoutMs = 120_000);
        yield return Host("DV-BC-02", "Step 11: Read Final Boot Counters and Calculate Deltas", DV, g, "uds.bootcounter",
            "All fail_cnt_xxx deltas must be zero. Warn if Δ ≠ 0. Record boot_okay_cnt only.", "Δ = final value − initial value", Obj(("mode", "end")))
            .With(i => i.WarnOnly = true);
        yield return Host("DV-RPT-01", "Step 12: Generate Test Report", DV, g, "report.generate",
            "Generate the PDF and Excel reports successfully", "Report file name: [Product]_[MIS]_[DateTime]");

        yield return Host("DV-DTC-01", "Read DTCs and Check the Allowed List", DV, g2, "uds.dtc.read",
            "Record all DTCs. Mark FAIL and highlight any DTC outside the allowed list.", "0x19 0x02 with the status mask (default 0x09)")
            .With(i => i.DefaultSelected = false);
        yield return Host("DV-SES-01", "Enter Diagnostic Session (10 03)", DV, g2, "uds.session",
            "Send 0x10 0x03 and receive the positive response 50 03", "Standalone version of DV-BOOT-02", Obj(("session", "0x03")))
            .With(i => i.DefaultSelected = false);
    }
}
