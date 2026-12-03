using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace M57.Core.Models;

/// <summary>以 "0x0756" 形式读写整数，便于配置文件阅读。</summary>
public sealed class HexIntConverter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number) return reader.GetInt32();
        return ParseHex(reader.GetString() ?? "0");
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) =>
        writer.WriteStringValue("0x" + value.ToString(value > 0xFFFF ? "X8" : value > 0xFF ? "X4" : "X2"));

    public static int ParseHex(string s)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.Parse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return int.Parse(s, CultureInfo.InvariantCulture);
    }
}

/// <summary>诊断通信参数（DoIP / DoCAN / UDS 定时）。</summary>
public sealed class DiagConfig
{
    /// <summary>传输方式：DoIP 或 DoCAN。</summary>
    public string Transport { get; set; } = "DoIP";
    public string EcuIp { get; set; } = "172.31.3.202";
    public int Port { get; set; } = 13400;
    public int VlanId { get; set; } = 3;
    [JsonConverter(typeof(HexIntConverter))] public int DoIpVersion { get; set; } = 0x02;
    [JsonConverter(typeof(HexIntConverter))] public int TesterAddress { get; set; } = 0x0E80;
    [JsonConverter(typeof(HexIntConverter))] public int EcuAddress { get; set; } = 0x0756;
    [JsonConverter(typeof(HexIntConverter))] public int FunctionalAddress { get; set; } = 0xE400;
    [JsonConverter(typeof(HexIntConverter))] public int ActivationType { get; set; } = 0x00;

    // DoCAN (ISO 15765-2) 参数
    public string CanChannel { get; set; } = "PCAN_USBBUS1";
    public int CanBitrate { get; set; } = 500_000;
    public int CanDataBitrate { get; set; } = 2_000_000;
    [JsonConverter(typeof(HexIntConverter))] public int CanRequestId { get; set; } = 0x756;
    [JsonConverter(typeof(HexIntConverter))] public int CanResponseId { get; set; } = 0x7D6;
    [JsonConverter(typeof(HexIntConverter))] public int CanFunctionalId { get; set; } = 0x7DF;
    public int CanTxDataLength { get; set; } = 64;
    [JsonConverter(typeof(HexIntConverter))] public int CanPadding { get; set; } = 0x55;
    public int StMinMs { get; set; } = 20;

    // UDS 定时
    public int P2ClientMs { get; set; } = 2000;
    public int P2StarClientMs { get; set; } = 6000;
    public int TesterPresentIntervalMs { get; set; } = 2000;
    public int BootTimeoutSec { get; set; } = 80;

    // 数据解析
    public bool FloatBigEndian { get; set; } = true;
    [JsonConverter(typeof(HexIntConverter))] public int DtcStatusMask { get; set; } = 0x09;
    [JsonConverter(typeof(HexIntConverter))] public int FaultRoutineId { get; set; } = 0x0A42;
    public int FaultRecordSize { get; set; } = 24;
    public int FaultMaxCount { get; set; } = 20;
    /// <summary>Security Access Level 1 的 requestSeed 子功能（sendKey = +1）。</summary>
    [JsonConverter(typeof(HexIntConverter))] public int SecuritySeedSubFunction { get; set; } = 0x01;

    public DiagConfig Clone() => new()
    {
        Transport = Transport,
        EcuIp = EcuIp,
        Port = Port,
        VlanId = VlanId,
        DoIpVersion = DoIpVersion,
        TesterAddress = TesterAddress,
        EcuAddress = EcuAddress,
        FunctionalAddress = FunctionalAddress,
        ActivationType = ActivationType,
        CanChannel = CanChannel,
        CanBitrate = CanBitrate,
        CanDataBitrate = CanDataBitrate,
        CanRequestId = CanRequestId,
        CanResponseId = CanResponseId,
        CanFunctionalId = CanFunctionalId,
        CanTxDataLength = CanTxDataLength,
        CanPadding = CanPadding,
        StMinMs = StMinMs,
        P2ClientMs = P2ClientMs,
        P2StarClientMs = P2StarClientMs,
        TesterPresentIntervalMs = TesterPresentIntervalMs,
        BootTimeoutSec = BootTimeoutSec,
        FloatBigEndian = FloatBigEndian,
        DtcStatusMask = DtcStatusMask,
        FaultRoutineId = FaultRoutineId,
        FaultRecordSize = FaultRecordSize,
        FaultMaxCount = FaultMaxCount,
        SecuritySeedSubFunction = SecuritySeedSubFunction,
    };
}

