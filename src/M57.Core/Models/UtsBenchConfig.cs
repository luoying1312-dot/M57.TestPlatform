namespace M57.Core.Models;

/// <summary>单工位蓝牙 MAC 配置（对应 LabVIEW Config.vi BT Config DUT1-DUT6）。</summary>
public sealed class StationBtConfig
{
    public string Station { get; set; } = "";
    public string BtMac1 { get; set; } = "00:1A:7D:DA:71:13";
    public string BtMac2 { get; set; } = "00:1A:7D:DA:71:14";
    public string BtName { get; set; } = "CCU_BT";
}

/// <summary>单通道 CAN/UDS 参数配置（对应 LabVIEW Config.vi CAN_UDS Settings 页签 UDS 通道数组元素）。</summary>
public sealed class UdsChannelConfig
{
    public bool Enabled { get; set; }
    public string UdsType { get; set; } = "CAN Data";
    public string ReqId { get; set; } = "0";
    public string ResId { get; set; } = "0";
    public string UdsIdOut { get; set; } = "0";
    public int TimeoutDiagCom { get; set; } = 500;
    public int TimeoutFcBs { get; set; } = 1000;
    public int TimeoutCfCr { get; set; } = 1000;
    public int BlockSize { get; set; } = 0;
    public int StMin { get; set; } = 0;
    public bool LogEnabled { get; set; }
    public bool CanFdSend { get; set; }
    public int MaxRspPendingCount { get; set; } = 30;
    public int TimeoutPending { get; set; } = 5000;
    public int TesterPresentInterval { get; set; } = 4000;
    public string TesterPresentSubFunc { get; set; } = "80";
    public string TesterPresentFuncId { get; set; } = "0";
    public int FillSize { get; set; } = 8;
    public string FillByte { get; set; } = "AA";
    public int LogMaxSizeMb { get; set; } = 10;
    public string LogDir { get; set; } = UtsBenchConfig.GetDefaultDataDir();
    public string LogBaseName { get; set; } = "udslog";
}

/// <summary>NI-MAX / VISA / 台架仪器配置项。</summary>
public sealed class NiMaxInstrumentConfig
{
    public bool Enabled { get; set; } = true;
    public string Alias { get; set; } = "";
    public string InstrumentType { get; set; } = "VISA";
    public string VisaResource { get; set; } = "";
    public string ChannelOrSlot { get; set; } = "";
    public string Model { get; set; } = "";
    public string StatusText { get; set; } = "Not Probed";
}

/// <summary>工位与仪器/板卡通道的绑定关系（MOD1~MOD6）。</summary>
public sealed class StationInstrumentBinding
{
    public int StationIndex { get; set; }
    public string Station { get; set; } = "";
    public string PowerInstrumentAlias { get; set; } = "";
    public string PowerChannel { get; set; } = "";
    public string DmmInstrumentAlias { get; set; } = "";
    public string DmmChannelSpec { get; set; } = "";
    public int CollectorChannel { get; set; } = 1;
    public int RsuSlot { get; set; } = 1;
    public string Can1Channel { get; set; } = "";
    public string Can2Channel { get; set; } = "";
    public string LinChannel { get; set; } = "";
    public string SwitchPortAddress { get; set; } = "";
    public string DaqDeviceChannel { get; set; } = "";
    public string LvdsChannel { get; set; } = "";
    public string RfPort { get; set; } = "";
}

/// <summary>
/// 1:1 复刻 LabVIEW Config.vi 扩展台架配置（System / BT / SSH / CAN_UDS / FM-AM），
/// 随 <see cref="TestProject"/> 持久化并在 Load/Save 时导入导出。
/// </summary>
public sealed class UtsBenchConfig
{
    // Top bar & System Settings
    public string PlatformType { get; set; } = "M57 8M-Core / M57H";
    public string PowerConfigPath { get; set; } = "data\\34922A.ini";
    public string RunTypeMode { get; set; } = "Single";
    public string AccessLevel { get; set; } = "Admin";
    public string TestCaseName { get; set; } = "";
    public string SelectedTestConfigPath { get; set; } = "";
    public int StartCycle { get; set; } = 1;
    public bool DebugModeEnabled { get; set; }
    public List<string> DutInfos { get; set; } = new() { "", "", "", "", "", "" };

