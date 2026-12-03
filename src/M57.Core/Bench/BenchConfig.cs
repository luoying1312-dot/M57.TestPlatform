using System.Text.Json;
using System.Text.Json.Serialization;
using M57.Core.Comm.Instruments;
using M57.Core.Models;

namespace M57.Core.Bench;

/// <summary>
/// 台架上一个 UDS 节点的 DoCAN 参数。原始工作簿里 UDS2 / UDS3 的数字就是节点号
/// （L243：2 = 8775，3 = 8650）。参数必须按台架实际值填写并把 Confirmed 置为 true，否则对应步骤不执行。
/// </summary>
public sealed class UdsNodeConfig
{
    /// <summary>已按台架实际值核对。为 false 时该节点的步骤显示为缺资料，不执行。</summary>
    public bool Confirmed { get; set; }
    public string Description { get; set; } = "";
    /// <summary>脚本里的 CAN 通道号（CAN1 ~ CAN8 的数字）。</summary>
    public int CanChannel { get; set; }
    [JsonConverter(typeof(HexIntConverter))] public int RequestId { get; set; }
    [JsonConverter(typeof(HexIntConverter))] public int ResponseId { get; set; }
    [JsonConverter(typeof(HexIntConverter))] public int FunctionalId { get; set; }
    /// <summary>发送帧数据长度：8（经典 CAN）或 64（CAN FD）。</summary>
    public int TxDataLength { get; set; } = 8;
    /// <summary>FKVCI CAN frame type: 0 = Classical, 1 = FD, 2 = FD+BRS. Null preserves the DLC-based default.</summary>
    public int? CanType { get; set; }
    [JsonConverter(typeof(HexIntConverter))] public int Padding { get; set; } = 0xAA;
    public int StMinMs { get; set; }
    public int P2ClientMs { get; set; } = 60;
    public int P2StarClientMs { get; set; } = 5000;
    public int NBsMs { get; set; } = 150;
    public int NCrMs { get; set; } = 150;

    [JsonIgnore]
    public bool IsUsable => Confirmed && CanChannel is >= 1 and <= 8 && RequestId > 0 && ResponseId > 0 &&
        TxDataLength is 8 or 12 or 16 or 20 or 24 or 32 or 48 or 64 && CanType is null or 0 or 1 or 2 &&
        (CanType != 0 || TxDataLength == 8);
}

/// <summary>CANDBC 步骤使用的 DBC 文件。</summary>
public sealed class DbcSettings
{
    /// <summary>DBC 文件路径；相对路径相对于台架配置文件所在目录。留空表示没有提供。</summary>
    public string Path { get; set; } = "";
    /// <summary>CANDBC 步骤监听的脚本 CAN 通道号。原始工作簿没有写明，默认 1（S32G 总线），需要按台架核对。</summary>
    public int CanChannel { get; set; } = 1;
    public int TimeoutMs { get; set; } = 1000;
}

/// <summary>一条供电线路（ACC / IG1 / VBAT1~4）的继电器指令。</summary>
public sealed class RelayLineConfig
{
    public string OnCommand { get; set; } = "";
    public string OffCommand { get; set; } = "";
}

/// <summary>测试结束后电源和继电器的输出状态。</summary>
public sealed class OutputEndState
{
    /// <summary>Off：关闭电源输出；Keep：保持最后一个阶段的输出。</summary>
    public string PowerOutput { get; set; } = "Off";
    /// <summary>Off：断开全部供电线路；Keep：保持最后一个阶段的状态。</summary>
    public string Relays { get; set; } = "Off";

