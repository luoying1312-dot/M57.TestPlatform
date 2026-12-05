using M57.Core.Comm.Agent;
using M57.Core.Comm.Can;
using M57.Core.Comm.DoIp;
using M57.Core.Comm.Fengke;
using M57.Core.Comm.Instruments;
using M57.Core.Comm.Rsu;
using M57.Core.Comm.Uds;
using M57.Core.Models;
using M57.Core.Simulation;

namespace M57.Core.Engine;

/// <summary>测试前置条件不满足（未连接、未配置等）。</summary>
public sealed class TestSetupException : Exception
{
    public TestSetupException(string message) : base(message) { }
}

/// <summary>ECU 诊断连接的稳定目标身份，用于判断当前连接是否匹配新目标而无需解析界面展示文本。</summary>
public sealed record EcuConnectionTarget(
    string Transport,
    string Host,
    int Port,
    int TesterAddress,
    int EcuAddress,
    int FunctionalAddress,
    byte ActivationType,
    bool UseFkDoIp,
    string BindLocalIp,
    string CanChannel,
    int CanRequestId,
    int CanResponseId,
    int CanFunctionalId,
    int CanTxDataLength,
    int CanPadding,
    int StMinMs,
    bool Simulated);

/// <summary>
/// 设备连接中心：统一管理 Agent（TCP JSON）、ECU 诊断通道（DoIP / DoCAN）、
/// 外部仪器以及内置仿真器的生命周期。
/// </summary>
public sealed class DeviceHub : IAsyncDisposable
{
    private readonly LxiRsuClient _ownedRsu = new(simulated: true);

    public AgentClient Agent { get; } = new();
    public UdsClient? Uds { get; private set; }
    public IPowerSupply? PowerSupply { get; private set; }
    public ICurrentMeter? CurrentMeter { get; private set; }
    /// <summary>5U/4U LXI RSU 机箱与 LXI DIO/PWM/AI/AO 客户端。</summary>
    public LxiRsuClient Rsu { get; private set; }

    public SimulatedEcu? SimEcu { get; private set; }
    public DoIpEcuServer? SimDoIp { get; private set; }
    public SimulatedAgentServer? SimAgent { get; private set; }
    public bool Simulated => SimEcu is not null;

    /// <summary>所属 DV 工位（单 DUT 模式为 null）。工位的 ECU / Agent 地址优先于工程全局设置。</summary>
    public StationConfig? Station { get; set; }
    /// <summary>多工位共用的程控电源协调器（单 DUT 模式为 null）。</summary>
    public SharedBenchCoordinator? SharedBench { get; set; }

    public bool EcuConnected => Uds is { IsConnected: true };
    public bool AgentConnected => Agent.IsConnected;
    public string EcuEndpoint { get; private set; } = "";
    public string AgentEndpoint { get; private set; } = "";
    public EcuConnectionTarget? ConnectedEcuTarget { get; private set; }

    /// <summary>任一连接状态发生变化。</summary>
    public event Action? StateChanged;
    /// <summary>所有 UDS 交互（用于诊断日志）。</summary>
    public event Action<RawExchange>? UdsExchanged;
    /// <summary>脚本后台周期报文发送失败。</summary>
    public event Action<string>? ScriptCanError;
    /// <summary>脚本总线 CAN 帧收发（channel, isTx, frame）。</summary>
    public event Action<int, bool, CanFrame>? ScriptCanFrame;
    internal event Action<int, bool, CanFrame, int?>? ScriptCanMatchedFrame;

    /// <summary>主动发布一条 UDS 交互记录（供仿真 node_required 等直通路径写入日志）。</summary>
    public void NotifyUdsExchange(RawExchange exchange) => UdsExchanged?.Invoke(exchange);

    private const int MaxRtcSamples = 256;
    private readonly List<double> _rtcSamples = new();
    private readonly object _unstoppedStepsSync = new();
    private readonly List<(string ItemId, string ItemName, Task Execution)> _unstoppedSteps = new();

    /// <summary>是否有超时或被取消后仍未退出后台执行的步骤占有当前工位设备。</summary>
    public bool HasUnstoppedStep => TryGetUnstoppedStep(out _);