    // Power & DMM
    public double OcpAmps { get; set; } = 200.0;
    public double OvpVolts { get; set; } = 20.0;
    public double CurrentQMinMa { get; set; } = 0.05;
    public double CurrentQMaxMa { get; set; } = 5.00;
    public string DmmNplc { get; set; } = "1";
    public int DelayTimeSec { get; set; } = 2;
    public int MaxDataRecords { get; set; } = 100000;
    public int MaxErrorRecords { get; set; } = 100000;

    // Chamber / Cooling / Serial / Switch / Display (Config.vi System Settings)
    public double TemperatureOffset { get; set; } = 0.0;
    public string TempFlowRs485 { get; set; } = "COM11";
    public string TempSerial { get; set; } = "COM31";
    public int TempBaudRate { get; set; } = 9600;
    public int ChamberTempSlaveId { get; set; } = 2;
    public int CabinetTempSlaveId { get; set; } = 1;
    public int TempRegisterAddress { get; set; } = 1;
    public string ChamberPort { get; set; } = "COM12";
    public string CoolingResPort { get; set; } = "COM13";
    public string DioPort { get; set; } = "COM20";
    public string PlcPort { get; set; } = "COM30";
    public string PowerIt6726C { get; set; } = "Power";
    public string Dsg815Name { get; set; } = "DSG815";
    public string Cmw100Name { get; set; } = "CMW100";
    public string DabPort { get; set; } = "DAB";
    public string Pci6509Device { get; set; } = "Dev1";
    public string Pci6363Device { get; set; } = "Dev2";
    public string LvdsRs485Port { get; set; } = "COM10";
    public string Lvds2Port { get; set; } = "COM27";
    public string EnetRs485Port { get; set; } = "COM7";
    public string LvdsControlIp { get; set; } = "10.0.0.201";
    public string Eth1SwitchIp { get; set; } = "192.168.246.201";
    public string Eth2SwitchIp { get; set; } = "192.168.246.202";
    public string Eth3SwitchIp { get; set; } = "10.0.0.202";
    public string Eth4SwitchIp { get; set; } = "10.0.0.101";
    public List<string> TxIpEndP7 { get; set; } = new() { "231", "232", "233", "234", "235", "236" };
    public List<string> TxIpEndP8 { get; set; } = new() { "241", "242", "243", "244", "245", "246" };
    public string LvdsStartIp { get; set; } = "192.168.245.11";
    public string LvdsPcIp { get; set; } = "192.168.245.99";
    public string PingIpEnd { get; set; } = "192.168.245.100";
    public string ImageResolution { get; set; } = "1920x1080";
    public bool Dis1Enabled { get; set; } = true;
    public bool Dis2Enabled { get; set; } = true;
    public bool Dis3Enabled { get; set; }
    public string ScpPythonPath { get; set; } = "";
    public string TsMasterRbsPath { get; set; } = "GMVCU_8775_TSMaster_RBS";

    // BT Settings
    public string BtUartPort { get; set; } = "COM4";
    public int BtBaudRate { get; set; } = 115200;
    public string BtRssiRangeDbm { get; set; } = "-65 .. 0";
    public string SsidName1 { get; set; } = "M57_AP_5G";
    public string SsidPassword1 { get; set; } = "";
    public string WifiMac1 { get; set; } = "AA:BB:CC:DD:EE:01";
    public string SsidName2 { get; set; } = "M57_AP_24G";
    public string SsidPassword2 { get; set; } = "";
    public string WifiMac2 { get; set; } = "AA:BB:CC:DD:EE:02";
    public string Cx1Bt1Name { get; set; } = "CX1_BT_1";
    public string Cx1Bt1Mac { get; set; } = "00:1A:7D:01:02:01";
    public string Cx1Bt2Name { get; set; } = "CX1_BT_2";
    public string Cx1Bt2Mac { get; set; } = "00:1A:7D:01:02:02";
    public List<StationBtConfig> StationBts { get; set; } = CreateDefaultStationBts();

