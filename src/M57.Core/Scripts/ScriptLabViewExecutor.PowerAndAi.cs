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

public sealed partial class ScriptLabViewExecutor
{
    private static async Task ExecutePwmAsync(string command, double? min, double? max, bool violate, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var parts = command.Split('|', StringSplitOptions.TrimEntries);
        var freq = parts.Length > 0 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 200.0;
        var duty = parts.Length > 1 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 50.0;

        if (!ctx.Simulated &&
            ctx.Hub.Bench?.Station(ctx.StationIndex)?.DmcManual is { PwmOutputs.Count: > 0 } dmc)
        {
            var reply = dmc.SetPwmOutput("PWM_Out", freq, duty, ct);
            await Task.Delay(100, ct).ConfigureAwait(false);
            result.Measurements.Add(Measurement.Text("PWM", $"{Math.Round(freq, MidpointRounding.AwayFromZero):0}Hz / {Math.Round(duty, MidpointRounding.AwayFromZero):0}%", null, true));
            result.JudgeFromMeasurements($"DMC PWM {reply}");
            return;
        }

        if (!ctx.Simulated && ctx.Hub.Rsu.Simulated)
            throw new TestSetupException("PWM requires RSU hardware to be enabled in bench configuration (rsu.enabled is false)");
        byte pwmoPos, pwmiPos;
        if (ctx.Simulated)
        {
            pwmoPos = ctx.Hub.Rsu.CardPositions.GetValueOrDefault("PWMO45-1", (byte)5);
            pwmiPos = ctx.Hub.Rsu.CardPositions.GetValueOrDefault("PWMI45-1", (byte)4);
        }
        else
        {
            if (!ctx.Hub.Rsu.CardPositions.TryGetValue("PWMO45-1", out pwmoPos) ||
                !ctx.Hub.Rsu.CardPositions.TryGetValue("PWMI45-1", out pwmiPos))
                throw new TestSetupException("PWM requires PWMO45-1 and PWMI45-1 card positions in RSU configuration");
        }
        var ch = (byte)(ResolveStationSlotIndex(ctx) + 1);
        var measured = await SetAndReadPwmAsync(ctx.Hub.Rsu, pwmoPos, pwmiPos, ch, freq, duty, ct).ConfigureAwait(false);
        var measuredFreq = ctx.Simulated && violate ? freq * 2.0 : measured.FrequencyHz;
        result.Measurements.Add(Measurement.Number("PWM Frequency", measuredFreq, "Hz", min ?? freq * 0.9, max ?? freq * 1.1));
        var (dutyMin, dutyMax) = PwmDutyLimits(duty);
        result.Measurements.Add(Measurement.Number("PWM Duty", measured.DutyPercent, "%", dutyMin, dutyMax));
        result.JudgeFromMeasurements($"PWM {freq:0.#}Hz / {duty:0.#}%");
    }

    /// <summary>回读占空比允许偏离设定值的百分点数。</summary>
    internal const double PwmDutyTolerancePoints = 5.0;

    /// <summary>
    /// 回读占空比的判定范围：设定值 ±5 个百分点（50% 时相当于 ±10%，和频率默认的 ±10% 一致），限制在 0~100 内。
    /// 行里的 Min/Max 只用于频率。设定值先按输出时的方式限制到 0~100。
    /// </summary>
    internal static (double Min, double Max) PwmDutyLimits(double commandedDuty)
    {
        var target = Math.Clamp(commandedDuty, 0, 100);
        return (Math.Max(0, target - PwmDutyTolerancePoints), Math.Min(100, target + PwmDutyTolerancePoints));
    }