    internal void RegisterUnstoppedStep(string itemId, string itemName, Task execution)
    {
        if (execution.IsCompleted) return;
        lock (_unstoppedStepsSync)
        {
            PruneCompletedUnstoppedStepsLocked();
            _unstoppedSteps.Add((itemId, itemName, execution));
        }
        _ = execution.ContinueWith(
            _ =>
            {
                lock (_unstoppedStepsSync)
                    PruneCompletedUnstoppedStepsLocked();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    internal bool TryGetUnstoppedStep(out string description)
    {
        lock (_unstoppedStepsSync)
        {
            PruneCompletedUnstoppedStepsLocked();
            if (_unstoppedSteps.Count == 0)
            {
                description = "";
                return false;
            }
            var first = _unstoppedSteps[0];
            description = string.IsNullOrWhiteSpace(first.ItemId)
                ? first.ItemName
                : string.IsNullOrWhiteSpace(first.ItemName)
                    ? first.ItemId
                    : $"{first.ItemId} ({first.ItemName})";
            return true;
        }
    }

    /// <summary>在所有未退出的后台步骤真正结束前持续持有共享仪器锁，避免其他工位并发访问同一设备。</summary>
    internal void HoldResourceUntilUnstoppedStepsComplete(IDisposable resource)
    {
        Task[] pending;
        lock (_unstoppedStepsSync)
        {
            PruneCompletedUnstoppedStepsLocked();
            if (_unstoppedSteps.Count == 0)
            {
                resource.Dispose();
                return;
            }
            pending = _unstoppedSteps.Select(s => s.Execution).ToArray();
        }
        _ = Task.WhenAll(pending).ContinueWith(
            _ =>
            {
                try { resource.Dispose(); } catch { }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void PruneCompletedUnstoppedStepsLocked() =>
        _unstoppedSteps.RemoveAll(s => s.Execution.IsCompleted);

    public void RecordRtcSample(double seconds)
    {
        lock (_rtcSamples)
        {
            if (_rtcSamples.Count >= MaxRtcSamples)
                _rtcSamples.RemoveRange(0, _rtcSamples.Count - MaxRtcSamples + 1);
            _rtcSamples.Add(seconds);
        }
    }

    public double[] ConsumeRtcSamples()
    {
        lock (_rtcSamples)
        {
            var copy = _rtcSamples.ToArray();
            _rtcSamples.Clear();
            return copy;
        }
    }

    public DeviceHub()
    {
        Rsu = _ownedRsu;
        Agent.ConnectionChanged += _ => StateChanged?.Invoke();
    }

    /// <summary>多工位实机模式由 StationManager 统一注入共享物理 RSU 客户端；传 null 恢复本工位隔离实例。</summary>
    internal void UseSharedRsu(LxiRsuClient? shared) => Rsu = shared ?? _ownedRsu;

    /// <summary>启动内置仿真 ECU / Agent / 电源（回环地址，随机端口）。</summary>
    /// <param name="profile">产品配置。</param>
    /// <param name="ownBench">是否创建本 DUT 独占的仿真电源；多工位共享电源时为 false。</param>
    /// <param name="unitIndex">仿真 DUT 序号，用于生成互不相同的序列号。</param>
    public async Task StartSimulationAsync(ProductProfile profile, bool ownBench = true, int unitIndex = 0)
    {
        await StopSimulationAsync().ConfigureAwait(false);
        DisposeOwnedInstruments();
        SimEcu = new SimulatedEcu(profile) { UnitIndex = unitIndex };
        SimDoIp = new DoIpEcuServer(SimEcu);
        if (Station is null) SimAgent = new SimulatedAgentServer(SimEcu);
        if (ownBench)
        {
            var bench = new SimulatedBench(SimEcu);
            PowerSupply = bench;
            CurrentMeter = bench;
        }
        UseSharedRsu(null);
        Rsu.Simulated = true;
        StateChanged?.Invoke();
    }

    private void DisposeOwnedInstruments()
    {
        var psu = PowerSupply;
        var meter = CurrentMeter;
        PowerSupply = null;
        CurrentMeter = null;
        if (!Simulated)
        {
            (meter as IDisposable)?.Dispose();
            if (!ReferenceEquals(psu, meter)) (psu as IDisposable)?.Dispose();
        }
    }

    public async Task StopSimulationAsync()
    {
        if (SimEcu is null) return;
        await DisconnectEcuAsync().ConfigureAwait(false);
        await Agent.CloseAsync().ConfigureAwait(false);
        if (SimDoIp is not null) await SimDoIp.DisposeAsync().ConfigureAwait(false);
        if (SimAgent is not null) await SimAgent.DisposeAsync().ConfigureAwait(false);
        SimEcu = null;
        SimDoIp = null;
        SimAgent = null;
        PowerSupply = null;
        CurrentMeter = null;
        StateChanged?.Invoke();
    }

    /// <summary>按工程配置创建真实仪器（仿真模式下保持仿真仪器）。</summary>
    public void ConfigureInstruments(InstrumentConfig config, ToolingConfig? tooling = null)
    {
        if (Simulated || SharedBench is not null) return;      // 多工位：仪器由共享协调器统一管理
        DisposeOwnedInstruments();
        var bench = config.Enabled ? new ScpiBench(config) : null;
        PowerSupply = bench;
        // 电流测量二选一：丰柯静态电流采集模块，或原有的 SCPI 电流表
        CurrentMeter = tooling is { UseFkCollector: true } ? CreateCollector(tooling, tooling.CollectorDutChannel) : bench;
        UseSharedRsu(null);
        if (Bench?.Rsu is { Enabled: true } rsuCfg)
        {
            Rsu.Simulated = false;
            Rsu.ApplyBenchConfig(rsuCfg, Bench.FilePath);
        }
        else Rsu.Simulated = true;
    }

    /// <summary>按工程设置创建丰柯静态电流采集模块（经丰柯 CAN 卡，首次测量时才打开通道）。</summary>
    public static FkCurrentCollector CreateCollector(ToolingConfig tooling, int dutChannel) =>
        new(new FkVciCanAdapter(), new CanBusConfig { Channel = tooling.CollectorChannel, Bitrate = 500_000, DataBitrate = 2_000_000 })
        {
            BaseCanId = (uint)tooling.CollectorBaseCanId,
            ModuleCount = Math.Max(1, tooling.CollectorModuleCount),
            DutChannel = dutChannel,
        };

    /// <summary>台架配置（UDS 节点、DBC、各工位的 CAN 通道）。只有原有台架工作簿的步骤用到，其余流程为 null 也不受影响。</summary>
    public Bench.BenchConfig? Bench { get; set; }

    /// <summary>仿真时让指定名称的步骤得到不合格的数据（验证失败记录用）；为 null 时仿真数据都满足判定表。</summary>
    public Func<TestItemDefinition, bool>? SimulateFailure { get; set; }

    private readonly Dictionary<int, UdsClient> _nodeUds = new();

    internal void StopDiagnosticTesterPresent()
    {
        Uds?.StopTesterPresent();
        lock (_nodeUds)
        {
            foreach (var uds in _nodeUds.Values)
                uds.StopTesterPresent();
        }
    }

    /// <summary>
    /// 取得某个 UDS 节点（UDS2 / UDS3 的数字）的诊断通道：在脚本的 CAN 通道上按台架配置的请求 / 响应 ID 建立 ISO-TP。
    /// 与同一通道上的报文步骤共用适配器，随脚本的 CAN 通道一起关闭。
    /// </summary>
    public UdsClient RequireNodeUds(int node, ProductProfile profile, TestProject project)
    {
        lock (_nodeUds)
        {
            if (_nodeUds.TryGetValue(node, out var existing)) return existing;
            var cfg = Bench?.FindStationNode(node, Station?.Index ?? 0);
            if (cfg is not { IsUsable: true })
            {
                var endpoint = node == M57.Core.Bench.BenchConfig.LegacyDcanNode ? "DCAN(U)" : $"UDS{node}";
                throw new TestSetupException($"{endpoint} DoCAN node is not configured or not confirmed for the selected station.");
            }
            var adapter = RequireScriptCan(profile, project).Adapter(cfg.CanChannel);
            var transport = new IsoTpTransport(adapter, (uint)cfg.RequestId, (uint)cfg.ResponseId, ownsAdapter: false)
            {
                FunctionalId = (uint)cfg.FunctionalId,
                TxDataLength = cfg.TxDataLength,
                UseCanFd = cfg.CanType is int canType ? canType != 0 : null,
                UseBitrateSwitch = cfg.CanType is int brsType ? brsType == 2 : null,
                Padding = (byte)cfg.Padding,
                StMinMs = (byte)cfg.StMinMs,
                NBsMs = cfg.NBsMs,
                NCrMs = cfg.NCrMs,
            };
            var uds = new UdsClient(transport) { P2ClientMs = cfg.P2ClientMs, P2StarClientMs = cfg.P2StarClientMs };
            uds.Exchanged += x =>
            {
                x.TxCanId ??= (uint)cfg.RequestId;
                x.RxCanId ??= (uint)cfg.ResponseId;
                UdsExchanged?.Invoke(x);
            };
            return _nodeUds[node] = uds;
        }
    }

    /// <summary>表格脚本的 CAN 报文步骤使用的通道（第一次用到时创建，执行结束时关闭）。</summary>
    public Scripts.ScriptCanBus? ScriptCan { get; private set; }

    private readonly Dictionary<int, FkVciLinAdapter> _scriptLin = new();
    private readonly Dictionary<int, FkSshClient> _scriptSsh = new();
    private readonly Dictionary<int, int> _lvdsInstances = new();
    private readonly object _cmwSync = new();
    private Cmw100Session? _cmw100;

    internal Cmw100Session RequireCmw100(UtsBenchConfig config)
    {
        var address = Cmw100Session.ResolveAddress(config);
        if (SharedBench is not null)
            return SharedBench.RequireCmw100(address);
        lock (_cmwSync)
        {
            if (_cmw100 is not null && !string.Equals(_cmw100.Address, address, StringComparison.OrdinalIgnoreCase))
                throw new TestSetupException("Close the existing CMW100 session before changing its address.");
            return _cmw100 ??= new Cmw100Session(address);
        }
    }

    internal async Task CloseCmw100Async()
    {
        if (SharedBench is not null)
        {
            await SharedBench.CloseCmw100Async().ConfigureAwait(false);
            return;
        }
        Cmw100Session? instrument;
        lock (_cmwSync)
        {
            instrument = _cmw100;
            _cmw100 = null;
        }
        if (instrument is not null)
            await instrument.CloseAsync().ConfigureAwait(false);
    }

    /// <summary>取得脚本用的丰柯 LIN 通道（LIN1~LIN4 / 8650LIN）；实机模式禁止回退仿真。</summary>
    public FkVciLinAdapter RequireScriptLin(int channel, TestProject project, uint baudRate = 19200)
    {
        lock (_scriptLin)
        {
            if (!Simulated && !project.Tooling.UseFkVci)
                throw new TestSetupException("LIN hardware execution requires FKVCI to be enabled in Project Settings → Test Tools");

            if (_scriptLin.TryGetValue(channel, out var existing))
            {
                existing.Simulated = Simulated;
                return existing;
            }
            var lin = new FkVciLinAdapter { Simulated = Simulated };
            try
            {
                int devIdx = 0;
                int linChIdx = Math.Max(0, channel - 1);
                int bindLocal = 0;
                var master = true;
                if (!lin.Simulated && Bench?.Station(Station?.Index ?? 0)?.LegacyLinChannels?.GetValueOrDefault(channel) is { } configured)
                {
                    (devIdx, linChIdx, bindLocal) = FkVciCanAdapter.ParseChannel(configured.Address);
                    baudRate = configured.BaudRate;
                    master = configured.Master;
                }
                else if (!lin.Simulated)
                {
                    var boundLin = Station is not null
                        ? (!string.IsNullOrWhiteSpace(Bench?.Station(Station.Index)?.LinChannel)
                            ? Bench!.Station(Station.Index)!.LinChannel
                            : project.Uts.GetStationBinding(Station.Index)?.LinChannel)
                        : null;
                    if (!string.IsNullOrWhiteSpace(boundLin))
                    {
                        var trimmedLin = boundLin.Trim();
                        if (int.TryParse(trimmedLin, out var explicitCh) && explicitCh >= 1)
                        {
                            try { devIdx = FkVciCanAdapter.ParseChannel(project.Tooling.FkVciChannel).Device; }
                            catch (ArgumentException e) { throw new TestSetupException($"Invalid FKVCI channel setting for LIN{channel}: {e.Message}"); }
                            linChIdx = explicitCh - 1 + Math.Max(0, channel - 1);
                        }
                        else
                        {
                            try
                            {
                                var parsedLin = FkVciCanAdapter.ParseChannel(trimmedLin);
                                devIdx = parsedLin.Device;
                                linChIdx = parsedLin.Channel + Math.Max(0, channel - 1);
                            }
                            catch (ArgumentException e)
                            {
                                throw new TestSetupException($"Invalid bound LIN channel '{trimmedLin}' for station {Station?.Name ?? "Manual"}: {e.Message}");
                            }
                        }
                    }
                    else
                    {
                        try { devIdx = FkVciCanAdapter.ParseChannel(project.Tooling.FkVciChannel).Device; }
                        catch (ArgumentException e) { throw new TestSetupException($"Invalid FKVCI channel setting for LIN{channel}: {e.Message}"); }
                    }
                }
                lin.Open(devIdx, linChIdx, baudRate, master, bindLocal: bindLocal);
            }
            catch (Exception e) when (e is DllNotFoundException or InvalidOperationException)
            {
                if (!Simulated)
                {
                    lin.Dispose();
                    throw new TestSetupException($"LIN{channel} hardware initialization failed: {e.Message}");
                }
                lin.Simulated = true;
            }
            return _scriptLin[channel] = lin;
        }
    }

    /// <summary>取得脚本用 SSH 会话（SSH1..SSH7）。</summary>
    public FkSshClient RequireScriptSsh(int slot)
    {
        lock (_scriptSsh)
        {
            if (_scriptSsh.TryGetValue(slot, out var existing))
            {
                existing.Simulated = Simulated;
                return existing;
            }
            var ssh = new FkSshClient { Simulated = Simulated };
            return _scriptSsh[slot] = ssh;
        }
    }

    public int GetLvdsInstance(int cardIndex)
    {
        lock (_lvdsInstances) return _lvdsInstances.TryGetValue(cardIndex, out var id) ? id : -1;
    }

    public void SetLvdsInstance(int cardIndex, int instanceId)
    {
        lock (_lvdsInstances)
        {
            if (instanceId < 0) _lvdsInstances.Remove(cardIndex);
            else _lvdsInstances[cardIndex] = instanceId;
        }
    }

    public void CloseLabViewResources()
    {
        Scripts.ScriptLabViewExecutor.ClearTsnActiveLogs(Station?.Index ?? 0);
        CloseScriptLin();
        lock (_scriptSsh)
        {
            foreach (var s in _scriptSsh.Values) { try { s.Dispose(); } catch { } }
            _scriptSsh.Clear();
        }
        lock (_lvdsInstances)
        {
            foreach (var id in _lvdsInstances.Values)
            {
                if (id < 0) continue;
                // 实例由哪个进程创建就在哪个进程断开：发布版的 LVDS 连接建在 native-worker 子进程里
                try
                {
                    if (NativeWorkerProxy.IsSupported) NativeWorkerProxy.Lvds.LvdsDisconnect(id);
                    else LvdsNativeClient.LvdsDisconnect(id);
                }
                catch { }
            }
            _lvdsInstances.Clear();
        }
    }

    public void CloseScriptLin()
    {
        lock (_scriptLin)
        {
            foreach (var l in _scriptLin.Values) { try { l.Dispose(); } catch { } }
            _scriptLin.Clear();
        }
    }

    /// <summary>
    /// 取得脚本用的 CAN 通道。仿真模式用进程内虚拟总线；实机按“工程设置 → 测试工具”的 CAN 卡：
    /// 丰柯 FKVCI 用 FKVCI 通道设置里的那台设备，脚本里的 CAN1~CAN8 对应它的通道 1~8；PCAN 对应 PCAN_USBBUS1~8。
    /// </summary>
    public Scripts.ScriptCanBus RequireScriptCan(ProductProfile profile, TestProject project)
    {
        lock (_nodeUds)
        {
            if (ScriptCan is not null) return ScriptCan;
            var bus = CreateScriptCan(profile, project);
            bus.CyclicError += OnScriptCanError;
            bus.FrameTransferred += OnScriptCanFrame;
            bus.ScriptFrameTransferred += OnScriptCanMatchedFrame;
            return ScriptCan = bus;
        }
    }

    private void OnScriptCanError(string message) => ScriptCanError?.Invoke(message);
    private void OnScriptCanFrame(int channel, bool isTx, CanFrame frame) => ScriptCanFrame?.Invoke(channel, isTx, frame);
    private void OnScriptCanMatchedFrame(int channel, bool isTx, CanFrame frame, int? periodMs) =>
        ScriptCanMatchedFrame?.Invoke(channel, isTx, frame, periodMs);

    private Scripts.ScriptCanBus CreateScriptCan(ProductProfile profile, TestProject project)
    {
        var diag = profile.Diag;
        var tooling = project.Tooling;
        if (Simulated)
        {
            var bus = Guid.NewGuid().ToString("N");
            return new Scripts.ScriptCanBus(ch => (new VirtualCanAdapter(), new CanBusConfig { Channel = $"script-{bus}-{ch}" }));
        }
        // 各工位各有一份设备连接，但 CAN 卡只有一块：并行时六个工位会抢同一个通道。
        // 台架配置里给工位分配了各自的物理通道时，按分配的通道走。
        if (Station is not null)
        {
            var map = Bench?.Station(Station.Index)?.CanChannels?
                .Select(c => c?.Trim() ?? "")
                .ToList() ?? new List<string>();
            if (map.Count == 0)
            {
                var binding = project.Uts.GetStationBinding(Station.Index);
                if (binding is not null)
                {
                    map.Add(binding.Can1Channel?.Trim() ?? "");
                    map.Add(binding.Can2Channel?.Trim() ?? "");
                }
            }
            if (map.Count == 0 || map.All(string.IsNullOrWhiteSpace))
                throw new TestSetupException("Parallel DV/PV stations share the CAN adapter, so CAN message steps are unavailable. " +
                                             $"Assign physical CAN channels to {Station.Name} in the bench configuration (stations[{Station.Index}].canChannels) to enable them.");
            var canBitrate = Bench?.CanBitrate ?? profile.Diag.CanBitrate;
            var canDataBitrate = Bench?.CanDataBitrate ?? profile.Diag.CanDataBitrate;
            var stationName = Station.Name;
            return new Scripts.ScriptCanBus(ch =>
            {
                var name = ch >= 1 && ch <= map.Count ? map[ch - 1] : "";
                if (name.Length == 0) throw new InvalidOperationException($"CAN{ch} has no physical channel assigned for {stationName} in the bench configuration");
                ICanAdapter adapter = name.StartsWith("FKVCI", StringComparison.OrdinalIgnoreCase) ? new FkVciCanAdapter() : new PcanAdapter();
                return (adapter, new CanBusConfig { Channel = name, Bitrate = canBitrate, DataBitrate = canDataBitrate });
            });
        }
        if (!tooling.UseFkVci)
            return new Scripts.ScriptCanBus(ch => (new PcanAdapter(),
                new CanBusConfig { Channel = $"PCAN_USBBUS{ch}", Bitrate = diag.CanBitrate, DataBitrate = diag.CanDataBitrate }));

        (int Device, int Channel, int BindLocal) card;
        try { card = FkVciCanAdapter.ParseChannel(tooling.FkVciChannel); }
        catch (ArgumentException e) { throw new TestSetupException("Invalid FKVCI channel setting: " + e.Message); }
        (int Device, int Channel, int BindLocal)? collector = null;
        if (tooling.UseFkCollector)
        {
            try { collector = FkVciCanAdapter.ParseChannel(tooling.CollectorChannel); }
            catch (ArgumentException) { /* 采集设置有误时由采集步骤自己报错 */ }
        }
        return new Scripts.ScriptCanBus(ch =>
        {
            if (collector is { } c && c.Device == card.Device && c.Channel == ch - 1)
                throw new InvalidOperationException($"CAN{ch} is assigned to the current collector (Project Settings → Test Tools → Collector CAN)");
            return (new FkVciCanAdapter(), new CanBusConfig
            {
                Channel = FkVciCanAdapter.FormatChannel(card.Device, ch - 1, card.BindLocal), Bitrate = diag.CanBitrate, DataBitrate = diag.CanDataBitrate,
            });
        });
    }

    /// <summary>停止脚本的周期报文并关闭它打开的 CAN 通道；返回停止的周期报文条数。</summary>
    public async Task<int> CloseScriptCanAsync()
    {
        CloseLabViewResources();
        Scripts.ScriptCanBus? bus;
        UdsClient[] nodes;
        lock (_nodeUds)
        {
            bus = ScriptCan;
            ScriptCan = null;
            nodes = _nodeUds.Values.ToArray();
            _nodeUds.Clear();
        }

        // 节点诊断通道挂在脚本的 CAN 适配器上，适配器关闭前先解除
        foreach (var uds in nodes)
        {
            try { await uds.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { System.Diagnostics.Trace.TraceWarning($"Closing script UDS: {error.Message}"); }
        }
        if (bus is null) return 0;
        bus.CyclicError -= OnScriptCanError;
        bus.FrameTransferred -= OnScriptCanFrame;
        bus.ScriptFrameTransferred -= OnScriptCanMatchedFrame;
        var count = bus.StopCyclic();
        bus.Dispose();
        return count;
    }

    public (string Host, int Port) ResolveAgentEndpoint(ProductProfile profile, TestProject project)
    {
        if (Station is not null) throw new TestSetupException("DV/PV stations run without Agent");
        if (Simulated) return ("127.0.0.1", SimAgent!.Port);
        var host = string.IsNullOrWhiteSpace(project.AgentIp) ? profile.Agent.Ip : project.AgentIp.Trim();
        var port = project.AgentPort > 0 ? project.AgentPort : profile.Agent.Port;
        return (host, port);
    }

    public (string Host, int Port) ResolveEcuEndpoint(ProductProfile profile, TestProject project)
    {
        if (Simulated) return ("127.0.0.1", SimDoIp!.Port);
        if (Station is not null) return ResolveStationEndpoint(Station, profile);
        var host = string.IsNullOrWhiteSpace(project.EcuIp) ? profile.Diag.EcuIp : project.EcuIp.Trim();
        return (host, profile.Diag.Port);
    }

    /// <summary>工位产品的 DoIP 地址：工程设置里填写的地址，留空时使用产品配置。</summary>
    public static (string Host, int Port) ResolveStationEndpoint(StationConfig station, ProductProfile profile) =>
        (string.IsNullOrWhiteSpace(station.EcuIp) ? profile.Diag.EcuIp : station.EcuIp.Trim(),
         station.EcuPort > 0 ? station.EcuPort : profile.Diag.Port);

    public async Task ConnectAgentAsync(ProductProfile profile, TestProject project, CancellationToken ct = default)
    {
        var (host, port) = ResolveAgentEndpoint(profile, project);
        await Agent.ConnectAsync(host, port, 3000, ct).ConfigureAwait(false);
        AgentEndpoint = $"{host}:{port}";
        try { await Agent.QueryVersionAsync(ct).ConfigureAwait(false); }
        catch (TimeoutException) when (Agent.IsConnected) { /* Agent 不支持版本查询：保留连接，版本未知 */ }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException)
        {
            // TCP 已建立但随即被对端关闭（板端尚未启动完成），按连接失败处理以便调用方重试
            await Agent.CloseAsync().ConfigureAwait(false);
            throw new IOException($"Agent {host}:{port} disconnected immediately after connecting. It may still be starting: {e.Message}");
        }
        StateChanged?.Invoke();
    }

    public async Task DisconnectAgentAsync()
    {
        await Agent.CloseAsync().ConfigureAwait(false);
        StateChanged?.Invoke();
    }

    /// <summary>解析当前工程与产品配置对应的稳定 ECU 连接身份。</summary>
    public EcuConnectionTarget ResolveEcuTarget(ProductProfile profile, TestProject project)
    {
        var diag = profile.Diag;
        var tooling = project.Tooling;
        if (!Simulated && string.Equals(diag.Transport, "DoCAN", StringComparison.OrdinalIgnoreCase))
        {
            var channel = tooling.UseFkVci ? tooling.FkVciChannel : diag.CanChannel;
            return new EcuConnectionTarget(
                Transport: "DoCAN",
                Host: "",
                Port: 0,
                TesterAddress: 0,
                EcuAddress: 0,
                FunctionalAddress: 0,
                ActivationType: 0,
                UseFkDoIp: false,
                BindLocalIp: "",
                CanChannel: channel,
                CanRequestId: diag.CanRequestId,
                CanResponseId: diag.CanResponseId,
                CanFunctionalId: diag.CanFunctionalId,
                CanTxDataLength: diag.CanTxDataLength,
                CanPadding: diag.CanPadding,
                StMinMs: diag.StMinMs,
                Simulated: false);
        }

        var (host, port) = ResolveEcuEndpoint(profile, project);
        var useFkDoIp = !Simulated && tooling.UseFkDoIp;
        return new EcuConnectionTarget(
            Transport: "DoIP",
            Host: host,
            Port: port,
            TesterAddress: (ushort)diag.TesterAddress,
            EcuAddress: (ushort)diag.EcuAddress,
            FunctionalAddress: (ushort)diag.FunctionalAddress,
            ActivationType: (byte)diag.ActivationType,
            UseFkDoIp: useFkDoIp,
            BindLocalIp: useFkDoIp ? (tooling.DoIpBindLocalIp ?? "") : "",
            CanChannel: "",
            CanRequestId: 0,
            CanResponseId: 0,
            CanFunctionalId: 0,
            CanTxDataLength: 0,
            CanPadding: 0,
            StMinMs: 0,
            Simulated: Simulated);
    }

    /// <summary>当前已建立的 ECU 连接是否仍匹配指定产品与工程目标。</summary>
    public bool IsConnectedTo(ProductProfile profile, TestProject project) =>
        EcuConnected && ConnectedEcuTarget is { } current && current == ResolveEcuTarget(profile, project);

    /// <summary>建立 ECU 诊断通道。DoIP：TCP + 路由激活；DoCAN：打开 CAN-FD 适配器。</summary>
    public async Task ConnectEcuAsync(ProductProfile profile, TestProject project, CancellationToken ct = default)
    {
        await DisconnectEcuAsync().ConfigureAwait(false);
        var target = ResolveEcuTarget(profile, project);
        var diag = profile.Diag;
        var tooling = project.Tooling;
        var p2 = diag.P2ClientMs;
        IUdsTransport transport;
        if (!Simulated && string.Equals(diag.Transport, "DoCAN", StringComparison.OrdinalIgnoreCase))
        {
            // CAN 卡二选一：丰柯 FKVCI，或原有的 PEAK PCAN
            ICanAdapter adapter = tooling.UseFkVci ? new FkVciCanAdapter() : new PcanAdapter();
            var channel = target.CanChannel;
            adapter.Open(new CanBusConfig { Channel = channel, Bitrate = diag.CanBitrate, DataBitrate = diag.CanDataBitrate });
            transport = new IsoTpTransport(adapter, (uint)diag.CanRequestId, (uint)diag.CanResponseId, ownsAdapter: true)
            {
                FunctionalId = (uint)diag.CanFunctionalId,
                TxDataLength = diag.CanTxDataLength,
                Padding = (byte)diag.CanPadding,
                StMinMs = (byte)diag.StMinMs,
            };
            EcuEndpoint = $"DoCAN {adapter.Name} {channel} 0x{diag.CanRequestId:X3}/0x{diag.CanResponseId:X3}";
        }
        else if (!Simulated && tooling.UseFkDoIp)
        {
            var (host, port) = (target.Host, target.Port);
            var fk = new FkDoIpTransport
            {
                ProtocolVersion = (byte)diag.DoIpVersion,
                TesterAddress = (ushort)diag.TesterAddress,
                EcuAddress = (ushort)diag.EcuAddress,
                ActivationType = (byte)diag.ActivationType,
                BindLocalIp = tooling.DoIpBindLocalIp,
                ResponseTimeoutMs = diag.P2ClientMs,
                PendingTimeoutMs = diag.P2StarClientMs,
            };
            await fk.ConnectAsync(host, port, ct).ConfigureAwait(false);
            transport = fk;
            // 丰柯库内部处理 NRC 0x78，上层只会看到最终响应，等待时限要覆盖整个挂起过程
            p2 = Math.Max(diag.P2ClientMs, diag.P2StarClientMs) + 1000;
            EcuEndpoint = $"DoIP (FigKey) {host}:{port} LA=0x{diag.EcuAddress:X4}";
        }
        else
        {
            var (host, port) = (target.Host, target.Port);
            var doip = new DoIpClient
            {
                ProtocolVersion = (byte)diag.DoIpVersion,
                TesterAddress = (ushort)diag.TesterAddress,
                EcuAddress = (ushort)diag.EcuAddress,
                FunctionalAddress = (ushort)diag.FunctionalAddress,
                ActivationType = (byte)diag.ActivationType,
            };
            await doip.ConnectAsync(host, port, ct).ConfigureAwait(false);
            transport = doip;
            EcuEndpoint = $"DoIP {host}:{port} LA=0x{diag.EcuAddress:X4}";
        }

        transport.ConnectionChanged += _ => StateChanged?.Invoke();
        var uds = new UdsClient(transport)
        {
            P2ClientMs = p2,
            P2StarClientMs = diag.P2StarClientMs,
            TesterPresentIntervalMs = diag.TesterPresentIntervalMs,
        };
        uds.Exchanged += x =>
        {
            if (string.Equals(target.Transport, "DoCAN", StringComparison.OrdinalIgnoreCase))
            {
                x.TxCanId ??= (uint)diag.CanRequestId;
                x.RxCanId ??= (uint)diag.CanResponseId;
            }
            UdsExchanged?.Invoke(x);
        };
        Uds = uds;
        ConnectedEcuTarget = target;
        StateChanged?.Invoke();
    }

    public async Task DisconnectEcuAsync()
    {
        var uds = Uds;
        Uds = null;
        ConnectedEcuTarget = null;
        if (uds is not null)
        {
            await uds.DisposeAsync().ConfigureAwait(false);
            StateChanged?.Invoke();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await CloseCmw100Async().ConfigureAwait(false); }
        catch (Exception error) { System.Diagnostics.Trace.TraceError(error.Message); }
        await CloseScriptCanAsync().ConfigureAwait(false);
        UseSharedRsu(null);
        _ownedRsu.Dispose();
        DisposeOwnedInstruments();
        await DisconnectEcuAsync().ConfigureAwait(false);
        await Agent.DisposeAsync().ConfigureAwait(false);
        await StopSimulationAsync().ConfigureAwait(false);
    }
}
