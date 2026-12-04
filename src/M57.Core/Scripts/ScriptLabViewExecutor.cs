using System.Collections.Concurrent;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using M57.Core.Comm.Can;
using M57.Core.Comm.Fengke;
using M57.Core.Comm.Rsu;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

/// <summary>
/// script.labview：执行 LabVIEW UTS 扩展步骤（RSU 机箱 / ADO / Relay / PWM / 电流 / 电压 / DMM / LXI_AI / LVDS / 以太网 / TSN / SSH / 丰柯 LIN / Empty）。
/// 在实机模式下调用对应硬件通信与原生 SDK，在仿真模式或未接设备时自动进行闭环状态仿真并按工作簿上下限判定。
/// </summary>
public sealed partial class ScriptLabViewExecutor : ITestExecutor
{
    public string Key => ScriptFormat.LabViewExecutor;

    public static double ParsePowerVoltage(string command)
    {
        if (!double.TryParse(command, NumberStyles.Float, CultureInfo.InvariantCulture, out var volts) ||
            !double.IsFinite(volts) || volts < 0)
            throw new FormatException($"Power requires a finite nonnegative voltage in V. Found '{command}'.");
        return volts;
    }

    [GeneratedRegex(@"^Current_([NQ])(\d?)$", RegexOptions.IgnoreCase)] private static partial Regex CurrentRegex();
    [GeneratedRegex(@"^SSH(\d+)_(Init|W|Stop)$", RegexOptions.IgnoreCase)] private static partial Regex SshRegex();
    [GeneratedRegex(@"^(?:LIN(\d)|(\d+)LIN)$", RegexOptions.IgnoreCase)] private static partial Regex LinRegex();
    [GeneratedRegex(@"^(?:Lvds)?(Open|Play|Stop|Close)(\d?)$", RegexOptions.IgnoreCase)] private static partial Regex LvdsActionRegex();
    [GeneratedRegex(@"^Lvds(?:Dis)?Connect(?:\[(\d+)\]|_(\d+))$", RegexOptions.IgnoreCase)] private static partial Regex LegacyLvdsRouteRegex();
    [GeneratedRegex(@"^[^\[\]]+\[([0-2])_([0-2])\]$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyLvdsChannelRegex();
    [GeneratedRegex(@"^(?<label>[^\[\]]+)\[(?<card>[0-2])_(?<ch>[0-2])_(?<interval>\d+)_(?<sx>\d+)_(?<ex>\d+)_(?<sy>\d+)_(?<ey>\d+)_(?<stat>[0-9A-Fa-f]+)_(?<ign>[0-9A-Fa-f]+)_(?<thr>\d+)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyLvdsStartCompRegex();
    [GeneratedRegex(@"\b\d{1,3}(?:\.\d{1,3}){3}\b")] private static partial Regex IpRegex();

    internal sealed record LegacyLvdsStartCompSpec(
        string Label, int CardIndex, int Channel, int IntervalMs,
        uint StartX, uint EndX, uint StartY, uint EndY,
        uint StatisticsPixelRgb, uint IgnoredPixelRgb, uint ErrorPixelThreshold);

    internal static (int CardIndex, int Channel) ParseLegacyLvdsStop(string command)
    {
        var route = LegacyLvdsChannelRegex().Match(command);
        if (!route.Success)
            throw new FormatException($"Invalid LVDS channel command '{command}'. Expected label[cardIndex_channelIndex].");
        return (int.Parse(route.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(route.Groups[2].Value, CultureInfo.InvariantCulture) + 1);
    }

    internal static LegacyLvdsStartCompSpec ParseLegacyLvdsStartComp(string command)
    {
        var m = LegacyLvdsStartCompRegex().Match(command.Trim());
        if (!m.Success)
            throw new FormatException($"Invalid LVDS start compare command '{command}'. Expected label[card_ch_interval_sx_ex_sy_ey_statRgb_ignRgb_thr].");
        return new LegacyLvdsStartCompSpec(
            Label: m.Groups["label"].Value.Trim(),
            CardIndex: int.Parse(m.Groups["card"].Value, CultureInfo.InvariantCulture),
            Channel: int.Parse(m.Groups["ch"].Value, CultureInfo.InvariantCulture) + 1,
            IntervalMs: int.Parse(m.Groups["interval"].Value, CultureInfo.InvariantCulture),
            StartX: uint.Parse(m.Groups["sx"].Value, CultureInfo.InvariantCulture),
            EndX: uint.Parse(m.Groups["ex"].Value, CultureInfo.InvariantCulture),
            StartY: uint.Parse(m.Groups["sy"].Value, CultureInfo.InvariantCulture),
            EndY: uint.Parse(m.Groups["ey"].Value, CultureInfo.InvariantCulture),
            StatisticsPixelRgb: uint.Parse(m.Groups["stat"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            IgnoredPixelRgb: uint.Parse(m.Groups["ign"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            ErrorPixelThreshold: uint.Parse(m.Groups["thr"].Value, CultureInfo.InvariantCulture));
    }

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        if (!ctx.Simulated && item.Params.GetBool("synthetic_data", false))
            throw new TestSetupException($"Not executable in hardware mode: {item.Params.GetString("synthetic_reason", "uses synthetic placeholder data")}");

        var p = item.Params;
        var lvType = p.GetString("lv_type").Trim();
        var command = p.GetString("lv_command").Trim();
        var minText = p.GetString("lv_min").Trim();
        var maxText = p.GetString("lv_max").Trim();
        var unit = p.GetString("lv_unit").Trim();
        if (lvType.Equals("CameraPara", StringComparison.OrdinalIgnoreCase))
        {
            await LegacyCameraTiming.Parse(command).ExecuteAsync(ctx, item, result, ct).ConfigureAwait(false);
            return;
        }
        if (lvType.Equals("LF", StringComparison.OrdinalIgnoreCase) && command.Equals("LF", StringComparison.OrdinalIgnoreCase))
        {
            await RigolDsg815LfStep.ExecuteAsync(ctx, item, result, ct).ConfigureAwait(false);
            return;
        }
        if (lvType.Equals("RF_OFF", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("AM", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("FM", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("FM_F", StringComparison.OrdinalIgnoreCase))
        {
            await RigolDsg815LfStep.ExecuteRfModeAsync(lvType, command, ctx, item, result, ct).ConfigureAwait(false);
            return;
        }
        if (lvType.Equals("UDS_Int", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.Hub.Bench?.FindStationNode(Bench.BenchConfig.LegacyDcanNode, ctx.StationIndex) is not { IsUsable: true })
                throw new TestSetupException("DCAN(U) is not configured for this station.");
            if (!ctx.Simulated)
                _ = ctx.Hub.RequireNodeUds(Bench.BenchConfig.LegacyDcanNode, ctx.Profile, ctx.Project);
            result.Status = TestStatus.Pass;
            result.Message = "DCAN(U) initialized";
            return;
        }
        if (lvType.Equals("Power", StringComparison.OrdinalIgnoreCase))
        {
            var volts = ParsePowerVoltage(command);
            var power = ctx.Hub.PowerSupply;
            if (power is null && ctx.Hub.SharedBench is { PowerSupply: { } sharedPower })
            {
                using var _ = await ctx.Hub.SharedBench.AcquireSharedPowerLockAsync(ctx.StationIndex, ct).ConfigureAwait(false);
                await sharedPower.SetVoltageAsync(volts, ct).ConfigureAwait(false);
                if (!ctx.Simulated && item.Params.GetString("src_sheet") is "BUB_Sleep_8V" or "BUB_Sleep_N")
                    await Task.Delay(500, ct).ConfigureAwait(false);
                result.Measurements.Add(Measurement.Number("Voltage setpoint", volts, "V", null, null, true));
                result.JudgeFromMeasurements();
                return;
            }
            if (power is null)
                throw new TestSetupException("Configure a programmable power supply to set its voltage.");
            await power.SetVoltageAsync(volts, ct).ConfigureAwait(false);
            if (!ctx.Simulated && item.Params.GetString("src_sheet") is "BUB_Sleep_8V" or "BUB_Sleep_N")
                await Task.Delay(500, ct).ConfigureAwait(false);
            result.Measurements.Add(Measurement.Number("Voltage setpoint", volts, "V", null, null, true));
            result.JudgeFromMeasurements();
            return;
        }

        if (Cmw100Step.IsType(lvType))
        {
            await Cmw100Step.Parse(lvType, command, minText, maxText, unit)
                .ExecuteAsync(item, result, ctx, ct).ConfigureAwait(false);
            return;
        }

        double? min = double.TryParse(minText, NumberStyles.Float, CultureInfo.InvariantCulture, out var lo) ? lo : null;
        double? max = double.TryParse(maxText, NumberStyles.Float, CultureInfo.InvariantCulture, out var hi) ? hi : null;
        var violate = ctx.Hub.SimulateFailure?.Invoke(item) == true;

        if (lvType.StartsWith("Empty", StringComparison.OrdinalIgnoreCase))
        {
            result.Measurements.Add(Measurement.Text(lvType, "Flushed / Idle", null, true));
            result.Status = TestStatus.Pass;
            result.Message = $"{lvType} completed";
            return;
        }

        if (lvType.Equals("TestStop", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Hub.ScriptCan?.StopCyclic(0);
            ctx.Hub.CloseScriptLin();
            result.Measurements.Add(Measurement.Text("TestStop", "Stopped", null, true));
            result.Status = TestStatus.Pass;
            result.Message = "Test sequence stopped cleanly";
            return;
        }

        if (lvType.Equals("A2B", StringComparison.OrdinalIgnoreCase))
        {
            await ExecuteA2bAsync(command, minText, maxText, unit, violate, result, ctx, ct).ConfigureAwait(false);
            return;
        }

        if (lvType.Equals("ADO", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("Relay", StringComparison.OrdinalIgnoreCase))
        {
            if (!ctx.Simulated &&
                ctx.Hub.Bench?.Station(ctx.StationIndex)?.DmcManual is { } dmc &&
                !string.IsNullOrWhiteSpace(dmc.Port) && dmc.ModuleId >= 0)
            {
                var upperCmd = command.ToUpperInvariant();
                if (upperCmd == "SLEEP-T")
                {
                    SetStationSleepQuiet(ctx.StationIndex, true);
                    // HornRlyCtrSw (ECALLKEY_IN) / Extern_TBox_Mute_IN (ResSingle) 保持脚本设定，Sleep-T 不动作
                    dmc.CloseIoRelaysForSleep(ct);
                    Exception? pwmError = null;
                    try { dmc.StopPwmOutputs(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        pwmError = ex;
                        ctx.Error(item.Id, ex.Message);
                    }
                    ctx.Hub.CloseScriptLin();
                    try
                    {
                        _ = dmc.OperateRelays("IGON_CDCU", false, ct);
                    }
                    catch (Exception relayEx) when (pwmError is not null && !(relayEx is OperationCanceledException && ct.IsCancellationRequested))
                    {
                        throw new InvalidOperationException($"{pwmError.Message}; IGON_CDCU off also failed: {relayEx.Message}",
                            new AggregateException(pwmError, relayEx));
                    }
                    if (pwmError is not null) throw pwmError;
                    await Task.Delay(150, ct).ConfigureAwait(false);
                    result.Measurements.Add(Measurement.Text(command, "IGON OFF", null, true));
                    result.JudgeFromMeasurements("IGON OFF");
                    return;
                }
                if (upperCmd == "RF-T" && dmc.RfSwitchLines.Count > 0)
                {
                    var switched = dmc.OperateRfSwitch(ct);
                    await Task.Delay(100, ct).ConfigureAwait(false);
                    result.Measurements.Add(Measurement.Text(command, $"SP6T ({switched} lines)", null, true));
                    result.JudgeFromMeasurements($"RF SP6T switch verified ({switched} lines)");
                    return;
                }
                if (upperCmd.Length > 2 && upperCmd[^2] == '-' && upperCmd[^1] is 'T' or 'F' &&
                    dmc.CanRelays.ContainsKey(upperCmd[..^2]))
                {
                    var relay = upperCmd[..^2];
                    var high = upperCmd[^1] == 'T';
                    var readback = dmc.OperateCanRelay(relay, high, ct);
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    result.Measurements.Add(Measurement.Text(command, readback ? "ON" : "OFF", null, true));
                    result.JudgeFromMeasurements($"CAN relay readback: {(readback ? "ON" : "OFF")}");
                    return;
                }
                var (dmcSig, dmcHigh) = upperCmd switch
                {
                    "KL30-T" => ("KL30", true),
                    "KL30-F" => ("KL30", false),
                    "IGON_CDCU-T" => ("IGON_CDCU", true),
                    "IGON_CDCU-F" => ("IGON_CDCU", false),
                    _ => ("", false)
                };
                if (dmcSig.Length > 0)
                {
                    if (dmcHigh) SetStationSleepQuiet(ctx.StationIndex, false);
                    var outputs = dmc.OperateRelays(dmcSig, dmcHigh, ct);
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    var active = dmcSig == "KL30" ? outputs.Kl30 : outputs.Ignition;
                    result.Measurements.Add(Measurement.Text(command, active ? "ON" : "OFF", null, true));
                    result.JudgeFromMeasurements($"{dmcSig} {(active ? "ON" : "OFF")}");
                    return;
                }
                (string Name, bool High)[]? namedOps = upperCmd switch
                {
                    "BLP_ALARM-T" or "BLP-ALARM-T" => [("BLP_Alarm", true)],
                    "BLP_ALARM-F" or "BLP-ALARM-F" => [("BLP_Alarm", false)],
                    "WLP_ALARM-T" => [("WLP_Alarm", true)],
                    "WLP_ALARM-F" => [("WLP_Alarm", false)],
                    "DOIP_ACT_IN-T" => [("DOIP_ACT_IN", true)],
                    "DOIP_ACT_IN-F" => [("DOIP_ACT_IN", false)],
                    "ECALLKEY_IN-T" or "HORNRLYCTRSW-T" => [("ECALLKEY_IN", true)],
                    "ECALLKEY_IN-F" or "HORNRLYCTRSW-F" => [("ECALLKEY_IN", false)],
                    "EXTERN_TBOX_MUTE_IN-T" => [("ResSingle", true)],
                    "EXTERN_TBOX_MUTE_IN-F" => [("ResSingle", false)],
                    "A2B1-T" => [("0-A2B1_1-A2B2", false)],
                    "A2B2-T" => [("0-A2B1_1-A2B2", true)],
                    "BUTTON_BOX_IN1-T" => [("BUTTON_BOX_IN_510R", false), ("BUTTON_BOX_IN_6.92K", false)],
                    "BUTTON_BOX_IN2-T" => [("BUTTON_BOX_IN_510R", true), ("BUTTON_BOX_IN_6.92K", false)],
                    "BUTTON_BOX_IN3-T" => [("BUTTON_BOX_IN_510R", false), ("BUTTON_BOX_IN_6.92K", true)],
                    "AI1-T" => [("IO1", false), ("IO2", false)],
                    "AI2-T" => [("IO1", true), ("IO2", false)],
                    "AI3-T" => [("IO1", true), ("IO2", true)],
                    _ => null
                };
                if (namedOps is not null)
                {
                    var readback = dmc.OperateNamedRelays(namedOps, ct);
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    result.Measurements.Add(Measurement.Text(command, readback ? "ON" : "OFF", null, true));
                    result.JudgeFromMeasurements($"{command} {(readback ? "ON" : "OFF")}");
                    return;
                }
            }
            if (!ctx.Simulated && ctx.Hub.Rsu.Simulated)
                throw new TestSetupException($"{lvType} requires RSU hardware to be enabled in bench configuration (rsu.enabled is false)");
            var status = await ctx.Hub.Rsu.ExecuteNamedSwitchAsync(command, ResolveStationSlotIndex(ctx), ct).ConfigureAwait(false);
            result.Measurements.Add(Measurement.Text($"{lvType} {command}", status, null, true));
            result.JudgeFromMeasurements(status);
            return;
        }

        if (lvType.Equals("PWM", StringComparison.OrdinalIgnoreCase))
        {
            await ExecutePwmAsync(command, min, max, violate, result, ctx, ct).ConfigureAwait(false);
            return;
        }

        if (lvType.Equals("RTC", StringComparison.OrdinalIgnoreCase))
        {
            double delta;
            if (ctx.Simulated)
            {
                delta = ComputeSimValue(min, max, 2.0, violate);
            }
            else
            {
                var samples = ctx.Hub.ConsumeRtcSamples();
                if (samples.Length < 2)
                    throw new TestSetupException("RTC_Result requires two preceding RTC_TIME_ReS readings.");
                delta = samples[^1] - samples[0];
                if (delta < 0) delta += 3600.0;
            }
            result.Measurements.Add(Measurement.Number(command.Length > 0 ? command : lvType, delta, unit.Length > 0 ? unit : "S", min, max));
            result.JudgeFromMeasurements();
            return;
        }

        var curMatch = CurrentRegex().Match(lvType);
        if (curMatch.Success)
        {
            await ExecuteCurrentAsync(curMatch, command, min, max, unit, violate, result, ctx, ct).ConfigureAwait(false);
            return;
        }

        if (lvType.Equals("Voltage", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("DMM_DC", StringComparison.OrdinalIgnoreCase))
        {
            await ExecuteVoltageAsync(lvType, command, min, max, unit, violate, result, ctx, ct).ConfigureAwait(false);
            return;
        }

        if (lvType.Equals("DMM_AC", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("LXI_AI", StringComparison.OrdinalIgnoreCase))
        {
            await ExecuteAnalogAudioAsync(lvType, command, p["ai_judges"] as JsonArray, min, max, unit, violate, result, ctx, ct).ConfigureAwait(false);
            return;
        }

        if (lvType.StartsWith("Lvds", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("Display", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("SavePicture", StringComparison.OrdinalIgnoreCase))
        {
            await ExecuteLvdsAsync(lvType, command, p["ai_judges"] as JsonArray, minText, maxText, unit,
                Math.Max(1, p.GetInt("retry_count", 1)), Math.Max(0, p.GetInt("retry_delay_ms", 0)),
                violate, result, ctx, ct).ConfigureAwait(false);
            return;
        }

        var linMatch = LinRegex().Match(lvType);
        if (linMatch.Success)
        {
            ExecuteLin(linMatch, command, minText, p.GetString("lin_frame"), violate, result, ctx, ct);
            return;
        }
        if (lvType.Equals("LINClose", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Hub.CloseScriptLin();
            result.Status = TestStatus.Pass;
            result.Message = "Script LIN channels released";
            return;
        }

        var sshMatch = SshRegex().Match(lvType);
        if (sshMatch.Success)
        {
            ExecuteSsh(sshMatch, command, result, ctx);
            return;
        }

        if (lvType.StartsWith("Eth", StringComparison.OrdinalIgnoreCase) ||
            lvType.StartsWith("Ethernet", StringComparison.OrdinalIgnoreCase) ||
            lvType.StartsWith("TSN", StringComparison.OrdinalIgnoreCase) ||
            lvType.StartsWith("PyT", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("Stop_Py", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("TX_iperf", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("PcieLog", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("BMC", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("DSSAD", StringComparison.OrdinalIgnoreCase) ||
            lvType.StartsWith("iperf", StringComparison.OrdinalIgnoreCase))
        {
            await ExecuteEthernetOrSwitchAsync(lvType, command, p.GetString("tsn_cmd"), min, max, unit, violate, result, ctx, ct).ConfigureAwait(false);
            return;
        }

        throw new TestSetupException($"Unsupported LabVIEW step Type '{lvType}' (command '{command}')");
    }

    internal static int ResolveStationSlotIndex(TestContext ctx)
    {
        var benchSlot = ctx.Hub.Bench?.Station(ctx.StationIndex)?.RsuSlot ?? 0;
        var utsSlot = benchSlot >= 1
            ? benchSlot
            : ctx.Project.Uts.GetStationBinding(ctx.StationIndex)?.RsuSlot ?? 0;
        return utsSlot >= 1 ? utsSlot - 1 : ctx.StationIndex;
    }

    internal static string ResolveSwitchPortAddress(TestContext ctx)
    {
        var bound = ctx.Hub.Bench?.Station(ctx.StationIndex)?.SwitchPortAddress?.Trim() ?? "";
        if (bound.Contains('/', StringComparison.Ordinal))
            return bound;

        var utsBound = ctx.Project.Uts.GetStationBinding(ctx.StationIndex)?.SwitchPortAddress?.Trim() ?? "";
        if (utsBound.Contains('/', StringComparison.Ordinal))
            return utsBound;

        var slot = ResolveStationSlotIndex(ctx) + 1;
        var baseIp = string.IsNullOrWhiteSpace(ctx.Project.Uts.Eth1SwitchIp)
            ? ctx.Project.Tooling.SwitchAddress
            : ctx.Project.Uts.Eth1SwitchIp.Trim().TrimEnd('/');
        return baseIp.Contains('/', StringComparison.Ordinal) ? baseIp : $"{baseIp}/{slot}";
    }

    private static string ResolveSwitchIp(TestContext ctx)
    {
        var sw = ResolveSwitchPortAddress(ctx);
        var slash = sw.IndexOf('/');
        return slash > 0 ? sw[..slash].Trim() : ctx.Project.Uts.Eth1SwitchIp;
    }

    private static double ComputeSimValue(double? min, double? max, double nominal, bool violate)
    {
        if (violate && (min is not null || max is not null))
            return max is not null ? max.Value + Math.Max(1.0, Math.Abs(max.Value) * 0.25) : min!.Value - Math.Max(1.0, Math.Abs(min.Value) * 0.25);
        return ClampOrMid(nominal, min, max);
    }

    private static double ClampOrMid(double nominal, double? min, double? max)
    {
        if (min is not null && max is not null)
            return nominal >= min.Value && nominal <= max.Value ? nominal : (min.Value + max.Value) / 2.0;
        if (min is not null) return Math.Max(nominal, min.Value);
        if (max is not null) return Math.Min(nominal, max.Value);
        return nominal;
    }
}
