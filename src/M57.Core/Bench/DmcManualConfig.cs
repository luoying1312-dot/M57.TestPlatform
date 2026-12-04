using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Ports;
using System.Runtime.ExceptionServices;
using System.Text.Json.Serialization;
using M57.Core.Comm.Instruments;

namespace M57.Core.Bench;

public sealed record DmcCanRelay(int Bus, int Channel);
public sealed record DmcPwmOutput(string Port, int ModuleId, int Channel);
public sealed record DmcRemoteRelayOp(string Name, string Port, int ModuleId, int Channel, bool High);

public sealed record DmcPowerStatus(bool OutputOn, double SetpointVolts, double MeasuredVolts, double MeasuredAmps)
{
    internal const double OffVoltageTolerance = 0.5;
    public bool IsVerifiedOff => !OutputOn && Math.Abs(MeasuredVolts) <= OffVoltageTolerance;
}

public sealed class DmcPowerRollbackException : AggregateException
{
    public Exception PrimaryError { get; }
    public Exception RollbackError { get; }
    public bool OutputVerifiedOff { get; }

    public DmcPowerRollbackException(Exception primaryError, Exception rollbackError, bool outputVerifiedOff)
        : base(
            outputVerifiedOff
                ? $"Manual power enable failed ({primaryError.Message}); current limit restore failed ({rollbackError.Message})"
                : $"Manual power enable failed ({primaryError.Message}); power-off verification failed ({rollbackError.Message})",
            primaryError,
            rollbackError)
    {
        PrimaryError = primaryError;
        RollbackError = rollbackError;
        OutputVerifiedOff = outputVerifiedOff;
    }
}

