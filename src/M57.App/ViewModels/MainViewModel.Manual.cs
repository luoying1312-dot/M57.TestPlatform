using System.Globalization;
using System.Text;
using M57.Core.Bench;
using M57.Core.Comm.Can;
using M57.Core.Comm.Instruments;
using M57.Core.Comm.Uds;
using M57.Core.Diagnostics;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.App.ViewModels;

/// <summary>手动调试窗口的一次遥测。VoltageNote / CurrentNote 说明对应读数为什么没有（读数失败、通道越界等），空串表示没有问题。</summary>
public sealed record ManualTelemetrySnapshot(
    bool EcuConnected,
    string EcuEndpoint,
    bool AgentConnected,
    string AgentEndpoint,
    double? VoltageV,
    double? CurrentMa,
    double? EcuTempC,
    bool Simulated,
    string VoltageNote,
    string CurrentNote);

public sealed record ManualUdsResponse(
    bool Success,
    string RequestHex,
    string ResponseHex,
    double ElapsedMs,
    string Message);

public readonly record struct ManualOpResult(bool Success, string Message);

/// <summary>手动调试台（Manual.vi / Debug.vi）与后端真实硬件/仿真器交互的统一入口。</summary>
public partial class MainViewModel
{
    private CommandRelayBoard? _hwRelays;
    private string _hwRelaysAddr = "";
    private readonly SemaphoreSlim _dmcManualIo = new(1, 1);

    internal bool HasDmcManualMode => _bench.Stations.Any(station => station?.DmcManual is not null);

    internal bool HasDmcManualMapping(int? stationIndex) =>
        stationIndex is int index && _bench.Station(index)?.DmcManual is not null;

    internal Task<(bool Kl30, bool Ignition)> OperateDmcManualAsync(int? stationIndex, string? signal, bool high,
        CancellationToken ct) =>
        RunDmcManualAsync(stationIndex, mapping => Task.FromResult(mapping.OperateRelays(signal, high, ct)), ct);

    internal bool HasDmcCanRelay(int? stationIndex, string signal) =>
        stationIndex is int index && _bench.Station(index)?.DmcManual?.CanRelays.ContainsKey(signal) == true;

    internal Task<bool> OperateDmcCanRelayAsync(int? stationIndex, string signal, bool high, CancellationToken ct) =>
        RunDmcManualAsync(stationIndex, mapping => Task.FromResult(mapping.OperateCanRelay(signal, high, ct)), ct);

    internal bool HasDmcNamedRelay(int? stationIndex, string name) =>
        stationIndex is int index && _bench.Station(index)?.DmcManual?.NamedRelays.ContainsKey(name) == true;

    internal Task<bool> OperateDmcNamedRelaysAsync(int? stationIndex, IReadOnlyList<(string Name, bool High)> ops, CancellationToken ct) =>
        RunDmcManualAsync(stationIndex, mapping => Task.FromResult(mapping.OperateNamedRelays(ops, ct)), ct);

    internal bool HasDmcRfSwitch(int? stationIndex) =>
        stationIndex is int index && _bench.Station(index)?.DmcManual?.RfSwitchLines.Count > 0;

    internal Task<int> OperateDmcRfSwitchAsync(int? stationIndex, CancellationToken ct) =>
        RunDmcManualAsync(stationIndex, mapping => Task.FromResult(mapping.OperateRfSwitch(ct)), ct);

    internal Task<double> SetDmcManualVoltageAsync(int? stationIndex, double volts, CancellationToken ct) =>
        RunDmcManualAsync(stationIndex, mapping => mapping.SetPowerVoltageAsync(volts, ct), ct);

    internal Task<DmcPowerStatus> SetActiveDmcManualVoltageAsync(int? stationIndex, double volts, CancellationToken ct) =>
        RunDmcManualAsync(stationIndex, mapping => mapping.SetActivePowerVoltageAsync(volts,
            Project.Instruments.SettleMs, Project.Instruments.PowerSupplyVoltageToleranceV, ct), ct);