    // SSH & Ethernet / TSN Settings
    public string SshUsername { get; set; } = "";
    public int SshTimeoutMs { get; set; } = 5000;
    public string SshDumpPath { get; set; } = "/var/log/dumps";
    public string PcIp1 { get; set; } = "192.168.3.202";
    public string PcIp2 { get; set; } = "192.168.1.201";
    public string PcIp3 { get; set; } = "192.168.10.10";
    public string TsnLinkSpeed { get; set; } = "1000M";
    public string IperfTargetIp { get; set; } = "192.168.3.202";
    public string PingTargetIp { get; set; } = "192.168.3.202";

    // CAN_UDS Settings
    public string FibexDbcPath { get; set; } = "Bosch.xml";
    public int CanSlot { get; set; } = 1;
    public int CanStartSlot { get; set; } = 1;
    public string Can2UdsType { get; set; } = "CAN FD+BRS Data";
    public string Can4UdsType { get; set; } = "CAN FD Data";
    public string Lin1BaudRate { get; set; } = "19.2 kBaud";
    public string Lin2BaudRate { get; set; } = "19.2 kBaud";
    public string Lin3BaudRate { get; set; } = "19.2 kBaud";
    public string Lin4BaudRate { get; set; } = "19.2 kBaud";
    public int Cyc1TMs { get; set; } = 50;
    public int Cyc2TMs { get; set; } = 200;
    public int Cyc3TMs { get; set; } = 4000;
    public int Cyc4TMs { get; set; } = 4000;
    public int Cyc5TMs { get; set; } = 500;
    public bool SaveCanLog { get; set; } = true;
    /// <summary>
    /// 测试数据目录格式："Template"（默认，客户 UTS 模板）或 "CcuV17"（原 LabVIEW CCU_V1.7 台架：
    /// 脚本名前缀、CANUDSudslog、Error_Log.txt、Module{N}\ 下的以太网打流与 LVDS 画面）。
    /// </summary>
    public string TestDataLayout { get; set; } = "Template";
    public string CanLogDir { get; set; } = GetDefaultCanLogDir();
    public string CanLogBaseName { get; set; } = "udslog";
    public int CanLogMaxSizeMb { get; set; } = 50;
    public int TimeoutFcBsMs { get; set; } = 200;
    public int TimeoutCfCrMs { get; set; } = 200;
    public int BlockSize { get; set; } = 0;
    public int MaxRspPendingCount { get; set; } = 30;
    public string TesterPresentSubFunc { get; set; } = "80";
    public int FillSize { get; set; } = 8;
    public string FillByte { get; set; } = "0";
    public int DoIpKeepTimeMs { get; set; } = 2000;
    public List<UdsChannelConfig> UdsChannels { get; set; } = CreateDefaultUdsChannels();

    // FM/AM/Cell Settings
    public string RfVisaResource { get; set; } = "TCPIP0::192.168.10.215::inst0::INSTR";
    public string RwComPort { get; set; } = "COM24";
    public string RigolComPort { get; set; } = "COM25";
    public string RfSwitchPort { get; set; } = "COM26";
    public double FmFreqMHz { get; set; } = 99.9;
    public double FmLevelDbm { get; set; } = -55.0;
    public double FmDevKHz { get; set; } = 75.0;
    public bool FmExternalSource { get; set; }
    public bool FmSquareWave { get; set; }
    public double FmInternalFreqHz { get; set; } = 900.0;
    public int FmSourceMode { get; set; }
    public int FmWaveMode { get; set; }
    public double AmFreqKHz { get; set; } = 999.0;
    public double AmFreqMHz { get; set; } = 0.99;
    public double AmLevelDbm { get; set; } = -55.0;
    public double AmDepthPct { get; set; } = 80.0;
    public bool AmExternalSource { get; set; }
    public bool AmSquareWave { get; set; }
    public double AmInternalFreqHz { get; set; } = 1900.0;
    public double LfFreqHz { get; set; } = 1000.0;
    public bool LfSquareWave { get; set; }
    public double LfAmplitudeV { get; set; } = 1.0;
    public string BackupBattVoltCmd { get; set; } = "DCAN(U)::BUB_CELL_P_ADC_ReS";
    public double BackupBattVoltThresh1 { get; set; } = 5.33;
    public double BackupBattVoltThresh2 { get; set; } = 4.96;
    public string BackupBattTempCmd { get; set; } = "DCAN(U)::BUB_CELL_NTC_DET_ReS";
    public double BackupBattTempThresh1 { get; set; } = 60.0;
    public double BackupBattTempThresh2 { get; set; } = 0.0;
    public bool RfBurstEnable { get; set; }
    public double RfBurstPhaseDeg { get; set; }
    public double RfBurstPeriodSec { get; set; } = 0.01;
    public int RfBurstCycles { get; set; } = 10;