    [JsonIgnore] public bool PowerOff => !PowerOutput.Equals("Keep", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public bool RelaysOff => !Relays.Equals("Keep", StringComparison.OrdinalIgnoreCase);

    public override string ToString() => $"power output {(PowerOff ? "OFF" : "kept")}, supply lines {(RelaysOff ? "all OFF" : "kept")}";
}

/// <summary>循环测试用到的电源与继电器接线映射。</summary>
public sealed class PowerBenchConfig
{
    /// <summary>接线映射和结束状态已在台架上核对。为 false 时不允许实机启动循环测试。</summary>
    public bool Confirmed { get; set; }
    /// <summary>继电器板地址（TCP 文本指令，格式 IP:端口）。</summary>
    public string RelayAddress { get; set; } = "";
    /// <summary>线路名（与循环表的列名一致）→ 接通 / 断开指令。</summary>
    /// <remarks>
    /// 本文件里按名字查找的字典都标了 Populate：System.Text.Json 默认会新建一个区分大小写的字典替换掉初始值，
    /// 手写的 json 里键名大小写和代码里不一致时就查不到。
    /// </remarks>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, RelayLineConfig> Lines { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>切换电压和继电器后的稳定时间（ms）。</summary>
    public int SettleMs { get; set; } = 500;
    public OutputEndState NormalEnd { get; set; } = new();
    public OutputEndState AbortEnd { get; set; } = new();
}

/// <summary>一个工位的台架接线：脚本里的 CAN1、CAN2、CAN3…依次对应的物理通道。</summary>
public sealed class StationBenchConfig
{
    public string FigKeyResourcesPath { get; set; } = "";
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, string> FigKeyResourceBindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string Dut { get; set; } = "";
    /// <summary>物理通道名，如 FKVCI:0:0 或 PCAN_USBBUS1；第 1 个对应脚本的 CAN1。</summary>
    public List<string> CanChannels { get; set; } = new();
    public UdsNodeConfig? LegacyDcan { get; set; }
    public Dictionary<int, LegacyLinChannelConfig> LegacyLinChannels { get; set; } = new();
    public List<LegacyLvdsCardConfig> LegacyLvdsCards { get; set; } = new();
    public Dictionary<int, LegacyLvdsCardConfig> LegacyCameraTimingCards { get; set; } = new();
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, LegacyLxiAiProfile> LegacyLxiAi { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, LegacyA2bProfile> LegacyA2bProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, string> LegacySwitchEndpoints { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string PowerInstrumentAlias { get; set; } = "";
    public string PowerChannel { get; set; } = "";
    public string DmmInstrumentAlias { get; set; } = "";
    public string DmmChannelSpec { get; set; } = "";
    public int CollectorChannel { get; set; }
    public int RsuSlot { get; set; }
    public string LinChannel { get; set; } = "";
    public string SwitchPortAddress { get; set; } = "";
    public string DaqDeviceChannel { get; set; } = "";
    public string LvdsChannel { get; set; } = "";
    public string RfPort { get; set; } = "";
    public DmcManualConfig? DmcManual { get; set; }
}

public sealed record LegacyLinChannelConfig(string Address, uint BaudRate, bool Master);
public sealed record LegacyLvdsCardConfig(string LocalIp, string ServerIp);
public sealed record LegacyLxiAiProfile(
    string Name,
    string ServerIp,
    string LocalIp,
    int RateHz,
    int Range,
    int Samples,
    int Mode,
    string SampleChannels,
    string[] Tests,
    string[] Aliases);

public sealed record LegacyA2bProfile(
    string Name,
    string ServerIp,
    string LocalIp,
    string Switch,
    string Channel,
    int TimeMs,
    string[] Tests,
    string Alias);

/// <summary>5U/4U LXI RSU 机箱通信配置（UDP Port 8080，子网 192.168.201.x）。</summary>
public sealed class RsuBenchConfig
{
    /// <summary>是否在实机模式下向 RSU 机箱发送真实 UDP 帧；false 时 RSU/DIO/AI 在软件内保持状态闭环。</summary>
    public bool Enabled { get; set; }
    public string SubnetPrefix { get; set; } = "192.168.201";
    public int Port { get; set; } = 8080;
    public int TimeoutMs { get; set; } = 500;
    /// <summary>可选 5U.ini 板卡槽位映射文件路径（相对路径相对于台架配置文件目录）。</summary>
    public string CardMapIniPath { get; set; } = "";
    /// <summary>可选 Configure.ini 矩阵切换点位映射文件路径。</summary>
    public string MatrixIniPath { get; set; } = "";
    /// <summary>可选 34922A.ini 采集通道映射文件路径。</summary>
    public string DmmIniPath { get; set; } = "";
}

/// <summary>
/// 台架配置（profiles/L243.bench.json）：原始工作簿和循环表里没有、只能从台架得到的资料。
/// 没有填写或没有确认的部分，对应的测试步骤显示缺什么资料，不执行，也不会判为通过。
/// </summary>
public sealed class BenchConfig
{
    public const string FileName = "L243.bench.json";
    public const int LegacyDcanNode = -1;
    public static readonly string[] SupplyLines = { "ACC", "IG1", "VBAT1", "VBAT2", "VBAT3", "VBAT4" };

    public string Note { get; set; } = "";
    public string FigKeyResourcesPath { get; set; } = "";
    public string FigKeySwitchTopologyPath { get; set; } = "";
    public string LegacyCcuHardwarePath { get; set; } = "";
    /// <summary>
    /// 是否启用完整的 LabVIEW 工作簿步骤集（ADO/Relay/PWM/Current/Voltage/DMM/LXI_AI/Lvds/Eth/TSN/SSH/LIN/CANDBC 自动解析等）。
    /// CreateTemplate() 默认保持 false 以兼容原有严格台架缺资料校验；上位机运行与 LabVIEW 全功能模式置为 true。
    /// </summary>
    public bool EnableLabViewSteps { get; set; }
    public int CanBitrate { get; set; } = 500_000;
    public int CanDataBitrate { get; set; } = 2_000_000;
    public Dictionary<string, UdsNodeConfig> UdsNodes { get; set; } = new();
    public DbcSettings Dbc { get; set; } = new();
    public PowerBenchConfig Power { get; set; } = new();
    public RsuBenchConfig Rsu { get; set; } = new();
    public List<StationBenchConfig> Stations { get; set; } = new();

    /// <summary>配置文件路径（用来解析相对的 DBC 路径）。</summary>
    [JsonIgnore] public string FilePath { get; set; } = "";

    public UdsNodeConfig? FindNode(int node) => UdsNodes.TryGetValue(node.ToString(), out var n) ? n : null;

    public UdsNodeConfig? FindStationNode(int node, int stationIndex) =>
        node == LegacyDcanNode ? Station(stationIndex)?.LegacyDcan : FindNode(node);

    [JsonIgnore] public bool HasLegacyDcan => Stations.Any(station => station?.LegacyDcan is { IsUsable: true });

    public StationBenchConfig? Station(int index) => index >= 0 && index < Stations.Count ? Stations[index] : null;

    /// <summary>
    /// 将 <see cref="Models.UtsBenchConfig"/> 中的 NI-MAX 别名与工位绑定同步到台架运行配置中。
    /// </summary>
    public void ApplyUtsStationBindings(
        Models.UtsBenchConfig uts,
        IEnumerable<Models.StationConfig>? stations = null,
        bool overwriteCanChannels = false)
    {
        ArgumentNullException.ThrowIfNull(uts);
        var hasNiMax = uts.NiMaxInstruments is { Count: > 0 };
        uts.EnsureStationBts();
        if (hasNiMax)
        {
            uts.SyncMirrorsFromNiMax();
            ScpiSessions.RegisterNiMaxAliases(uts.NiMaxInstruments);
        }

        var stationList = stations?.ToList();
        if (Stations.Count == 0)
        {
            var count = stationList is { Count: > 0 } ? stationList.Count : Models.TestProject.StationCount;
            for (var i = 0; i < count; i++)
                Stations.Add(new StationBenchConfig());
        }

        for (var i = 0; i < Stations.Count; i++)
        {
            var target = Stations[i] ??= new StationBenchConfig();
            var binding = uts.GetStationBinding(i);
            if (binding is null) continue;

            if (stationList is not null && i < stationList.Count &&
                string.IsNullOrWhiteSpace(target.Dut) &&
                !string.IsNullOrWhiteSpace(stationList[i].Name))
            {
                target.Dut = stationList[i].Name;
            }

            target.PowerInstrumentAlias = binding.PowerInstrumentAlias?.Trim() ?? "";
            target.PowerChannel = binding.PowerChannel?.Trim() ?? "";
            target.DmmInstrumentAlias = binding.DmmInstrumentAlias?.Trim() ?? "";
            target.DmmChannelSpec = binding.DmmChannelSpec?.Trim() ?? "";
            target.CollectorChannel = binding.CollectorChannel;
            target.RsuSlot = binding.RsuSlot;
            target.LinChannel = binding.LinChannel?.Trim() ?? "";
            target.SwitchPortAddress = binding.SwitchPortAddress?.Trim() ?? "";
            target.DaqDeviceChannel = binding.DaqDeviceChannel?.Trim() ?? "";
            target.LvdsChannel = binding.LvdsChannel?.Trim() ?? "";
            target.RfPort = binding.RfPort?.Trim() ?? "";

            void BindKey(string key, string? val, bool clearEmpty = false)
            {
                if (!string.IsNullOrWhiteSpace(val))
                    target.FigKeyResourceBindings[key] = val.Trim();
                else if (clearEmpty)
                    target.FigKeyResourceBindings.Remove(key);
            }

            BindKey(nameof(StationInstrumentBinding.PowerInstrumentAlias), target.PowerInstrumentAlias);
            BindKey(nameof(StationInstrumentBinding.PowerChannel), target.PowerChannel);
            BindKey(nameof(StationInstrumentBinding.DmmInstrumentAlias), target.DmmInstrumentAlias);
            BindKey(nameof(StationInstrumentBinding.DmmChannelSpec), target.DmmChannelSpec);
            if (target.CollectorChannel > 0) BindKey(nameof(StationInstrumentBinding.CollectorChannel), target.CollectorChannel.ToString());
            if (target.RsuSlot > 0) BindKey(nameof(StationInstrumentBinding.RsuSlot), target.RsuSlot.ToString());
            BindKey(nameof(StationInstrumentBinding.Can1Channel), binding.Can1Channel, overwriteCanChannels);
            BindKey(nameof(StationInstrumentBinding.Can2Channel), binding.Can2Channel, overwriteCanChannels);
            BindKey(nameof(StationInstrumentBinding.LinChannel), target.LinChannel);
            BindKey(nameof(StationInstrumentBinding.SwitchPortAddress), target.SwitchPortAddress);
            BindKey(nameof(StationInstrumentBinding.DaqDeviceChannel), target.DaqDeviceChannel);
            BindKey(nameof(StationInstrumentBinding.LvdsChannel), target.LvdsChannel);
            BindKey(nameof(StationInstrumentBinding.RfPort), target.RfPort);

            var mappedCan = new[] { binding.Can1Channel?.Trim() ?? "", binding.Can2Channel?.Trim() ?? "" };
            // Earlier versions saved a lone CAN2 value at index 0 when CAN1 was blank.
            var compactedCan2 = mappedCan[0].Length == 0 && mappedCan[1].Length > 0 &&
                target.CanChannels.Count == 1 && string.Equals(target.CanChannels[0]?.Trim(), mappedCan[1], StringComparison.OrdinalIgnoreCase);
            if (overwriteCanChannels || compactedCan2 ||
                (mappedCan.Any(c => c.Length > 0) && target.CanChannels.All(string.IsNullOrWhiteSpace)))
            {
                target.CanChannels = mappedCan.Concat(target.CanChannels.Skip(mappedCan.Length)).ToList();
            }
        }
    }

    public string DutName(int stationIndex) =>
        Station(stationIndex) is { Dut.Length: > 0 } s ? s.Dut : $"DUT{stationIndex + 1}";

    public string ResolveDbcPath()
    {
        if (string.IsNullOrWhiteSpace(Dbc.Path)) return "";
        var path = Dbc.Path.Trim();
        if (System.IO.Path.IsPathRooted(path) || FilePath.Length == 0) return path;
        return System.IO.Path.Combine(System.IO.Path.GetDirectoryName(FilePath) ?? "", path);
    }

    /// <summary>实机循环测试前必须解决的问题；没有问题时为空。</summary>
    public List<string> PowerProblems(bool hasPowerSupply, IEnumerable<string>? requiredLines = null)
    {
        var problems = new List<string>();
        if (!hasPowerSupply) problems.Add("The programmable power supply is not configured (Project Settings → Instruments)");
        if (string.IsNullOrWhiteSpace(Power.RelayAddress)) problems.Add("The relay board address is empty (power.relayAddress)");
        foreach (var line in requiredLines ?? SupplyLines)
        {
            if (!Power.Lines.TryGetValue(line, out var cfg) || string.IsNullOrWhiteSpace(cfg.OnCommand) || string.IsNullOrWhiteSpace(cfg.OffCommand))
                problems.Add($"Supply line {line} has no relay on/off command (power.lines.{line})");
        }
        if (!Power.Confirmed) problems.Add("The power and relay wiring map has not been confirmed on the bench (power.confirmed is false)");
        return problems;
    }

    /// <summary>检查指定工位是否全部具备已验证的 DMC 继电器电源映射（COM/ID + KL30 + IGON）。</summary>
    public bool HasVerifiedDmcPower(IEnumerable<int> stationIndices)
    {
        var any = false;
        foreach (var index in stationIndices)
        {
            any = true;
            var dmc = Station(index)?.DmcManual;
            if (dmc is null || string.IsNullOrWhiteSpace(dmc.Port) || dmc.ModuleId is < 0 or > 15 ||
                dmc.Kl30Channel is < 1 or > 48 || dmc.IgnitionChannel is < 1 or > 48 ||
                dmc.Kl30Channel == dmc.IgnitionChannel)
                return false;
        }
        return any;
    }

    /// <summary>首次使用时生成的模板：全部项目都没有确认。</summary>
    public static BenchConfig CreateTemplate()
    {
        var config = new BenchConfig
        {
            Note = "L243 bench data that is not in the sequence workbook or the cycle table. Fill in the real values and set confirmed to true. " +
                   "Unconfirmed items keep the related steps out of execution.",
            UdsNodes =
            {
                ["2"] = new UdsNodeConfig { Description = "UDS2 = 8775 (IDC). CAN channel, request ID, response ID, and frame parameters must come from the bench." , CanChannel = 2 },
                ["3"] = new UdsNodeConfig { Description = "UDS3 = 8650 (ADAS). CAN channel, request ID, response ID, and frame parameters must come from the bench.", CanChannel = 3 },
            },
        };
        foreach (var line in SupplyLines) config.Power.Lines[line] = new RelayLineConfig();
        for (var i = 0; i < TestProject.StationCount; i++) config.Stations.Add(new StationBenchConfig { Dut = $"DUT{i + 1}" });
        return config;
    }

    /// <summary>生成 LabVIEW UTS 默认台架配置：未由用户确认的 DoCAN 节点默认 Confirmed = false 且不预设 CAN ID。</summary>
    public static BenchConfig CreateLabViewDefault()
    {
        var config = new BenchConfig
        {
            Note = "L243 / SGM8397 LabVIEW bench configuration. Confirm UDS nodes, DBC, RSU, and power wiring before hardware runs.",
            EnableLabViewSteps = true,
            UdsNodes =
            {
                ["2"] = new UdsNodeConfig
                {
                    Confirmed = false, CanChannel = 2, TxDataLength = 64, Padding = 0x55,
                    Description = "UDS2 = 8775 (IDC) DoCAN (unconfirmed: fill real RequestId/ResponseId and set confirmed=true)",
                },
                ["3"] = new UdsNodeConfig
                {
                    Confirmed = false, CanChannel = 3, TxDataLength = 64, Padding = 0x55,
                    Description = "UDS3 = 8650 (ADAS) DoCAN (unconfirmed: fill real RequestId/ResponseId and set confirmed=true)",
                },
                ["4"] = new UdsNodeConfig
                {
                    Confirmed = false, CanChannel = 4, TxDataLength = 64, Padding = 0x55,
                    Description = "UDS4 = ADAS2 / BMC DoCAN (unconfirmed: fill real RequestId/ResponseId and set confirmed=true)",
                },
            },
        };
        foreach (var line in SupplyLines) config.Power.Lines[line] = new RelayLineConfig();
        for (var i = 0; i < TestProject.StationCount; i++) config.Stations.Add(new StationBenchConfig { Dut = $"DUT{i + 1}" });
        return config;
    }

    /// <summary>读取台架配置；文件不存在时先写出模板或 LabVIEW 默认配置。读取失败时抛出，调用方决定如何提示。</summary>
    public static BenchConfig LoadOrCreate(string file, bool labViewDefault = false)
    {
        if (!File.Exists(file))
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
            var seed = labViewDefault ? CreateLabViewDefault() : CreateTemplate();
            File.WriteAllText(file, JsonSerializer.Serialize(seed, ConfigStore.JsonOptions));
        }
        var config = JsonSerializer.Deserialize<BenchConfig>(File.ReadAllText(file), ConfigStore.JsonOptions)
                     ?? throw new InvalidDataException($"Invalid bench configuration: {file}");
        config.FilePath = file;
        if (!string.IsNullOrWhiteSpace(config.LegacyCcuHardwarePath))
        {
            var path = Path.GetFullPath(config.LegacyCcuHardwarePath, Path.GetDirectoryName(Path.GetFullPath(file))!);
            LegacyCcuHardware.ApplyMappings(config, path);
        }
        return config;
    }
}

/// <summary>供电线路继电器（ACC / IG1 / VBAT1~4）。</summary>
public interface IRelayBoard
{
    Task SetAsync(string line, bool on, CancellationToken ct = default);
}

/// <summary>按台架配置里的指令模板，经 TCP 文本指令控制继电器板。</summary>
public sealed class CommandRelayBoard : IRelayBoard, IDisposable
{
    private readonly PowerBenchConfig _config;
    private readonly IScpiSession _client;