/// <summary>电源轨规格（DID 0x0367 内的偏移）。</summary>
public sealed class RailSpec
{
    public string Name { get; set; } = "";
    public int Offset { get; set; }
    public double Nominal { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public bool Judge { get; set; } = true;
    /// <summary>预留开发中的电源轨：读取失败或数据缺失时不报错。</summary>
    public bool Reserved { get; set; }
}

/// <summary>温度测点规格（DID 0x0366 内的偏移）。</summary>
public sealed class TempSpec
{
    public string Name { get; set; } = "";
    public int Offset { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public bool Judge { get; set; } = true;
}

/// <summary>整机电流规格。</summary>
public sealed class CurrentSpec
{
    public string Label { get; set; } = "";
    public double Voltage { get; set; }
    public double MinmA { get; set; }
    public double MaxmA { get; set; }
}

public sealed class AgentConfig
{
    public string Ip { get; set; } = "192.168.1.10";
    public int Port { get; set; } = 8888;
    public string ExpectedVersion { get; set; } = "";
}

/// <summary>产品配置插件：一个 JSON 文件对应一款产品，新增产品无需修改代码。</summary>
public sealed class ProductProfile
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public DiagConfig Diag { get; set; } = new();
    public AgentConfig Agent { get; set; } = new();
    [JsonConverter(typeof(HexIntConverter))] public int VoltageDid { get; set; } = 0x0367;
    [JsonConverter(typeof(HexIntConverter))] public int TemperatureDid { get; set; } = 0x0366;
    [JsonConverter(typeof(HexIntConverter))] public int BootCounterDid { get; set; } = 0x0335;
    public List<RailSpec> Voltages { get; set; } = new();
    public List<TempSpec> Temperatures { get; set; } = new();
    /// <summary>Boot Counter 字段名，第一个为 8 字节 boot_okay_cnt，其余每个 4 字节。</summary>
    public List<string> BootCounters { get; set; } = new();
    public List<CurrentSpec> Currents { get; set; } = new();
    public List<string> AllowedDtcs { get; set; } = new();
    public int CanChannelCount { get; set; } = 6;
    public List<TestItemDefinition> Items { get; set; } = new();
    /// <summary>DV/PV 全自动流程的固定执行顺序（测试项 ID）。</summary>
    public List<string> DvSequence { get; set; } = new();

    public TestItemDefinition? FindItem(string id) =>
        SequenceConnection.Create(id) ?? Items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>表格序列可引用的连接步骤。旧产品配置也可使用。</summary>
public static class SequenceConnection
{
    public const string Agent = "CONNECT-AGENT";
    public const string Ecu = "CONNECT-ECU";
    public const string Executor = "device.connect";