    // ── NI-MAX 仪器表 & 工位绑定表 ──────────────────────────────────────────
    public List<NiMaxInstrumentConfig> NiMaxInstruments { get; set; } = new();
    public List<StationInstrumentBinding> StationBindings { get; set; } = new();

    public void EnsureStationBts()
    {
        EnsureNiMaxInstruments();
        EnsureStationBindings();
        EnsureFixedStringList(DutInfos ??= new List<string>(), TestProject.StationCount, _ => "");
        EnsureFixedStringList(TxIpEndP7 ??= new List<string>(), TestProject.StationCount, i => (231 + i).ToString());
        EnsureFixedStringList(TxIpEndP8 ??= new List<string>(), TestProject.StationCount, i => (241 + i).ToString());

        UdsChannels ??= new List<UdsChannelConfig>();
        var defaults = CreateDefaultUdsChannels();
        for (var i = UdsChannels.Count; i < defaults.Count; i++)
            UdsChannels.Add(defaults[i]);
        if (UdsChannels.Count > defaults.Count)
            UdsChannels.RemoveRange(defaults.Count, UdsChannels.Count - defaults.Count);

        for (var i = StationBts.Count; i < TestProject.StationCount; i++)
        {
            StationBts.Add(new StationBtConfig
            {
                Station = $"Module {i + 1}",
                BtMac1 = $"00:1A:7D:DA:{i + 1:X2}:01",
                BtMac2 = $"00:1A:7D:DA:{i + 1:X2}:02",
                BtName = $"CCU_M{i + 1}_BT",
            });
        }
        if (StationBts.Count > TestProject.StationCount)
            StationBts.RemoveRange(TestProject.StationCount, StationBts.Count - TestProject.StationCount);
    }

    private static void EnsureFixedStringList(List<string> list, int count, Func<int, string> defaultFactory)
    {
        for (var i = list.Count; i < count; i++) list.Add(defaultFactory(i));
        if (list.Count > count) list.RemoveRange(count, list.Count - count);
    }