    public CommandRelayBoard(PowerBenchConfig config)
    {
        _config = config;
        _client = ScpiSessions.Create(config.RelayAddress);
    }

    public Task SetAsync(string line, bool on, CancellationToken ct = default)
    {
        if (!_config.Lines.TryGetValue(line, out var cfg)) throw new InvalidOperationException($"Supply line {line} is not mapped in the bench configuration");
        var command = on ? cfg.OnCommand : cfg.OffCommand;
        if (string.IsNullOrWhiteSpace(command)) throw new InvalidOperationException($"Supply line {line} has no {(on ? "on" : "off")} command");
        return _client.WriteAsync(command, ct);
    }

    public void Dispose() => _client.Dispose();
}

/// <summary>通过已验证的 DMC-DIO48 串口继电器板执行循环测试的 KL30/VBAT 与 IG1/IGON 开关。</summary>
public sealed class DmcCycleRelayBoard : IRelayBoard
{
    private readonly IReadOnlyList<DmcManualConfig> _stations;

    public DmcCycleRelayBoard(IReadOnlyList<DmcManualConfig> stations)
    {
        if (stations.Count == 0)
            throw new ArgumentException("At least one DMC station mapping is required.", nameof(stations));
        _stations = stations;
    }

    public Task SetAsync(string line, bool on, CancellationToken ct = default)
    {
        var key = (line ?? "").Trim().ToUpperInvariant();
        string? signal = key switch
        {
            "KL30" or "VBAT" or "VBAT1" or "VBAT2" or "VBAT3" or "VBAT4" => "KL30",
            "IG1" or "IGON" or "IGON_CDCU" => "IGON_CDCU",
            "ACC" => null, // CCU 台架仅使用 KL30 + IGON_CDCU，无独立 ACC 继电器
            _ => null
        };
        if (signal is null) return Task.CompletedTask;
        return Task.Run(() =>
        {
            List<Exception>? errors = null;
            foreach (var dmc in _stations)
            {
                if (on)
                {
                    ct.ThrowIfCancellationRequested();
                    dmc.OperateRelays(signal, true, ct);
                }
                else
                {
                    try
                    {
                        dmc.OperateRelays(signal, false, ct.IsCancellationRequested ? CancellationToken.None : ct);
                    }
                    catch (Exception ex)
                    {
                        // 断电路径必须隔离单工位串口故障，确保其余工位全部断电
                        (errors ??= []).Add(ex);
                    }
                }
            }
            if (errors is { Count: 1 })
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            if (errors is { Count: > 1 })
                throw new AggregateException("One or more stations failed to open relays.", errors);
        }, on ? ct : CancellationToken.None);
    }
}

/// <summary>仿真继电器板：只记录各线路的状态和最近操作顺序（有界防长周期 OOM）。</summary>
public sealed class SimulatedRelayBoard : IRelayBoard
{
    public const int MaxHistory = 2000;
    private readonly object _sync = new();
    public Dictionary<string, bool> State { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(DateTime Time, string Line, bool On)> History { get; } = new();

    public Task SetAsync(string line, bool on, CancellationToken ct = default)
    {
        lock (_sync)
        {
            State[line] = on;
            if (History.Count >= MaxHistory)
                History.RemoveRange(0, History.Count - MaxHistory + 1);
            History.Add((DateTime.Now, line, on));
        }
        return Task.CompletedTask;
    }
}

/// <summary>仿真程控电源：只记录电压、输出状态和最近操作历史（有界防长周期 OOM）。循环测试的单元测试和隔离仿真使用。</summary>
public sealed class RecordingPowerSupply : IPowerSupply
{
    public const int MaxHistory = 2000;
    private readonly object _sync = new();
    public double Voltage { get; private set; }
    public bool Output { get; private set; }
    public List<(DateTime Time, string Action)> History { get; } = new();

    private void AppendHistoryLocked(string action)
    {
        if (History.Count >= MaxHistory)
            History.RemoveRange(0, History.Count - MaxHistory + 1);
        History.Add((DateTime.Now, action));
    }

    public Task SetVoltageAsync(double volts, CancellationToken ct = default)
    {
        lock (_sync) { Voltage = volts; AppendHistoryLocked($"VOLT {volts:0.###}"); }
        return Task.CompletedTask;
    }

    public Task SetOutputAsync(bool on, CancellationToken ct = default)
    {
        lock (_sync) { Output = on; AppendHistoryLocked(on ? "OUTP ON" : "OUTP OFF"); }
        return Task.CompletedTask;
    }
}