    /// <summary>
    /// 设置 PWMO45 输出后回读 PWMI45。实机上先等 <see cref="PwmSettleMs"/>：PWMI45 回读的是它最近测到的周期，
    /// 刚改完设置就读可能拿到上一个设置的占空比，按设定值判定时会误判 FAIL。
    /// </summary>
    internal static async Task<PwmMeasurement> SetAndReadPwmAsync(LxiRsuClient rsu, byte pwmoPos, byte pwmiPos, byte channel,
        double frequencyHz, double dutyPercent, CancellationToken ct)
    {
        await rsu.SetPwmOutputAsync(pwmoPos, channel, frequencyHz, dutyPercent, enable: true, ct).ConfigureAwait(false);
        if (!rsu.Simulated) await Task.Delay(PwmSettleMs(frequencyHz), ct).ConfigureAwait(false);
        return await rsu.ReadPwmInputAsync(pwmiPos, channel, ct).ConfigureAwait(false);
    }

    /// <summary>改完 PWM 输出到回读之间的等待：至少 100 ms（和 DMC 路径一致），低频时至少 3 个周期，最长 3 s。</summary>
    internal static int PwmSettleMs(double frequencyHz) =>
        double.IsFinite(frequencyHz) && frequencyHz > 0 ? (int)Math.Clamp(Math.Ceiling(3000.0 / frequencyHz), 100, 3000) : 100;

    private static async Task ExecuteCurrentAsync(Match m, string command, double? min, double? max, string unit, bool violate, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var isQuiescent = m.Groups[1].Value.Equals("Q", StringComparison.OrdinalIgnoreCase);
        var subIdx = m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var n) ? n : 0;

        if (!ctx.Simulated && ctx.Hub.Rsu.Simulated)
        {
            var station = ctx.Hub.Bench?.Station(ctx.StationIndex);
            if (station?.LegacyLxiAi.TryGetValue("DC", out var dcProfile) == true)
            {
                var channels = LxiAiNativeClient.AcquireChannels(dcProfile);
                var alias = isQuiescent ? "S_Current" : "W_Current";
                var chIdx = Array.FindIndex(dcProfile.Aliases, a => a.Equals(alias, StringComparison.OrdinalIgnoreCase));
                if (chIdx < 0) chIdx = isQuiescent ? 0 : 1;
                if (chIdx >= channels.Length)
                    throw new TestSetupException($"{m.Value} channel index {chIdx} exceeds LXI_AI DC channels ({channels.Length}).");
                var rawVoltage = LxiAiNativeClient.ComputeDc(channels[chIdx]);
                var currentVal = rawVoltage * 10.0;
                var lbl = string.IsNullOrEmpty(command) ? m.Value : command;
                var resolvedUnit = unit.Length > 0 ? unit : (isQuiescent ? "mA" : "A");
                var detail = isQuiescent ? $"S_Current raw={rawVoltage:0.####} V" : $"W_Current raw={rawVoltage:0.####} V";
                result.Measurements.Add(Measurement.Number(lbl, currentVal, resolvedUnit, min, max, format: isQuiescent ? "0.###" : "0.##"));
                if (isQuiescent)
                {
                    result.Measurements.Add(Measurement.Number("S_Current_Raw", rawVoltage, "V", null, null, judge: false, format: "0.####"));
                    var wIdx = Array.FindIndex(dcProfile.Aliases, a => a.Equals("W_Current", StringComparison.OrdinalIgnoreCase));
                    if (wIdx >= 0 && wIdx < channels.Length)
                        result.Measurements.Add(Measurement.Number("W_Current_Raw", LxiAiNativeClient.ComputeDc(channels[wIdx]), "V", null, null, judge: false, format: "0.####"));
                    if (station.DmcManual is { } dmcDiag)
                    {
                        try
                        {
                            var pwr = await dmcDiag.ReadLivePowerAsync(null, ct).ConfigureAwait(false);
                            detail += $", PSU={pwr.MeasuredVolts:0.##}V/{pwr.MeasuredAmps * 1000.0:0.#}mA";
                            result.Measurements.Add(Measurement.Number("PSU_Voltage_Diag", pwr.MeasuredVolts, "V", null, null, judge: false, format: "0.###"));
                            result.Measurements.Add(Measurement.Number("PSU_Current_Diag", pwr.MeasuredAmps * 1000.0, "mA", null, null, judge: false, format: "0.#"));
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch { }
                    }
                }
                result.JudgeFromMeasurements(detail);
                return;
            }
            if (!isQuiescent && station?.DmcManual is { } dmcPower)
            {
                var status = await dmcPower.ReadPowerAsync(ct).ConfigureAwait(false);
                var lbl = string.IsNullOrEmpty(command) ? m.Value : command;
                result.Measurements.Add(Measurement.Number(lbl, status.MeasuredAmps, unit.Length > 0 ? unit : "A", min, max, format: "0.###"));
                result.JudgeFromMeasurements();
                return;
            }
            throw new TestSetupException($"{m.Value} requires RSU hardware to be enabled in bench configuration (rsu.enabled is false)");
        }
        var swTag = $"{(isQuiescent ? "Current_Q" : "Current_N")}{(subIdx > 0 ? subIdx.ToString() : "")}_T";
        if (!ctx.Simulated)
            await ctx.Hub.Rsu.ExecuteNamedSwitchAsync(swTag, ResolveStationSlotIndex(ctx), ct).ConfigureAwait(false);

        double value;
        if (!ctx.Simulated)
        {
            if (ctx.Hub.CurrentMeter is not null)
                value = await ctx.Hub.CurrentMeter.MeasureCurrentmAAsync(ct).ConfigureAwait(false) / 1000.0;
            else if (ctx.Hub.PowerSupply is not null)
                value = await ctx.Hub.PowerSupply.MeasureOutputCurrentAmpsAsync(ct).ConfigureAwait(false) ?? throw new TestSetupException("Power supply returned no current reading");
            else
                throw new TestSetupException($"No current measurement instrument (CurrentMeter or PowerSupply) is configured for hardware {m.Value}");
        }
        else
        {
            value = ComputeSimValue(min, max, isQuiescent ? 0.0001 : 2.15, violate);
        }

        var label = string.IsNullOrEmpty(command) ? m.Value : command;
        result.Measurements.Add(Measurement.Number(label, value, unit.Length > 0 ? unit : "A", min, max, format: isQuiescent ? "0.######" : "0.###"));
        result.JudgeFromMeasurements();
    }