    /// <summary>返回用户本机默认测试数据目录（优先使用 M57_DATA_DIR）。</summary>
    public static string GetDefaultDataDir()
    {
        var custom = Environment.GetEnvironmentVariable("M57_DATA_DIR");
        var root = !string.IsNullOrWhiteSpace(custom)
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "M57TestPlatform");
        return Path.Combine(root, "TestData");
    }

    /// <summary>返回用户本机默认 CAN 日志目录。</summary>
    public static string GetDefaultCanLogDir() => Path.Combine(GetDefaultDataDir(), "canlog");

    private static List<UdsChannelConfig> CreateDefaultUdsChannels() => new()
    {
        new UdsChannelConfig
        {
            Enabled = true,
            UdsType = "CAN FD+BRS",
            ReqId = "721",
            ResId = "729",
            UdsIdOut = "0",
            TimeoutDiagCom = 200,
            TimeoutFcBs = 200,
            TimeoutCfCr = 200,
            BlockSize = 0,
            StMin = 0,
            LogEnabled = true,
            CanFdSend = true,
            MaxRspPendingCount = 30,
            TimeoutPending = 5000,
            TesterPresentInterval = 0,
            TesterPresentSubFunc = "80",
            TesterPresentFuncId = "0",
            FillSize = 8,
            FillByte = "0",
            LogMaxSizeMb = 10,
            LogDir = GetDefaultDataDir(),
            LogBaseName = "udslog",
        },
        new UdsChannelConfig { Enabled = false },
        new UdsChannelConfig { Enabled = false },
    };

    private static List<StationBtConfig> CreateDefaultStationBts()
    {
        var list = new List<StationBtConfig>(TestProject.StationCount);
        for (var i = 0; i < TestProject.StationCount; i++)
        {
            list.Add(new StationBtConfig
            {
                Station = $"Module {i + 1}",
                BtMac1 = $"00:1A:7D:DA:{i + 1:X2}:01",
                BtMac2 = $"00:1A:7D:DA:{i + 1:X2}:02",
                BtName = $"CCU_M{i + 1}_BT",
            });
        }
        return list;
    }

    private sealed record NiMaxMirrorSpec(
        string Alias,
        string InstrumentType,
        string ChannelOrSlot,
        string Model,
        Func<UtsBenchConfig, string> Get,
        Action<UtsBenchConfig, string> Set);

    private static readonly NiMaxMirrorSpec[] MirrorSpecs =
    {
        new("IT6726C_PWR", "Power", "CH1", "ITECH IT6726C", u => u.PowerIt6726C, (u, v) => u.PowerIt6726C = v),
        new("TEMP_CHAMBER", "Serial", "COM", "Temp Chamber", u => u.TempSerial, (u, v) => u.TempSerial = v),
        new("RF_SWITCH", "RF_Switch", "COM", "RF Switch Matrix", u => u.RfSwitchPort, (u, v) => u.RfSwitchPort = v),
        new("DSG815", "RF_Gen", "RF1", "RIGOL DSG815", u => u.Dsg815Name, (u, v) => u.Dsg815Name = v),
        new("CMW100", "RF_Tester", "RF2", "R&S CMW100", u => u.Cmw100Name, (u, v) => u.Cmw100Name = v),
        new("DIO_CTRL", "DIO", "COM", "DIO Control Board", u => u.DioPort, (u, v) => u.DioPort = v),
        new("PLC_CTRL", "PLC", "COM", "PLC Controller", u => u.PlcPort, (u, v) => u.PlcPort = v),
        new("DAB_CTRL", "DAB", "COM", "DAB Source", u => u.DabPort, (u, v) => u.DabPort = v),
        new("RF_VISA", "RF_VISA", "RF", "RF Instrument", u => u.RfVisaResource, (u, v) => u.RfVisaResource = v),
        new("PCI6509", "DAQ_DIO", "port0-11", "NI PCI-6509", u => u.Pci6509Device, (u, v) => u.Pci6509Device = v),
        new("PCI6363", "DAQ_AI", "ai0-7", "NI PCIe-6363", u => u.Pci6363Device, (u, v) => u.Pci6363Device = v),
    };

    private static readonly string[] Default34922AChannelSpecs =
    {
        "1001-1015,1911",
        "1016-1030,1911",
        "1036-1050,1921",
        "1051-1065,1921",
        "2001-2015,2911",
        "2016-2030,2911",
    };

    public void EnsureNiMaxInstruments()
    {
        NiMaxInstruments ??= new List<NiMaxInstrumentConfig>();
        if (NiMaxInstruments.Count == 0)
        {
            SyncNiMaxFromMirrors();
            NiMaxInstruments.Add(new NiMaxInstrumentConfig
            {
                Enabled = true,
                Alias = "34970A_DMM",
                InstrumentType = "DMM",
                VisaResource = "GPIB0::9::INSTR",
                ChannelOrSlot = "1001-2030",
                Model = "Keysight 34970A/34980A",
                StatusText = "Not Probed",
            });
            NiMaxInstruments.Add(new NiMaxInstrumentConfig
            {
                Enabled = true,
                Alias = "Collector_FK",
                InstrumentType = "Collector",
                VisaResource = "FKVCI:0:0",
                ChannelOrSlot = "CH1-CH6",
                Model = "FigKey Collector",
                StatusText = "Not Probed",
            });
            NiMaxInstruments.Add(new NiMaxInstrumentConfig
            {
                Enabled = true,
                Alias = "RSU_CHASSIS",
                InstrumentType = "RSU",
                VisaResource = "192.168.201.1:8080",
                ChannelOrSlot = "Slot1-Slot6",
                Model = "FigKey RSU",
                StatusText = "Not Probed",
            });
        }
    }

    public void EnsureStationBindings()
    {
        StationBindings ??= new List<StationInstrumentBinding>();
        for (var i = 0; i < StationBindings.Count; i++)
        {
            StationBindings[i] ??= CreateDefaultStationBinding(i);
            StationBindings[i].StationIndex = i;
            if (string.IsNullOrWhiteSpace(StationBindings[i].Station))
                StationBindings[i].Station = $"Module {i + 1}";
        }
        while (StationBindings.Count < TestProject.StationCount)
            StationBindings.Add(CreateDefaultStationBinding(StationBindings.Count));
        if (StationBindings.Count > TestProject.StationCount)
            StationBindings.RemoveRange(TestProject.StationCount, StationBindings.Count - TestProject.StationCount);
    }

    public StationInstrumentBinding? GetStationBinding(int stationIndex)
    {
        if (stationIndex < 0) return null;
        EnsureStationBindings();
        return stationIndex < StationBindings.Count ? StationBindings[stationIndex] : null;
    }

    public void SyncMirrorsFromNiMax()
    {
        EnsureNiMaxInstruments();
        foreach (var spec in MirrorSpecs)
        {
            var item = FindMirrorItem(spec);
            if (item is not null && !string.IsNullOrWhiteSpace(item.VisaResource))
                spec.Set(this, item.VisaResource.Trim());
        }
    }

    public void SyncNiMaxFromMirrors()
    {
        NiMaxInstruments ??= new List<NiMaxInstrumentConfig>();
        foreach (var spec in MirrorSpecs)
        {
            var val = (spec.Get(this) ?? "").Trim();
            var item = FindMirrorItem(spec);
            if (item is null)
            {
                NiMaxInstruments.Add(new NiMaxInstrumentConfig
                {
                    Enabled = true,
                    Alias = spec.Alias,
                    InstrumentType = spec.InstrumentType,
                    VisaResource = val,
                    ChannelOrSlot = spec.ChannelOrSlot,
                    Model = spec.Model,
                    StatusText = "Not Probed",
                });
            }
            else if (!string.IsNullOrWhiteSpace(val))
            {
                item.VisaResource = val;
            }
        }
    }

    public void ResetDefaultStationBindings()
    {
        EnsureNiMaxInstruments();
        StationBindings = new List<StationInstrumentBinding>(TestProject.StationCount);
        for (var i = 0; i < TestProject.StationCount; i++)
            StationBindings.Add(CreateDefaultStationBinding(i));
    }

    public int ImportStationBindingsFrom34922AIni(string iniContent)
    {
        EnsureStationBindings();
        if (string.IsNullOrWhiteSpace(iniContent)) return 0;

        var dmmAlias = FindPreferredAlias("DMM", "34970A_DMM");
        var perStationChannels = new Dictionary<int, SortedSet<int>>();
        var currentStation = -1;

        foreach (var rawLine in iniContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                continue;

            var commentIdx = line.IndexOf(';');
            if (commentIdx >= 0) line = line[..commentIdx].Trim();

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var sec = line[1..^1].Trim();
                currentStation = -1;
                if (sec.StartsWith("DUT", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(sec[3..].Trim(), out var dutNum) &&
                    dutNum is >= 1 and <= TestProject.StationCount)
                {
                    currentStation = dutNum - 1;
                    perStationChannels.TryAdd(currentStation, new SortedSet<int>());
                }
                continue;
            }

            if (currentStation < 0) continue;
            var eqIdx = line.IndexOf('=');
            var rhs = eqIdx >= 0 ? line[(eqIdx + 1)..] : line;
            foreach (var token in rhs.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(token.Trim(), out var ch) && ch >= 100)
                    perStationChannels[currentStation].Add(ch);
            }
        }

        var updated = 0;
        foreach (var (stationIdx, channels) in perStationChannels)
        {
            if (channels.Count == 0) continue;
            var binding = StationBindings[stationIdx];
            binding.DmmInstrumentAlias = dmmAlias;
            binding.DmmChannelSpec = FormatChannelRanges(channels);
            updated++;
        }
        return updated;
    }

    public List<string> ValidateStationBindings(IEnumerable<bool>? stationEnabled = null)
    {
        EnsureStationBindings();
        var enabledFlags = stationEnabled?.ToArray();
        var warnings = new List<string>();
        bool IsEnabled(int idx) => enabledFlags is null || idx >= enabledFlags.Length || enabledFlags[idx];

        var powerOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var collectorOwners = new Dictionary<int, string>();
        var rsuOwners = new Dictionary<int, string>();
        var canOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var linOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var switchOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var daqOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rfOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dmmChannelOwners = new Dictionary<int, string>();
        var dmmSpecOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < StationBindings.Count; i++)
        {
            if (!IsEnabled(i)) continue;
            var b = StationBindings[i];
            var st = string.IsNullOrWhiteSpace(b.Station) ? $"Module {i + 1}" : b.Station;

            if (!string.IsNullOrWhiteSpace(b.PowerChannel))
            {
                var pKey = $"{b.PowerInstrumentAlias.Trim()}:{b.PowerChannel.Trim()}";
                if (!powerOwners.TryAdd(pKey, st))
                    warnings.Add($"Power channel conflict: {st} and {powerOwners[pKey]} are both bound to {pKey}");
            }

            if (b.CollectorChannel > 0 && !collectorOwners.TryAdd(b.CollectorChannel, st))
                warnings.Add($"Static collector channel conflict: {st} and {collectorOwners[b.CollectorChannel]} are both bound to Collector CH{b.CollectorChannel}");

            if (b.RsuSlot > 0 && !rsuOwners.TryAdd(b.RsuSlot, st))
                warnings.Add($"RSU slot conflict: {st} and {rsuOwners[b.RsuSlot]} are both bound to Slot {b.RsuSlot}");

            var c1 = b.Can1Channel.Trim();
            var c2 = b.Can2Channel.Trim();
            if (!string.IsNullOrWhiteSpace(c1) && !string.IsNullOrWhiteSpace(c2) &&
                string.Equals(c1, c2, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Duplicate intra-station CAN channel: {st} CAN1 and CAN2 are both bound to {c1}");
            }
            if (!string.IsNullOrWhiteSpace(c1) && !canOwners.TryAdd(c1, $"{st}.CAN1"))
                warnings.Add($"CAN channel conflict: {st}.CAN1 and {canOwners[c1]} share {c1}");
            if (!string.IsNullOrWhiteSpace(c2) && !canOwners.TryAdd(c2, $"{st}.CAN2"))
                warnings.Add($"CAN channel conflict: {st}.CAN2 and {canOwners[c2]} share {c2}");

            var lin = b.LinChannel.Trim();
            if (!string.IsNullOrWhiteSpace(lin) && !linOwners.TryAdd(lin, st))
                warnings.Add($"LIN channel conflict: {st} and {linOwners[lin]} are both bound to {lin}");

            var sw = b.SwitchPortAddress.Trim();
            if (!string.IsNullOrWhiteSpace(sw) && !switchOwners.TryAdd(sw, st))
                warnings.Add($"Switch traffic port conflict: {st} and {switchOwners[sw]} are both bound to {sw}");

            var daq = b.DaqDeviceChannel.Trim();
            if (!string.IsNullOrWhiteSpace(daq) && !daqOwners.TryAdd(daq, st))
                warnings.Add($"DAQ board channel conflict: {st} and {daqOwners[daq]} are both bound to {daq}");

            var rf = b.RfPort.Trim();
            if (!string.IsNullOrWhiteSpace(rf) && !rfOwners.TryAdd(rf, st))
                warnings.Add($"RF port conflict: {st} and {rfOwners[rf]} are both bound to {rf}");

            var dmmSpec = b.DmmChannelSpec.Trim();
            if (!string.IsNullOrWhiteSpace(dmmSpec))
            {
                var dmmChannels = ParseDmmMeasureChannels(dmmSpec);
                if (dmmChannels.Count == 0)
                {
                    if (!dmmSpecOwners.TryAdd($"{b.DmmInstrumentAlias.Trim()}:{dmmSpec}", st))
                        warnings.Add($"DMM channel conflict: {st} and {dmmSpecOwners[$"{b.DmmInstrumentAlias.Trim()}:{dmmSpec}"]} share {dmmSpec}");
                }
                else
                {
                    var reportedWith = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var ch in dmmChannels)
                    {
                        if (!dmmChannelOwners.TryAdd(ch, st) && reportedWith.Add(dmmChannelOwners[ch]))
                            warnings.Add($"DMM channel conflict: {st} and {dmmChannelOwners[ch]} have overlapping measurement channel CH{ch}");
                    }
                }
            }
        }
        return warnings;
    }

    private NiMaxInstrumentConfig? FindMirrorItem(NiMaxMirrorSpec spec) =>
        NiMaxInstruments.FirstOrDefault(x =>
            string.Equals(x.Alias?.Trim(), spec.Alias, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(x.InstrumentType?.Trim(), spec.InstrumentType, StringComparison.OrdinalIgnoreCase));

    private string FindPreferredAlias(string typePrefix, string fallback) =>
        NiMaxInstruments.FirstOrDefault(x =>
            x.Enabled &&
            x.InstrumentType.Contains(typePrefix, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(x.Alias))?.Alias.Trim()
        ?? fallback;

    private StationInstrumentBinding CreateDefaultStationBinding(int i)
    {
        var switchBase = string.IsNullOrWhiteSpace(Eth1SwitchIp) ? "192.168.246.201" : Eth1SwitchIp.Trim().TrimEnd('/');
        var daqDev = string.IsNullOrWhiteSpace(Pci6509Device) ? "Dev1" : Pci6509Device.Trim();
        return new StationInstrumentBinding
        {
            StationIndex = i,
            Station = $"Module {i + 1}",
            PowerInstrumentAlias = FindPreferredAlias("Power", "IT6726C_PWR"),
            PowerChannel = $"CH{i + 1}",
            DmmInstrumentAlias = FindPreferredAlias("DMM", "34970A_DMM"),
            DmmChannelSpec = i < Default34922AChannelSpecs.Length ? Default34922AChannelSpecs[i] : "",
            CollectorChannel = i + 1,
            RsuSlot = i + 1,
            Can1Channel = $"FKVCI:{i / 4}:{(i * 2) % 8}",
            Can2Channel = $"FKVCI:{i / 4}:{(i * 2 + 1) % 8}",
            LinChannel = $"FKVCI:{i / 2}:{i % 2}",
            SwitchPortAddress = $"{switchBase}/{i + 1}",
            DaqDeviceChannel = $"{daqDev}/port{i}",
            LvdsChannel = $"LVDS{i + 1}",
            RfPort = $"RF_PORT{i + 1}",
        };
    }

    private static string FormatChannelRanges(IEnumerable<int> sortedChannels)
    {
        var parts = new List<string>();
        int? start = null, prev = null;
        foreach (var ch in sortedChannels)
        {
            if (start is null)
            {
                start = prev = ch;
            }
            else if (ch == prev + 1 && ch % 1000 < 900 && prev % 1000 < 900)
            {
                prev = ch;
            }
            else
            {
                parts.Add(start == prev ? start.Value.ToString() : $"{start}-{prev}");
                start = prev = ch;
            }
        }
        if (start is not null)
            parts.Add(start == prev ? start.Value.ToString() : $"{start}-{prev}");
        return string.Join(",", parts);
    }

    private static HashSet<int> ParseDmmMeasureChannels(string spec)
    {
        var result = new HashSet<int>();
        foreach (var raw in spec.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim();
            if (token.StartsWith("CH", StringComparison.OrdinalIgnoreCase))
                token = token[2..].Trim();
            var dash = token.IndexOf('-');
            if (dash > 0 &&
                int.TryParse(token[..dash], out var s) &&
                int.TryParse(token[(dash + 1)..], out var e) &&
                s <= e && e - s <= 500)
            {
                for (var c = s; c <= e; c++)
                {
                    // 34922A x911/x921 为同卡背板继电器公共汇总通道，允许同卡 DUT1/DUT2 共享
                    if (c % 1000 < 900) result.Add(c);
                }
            }
            else if (int.TryParse(token, out var single) && single % 1000 < 900)
            {
                result.Add(single);
            }
        }
        return result;
    }
}