    /// <summary>
    /// 读取 DMC 对应的 IT6726C 实时电压/电流。
    /// 不再经过 RunOnDebugStationAsync（不抢工位 _stepLock），确保测试项在 Wait 延时或长步骤执行期间仍每秒实时刷新电流；
    /// 底层通过 _dmcManualIo 与手动上下电互斥，并通过 VisaScpiSession 同资源锁与脚本 Power 步骤安全串行。
    /// </summary>
    internal async Task<DmcPowerStatus> ReadDmcManualPowerAsync(int? stationIndex, CancellationToken ct)
    {
        await _dmcManualIo.WaitAsync(ct);
        try
        {
            var mapping = RequireDmcManualMapping(stationIndex);
            return await Task.Run(() => mapping.ReadPowerAsync(ct), ct);
        }
        finally
        {
            _dmcManualIo.Release();
        }
    }

    /// <summary>定时静默遥测：若手动上下电操作正在占用 _dmcManualIo，则跳过本轮返回 null，避免阻塞开关电源。</summary>
    internal async Task<DmcPowerStatus?> TryReadDmcManualPowerAsync(int? stationIndex, double? cachedSetpointVolts, CancellationToken ct)
    {
        if (!await _dmcManualIo.WaitAsync(0, ct))
            return null;
        try
        {
            var mapping = RequireDmcManualMapping(stationIndex);
            return await Task.Run(() => mapping.ReadLivePowerAsync(cachedSetpointVolts, ct), ct);
        }
        finally
        {
            _dmcManualIo.Release();
        }
    }