    private static async Task ExecuteVoltageAsync(string lvType, string command, double? min, double? max, string unit, bool violate, TestResult result, TestContext ctx, CancellationToken ct)
    {
        if (!ctx.Simulated && ctx.Hub.Rsu.Simulated)
            throw new TestSetupException($"{lvType} requires RSU hardware to be enabled in bench configuration (rsu.enabled is false)");
        if (!ctx.Simulated)
            await ctx.Hub.Rsu.ExecuteNamedSwitchAsync(command.Length > 0 ? command : lvType, ResolveStationSlotIndex(ctx), ct).ConfigureAwait(false);
        double value;
        if (!ctx.Simulated)
        {
            if (!ctx.Hub.Rsu.CardPositions.TryGetValue("AI45-1", out var aiPos))
                throw new TestSetupException($"{lvType} requires AI45-1 card position in RSU configuration");
            value = await ctx.Hub.Rsu.ReadAiVoltageAsync(aiPos, (byte)(ResolveStationSlotIndex(ctx) + 1), ct).ConfigureAwait(false);
        }
        else
        {
            var simV = ctx.Hub.SimEcu?.SupplyVoltage ?? 13.8;
            if (simV <= 0 && min is > 1) simV = ComputeSimValue(min, max, 13.8, violate: false);
            value = violate ? (max is not null ? max.Value + 5.0 : 0.0) : ClampOrMid(simV, min, max);
        }
        var label = command.Length > 0 ? command : lvType;
        result.Measurements.Add(Measurement.Number(label, value, unit.Length > 0 ? unit : "V", min, max));
        result.JudgeFromMeasurements();
    }