    public static TestItemDefinition? Create(string id)
    {
        var agent = id.Equals(Agent, StringComparison.OrdinalIgnoreCase);
        if (!agent && !id.Equals(Ecu, StringComparison.OrdinalIgnoreCase)) return null;
        var device = agent ? "Agent" : "ECU";
        return new TestItemDefinition
        {
            Id = agent ? Agent : Ecu,
            Name = $"Connect {device}",
            Group = "Device Connections",
            Category = TestCategory.EE,
            Executor = Executor,
            Command = device,
            Description = $"Connect to {device} using the project or station settings",
            Acceptance = "Connection succeeded",
            TimeoutMs = 15000,
            AbortOnFail = true,
        };
    }
}

/// <summary>外部仪器配置（可编程电源 / 电流表，SCPI over TCP）。</summary>
public sealed class InstrumentConfig
{
    public bool Enabled { get; set; }
    public string PowerSupplyAddress { get; set; } = "192.168.1.50:5025";
    public double? ManualVoltageV { get; set; }
    public double? ManualCurrentLimitA { get; set; }
    public string PowerSupplySetCommand { get; set; } = "VOLT {0},(@1)";
    public string PowerSupplyOnCommand { get; set; } = "OUTP ON,(@1)";
    public string PowerSupplyOffCommand { get; set; } = "OUTP OFF,(@1)";
    public string PowerSupplyCompletionQuery { get; set; } = "";
    public string PowerSupplyErrorQuery { get; set; } = "";
    public string PowerSupplyVoltageReadbackQuery { get; set; } = "";
    public double PowerSupplyVoltageToleranceV { get; set; } = 0.2;
    /// <summary>回读程控电源输出电流的 SCPI 指令，返回单位为 A。</summary>
    public string PowerSupplyReadCurrentCommand { get; set; } = "MEAS:CURR?";
    /// <summary>回读程控电源输出电压的 SCPI 指令，返回单位为 V（手动调试窗口显示输出电压）。</summary>
    public string PowerSupplyReadVoltageCommand { get; set; } = "MEAS:VOLT?";
    public string MeterAddress { get; set; } = "192.168.1.51:5025";
    /// <summary>查询电流的 SCPI 指令，返回单位为 A。</summary>
    public string MeterQueryCommand { get; set; } = "MEAS:CURR:DC?";
    public int SettleMs { get; set; } = 1500;
}

/// <summary>
/// 测试工具选择。丰柯工具（FKVCI CAN 卡、DoIP 库、打流交换机）与原有工具（PCAN、内置 DoIP、PC 上的 iperf3）并存，
/// 按这里的设置选用；仿真模式始终走内置实现。
/// </summary>
public sealed class ToolingConfig
{
    public const string FkDoIp = "FKDoIP", BuiltinDoIp = "Builtin";
    public const string FkVci = "FKVCI", Pcan = "PCAN";
    public const string FkSwitch = "FKSwitch", PcIperf = "PC";

    /// <summary>DoIP 协议栈：FKDoIP（丰柯 doip_api.dll）或 Builtin（内置实现）。</summary>
    public string DoIpStack { get; set; } = FkDoIp;
    /// <summary>DoIP 绑定的本地网卡 IP（多网卡 / 多工位同 IP 的 DUT 时使用），仅丰柯 DoIP 支持。</summary>
    public string DoIpBindLocalIp { get; set; } = "";
    /// <summary>DoCAN 使用的 CAN 卡：FKVCI（丰柯）或 PCAN（PEAK，原有方式）。</summary>
    public string CanAdapter { get; set; } = FkVci;
    /// <summary>FKVCI 通道，格式 FKVCI:设备索引:通道索引[:本地网卡末位]。</summary>
    public string FkVciChannel { get; set; } = "FKVCI:0:0";
    /// <summary>以太网打流工具：FKSwitch（丰柯打流交换机）或 PC（上位机本机 iperf3，原有方式）。</summary>
    public string IperfTool { get; set; } = FkSwitch;
    /// <summary>打流交换机上作为 iperf3 客户端的 DUT 口，格式 交换机IP/DUT索引。</summary>
    public string SwitchAddress { get; set; } = "192.168.1.120/1";
    /// <summary>被测板的测试网口 IP（iperf3 -c 的目标）。留空使用 Agent 地址。</summary>
    public string SwitchTargetIp { get; set; } = "";

    public const string FkCollector = "FKCollector", ScpiMeter = "SCPI";