/// <summary>Verified DMC-DIO48 channel and shared supply mapping for manual debugging.</summary>
public sealed class DmcManualConfig
{
    public static readonly TimeSpan DefaultPowerRecoveryTimeout = TimeSpan.FromSeconds(12);
    internal TimeSpan PowerRecoveryTimeout { get; init; } = DefaultPowerRecoveryTimeout;
    public string Port { get; set; } = "";
    public int ModuleId { get; set; } = -1;
    public int Kl30Channel { get; set; }
    public int IgnitionChannel { get; set; }
    public string PowerAddress { get; set; } = "";
    public double MaxManualCurrentAmps { get; set; }
    // Populate：反序列化时往这些忽略大小写的字典里填，而不是换成区分大小写的新字典（见 PowerBenchConfig.Lines）
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, DmcCanRelay> CanRelays { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, int> NamedRelays { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, DmcPwmOutput> PwmOutputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<DmcRemoteRelayOp> RfSwitchLines { get; set; } = new();

    private static readonly ConcurrentDictionary<string, object> PortLocks = new(StringComparer.OrdinalIgnoreCase);
    private static object AcquirePortLock(string port) => PortLocks.GetOrAdd(port, _ => new object());

    /// <summary>
    /// IO 信号测试完成及进入休眠前的安全空闲状态：
    /// 关闭 AI 复用 (IO1/IO2)、A2B 切换、BUTTON_BOX 下拉与 KL30 上拉激励 (DOIP_ACT_IN/ECALLKEY_IN/ResSingle)，
    /// 并将低有效报警输入 (WLP_Alarm/BLP_Alarm) 置为悬空，避免影响 DUT 休眠。
    /// </summary>
    public static readonly (string Name, bool High)[] IdleSafeIoStates =
    [
        ("IO1", false), ("IO2", false), ("0-A2B1_1-A2B2", false),
        ("DOIP_ACT_IN", false), ("ECALLKEY_IN", false),
        ("ResSingle", false), ("BUTTON_BOX_IN_510R", false), ("BUTTON_BOX_IN_6.92K", false),
        ("WLP_Alarm", true), ("BLP_Alarm", true),
    ];

    /// <summary>判断测试分组是否会切换外部 IO/报警/A2B 继电器，测试完成后应自动关闭恢复安全空闲态。</summary>
    public static bool IsIoRelayTestGroup(string? group) =>
        !string.IsNullOrWhiteSpace(group) &&
        (group.Equals("IO", StringComparison.OrdinalIgnoreCase) ||
         group.Equals("AIRBAG", StringComparison.OrdinalIgnoreCase) ||
         group.Equals("A2B", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 脚本执行 Sleep-T 时不动作的信号，保持脚本此前设置的状态：
    /// ECALLKEY_IN（脚本 HornRlyCtrSw-T/F）与 ResSingle（脚本 Extern_TBox_Mute_IN-T/F）。
    /// 测试结束 / 循环清理仍按 <see cref="IdleSafeIoStates"/> 全部复位。
    /// </summary>
    public static readonly string[] SleepPreservedIoSignals = ["ECALLKEY_IN", "ResSingle"];

    /// <summary>将本工位已映射的 IO 测试继电器关闭/恢复到不影响休眠的安全空闲状态。</summary>
    public bool CloseIoRelaysToIdle(CancellationToken ct)
    {
        var ops = IdleSafeIoStates.Where(op => NamedRelays.ContainsKey(op.Name)).ToList();
        return ops.Count == 0 || OperateNamedRelays(ops, ct);
    }

    /// <summary>Sleep-T 用：与 <see cref="CloseIoRelaysToIdle(CancellationToken)"/> 相同，但跳过 <see cref="SleepPreservedIoSignals"/>。</summary>
    public bool CloseIoRelaysForSleep(CancellationToken ct)
    {
        var ops = SleepIdleOps();
        return ops.Count == 0 || OperateNamedRelays(ops, ct);
    }

    internal bool CloseIoRelaysForSleep(CancellationToken ct, Func<string> readOutputs, Func<string, string> sendCommand)
    {
        var ops = SleepIdleOps();
        return ops.Count == 0 || OperateNamedRelays(ops, ct, readOutputs, sendCommand);
    }

    private List<(string Name, bool High)> SleepIdleOps() =>
        IdleSafeIoStates
            .Where(op => NamedRelays.ContainsKey(op.Name) &&
                         !SleepPreservedIoSignals.Contains(op.Name, StringComparer.OrdinalIgnoreCase))
            .ToList();

    /// <summary>
    /// 尝试将本工位已映射的全部 PWM 输出归零（0 Hz / 0%），返回所有归零失败的通道与异常，不静默吞掉错误。
    /// 单通道失败不会中断其余通道的归零尝试。
    /// </summary>
    public IReadOnlyList<(string Channel, Exception Error)> TryStopPwmOutputs(CancellationToken ct) =>
        TryStopPwmOutputs(ct, SetPwmOutput);

    internal IReadOnlyList<(string Channel, Exception Error)> TryStopPwmOutputs(
        CancellationToken ct,
        Func<string, double, double, CancellationToken, string> setPwm)
    {
        var failures = new List<(string Channel, Exception Error)>();
        foreach (var name in PwmOutputs.Keys)
        {
            try { _ = setPwm(name, 0, 0, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { failures.Add((name, ex)); }
        }
        return failures;
    }

    /// <summary>
    /// 将本工位已映射的 PWM 输出全部归零（0 Hz / 0%），防止残留方波唤醒或干扰休眠电流。
    /// 任一通道归零失败时会先尽力完成其余通道归零，随后抛出包含全部失败通道明细的异常。
    /// </summary>
    public void StopPwmOutputs(CancellationToken ct) =>
        StopPwmOutputs(ct, SetPwmOutput);

    internal void StopPwmOutputs(
        CancellationToken ct,
        Func<string, double, double, CancellationToken, string> setPwm)
    {
        var failures = TryStopPwmOutputs(ct, setPwm);
        if (failures.Count == 0) return;
        var detail = string.Join("; ", failures.Select(f => $"{f.Channel}: {f.Error.Message}"));
        throw new InvalidOperationException(
            $"Failed to zero DMC PWM output(s): {detail}",
            failures.Count == 1 ? failures[0].Error : new AggregateException(failures.Select(f => f.Error)));
    }

    internal bool CloseIoRelaysToIdle(CancellationToken ct, Func<string> readOutputs, Func<string, string> sendCommand)
    {
        var ops = IdleSafeIoStates.Where(op => NamedRelays.ContainsKey(op.Name)).ToList();
        return ops.Count == 0 || OperateNamedRelays(ops, ct, readOutputs, sendCommand);
    }

    public (bool Kl30, bool Ignition) OperateRelays(string? signal, bool high, CancellationToken ct)
    {
        if (Kl30Channel is < 1 or > 48 || IgnitionChannel is < 1 or > 48 || Kl30Channel == IgnitionChannel)
            throw new InvalidOperationException("Invalid DMC manual relay mapping.");
        return UseRelayBoard(ct, (read, send) => OperateRelays(signal, high, ct, read, send));
    }

    internal (bool Kl30, bool Ignition) OperateRelays(string? signal, bool high, CancellationToken ct,
        Func<string> readOutputs, Func<string, string> sendCommand)
    {
        var outputs = readOutputs();
        void SetOutput(int channel, bool on) =>
            outputs = SetRelayOutput(channel, on, outputs, ct, readOutputs, sendCommand);

        switch (signal)
        {
            case null: break;
            case "KL30": SetOutput(Kl30Channel, high); break;
            case "IGON_CDCU": SetOutput(IgnitionChannel, high); break;
            case "RESET":
                SetOutput(IgnitionChannel, false);
                SetOutput(Kl30Channel, false);
                foreach (var ch in NamedRelays.Values.Concat(CanRelays.Values.Select(c => c.Channel)).Distinct())
                {
                    if (ch is >= 1 and <= 48 && ch != Kl30Channel && ch != IgnitionChannel)
                        SetOutput(ch, false);
                }
                break;
            default: throw new ArgumentException($"Unsupported DMC manual signal: {signal}", nameof(signal));
        }

        return (outputs[Kl30Channel - 1] == '1', outputs[IgnitionChannel - 1] == '1');
    }

    public bool OperateCanRelay(string name, bool? high, CancellationToken ct, Action<int, bool>? remember = null) =>
        UseRelayBoard(ct, (read, send) => OperateCanRelay(name, high, ct, read, send, remember));

    internal bool OperateCanRelay(string name, bool? high, CancellationToken ct,
        Func<string> readOutputs, Func<string, string> sendCommand, Action<int, bool>? remember = null)
    {
        if (!CanRelays.TryGetValue(name, out var route))
            throw new InvalidOperationException($"No verified {name} relay address for the selected module.");
        var channels = CanRelays.Values.Where(relay => relay.Bus == route.Bus).Select(relay => relay.Channel).ToArray();
        if (channels.Any(channel => channel is < 1 or > 48 || channel == Kl30Channel || channel == IgnitionChannel) ||
            channels.Distinct().Count() != channels.Length)
            throw new InvalidOperationException($"Invalid CAN{route.Bus} relay mapping.");

        var outputs = readOutputs();
        if (high is null)
            return outputs[route.Channel - 1] == '1' && channels.Count(channel => outputs[channel - 1] == '1') == 1;

        var active = channels.Count(channel => outputs[channel - 1] == '1');
        if (high.Value && active > 1)
            throw new InvalidOperationException($"Multiple CAN{route.Bus} relay outputs are ON. Check the selector state before transmitting.");
        if (high.Value)
        {
            // Open the old route before joining a different DUT bus to the tester channel.
            foreach (var channel in channels.Where(channel => channel != route.Channel && outputs[channel - 1] == '1'))
            {
                remember?.Invoke(channel, true);
                outputs = SetRelayOutput(channel, false, outputs, ct, readOutputs, sendCommand);
            }
        }
        remember?.Invoke(route.Channel, outputs[route.Channel - 1] == '1');
        outputs = SetRelayOutput(route.Channel, high.Value, outputs, ct, readOutputs, sendCommand);
        return outputs[route.Channel - 1] == '1';
    }

    public bool OperateNamedRelays(IReadOnlyList<(string Name, bool High)> ops, CancellationToken ct) =>
        UseRelayBoard(ct, (read, send) => OperateNamedRelays(ops, ct, read, send));

    internal bool OperateNamedRelays(IReadOnlyList<(string Name, bool High)> ops, CancellationToken ct,
        Func<string> readOutputs, Func<string, string> sendCommand)
    {
        if (ops.Count == 0) throw new ArgumentException("At least one relay operation is required.", nameof(ops));
        var resolved = new List<(int Channel, bool High)>(ops.Count);
        foreach (var (name, high) in ops)
        {
            if (!NamedRelays.TryGetValue(name, out var channel))
                throw new InvalidOperationException($"No verified {name} DMC relay address for the selected module.");
            if (channel is < 1 or > 48 || channel == Kl30Channel || channel == IgnitionChannel)
                throw new InvalidOperationException($"Invalid DMC relay channel {channel} for {name}.");
            resolved.Add((channel, high));
        }

        var outputs = readOutputs();
        foreach (var (channel, high) in resolved)
            outputs = SetRelayOutput(channel, high, outputs, ct, readOutputs, sendCommand);
        return outputs[resolved[^1].Channel - 1] == '1';
    }

    public int OperateRfSwitch(CancellationToken ct)
    {
        if (RfSwitchLines.Count == 0)
            throw new InvalidOperationException("No verified RF SP6T switch mapping for the selected module.");
        var count = 0;
        foreach (var group in RfSwitchLines.GroupBy(op => (Port: op.Port.ToUpperInvariant(), op.ModuleId)))
        {
            var (port, moduleId) = group.Key;
            if (string.IsNullOrWhiteSpace(port) || moduleId is < 0 or > 15)
                throw new InvalidOperationException($"Invalid RF SP6T DMC mapping: {port}/ID{moduleId}.");
            ct.ThrowIfCancellationRequested();
            lock (AcquirePortLock(port))
            {
                ct.ThrowIfCancellationRequested();
                using var serial = new SerialPort(port, 115200, Parity.None, 8, StopBits.One)
                {
                    ReadTimeout = 800,
                    WriteTimeout = 800,
                    NewLine = "!"
                };
                serial.Open();
                serial.DiscardInBuffer();
                count += OperateRemoteRelayGroup(moduleId, group.ToList(), ct,
                    () => ReadRelayOutputs(serial, moduleId),
                    command =>
                    {
                        serial.Write(command + "#");
                        return serial.ReadLine();
                    });
            }
        }
        return count;
    }

    internal static int OperateRemoteRelayGroup(int moduleId, IReadOnlyList<DmcRemoteRelayOp> ops, CancellationToken ct,
        Func<string> readOutputs, Func<string, string> sendCommand)
    {
        var outputs = readOutputs();
        foreach (var op in ops)
        {
            ct.ThrowIfCancellationRequested();
            if (op.Channel is < 1 or > 48)
                throw new InvalidOperationException($"Invalid DMC channel {op.Channel} for '{op.Name}'.");
            if (outputs[op.Channel - 1] == (op.High ? '1' : '0')) continue;
            var command = FormattableString.Invariant($"M{moduleId:X}DOC{op.Channel:D2}S{(op.High ? 1 : 0)}");
            var reply = sendCommand(command);
            if (reply != command + ",OK")
                throw new InvalidOperationException($"DMC {op.Port}/ID{moduleId} channel {op.Channel} ({op.Name}) rejected command: {reply}!");
            outputs = readOutputs();
            if (outputs[op.Channel - 1] != (op.High ? '1' : '0'))
                throw new InvalidOperationException($"DMC {op.Port}/ID{moduleId} channel {op.Channel} ({op.Name}) readback mismatch.");
        }
        return ops.Count;
    }

    public void RestoreCanRelays(IReadOnlyDictionary<int, bool> original, CancellationToken ct) =>
        UseRelayBoard(ct, (read, send) =>
        {
            var outputs = read();
            foreach (var (channel, on) in original.OrderBy(pair => pair.Value))
                outputs = SetRelayOutput(channel, on, outputs, ct, read, send);
            return true;
        });

    private string SetRelayOutput(int channel, bool on, string outputs, CancellationToken ct,
        Func<string> readOutputs, Func<string, string> sendCommand)
    {
        ct.ThrowIfCancellationRequested();
        if (outputs[channel - 1] == (on ? '1' : '0')) return outputs;
        var command = FormattableString.Invariant($"M{ModuleId:X}DOC{channel:D2}S{(on ? 1 : 0)}");
        var reply = sendCommand(command);
        if (reply != command + ",OK")
            throw new InvalidOperationException($"DMC channel {channel} rejected the command: {reply}!");
        outputs = readOutputs();
        if (outputs[channel - 1] != (on ? '1' : '0'))
            throw new InvalidOperationException($"DMC channel {channel} readback did not match the command.");
        return outputs;
    }

    public string SetPwmOutput(string name, double frequencyHz, double dutyPercent, CancellationToken ct)
    {
        if (!PwmOutputs.TryGetValue(name, out var route))
        {
            if (PwmOutputs.Count == 1 && (string.IsNullOrWhiteSpace(name) || string.Equals(name, "PWM_Out", StringComparison.OrdinalIgnoreCase)))
                route = PwmOutputs.Values.First();
            else
                throw new InvalidOperationException($"No verified DMC PWM mapping for '{name}'.");
        }
        if (string.IsNullOrWhiteSpace(route.Port) || route.ModuleId is < 0 or > 15 || route.Channel is < 1 or > 48)
            throw new InvalidOperationException($"Invalid DMC PWM mapping for '{name}': {route.Port}/ID{route.ModuleId}/CH{route.Channel}.");
        if (!double.IsFinite(frequencyHz) || frequencyHz < 0 || frequencyHz > 59999)
            throw new ArgumentOutOfRangeException(nameof(frequencyHz), frequencyHz, "PWM frequency must be a finite value between 0 and 59999 Hz.");
        if (!double.IsFinite(dutyPercent) || dutyPercent < 0 || dutyPercent > 100)
            throw new ArgumentOutOfRangeException(nameof(dutyPercent), dutyPercent, "PWM duty cycle must be a finite value between 0 and 100%.");
        ct.ThrowIfCancellationRequested();
        var freq = Math.Clamp((int)Math.Round(frequencyHz, MidpointRounding.AwayFromZero), 0, 59999);
        var duty = Math.Clamp((int)Math.Round(dutyPercent, MidpointRounding.AwayFromZero), 0, 100);
        var command = FormattableString.Invariant($"M{route.ModuleId:X}POC{route.Channel:D2}F{freq:D5}D{duty:D3}");
        lock (AcquirePortLock(route.Port))
        {
            ct.ThrowIfCancellationRequested();
            using var serial = new SerialPort(route.Port, 115200, Parity.None, 8, StopBits.One)
            {
                ReadTimeout = 800,
                WriteTimeout = 800,
                NewLine = "!"
            };
            serial.Open();
            serial.DiscardInBuffer();
            serial.Write(command + "#");
            var reply = serial.ReadLine().Trim();
            if (!reply.StartsWith(command, StringComparison.OrdinalIgnoreCase) ||
                !reply.EndsWith(",OK", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"DMC PWM module rejected '{command}': {reply}!");
            return reply + "!";
        }
    }

    private T UseRelayBoard<T>(CancellationToken ct, Func<Func<string>, Func<string, string>, T> action)
    {
        if (ModuleId is < 0 or > 15 || string.IsNullOrWhiteSpace(Port))
            throw new InvalidOperationException("Invalid DMC manual bench mapping.");
        ct.ThrowIfCancellationRequested();
        lock (AcquirePortLock(Port))
        {
            ct.ThrowIfCancellationRequested();
            using var serial = CreateDmcPort();
            serial.Open();
            serial.DiscardInBuffer();
            return action(() => ReadRelayOutputs(serial, ModuleId), command =>
            {
                serial.Write(command + "#");
                return serial.ReadLine();
            });
        }
    }

    public async Task<DmcPowerStatus> ReadPowerAsync(CancellationToken ct)
    {
        using var power = OpenPower();
        await VerifyIdentityAsync(power, ct).ConfigureAwait(false);
        return await ReadPowerAsync(power, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 轻量级实时遥测读取：仅查询 OUTP?、MEAS:VOLT?、MEAS:CURR?（若未提供缓存设定值再查 VOLT?），
    /// 跳过周期刷新的 *IDN?，降低 USB-TMC 总线通信频次并避免与手动上下电争抢。
    /// </summary>
    public async Task<DmcPowerStatus> ReadLivePowerAsync(double? cachedSetpointVolts, CancellationToken ct)
    {
        using var power = OpenPower();
        var outputOn = await ReadOutputOnAsync(power, ct).ConfigureAwait(false);
        var setpoint = cachedSetpointVolts is double v && double.IsFinite(v)
            ? v
            : await ReadNumberAsync(power, "VOLT?", ct).ConfigureAwait(false);
        var measuredVolts = await ReadNumberAsync(power, "MEAS:VOLT?", ct).ConfigureAwait(false);
        var measuredAmps = await ReadNumberAsync(power, "MEAS:CURR?", ct).ConfigureAwait(false);
        return new(outputOn, setpoint, measuredVolts, measuredAmps);
    }

    public void ValidateManualPower(double volts, double limitAmps, IReadOnlyList<DmcManualConfig>? stations = null)
    {
        if (!double.IsFinite(volts) || volts is < 0.01 or > 32)
            throw new InvalidOperationException("Configure a manual voltage from 0.01 V through 32 V.");

        // A station without a more specific limit uses the existing shared-supply ceiling.
        var ceiling = MaxManualCurrentAmps == 0 && stations is not null
            ? stations.Where(s => HasSameSupply(s) && double.IsFinite(s.MaxManualCurrentAmps) && s.MaxManualCurrentAmps >= 0.01)
                      .Select(s => s.MaxManualCurrentAmps).DefaultIfEmpty(0).Min()
            : MaxManualCurrentAmps;
        if (!double.IsFinite(ceiling) || ceiling < 0.01)
            throw new InvalidOperationException("No approved manual current ceiling for the mapped power supply.");
        if (!double.IsFinite(limitAmps) || limitAmps < 0.01 || limitAmps > ceiling)
            throw new InvalidOperationException($"Configure a manual current limit from 0.01 A through {ceiling:0.##} A.");
    }

    private bool HasSameSupply(DmcManualConfig station) =>
        string.Equals(station.PowerAddress, PowerAddress, StringComparison.OrdinalIgnoreCase);

    public async Task<DmcPowerStatus> EnablePowerAsync(double volts, double limitAmps, int settleMs, double voltageTolerance,
        IReadOnlyList<DmcManualConfig> stations, Action<double> reservePower, CancellationToken ct)
    {
        ValidateManualPower(volts, limitAmps, stations);
        ValidateVerificationSettings(settleMs, voltageTolerance);
        var targetLimit = Math.Round(limitAmps, 2, MidpointRounding.ToZero);
        var targetVoltage = Math.Round(volts, 2, MidpointRounding.AwayFromZero);
        using var power = OpenPower();
        return await EnablePowerAsync(power, targetVoltage, targetLimit, settleMs, voltageTolerance, reservePower, ct)
            .ConfigureAwait(false);
    }

    internal async Task<DmcPowerStatus> EnablePowerAsync(IScpiSession power, double targetVoltage, double targetLimit,
        int settleMs, double voltageTolerance, Action<double> reservePower, CancellationToken ct)
    {
        await VerifyUnpoweredAsync(power, ct).ConfigureAwait(false);
        await VerifyPowerSetpointAsync(power, targetVoltage, ct).ConfigureAwait(false);
        var originalLimit = await ReadNumberAsync(power, "CURR?", ct).ConfigureAwait(false);
        await RequireOutputOffAsync(power, ct).ConfigureAwait(false);
        reservePower(originalLimit);
        try
        {
            await WriteCurrentLimitAsync(power, targetLimit, ct).ConfigureAwait(false);
            await EnableOutputAsync(power, targetVoltage, settleMs, voltageTolerance, ct).ConfigureAwait(false);
            var status = await ReadPowerAsync(power, ct).ConfigureAwait(false);
            if (!status.OutputOn)
                throw new IOException("IT6726C output stopped before the final power readback.");
            if (Math.Round(status.SetpointVolts, 2, MidpointRounding.AwayFromZero) != targetVoltage ||
                Math.Abs(status.MeasuredVolts - targetVoltage) > voltageTolerance)
                throw new IOException($"IT6726C final readback was {status.SetpointVolts:0.##} V setpoint and {status.MeasuredVolts:0.##} V measured, expected {targetVoltage:0.##} V within {voltageTolerance:0.##} V.");
            return status;
        }
        catch (Exception primary)
        {
            var outputVerifiedOff = false;
            using var rollbackCts = new CancellationTokenSource(PowerRecoveryTimeout);
            try
            {
                await ShutdownAndRestoreLimitAsync(power, originalLimit, rollbackCts.Token,
                    () => outputVerifiedOff = true).ConfigureAwait(false);
            }
            catch (Exception rollbackEx)
            {
                throw new DmcPowerRollbackException(primary, rollbackEx, outputVerifiedOff);
            }
            ExceptionDispatchInfo.Capture(primary).Throw();
            throw;
        }
    }

    private static void ValidateVerificationSettings(int settleMs, double tolerance)
    {
        if (!double.IsFinite(tolerance) || tolerance < 0 || settleMs < 0)
            throw new InvalidOperationException("Invalid power output verification settings.");
    }

    private static async Task VerifyPowerSetpointAsync(IScpiSession power, double targetVoltage, CancellationToken ct)
    {
        var setpoint = await ReadNumberAsync(power, "VOLT?", ct).ConfigureAwait(false);
        var protection = await ReadNumberAsync(power, "VOLT:PROT?", ct).ConfigureAwait(false);
        if ((await power.QueryAsync("VOLT:PROT:STAT?", ct).ConfigureAwait(false)).Trim() != "1" ||
            Math.Round(setpoint, 2, MidpointRounding.AwayFromZero) != targetVoltage || setpoint > protection)
            throw new InvalidOperationException("The voltage setpoint must match the manual configuration and be within the enabled overvoltage protection limit.");
    }

    private static async Task EnableOutputAsync(IScpiSession power, double targetVoltage, int settleMs, double tolerance, CancellationToken ct)
    {
        await power.WriteAsync("OUTP ON", ct).ConfigureAwait(false);
        if (settleMs > 0) await Task.Delay(settleMs, ct).ConfigureAwait(false);
        if (!await ReadOutputOnAsync(power, ct).ConfigureAwait(false))
            throw new IOException("IT6726C did not confirm output ON.");
        var volts = await ReadNumberAsync(power, "MEAS:VOLT?", ct).ConfigureAwait(false);
        if (!double.IsFinite(volts) || Math.Abs(volts - targetVoltage) > tolerance)
            throw new IOException($"IT6726C measured {volts:0.##} V after enabling output, expected {targetVoltage:0.##} V.");
    }

    public async Task<DmcPowerStatus> DisablePowerAsync(double? restoreLimit, CancellationToken ct)
    {
        using var power = OpenPower();
        return await DisablePowerAsync(power, restoreLimit, ct).ConfigureAwait(false);
    }

    internal async Task<DmcPowerStatus> DisablePowerAsync(IScpiSession power, double? restoreLimit, CancellationToken ct)
    {
        // 断电收尾不可被已触发的外部取消令牌阻断，且必须使用独立有界超时防止无限阻塞。
        using var shutdownCts = CreateBoundedShutdownCts(ct);
        await VerifyIdentityAsync(power, shutdownCts.Token).ConfigureAwait(false);
        await ShutdownAndRestoreLimitAsync(power, restoreLimit, shutdownCts.Token).ConfigureAwait(false);
        return await ReadPowerAsync(power, shutdownCts.Token).ConfigureAwait(false);
    }

    private CancellationTokenSource CreateBoundedShutdownCts(CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return new CancellationTokenSource(PowerRecoveryTimeout);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(PowerRecoveryTimeout);
        return linked;
    }

    private static async Task ShutdownAndRestoreLimitAsync(
        IScpiSession power, double? restoreLimit, CancellationToken ct, Action? onOutputVerifiedOff = null)
    {
        // Send OFF even when the last readback is stale or an ON command failed partway.
        await power.WriteAsync("OUTP OFF", ct).ConfigureAwait(false);
        await WaitForOutputOffAsync(power, ct).ConfigureAwait(false);
        onOutputVerifiedOff?.Invoke();
        // 仅在确认输出已断开且电压归零后再恢复原限流，避免仍可能输出时盲目提高限流。
        if (restoreLimit is double previous)
            await WriteCurrentLimitAsync(power, previous, ct).ConfigureAwait(false);
    }

    private static async Task WaitForOutputOffAsync(IScpiSession power, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (!await ReadOutputOnAsync(power, ct).ConfigureAwait(false) &&
                Math.Abs(await ReadNumberAsync(power, "MEAS:VOLT?", ct).ConfigureAwait(false)) <= DmcPowerStatus.OffVoltageTolerance)
                return;
            if (attempt < 7)
                await Task.Delay(200, ct).ConfigureAwait(false);
        }
        throw new IOException("IT6726C output has not been verified OFF at near-zero voltage.");
    }

    private SerialPort CreateDmcPort() => new(Port, 115200, Parity.None, 8, StopBits.One)
    {
        ReadTimeout = 800,
        WriteTimeout = 800,
        NewLine = "!"
    };

    private static string ReadRelayOutputs(SerialPort port, int module)
    {
        var prefix = FormattableString.Invariant($"M{module:X}DORALLS");
        port.Write(prefix + "?");
        var reply = port.ReadLine();
        if (!reply.StartsWith(prefix, StringComparison.Ordinal) ||
            reply.Length != prefix.Length + 48 || reply[prefix.Length..].Any(bit => bit is not ('0' or '1')))
            throw new InvalidOperationException($"Invalid DMC output readback: {reply}!");
        return reply[prefix.Length..];
    }

    private IScpiSession OpenPower() => string.IsNullOrWhiteSpace(PowerAddress)
        ? throw new InvalidOperationException("The DMC power address is not configured.")
        : ScpiSessions.CreateResolved(PowerAddress);

    private static async Task<DmcPowerStatus> ReadPowerAsync(IScpiSession power, CancellationToken ct)
    {
        return new(await ReadOutputOnAsync(power, ct).ConfigureAwait(false),
            await ReadNumberAsync(power, "VOLT?", ct).ConfigureAwait(false),
            await ReadNumberAsync(power, "MEAS:VOLT?", ct).ConfigureAwait(false),
            await ReadNumberAsync(power, "MEAS:CURR?", ct).ConfigureAwait(false));
    }

    private static async Task<bool> ReadOutputOnAsync(IScpiSession power, CancellationToken ct) =>
        (await power.QueryAsync("OUTP?", ct).ConfigureAwait(false)).Trim() switch
        {
            "0" => false,
            "1" => true,
            var reply => throw new InvalidDataException($"Invalid IT6726C output state: {reply}")
        };

    private static async Task<double> ReadNumberAsync(IScpiSession power, string query, CancellationToken ct)
    {
        var reply = await power.QueryAsync(query, ct).ConfigureAwait(false);
        if (!double.TryParse(reply, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new InvalidDataException($"Invalid IT6726C readback for {query}: {reply}");
        return value;
    }

    private static async Task WriteCurrentLimitAsync(IScpiSession power, double limit, CancellationToken ct)
    {
        await power.WriteAsync(FormattableString.Invariant($"CURR {limit:0.##}"), ct).ConfigureAwait(false);
        var actual = await ReadNumberAsync(power, "CURR?", ct).ConfigureAwait(false);
        if (Math.Round(actual, 2) != Math.Round(limit, 2))
            throw new InvalidDataException($"IT6726C current limit readback {actual} A does not match {limit} A.");
    }

    public async Task<double> SetPowerVoltageAsync(double volts, CancellationToken ct)
    {
        if (!double.IsFinite(volts) || volts is < 0 or > 32)
            throw new ArgumentOutOfRangeException(nameof(volts), "IT6726C setpoint must be between 0 V and 32 V.");
        ct.ThrowIfCancellationRequested();
        using var power = OpenPower();
        await VerifyUnpoweredAsync(power, ct).ConfigureAwait(false);
        var setpoint = Math.Round(volts, 2, MidpointRounding.AwayFromZero);
        await power.WriteAsync(FormattableString.Invariant($"VOLT {setpoint:0.##}"), ct).ConfigureAwait(false);
        var reply = await power.QueryAsync("VOLT?", ct).ConfigureAwait(false);
        await RequireOutputOffAsync(power, ct).ConfigureAwait(false);
        if (!double.TryParse(reply, NumberStyles.Float, CultureInfo.InvariantCulture, out var actual) ||
            !double.IsFinite(actual) || Math.Round(actual, 2, MidpointRounding.AwayFromZero) != setpoint)
            throw new InvalidDataException($"IT6726C setpoint readback '{reply}' does not match {setpoint} V.");
        return actual;
    }

    public async Task<DmcPowerStatus> SetActivePowerVoltageAsync(double volts, int settleMs, double tolerance, CancellationToken ct)
    {
        using var power = OpenPower();
        return await SetActivePowerVoltageAsync(power, volts, settleMs, tolerance, ct).ConfigureAwait(false);
    }

    internal static async Task<DmcPowerStatus> SetActivePowerVoltageAsync(IScpiSession power, double volts,
        int settleMs, double tolerance, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!double.IsFinite(volts) || volts is < 0.01 or > 32)
            throw new ArgumentOutOfRangeException(nameof(volts), "IT6726C active setpoint must be between 0.01 V and 32 V.");
        ValidateVerificationSettings(settleMs, tolerance);
        var target = Math.Round(volts, 2, MidpointRounding.AwayFromZero);
        await VerifyIdentityAsync(power, ct).ConfigureAwait(false);
        if (!await ReadOutputOnAsync(power, ct).ConfigureAwait(false))
            throw new InvalidOperationException("IT6726C output must be ON. Click Manual Start first.");
        var protection = await ReadNumberAsync(power, "VOLT:PROT?", ct).ConfigureAwait(false);
        if ((await power.QueryAsync("VOLT:PROT:STAT?", ct).ConfigureAwait(false)).Trim() != "1" || target > protection)
            throw new InvalidOperationException($"IT6726C requires active overvoltage protection and a setpoint no higher than {protection:0.##} V.");

        await power.WriteAsync(FormattableString.Invariant($"VOLT {target:0.##}"), ct).ConfigureAwait(false);
        var actual = await ReadNumberAsync(power, "VOLT?", ct).ConfigureAwait(false);
        if (Math.Round(actual, 2, MidpointRounding.AwayFromZero) != target)
            throw new IOException($"IT6726C read back a {actual:0.##} V setpoint, expected {target:0.##} V.");

        if (settleMs > 0) await Task.Delay(settleMs, ct).ConfigureAwait(false);
        DmcPowerStatus status;
        var retries = 5;
        do
        {
            status = await ReadPowerAsync(power, ct).ConfigureAwait(false);
            if (!status.OutputOn)
                throw new IOException("IT6726C output stopped during the voltage adjustment.");
            if (Math.Round(status.SetpointVolts, 2, MidpointRounding.AwayFromZero) != target)
                throw new IOException($"IT6726C setpoint changed to {status.SetpointVolts:0.##} V during the adjustment.");
            if (Math.Abs(status.MeasuredVolts - target) <= tolerance)
                return status;
            if (retries > 0) await Task.Delay(200, ct).ConfigureAwait(false);
        } while (retries-- > 0);

        throw new IOException($"IT6726C measured {status.MeasuredVolts:0.##} V, outside the {target:0.##} V ± {tolerance:0.##} V tolerance.");
    }

    private static async Task VerifyUnpoweredAsync(IScpiSession power, CancellationToken ct)
    {
        await VerifyIdentityAsync(power, ct).ConfigureAwait(false);
        await RequireOutputOffAsync(power, ct).ConfigureAwait(false);
        if (Math.Abs(await ReadNumberAsync(power, "MEAS:VOLT?", ct).ConfigureAwait(false)) > DmcPowerStatus.OffVoltageTolerance)
            throw new InvalidOperationException("DMC manual control requires measured bench voltage within 0.5 V of zero.");
    }

    private static async Task VerifyIdentityAsync(IScpiSession power, CancellationToken ct)
    {
        var identity = (await power.QueryAsync("*IDN?", ct).ConfigureAwait(false)).Split(',');
        if (identity.Length < 2 || !identity[0].Trim().Equals("ITECH Electronics", StringComparison.OrdinalIgnoreCase) ||
            !identity[1].Trim().Equals("IT6726C", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("DMC manual control requires the verified ITECH IT6726C supply.");

    }

    private static async Task RequireOutputOffAsync(IScpiSession power, CancellationToken ct)
    {
        if ((await power.QueryAsync("OUTP?", ct).ConfigureAwait(false)).Trim() != "0")
            throw new InvalidOperationException("DMC manual control requires the bench power output OFF.");
    }
}