    private static async Task ExecuteAnalogAudioAsync(string lvType, string command, JsonArray? aiJudges, double? min, double? max, string unit, bool violate, TestResult result, TestContext ctx, CancellationToken ct)
    {
        if (!ctx.Simulated)
        {
            var profiles = ctx.Hub.Bench?.Station(ctx.StationIndex)?.LegacyLxiAi;
            if (profiles is null || profiles.Count == 0)
                throw new TestSetupException($"{lvType} requires LXI_AIConfig in the station hardware configuration.");

            var isDc = command.StartsWith("DC_", StringComparison.OrdinalIgnoreCase);
            var isUsbVolt = command.StartsWith("USB_", StringComparison.OrdinalIgnoreCase);
            var isPps = command.StartsWith("PPS", StringComparison.OrdinalIgnoreCase);
            var profileKey = (isDc || isUsbVolt) ? "DC" : isPps ? "PPS" : "Speak";
            if (!profiles.TryGetValue(profileKey, out var profile))
                throw new TestSetupException($"{lvType} '{command}' has no '{profileKey}' LXI_AI profile configured.");

            if (isPps)
            {
                var (periodUs, dutyPct) = LxiAiNativeClient.AcquirePps(profile);
                if (periodUs <= 0)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    (periodUs, dutyPct) = LxiAiNativeClient.AcquirePps(profile);
                }
                if (aiJudges is { Count: > 0 })
                {
                    foreach (var node in aiJudges)
                    {
                        if (node is not JsonObject j) continue;
                        var sig = j.GetString("signal", command);
                        var factor = j.GetDouble("factor", 1);
                        var offset = j.GetDouble("offset", 0);
                        var minParts = j.GetString("min").Split('|', StringSplitOptions.TrimEntries);
                        var maxParts = j.GetString("max").Split('|', StringSplitOptions.TrimEntries);
                        var unitParts = j.GetString("unit").Split('|', StringSplitOptions.TrimEntries);
                        var metricNames = sig.Contains('|') ? sig[(sig.IndexOf('|') + 1)..].Split('|', StringSplitOptions.TrimEntries) : ["T", "DUTY"];
                        var baseName = sig.Contains('|') ? sig[..sig.IndexOf('|')] : sig;
                        for (var mIdx = 0; mIdx < metricNames.Length; mIdx++)
                        {
                            var metric = metricNames[mIdx].ToUpperInvariant();
                            var rawVal = metric == "DUTY" ? dutyPct : periodUs;
                            var val = rawVal * factor + offset;
                            double? mMin = mIdx < minParts.Length && double.TryParse(minParts[mIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out var lo) ? lo : min;
                            double? mMax = mIdx < maxParts.Length && double.TryParse(maxParts[mIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out var hi) ? hi : max;
                            var mUnit = mIdx < unitParts.Length && unitParts[mIdx].Length > 0 ? unitParts[mIdx] : (metric == "DUTY" ? "%" : "uS");
                            result.Measurements.Add(Measurement.Number($"{baseName}_{metric}", val, mUnit, mMin, mMax, format: "0.###"));
                        }
                    }
                }
                else
                {
                    result.Measurements.Add(Measurement.Number("PPS_T", periodUs, "uS", min, max, format: "0.###"));
                    result.Measurements.Add(Measurement.Number("PPS_DUTY", dutyPct, "%", 49, 50, format: "0.###"));
                }
                result.JudgeFromMeasurements();
                return;
            }

            var channels = LxiAiNativeClient.AcquireChannels(profile);
            var dcOffset = isDc
                ? Math.Max(0, Array.FindIndex(profile.Aliases, a => a.Equals("DC1", StringComparison.OrdinalIgnoreCase)))
                : isUsbVolt
                    ? Math.Max(0, Array.FindIndex(profile.Aliases, a => a.Equals("DC7", StringComparison.OrdinalIgnoreCase)))
                    : 0;

            if (aiJudges is { Count: > 0 })
            {
                foreach (var node in aiJudges)
                {
                    if (node is not JsonObject j) continue;
                    var sig = j.GetString("signal", command);
                    var aiIdx = j.GetInt("ai_index", 0) + dcOffset;
                    if (aiIdx < 0 || aiIdx >= channels.Length)
                        throw new TestSetupException($"{lvType} signal '{sig}' references channel index {aiIdx}, but only {channels.Length} channels were acquired.");

                    var factor = j.GetDouble("factor", 1);
                    var offset = j.GetDouble("offset", 0);
                    var minParts = j.GetString("min").Split('|', StringSplitOptions.TrimEntries);
                    var maxParts = j.GetString("max").Split('|', StringSplitOptions.TrimEntries);
                    var unitParts = j.GetString("unit").Split('|', StringSplitOptions.TrimEntries);

                    if (isDc || isUsbVolt)
                    {
                        var val = LxiAiNativeClient.ComputeDc(channels[aiIdx]) * factor + offset;
                        double? jMin = double.TryParse(minParts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lo) ? lo : min;
                        double? jMax = double.TryParse(maxParts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var hi) ? hi : max;
                        var jUnit = unitParts[0].Length > 0 ? unitParts[0] : (unit.Length > 0 ? unit : "V");
                        result.Measurements.Add(Measurement.Number(sig, val, jUnit, jMin, jMax, format: "0.###"));
                    }
                    else
                    {
                        var (freqHz, rms, sinadDb, thdPct) = LxiAiNativeClient.AnalyzeAudio(channels[aiIdx], profile.RateHz);
                        var metricNames = sig.Contains('|') ? sig[(sig.IndexOf('|') + 1)..].Split('|', StringSplitOptions.TrimEntries) : ["RMS"];
                        var baseName = sig.Contains('|') ? sig[..sig.IndexOf('|')] : sig;
                        for (var mIdx = 0; mIdx < metricNames.Length; mIdx++)
                        {
                            var metric = metricNames[mIdx].ToUpperInvariant();
                            var rawVal = metric switch
                            {
                                "F" => freqHz,
                                "RMS" => rms,
                                "SINAD" => sinadDb,
                                "THD" => thdPct,
                                _ => rms
                            };
                            var val = rawVal * factor + offset;
                            double? mMin = mIdx < minParts.Length && double.TryParse(minParts[mIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out var lo) ? lo : min;
                            double? mMax = mIdx < maxParts.Length && double.TryParse(maxParts[mIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out var hi) ? hi : max;
                            var mUnit = mIdx < unitParts.Length && unitParts[mIdx].Length > 0 ? unitParts[mIdx] : unit;
                            result.Measurements.Add(Measurement.Number($"{baseName}_{metricNames[mIdx]}", val, mUnit, mMin, mMax, format: "0.###"));
                        }
                    }
                }
                result.JudgeFromMeasurements();
                return;
            }

            var fallbackVal = isDc ? LxiAiNativeClient.ComputeDc(channels[dcOffset]) : LxiAiNativeClient.ComputeRms(channels[0]);
            result.Measurements.Add(Measurement.Number(command.Length > 0 ? command : lvType, fallbackVal, unit.Length > 0 ? unit : (isDc ? "V" : "Vrms"), min, max, format: "0.####"));
            result.JudgeFromMeasurements();
            return;
        }

        if (aiJudges is { Count: > 0 })
        {
            foreach (var node in aiJudges)
            {
                if (node is not JsonObject j) continue;
                var sig = j.GetString("signal", command);
                var jMin = double.TryParse(j.GetString("min"), NumberStyles.Float, CultureInfo.InvariantCulture, out var lo) ? lo : min;
                var jMax = double.TryParse(j.GetString("max"), NumberStyles.Float, CultureInfo.InvariantCulture, out var hi) ? hi : max;
                var jUnit = j.GetString("unit", unit.Length > 0 ? unit : "Vrms");
                var target = ComputeSimValue(jMin, jMax, 1.41, violate);
                var samples = LxiAiNativeClient.GenerateSineWave(target);
                target = LxiAiNativeClient.ComputeRms(samples);
                result.Measurements.Add(Measurement.Number(sig, target, jUnit, jMin, jMax, format: "0.####"));
                violate = false; // 注入失败时仅使首条测量超限
            }
            result.JudgeFromMeasurements();
            return;
        }

        var fallbackRms = ComputeSimValue(min, max, 1.0, violate);
        result.Measurements.Add(Measurement.Number(command.Length > 0 ? command : lvType, fallbackRms, unit.Length > 0 ? unit : "Vrms", min, max, format: "0.####"));
        result.JudgeFromMeasurements();
    }
}