    /// <summary>电流测量：FKCollector（丰柯静态电流采集模块，经丰柯 CAN 卡）或 SCPI（原有的 SCPI 电流表）。</summary>
    public string CurrentTool { get; set; } = FkCollector;
    /// <summary>采集模块所在的 FKVCI 通道，格式同 FkVciChannel；界面上按 CAN 卡 IP 和 CAN1~CAN8 选择。</summary>
    public string CollectorChannel { get; set; } = "FKVCI:0:0";
    /// <summary>采集模块的基础 CAN ID，第 N 个模块为 基础 ID + N。</summary>
    [JsonConverter(typeof(HexIntConverter))] public int CollectorBaseCanId { get; set; } = 0x100;
    /// <summary>采集模块数量，每个模块 8 路。</summary>
    public int CollectorModuleCount { get; set; } = 1;
    /// <summary>DUT 所接的采集通道（从 0 开始）。DV 多工位时为工位 1 的通道，后续工位依次 +1。</summary>
    public int CollectorDutChannel { get; set; }

    public bool UseFkCollector => CurrentTool.Equals(FkCollector, StringComparison.OrdinalIgnoreCase);
    public bool UseFkDoIp => DoIpStack.Equals(FkDoIp, StringComparison.OrdinalIgnoreCase);
    public bool UseFkVci => CanAdapter.Equals(FkVci, StringComparison.OrdinalIgnoreCase);
    public bool UseFkSwitch => IperfTool.Equals(FkSwitch, StringComparison.OrdinalIgnoreCase);
}

/// <summary>DV 工位配置：每个工位一台 DUT，各自的 ECU / Agent 地址，可单独启用。</summary>
public sealed class StationConfig
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>该工位产品的 DoIP 地址（经打流交换机和 T1 转 TX 盒子访问）；留空使用产品配置。并行运行时各工位地址必须互不相同。</summary>
    public string EcuIp { get; set; } = "";
    public int EcuPort { get; set; }
    /// <summary>该工位下位机 Agent 地址；留空表示不使用 Agent（Step 2 CAN 信号注入将告警跳过）。</summary>
    public string AgentIp { get; set; } = "";
    public int AgentPort { get; set; }
}

/// <summary>测试工程（.fk）：产品型号、测试项选择、参数配置等。</summary>
public sealed class TestProject
{
    public const int StationCount = 6;

    public string Name { get; set; } = "Untitled Project";
    public string ProductId { get; set; } = "8M_CORE";
    /// <summary>当前测试类型（EE / EMC / DV 三选一）。</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))] public TestKind TestKind { get; set; } = TestKind.EE;
    /// <summary>DV 并行工位（固定 6 个）。</summary>
    public List<StationConfig> Stations { get; set; } = new();