    internal Task StopDmcManualPwmAndLinAsync(int? stationIndex, CancellationToken ct) =>
        RunDmcManualAsync(stationIndex, mapping =>
        {
            Exception? pwmError = null;
            try { mapping.StopPwmOutputs(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { pwmError = ex; }
            ResolveManualHub(stationIndex)?.CloseScriptLin();
            if (pwmError is not null) throw pwmError;
            return Task.FromResult(true);
        }, ct);

    internal (double Voltage, double CurrentLimit) GetDmcManualPowerSettings(int? stationIndex)
    {
        var mapping = RequireDmcManualMapping(stationIndex);
        var power = Project.Instruments;
        if (!power.Enabled || !ScpiSessions.IsSameResource(power.PowerSupplyAddress, mapping.PowerAddress))
            throw new InvalidOperationException("Enable the mapped programmable power supply in Config / System Settings.");
        if (power.ManualVoltageV is not double volts || power.ManualCurrentLimitA is not double limit)
            throw new InvalidOperationException("Set Manual Voltage and Manual Limit in Config / System Settings.");
        mapping.ValidateManualPower(volts, limit, DmcStations());
        return (volts, limit);
    }

    internal Task<DmcPowerStatus> EnableDmcManualPowerAsync(int? stationIndex, double volts, double limit, Action<double> reserve, CancellationToken ct) =>
        RunDmcManualAsync(stationIndex, mapping => mapping.EnablePowerAsync(volts, limit,
            Project.Instruments.SettleMs, Project.Instruments.PowerSupplyVoltageToleranceV, DmcStations(), reserve, ct), ct);

    internal async Task<DmcPowerStatus> DisableDmcManualPowerAsync(int? stationIndex, double? restoreLimit, CancellationToken ct)
    {
        // 断电收尾与限流恢复不可被已触发的取消令牌在进入底层前直接拦截，使用独立有界令牌获取互斥锁。
        using var lockCts = ct.IsCancellationRequested
            ? new CancellationTokenSource(DmcManualConfig.DefaultPowerRecoveryTimeout)
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!ct.IsCancellationRequested)
            lockCts.CancelAfter(DmcManualConfig.DefaultPowerRecoveryTimeout);
        return await RunDmcManualAsync(stationIndex, mapping => mapping.DisablePowerAsync(restoreLimit, ct), lockCts.Token);
    }

    private DmcManualConfig[] DmcStations() =>
        _bench.Stations.Select(station => station?.DmcManual).OfType<DmcManualConfig>().ToArray();

    private async Task<T> RunDmcManualAsync<T>(int? stationIndex, Func<DmcManualConfig, Task<T>> operation, CancellationToken ct)
    {
        await _dmcManualIo.WaitAsync(ct);
        try
        {
            var mapping = RequireDmcManualMapping(stationIndex);
            return await RunOnDebugStationAsync(stationIndex, () => Task.Run(() => operation(mapping), ct), ct);
        }
        finally { _dmcManualIo.Release(); }
    }

    private DmcManualConfig RequireDmcManualMapping(int? stationIndex)
    {
        if (IsRunning)
            throw new InvalidOperationException("Stop the automatic test before using DMC manual control.");
        if (ResolveManualHub(stationIndex) is not { Simulated: false })
            throw new InvalidOperationException("DMC manual control requires Hardware Mode.");
        if (stationIndex is not int index || _bench.Station(index)?.DmcManual is not { } mapping)
            throw new InvalidOperationException("No verified DMC manual mapping for this module.");
        return mapping;
    }

    /// <summary>解析手动调试目标对应的 DeviceHub（支持指定 DV 工位序号或单 DUT）。</summary>
    public DeviceHub? ResolveManualHub(int? stationIndex = null)
    {
        if (IsDv)
        {
            var idx = stationIndex ?? SelectedStation?.Index ?? 0;
            if (idx >= 0 && idx < Stations.Count)
                return StationHub(Stations[idx]);
        }
        return Hub;
    }

    private (IPowerSupply? Psu, ICurrentMeter? Meter) ResolveBenchInstruments(DeviceHub hub)
    {
        var psu = hub.PowerSupply ?? hub.SharedBench?.PowerSupply;
        var meter = hub.CurrentMeter ?? hub.SharedBench?.CurrentMeter;
        return (psu, meter);
    }

    private IRelayBoard? ResolveRelayBoard(out string hint)
    {
        var addr = (_bench.Power.RelayAddress ?? "").Trim();
        if (string.IsNullOrEmpty(addr))
        {
            hint = "Relay address (power.relayAddress) is not configured in bench.json";
            return null;
        }
        if (_hwRelays is null || !string.Equals(_hwRelaysAddr, addr, StringComparison.OrdinalIgnoreCase))
        {
            _hwRelays?.Dispose();
            _hwRelays = new CommandRelayBoard(_bench.Power);
            _hwRelaysAddr = addr;
        }
        hint = $"HW Relay {addr}";
        return _hwRelays;
    }

    /// <summary>生成针对选定工位的手动调试工程副本（非 DV 模式下亦按工位覆盖 ECU / Agent 地址）。</summary>
    public TestProject BuildManualProject(int? stationIndex = null)
    {
        var copy = Project.Clone();
        if (!IsDv && stationIndex is int idx && idx >= 0 && idx < copy.Stations.Count)
        {
            var st = copy.Stations[idx];
            if (!string.IsNullOrWhiteSpace(st.EcuIp)) copy.EcuIp = st.EcuIp;
            if (!string.IsNullOrWhiteSpace(st.AgentIp)) copy.AgentIp = st.AgentIp;
            if (st.AgentPort > 0) copy.AgentPort = st.AgentPort;
        }
        return copy;
    }

    public async Task<ManualOpResult> ManualConnectEcuResultAsync(int? stationIndex = null)
    {
        if (!CanDebugStation(stationIndex, out var reason)) return new(false, reason);
        if (SelectedProfile is not { } profile || ResolveManualHub(stationIndex) is not { } hub)
            return new(false, "Device connection is not ready.");
        try
        {
            var project = BuildManualProject(stationIndex);
            await RunOnDebugStationAsync(stationIndex, () => Task.Run(() => hub.ConnectEcuAsync(profile, project)));
            OnUi(() => SyncManualStationState(stationIndex));
            return new(true, $"ECU Connected: {hub.EcuEndpoint}");
        }
        catch (Exception e)
        {
            return new(false, "ECU connection failed: " + e.Message);
        }
    }

    public async Task<string> ManualConnectEcuAsync(int? stationIndex = null) =>
        (await ManualConnectEcuResultAsync(stationIndex)).Message;

    public async Task<ManualOpResult> ManualDisconnectEcuResultAsync(int? stationIndex = null, CancellationToken ct = default)
    {
        if (!CanDebugStation(stationIndex, out var reason)) return new(false, reason);
        if (ResolveManualHub(stationIndex) is not { } hub) return new(false, "Device connection is not ready.");
        try
        {
            await RunOnDebugStationAsync(stationIndex, () => Task.Run(hub.DisconnectEcuAsync, ct), ct).WaitAsync(ct);
            OnUi(() => SyncManualStationState(stationIndex));
            return new(true, "ECU Disconnected.");
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return new(false, "ECU disconnect failed: " + e.Message);
        }
    }

    public async Task<string> ManualDisconnectEcuAsync(int? stationIndex = null) =>
        (await ManualDisconnectEcuResultAsync(stationIndex)).Message;

    public async Task<ManualOpResult> ManualConnectAgentResultAsync(int? stationIndex = null)
    {
        if (!CanDebugStation(stationIndex, out var reason)) return new(false, reason);
        if (SelectedProfile is not { } profile || ResolveManualHub(stationIndex) is not { } hub)
            return new(false, "Device connection is not ready.");
        if (hub.Station is not null)
            return new(false, "Board Agent is not used in DV/PV multi-station mode; debug via DoIP/CAN.");
        try
        {
            var project = BuildManualProject(stationIndex);
            await RunOnDebugStationAsync(stationIndex, () => Task.Run(() => hub.ConnectAgentAsync(profile, project)));
            return new(true, $"Agent Connected: {hub.AgentEndpoint}");
        }
        catch (Exception e)
        {
            return new(false, "Agent connection failed: " + e.Message);
        }
    }

    public async Task<string> ManualConnectAgentAsync(int? stationIndex = null) =>
        (await ManualConnectAgentResultAsync(stationIndex)).Message;

    public async Task<ManualOpResult> ManualSetPowerResultAsync(double volts, bool outputOn, int? stationIndex = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (IsRunning) return new(false, "Test is running; stop the test before operating the power supply.");
        if (ResolveManualHub(stationIndex) is not { } hub) return new(false, "Device hub is not ready.");
        hub.ConfigureInstruments(Project.Instruments, Project.Tooling);
        var (psu, _) = ResolveBenchInstruments(hub);
        if (psu is null)
            return new(false, "Programmable power supply is not configured (configure and enable power address in Config / Project Settings).");

        try
        {
            if (outputOn)
            {
                await Task.Run(() => psu.SetVoltageAsync(volts, ct), ct);
                ct.ThrowIfCancellationRequested();
                await Task.Run(() => psu.SetOutputAsync(true, ct), ct);
            }
            else
            {
                await Task.Run(() => psu.SetOutputAsync(false, ct), ct);
            }
            return new(true, $"Power command sent: {(outputOn ? $"ON @ {volts:0.00} V" : "OFF")}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            return new(false, "Power operation failed: " + e.Message);
        }
    }

    public async Task<string> ManualSetPowerAsync(double volts, bool outputOn, int? stationIndex = null) =>
        (await ManualSetPowerResultAsync(volts, outputOn, stationIndex)).Message;

    public async Task<ManualOpResult> ManualSetRelayResultAsync(string line, bool on, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (IsRunning) return new(false, "Test is running; stop the test before operating relays.");
        var board = ResolveRelayBoard(out var hint);
        if (board is null) return new(false, $"Relay [{line}] is not ready ({hint})");
        try
        {
            await Task.Run(() => board.SetAsync(line, on, ct), ct);
            return new(true, $"Relay [{line}] -> {(on ? "Closed (ON)" : "Open (OFF)")} ({hint})");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            return new(false, $"Relay [{line}] operation failed: {e.Message}");
        }
    }

    public async Task<string> ManualSetRelayAsync(string line, bool on) =>
        (await ManualSetRelayResultAsync(line, on)).Message;

    internal void LogManualWarning(string message) => Info("WARN", message);

    internal void DisposeManualRelays()
    {
        _hwRelays?.Dispose();
        _hwRelays = null;
        _hwRelaysAddr = "";
    }

    public async Task<ManualTelemetrySnapshot> ManualMeasureTelemetryAsync(int? stationIndex = null)
    {
        var hub = ResolveManualHub(stationIndex);
        if (hub is null)
            return new(false, "", false, "", null, null, null, false, "Device is not initialized", "Device is not initialized");

        if (hub.PowerSupply is null && Project.Instruments.Enabled)
            hub.ConfigureInstruments(Project.Instruments, Project.Tooling);

        var (psu, meter) = ResolveBenchInstruments(hub);
        double? volt = null;
        double? currMa = null;
        double? tempC = null;
        var voltageNote = "";
        var notes = new List<string>();
        // 电压和电流同时读：电源掉线时会话要等满超时，不能让电流读数跟着晚几秒
        var voltageRead = psu is not null && !IsRunning ? Task.Run(() => psu.MeasureOutputVoltageAsync()) : null;

        if (meter is not null && !IsRunning)
        {
            try
            {
                if (meter is IChannelCurrentMeter chMeter && IsDv)
                {
                    var list = await Task.Run(() => chMeter.MeasureChannelsmAAsync());
                    var stIdx = stationIndex ?? SelectedStation?.Index ?? 0;
                    var boundCollector = _bench.Station(stIdx)?.CollectorChannel is int bc && bc >= 1
                        ? bc
                        : Project.Uts.GetStationBinding(stIdx)?.CollectorChannel ?? 0;
                    var baseChannel = boundCollector >= 1 && (boundCollector != stIdx + 1 || Project.Tooling.CollectorDutChannel == 0)
                        ? boundCollector - 1
                        : stIdx + Project.Tooling.CollectorDutChannel;
                    // 绑定的通道超出采集器范围时不能退到最后一路：那是别的工位或空通道的电流
                    if (baseChannel < 0 || baseChannel >= list.Count)
                        notes.Add($"Current input {baseChannel + 1} is out of range ({list.Count} collector inputs available). Check the station's collector channel binding.");
                    else if (double.IsNaN(list[baseChannel]))
                        notes.Add($"Current input {baseChannel + 1} returned an invalid marker. The sensor may be disconnected or the input disabled.");
                    else
                        currMa = list[baseChannel];
                }
                else
                {
                    currMa = await Task.Run(() => meter.MeasureCurrentmAAsync());
                }
            }
            catch (Exception e) { notes.Add($"Current read failed: {e.Message}"); }
        }

        if (voltageRead is not null)
        {
            try { volt = await voltageRead; }
            catch (Exception e) { voltageNote = $"Voltage read failed: {e.Message}"; }
        }

        if (hub.Uds is { IsConnected: true } && SelectedProfile is { } profile && !IsRunning)
        {
            try
            {
                var tData = await Task.Run(() => hub.Uds.ReadDidAsync(profile.TemperatureDid));
                var parsed = DidParsers.ParseTemperatures(tData, profile.Temperatures, profile.Diag.FloatBigEndian);
                if (parsed.FirstOrDefault() is { } firstTemp &&
                    double.TryParse(firstTemp.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedC))
                    tempC = parsedC;
            }
            catch { /* 非阻塞可选读数 */ }
        }

        return new ManualTelemetrySnapshot(
            hub.EcuConnected,
            hub.EcuEndpoint,
            hub.AgentConnected,
            hub.AgentEndpoint,
            volt,
            currMa,
            tempC,
            hub.Simulated,
            voltageNote,
            string.Join("; ", notes));
    }

    public bool IsManualEcuConnectedToTarget(int? stationIndex = null)
    {
        if (SelectedProfile is not { } profile || ResolveManualHub(stationIndex) is not { } hub)
            return false;
        return hub.IsConnectedTo(profile, BuildManualProject(stationIndex));
    }

    public async Task<ManualUdsResponse> ManualSendUdsAsync(string hexPayload, int? stationIndex = null)
    {
        if (!CanDebugStation(stationIndex, out var reason))
            return new(false, hexPayload, "", 0, reason);
        if (SelectedProfile is not { } profile || ResolveManualHub(stationIndex) is not { } hub)
            return new(false, hexPayload, "", 0, "Device connection is not ready.");

        byte[] req;
        try
        {
            req = UdsClient.ParseHex(hexPayload);
            if (req.Length == 0)
                return new(false, hexPayload, "", 0, "Hex command is empty; enter e.g. 22 F1 89 or 10 03");
        }
        catch (Exception e)
        {
            return new(false, hexPayload, "", 0, "Invalid hex format: " + e.Message);
        }

        var trace = new List<RawExchange>();
        try
        {
            var resp = await RunOnDebugStationAsync(stationIndex, async () =>
            {
                var project = BuildManualProject(stationIndex);
                if (!hub.IsConnectedTo(profile, project))
                {
                    await Task.Run(() => hub.ConnectEcuAsync(profile, project));
                    OnUi(() => SyncManualStationState(stationIndex));
                }
                return await Task.Run(() => hub.Uds!.RequestAsync(req, CancellationToken.None, trace));
            });
            var last = trace.LastOrDefault();
            return new(true, UdsClient.Hex(req), UdsClient.Hex(resp), last?.ElapsedMs ?? 0, "Positive Response");
        }
        catch (UdsNegativeResponseException nrc)
        {
            var last = trace.LastOrDefault();
            return new(false, UdsClient.Hex(req), last?.Response ?? $"7F {nrc.ServiceId:X2} {nrc.Nrc:X2}", last?.ElapsedMs ?? 0, nrc.Message);
        }
        catch (Exception e)
        {
            var last = trace.LastOrDefault();
            return new(false, UdsClient.Hex(req), last?.Response ?? "", last?.ElapsedMs ?? 0, e.Message);
        }
    }

    public Task<string> ManualSetTesterPresentAsync(bool enabled, int? stationIndex = null)
    {
        if (!CanDebugStation(stationIndex, out var reason)) return Task.FromResult(reason);
        var hub = ResolveManualHub(stationIndex);
        if (hub?.Uds is not { IsConnected: true })
            return Task.FromResult("ECU is not connected; connect ECU first.");
        if (enabled)
        {
            hub.Uds.StartTesterPresent();
            return Task.FromResult("TesterPresent (3E 80) periodic keep-alive started.");
        }
        hub.Uds.StopTesterPresent();
        return Task.FromResult("TesterPresent periodic keep-alive stopped.");
    }

    public async Task<string> ManualSendCanAsync(int channel, string idHex, string dataHex, CanFrameKind kind, int periodMs, int? stationIndex = null)
    {
        if (!CanDebugStation(stationIndex, out var reason)) return reason;
        if (SelectedProfile is not { } profile || ResolveManualHub(stationIndex) is not { } hub)
            return "Device connection is not ready.";

        try
        {
            var id = CanMessage.ParseId(idHex);
            var data = string.IsNullOrWhiteSpace(dataHex) ? Array.Empty<byte>() : ScriptFormat.ParseHex(dataHex);
            var frame = new CanFrame(
                id,
                data,
                Extended: id > 0x7FF,
                Fd: kind is CanFrameKind.CanFd or CanFrameKind.CanFdBrs,
                Brs: kind == CanFrameKind.CanFdBrs);

            return await RunOnDebugStationAsync(stationIndex, async () =>
            {
                var bus = await Task.Run(() => hub.RequireScriptCan(profile, Project));
                if (periodMs > 0)
                {
                    await Task.Run(() => bus.StartCyclic(channel, frame, periodMs));
                    return $"CAN{channel} cyclic send started ({periodMs} ms): {new CanMessage(id, frame.Extended, data)} [{kind}] ({bus.CyclicCount} active)";
                }
                await Task.Run(() => bus.Send(channel, frame));
                return $"CAN{channel} single frame sent: {new CanMessage(id, frame.Extended, data)} [{kind}]";
            });
        }
        catch (Exception e)
        {
            return "CAN transmit failed: " + e.Message;
        }
    }

    public string ManualStopCanCyclic(int channel = 0, int? stationIndex = null)
    {
        if (!CanDebugStation(stationIndex, out var reason)) return reason;
        var hub = ResolveManualHub(stationIndex);
        if (hub?.ScriptCan is null) return "No active manual cyclic CAN messages.";
        var count = hub.ScriptCan.StopCyclic(channel);
        return $"Stopped {count} cyclic CAN channels.";
    }

    private void SyncManualStationState(int? stationIndex)
    {
        if (!IsDv) return;
        var idx = stationIndex ?? SelectedStation?.Index ?? 0;
        if (idx >= 0 && idx < Stations.Count)
            SyncStationState(Stations[idx]);
    }
}