    /// <summary>补齐 / 规范化工位列表（兼容旧工程文件）。</summary>
    public void EnsureStations()
    {
        for (var i = Stations.Count; i < StationCount; i++) Stations.Add(new StationConfig());
        if (Stations.Count > StationCount) Stations.RemoveRange(StationCount, Stations.Count - StationCount);
        for (var i = 0; i < Stations.Count; i++)
        {
            Stations[i].Index = i;
            if (string.IsNullOrWhiteSpace(Stations[i].Name)) Stations[i].Name = $"Station {i + 1}";
        }
        Uts ??= new UtsBenchConfig();
        Uts.EnsureStationBts();
    }
    /// <summary>表格脚本（.xlsx）路径：测试序列、产品、测试类型都由它决定。留空使用程序自带的默认脚本。</summary>
    public string ScriptPath { get; set; } = "";
    /// <summary>循环脚本（如 5P-8397.xlsx）路径；留空表示不做电源循环。</summary>
    public string CycleScriptPath { get; set; } = "";
    /// <summary>循环测试的准备步骤表（原有工作簿里没有在 TestGroup 启用的表，如 Initial）。</summary>
    public string CyclePrepareSheet { get; set; } = "";
    /// <summary>循环测试的休眠步骤表（如 Sleep）。</summary>
    public string CycleSleepSheet { get; set; } = "";
    /// <summary>休眠表里重复部分的起始行；0 表示自动取第一条静态电流测量所在的行。</summary>
    public int CycleSleepRepeatRow { get; set; }
    /// <summary>循环表的 Interval Time(s) 为空时使用的间隔（秒）。</summary>
    public double CycleIntervalSec { get; set; } = 60;
    /// <summary>循环测试总轮数覆盖（null 表示使用循环表内默认 Cycle No.）。</summary>
    public int? CycleRoundsOverride { get; set; }
    public string Operator { get; set; } = "";
    public bool UseSimulation { get; set; } = true;
    public string AgentIp { get; set; } = "";
    public int AgentPort { get; set; }
    public string EcuIp { get; set; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter))] public FailPolicy EePolicy { get; set; } = FailPolicy.Skip;
    [JsonConverter(typeof(JsonStringEnumConverter))] public FailPolicy PtPolicy { get; set; } = FailPolicy.Skip;
    public string ReportDirectory { get; set; } = "";
    public bool ReportPdf { get; set; } = true;
    public bool ReportExcel { get; set; } = true;
    public string SdkVersion { get; set; } = "M57_R1.26.0501";
    public string Mcm6cVersion { get; set; } = "";
    /// <summary>Master File：DID（如 F180 / F189 / 0322）→ 期望版本字符串；为空表示仅记录。</summary>
    public Dictionary<string, string> MasterFile { get; set; } = new();
    /// <summary>为空则使用产品配置中的 Allowed DTC 列表。</summary>
    public List<string> AllowedDtcs { get; set; } = new();
    public InstrumentConfig Instruments { get; set; } = new();
    /// <summary>测试工具选择（丰柯工具 / 原有工具）。</summary>
    public ToolingConfig Tooling { get; set; } = new();
    /// <summary>LabVIEW Config.vi 台架扩展参数配置。</summary>
    public UtsBenchConfig Uts { get; set; } = new();
    public List<string> SelectedItems { get; set; } = new();
    /// <summary>测试项 ID → 覆盖的参数。</summary>
    public Dictionary<string, JsonObject> ParamOverrides { get; set; } = new();
    /// <summary>工程级产品诊断参数覆盖（ProductId → DiagConfig），仅随工程保存，不修改全局产品文件。</summary>
    /// <remarks>Populate：读工程文件和 <see cref="Clone"/> 时保留忽略大小写的比较器。</remarks>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, DiagConfig> ProductDiagOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>生成运行期隔离的深拷贝快照，防止界面改配置影响后台正在运行的测试线程。</summary>
    public TestProject Clone()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, ConfigStore.JsonOptions);
        var copy = JsonSerializer.Deserialize<TestProject>(bytes, ConfigStore.JsonOptions)!;
        copy.EnsureStations();
        return copy;
    }
}

/// <summary>配置与工程文件的读写。</summary>
public static class ConfigStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public const string ProjectExtension = ".fk";
    public const string LegacyProjectExtension = ".m57test";

    public static bool IsProjectFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(ProjectExtension, StringComparison.OrdinalIgnoreCase)
            || extension.Equals(LegacyProjectExtension, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>加载目录下全部产品配置（*.profile.json）。</summary>
    public static List<ProductProfile> LoadProfiles(string directory)
    {
        var list = new List<ProductProfile>();
        if (!Directory.Exists(directory)) return list;
        foreach (var file in Directory.GetFiles(directory, "*.profile.json").OrderBy(f => f))
        {
            var p = JsonSerializer.Deserialize<ProductProfile>(File.ReadAllText(file), JsonOptions)
                    ?? throw new InvalidDataException($"Invalid product profile: {file}");
            if (string.IsNullOrWhiteSpace(p.Id)) throw new InvalidDataException($"Product profile is missing its id: {file}");
            list.Add(p);
        }
        return list;
    }

    public static void WriteAllTextAtomic(string file, string content)
    {
        var fullPath = Path.GetFullPath(file);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, content);
            File.Move(tmp, fullPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    public static void SaveProfile(ProductProfile profile, string file) =>
        WriteAllTextAtomic(file, JsonSerializer.Serialize(profile, JsonOptions));

    public static TestProject LoadProject(string file) =>
        JsonSerializer.Deserialize<TestProject>(File.ReadAllText(file), JsonOptions)
        ?? throw new InvalidDataException($"Invalid project file: {file}");

    public static void SaveProject(TestProject project, string file) =>
        WriteAllTextAtomic(file, JsonSerializer.Serialize(project, JsonOptions));
}
