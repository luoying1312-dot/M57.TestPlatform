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
    internal static string BuildLvdsStartParams(string imagePath, int channel, int intervalMs, int refTimeoutMs) =>
        $"--imagePath {imagePath} --channel {channel} --threshold 30 --interval {intervalMs} --refTimeout {refTimeoutMs} --imageFormat png";

    private static int EnsureLegacyLvdsConnected(int cardIndex, TestContext ctx)
    {
        var instance = ctx.Hub.GetLvdsInstance(cardIndex);
        if (instance > 0)
        {
            var connected = NativeWorkerProxy.IsSupported
                ? NativeWorkerProxy.Lvds.LvdsIsConnected(instance)
                : LvdsNativeClient.LvdsIsConnected(instance);
            if (connected == 1) return instance;
            try
            {
                if (NativeWorkerProxy.IsSupported) NativeWorkerProxy.Lvds.LvdsDisconnect(instance);
                else LvdsNativeClient.LvdsDisconnect(instance);
            }
            catch { }
            ctx.Hub.SetLvdsInstance(cardIndex, -1);
        }

        var cards = ctx.Hub.Bench?.Station(ctx.StationIndex)?.LegacyLvdsCards;
        if (cards is null || cardIndex < 0 || cardIndex >= cards.Count)
            throw new TestSetupException($"LVDS card {cardIndex} has no verified endpoint for this station.");
        var endpoint = cards[cardIndex];
        if (!System.Net.IPAddress.TryParse(endpoint.LocalIp, out var local) ||
            !System.Net.IPAddress.TryParse(endpoint.ServerIp, out var server))
            throw new TestSetupException($"Invalid LVDS endpoint for card {cardIndex}.");
        var connParams = $"--serverIp {server} --localIp {local}";
        instance = NativeWorkerProxy.IsSupported
            ? NativeWorkerProxy.Lvds.LvdsConnect(connParams)
            : LvdsNativeClient.LvdsConnect(connParams);
        if (instance <= 0)
            throw new IOException($"LVDS connection to {server} failed ({instance}).");
        ctx.Hub.SetLvdsInstance(cardIndex, instance);
        return instance;
    }

    private static async Task ExecuteLvdsAsync(string lvType, string command, JsonArray? aiJudges, string minText, string maxText, string unit,
        int retryCount, int retryDelayMs, bool violate, TestResult result, TestContext ctx, CancellationToken ct)
    {
        if (lvType.Equals("LvdsTouch", StringComparison.OrdinalIgnoreCase))
        {
            var (card, channel) = ParseLegacyLvdsStop(command);
            var triggered = !violate;
            if (!ctx.Simulated)
            {
                var cards = ctx.Hub.Bench?.Station(ctx.StationIndex)?.LegacyLvdsCards;
                if (cards is null || card >= cards.Count)
                    throw new TestSetupException($"Touch requires a verified LVDS J{card + 1} endpoint.");
                var route = cards[card];
                var target = $"LVDS J{card + 1} CH{channel} · {route.ServerIp}:5555";
                using var client = LegacyLvdsBoardTransport.Open(route, target);
                var reply = await LegacyLvdsBoardTransport.ExchangeAsync(client, target,
                    LegacyLvdsBoardProtocol.BuildTouchRequest(channel), result, ct, timeoutMs: 5000).ConfigureAwait(false);
                triggered = LegacyLvdsBoardProtocol.ParseTouchReply(reply, channel);
            }

            var minimum = double.TryParse(minText, NumberStyles.Float, CultureInfo.InvariantCulture, out var minTouch) ? minTouch : 1;
            var maximum = double.TryParse(maxText, NumberStyles.Float, CultureInfo.InvariantCulture, out var maxTouch) ? maxTouch : 1;
            result.Measurements.Add(Measurement.Number(command, triggered ? 1 : 0, unit.Length > 0 ? unit : "bool", minimum, maximum));
            result.JudgeFromMeasurements();
            return;
        }

        if (lvType.Equals("LvdsStopComp", StringComparison.OrdinalIgnoreCase))
        {
            var (card, channel) = ParseLegacyLvdsStop(command);
            if (!ctx.Simulated)
            {
                var id = ctx.Hub.GetLvdsInstance(card);
                if (id <= 0) throw new TestSetupException($"LVDS card {card} is not connected.");
                var code = NativeWorkerProxy.IsSupported
                    ? NativeWorkerProxy.Lvds.LvdsStopChannelComparison(id, channel)
                    : LvdsNativeClient.LvdsStopChannelComparison(id, channel);
                // -32 = LVDS_RESULT_NOT_RUNNING; stopping an idle channel is a valid no-op in LabVIEW.
                if (code != 0 && code != -32) throw new IOException($"Stopping LVDS card {card}, channel {channel} failed ({code}).");
            }
            result.Measurements.Add(Measurement.Text(lvType, command, null, !violate));
            result.JudgeFromMeasurements();
            return;
        }

        if (lvType.Equals("LvdsStartComp", StringComparison.OrdinalIgnoreCase))
        {
            var spec = ParseLegacyLvdsStartComp(command);
            if (!ctx.Simulated)
            {
                var id = EnsureLegacyLvdsConnected(spec.CardIndex, ctx);
                var rawTemp = Path.Combine(Path.GetTempPath(), "M57LvdsCompare", $"M{ctx.StationIndex + 1}_C{spec.CardIndex}_CH{spec.Channel}");
                var imgDir = rawTemp.Contains(' ')
                    ? Path.Combine(@"C:\Temp\M57LvdsCompare", $"M{ctx.StationIndex + 1}_C{spec.CardIndex}_CH{spec.Channel}")
                    : rawTemp;
                Directory.CreateDirectory(imgDir);
                var imgPathArg = imgDir.Replace('\\', '/');
                var refTimeout = Math.Max(2000, spec.IntervalMs);
                // Match LabVIEW Lvds Start Comparison.vi exact argument syntax (unquoted path, default --threshold 30 = 0x1E).
                var startParams = BuildLvdsStartParams(imgPathArg, spec.Channel, spec.IntervalMs, refTimeout);

                var lastRc = -1;
                for (var attempt = 1; attempt <= retryCount; attempt++)
                {
                    if (attempt > 1 && retryDelayMs > 0)
                        await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
                    if (NativeWorkerProxy.IsSupported)
                    {
                        var cfgRc = NativeWorkerProxy.Lvds.LvdsSetStatisticsPixel(id, spec.Channel, spec.StatisticsPixelRgb);
                        if (cfgRc == 0) cfgRc = NativeWorkerProxy.Lvds.LvdsSetIgnoredPixel(id, spec.Channel, spec.IgnoredPixelRgb);
                        if (cfgRc == 0) cfgRc = NativeWorkerProxy.Lvds.LvdsSetCompareArea(id, spec.Channel, spec.StartX, spec.EndX, spec.StartY, spec.EndY);
                        if (cfgRc == 0 && NativeWorkerProxy.Lvds.LvdsSetErrorPixelCountThreshold(id, spec.Channel, spec.ErrorPixelThreshold) is { Supported: true, Value: var workerThrRc })
                            cfgRc = workerThrRc;
                        if (cfgRc != 0)
                        {
                            lastRc = cfgRc;
                            continue;
                        }
                        lastRc = NativeWorkerProxy.Lvds.LvdsStartComparison(id, startParams);
                        if (lastRc == -31)
                        {
                            _ = NativeWorkerProxy.Lvds.LvdsStopChannelComparison(id, spec.Channel);
                            lastRc = NativeWorkerProxy.Lvds.LvdsStartComparison(id, startParams);
                        }
                    }
                    else
                    {
                        var cfgRc = LvdsNativeClient.LvdsSetStatisticsPixel(id, spec.Channel, spec.StatisticsPixelRgb);
                        if (cfgRc == 0) cfgRc = LvdsNativeClient.LvdsSetIgnoredPixel(id, spec.Channel, spec.IgnoredPixelRgb);
                        if (cfgRc == 0) cfgRc = LvdsNativeClient.LvdsSetCompareArea(id, spec.Channel, spec.StartX, spec.EndX, spec.StartY, spec.EndY);
                        if (cfgRc == 0 && LvdsNativeClient.TrySetErrorPixelCountThreshold(id, spec.Channel, spec.ErrorPixelThreshold, out var thrRc))
                            cfgRc = thrRc;
                        if (cfgRc != 0)
                        {
                            lastRc = cfgRc;
                            continue;
                        }
                        lastRc = LvdsNativeClient.LvdsStartComparison(id, startParams);
                        if (lastRc == -31)
                        {
                            _ = LvdsNativeClient.LvdsStopChannelComparison(id, spec.Channel);
                            lastRc = LvdsNativeClient.LvdsStartComparison(id, startParams);
                        }
                    }
                    if (lastRc == 0) break;
                }
                if (lastRc != 0)
                {
                    result.Measurements.Add(Measurement.Number($"{spec.Label}_J{spec.CardIndex + 1}_CH{spec.Channel}", 0, "bool", 1, 1));
                    result.Status = TestStatus.Fail;
                    result.Message = $"LvdsStartComparison failed after {retryCount} attempt(s) (rc={lastRc}, args='{startParams}').";
                    return;
                }
            }
            result.Measurements.Add(Measurement.Number($"{spec.Label}_J{spec.CardIndex + 1}_CH{spec.Channel}", violate ? 0 : 1, "bool", 1, 1));
            result.JudgeFromMeasurements($"LVDS compare started on J{spec.CardIndex + 1} CH{spec.Channel}");
            return;
        }

        if (lvType.Equals("LvdsResult", StringComparison.OrdinalIgnoreCase))
        {
            var (card, channel) = ParseLegacyLvdsStop(command);
            var bracket = command.IndexOf('[');
            var prefix = bracket > 0 ? command[..bracket].Trim() : command;
            if (!ctx.Simulated)
            {
                var id = EnsureLegacyLvdsConnected(card, ctx);
                List<Measurement>? lastMeasures = null;
                var lastRc = -1;
                for (var attempt = 1; attempt <= retryCount; attempt++)
                {
                    if (attempt > 1 && retryDelayMs > 0)
                        await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
                    LvdsNativeClient.LvdsImageStatus status;
                    lastRc = NativeWorkerProxy.IsSupported
                        ? NativeWorkerProxy.Lvds.LvdsGetImageCompareStatus(id, channel, out status)
                        : LvdsNativeClient.LvdsGetImageCompareStatus(id, channel, out status);
                    if (lastRc != 0) continue;

                    var errCount = NativeWorkerProxy.IsSupported
                        ? NativeWorkerProxy.Lvds.LvdsGetChannelErrorRecordCount(id, channel)
                        : LvdsNativeClient.LvdsGetChannelErrorRecordCount(id, channel);
                    var curMeasures = BuildLvdsResultMeasurements(prefix, card, channel, aiJudges, status, errCount);
                    lastMeasures = curMeasures;
                    if (curMeasures.All(m => m.Pass != false)) break;
                }
                if (lastMeasures is null)
                    throw new IOException($"LvdsGetImageCompareStatus(card={card}, ch={channel}) failed (rc={lastRc}).");
                foreach (var m in lastMeasures) result.Measurements.Add(m);
                result.JudgeFromMeasurements("LVDS compare result verified");
                return;
            }

            var simStatus = new LvdsNativeClient.LvdsImageStatus
            {
                Width = 1920, Height = 1080, Fps = 60, StatisticsPixelCount = 200_000
            };
            if (aiJudges is { Count: > 0 } && aiJudges[0] is JsonObject firstJudge)
            {
                var sig = firstJudge.GetString("signal", prefix);
                var metricNames = sig.Contains('|') ? sig[(sig.IndexOf('|') + 1)..].Split('|', StringSplitOptions.TrimEntries) : ["rgb_cnt_pixel", "width", "height", "fps"];
                var minParts = firstJudge.GetString("min").Split('|', StringSplitOptions.TrimEntries);
                var maxParts = firstJudge.GetString("max").Split('|', StringSplitOptions.TrimEntries);
                var unitParts = firstJudge.GetString("unit").Split('|', StringSplitOptions.TrimEntries);
                var baseName = sig.Contains('|') ? sig[..sig.IndexOf('|')] : $"{prefix}_J{card + 1}_CH{channel}";
                for (var i = 0; i < metricNames.Length; i++)
                {
                    double? lo = i < minParts.Length && double.TryParse(minParts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ? a : null;
                    double? hi = i < maxParts.Length && double.TryParse(maxParts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ? b : null;
                    var u = i < unitParts.Length ? unitParts[i] : "";
                    var val = ComputeSimValue(lo, hi, i == 3 ? 60 : 1920, violate && i == 0);
                    result.Measurements.Add(Measurement.Number($"{baseName}_{metricNames[i]}", val, u, lo, hi, format: "0.##"));
                }
            }
            else
            {
                foreach (var m in BuildLvdsResultMeasurements(prefix, card, channel, null, simStatus, 0))
                    result.Measurements.Add(m);
            }
            result.JudgeFromMeasurements("LVDS compare result verified");
            return;
        }

        if (lvType.Equals("LvdsGetPocVolt1", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("LvdsGetPocVolt2", StringComparison.OrdinalIgnoreCase))
        {
            var isGroup2 = lvType.EndsWith("2", StringComparison.Ordinal);
            var cardIndex = isGroup2 ? 5 : 4;
            var startIdx = isGroup2 ? 5 : 1;
            double? lo = double.TryParse(minText, NumberStyles.Float, CultureInfo.InvariantCulture, out var minV) ? minV : null;
            double? hi = double.TryParse(maxText, NumberStyles.Float, CultureInfo.InvariantCulture, out var maxV) ? maxV : null;
            var resolvedUnit = unit.Length > 0 ? unit : "mV";

            ushort[] volts;
            if (!ctx.Simulated)
            {
                var station = ctx.Hub.Bench?.Station(ctx.StationIndex);
                if (station is null || !station.LegacyCameraTimingCards.TryGetValue(cardIndex, out var route))
                    throw new TestSetupException($"{lvType} requires verified J{cardIndex + 1} camera board IP in LegacyCameraTimingCards[{cardIndex}].");
                var target = $"LVDS J{cardIndex + 1} PoC · {route.ServerIp}:5555";
                using var client = LegacyLvdsBoardTransport.Open(route, target);
                var reply = await LegacyLvdsBoardTransport.ExchangeAsync(client, target,
                    LegacyLvdsBoardProtocol.BuildPocRequest(), result, ct).ConfigureAwait(false);
                volts = LegacyLvdsBoardProtocol.ParsePocReply(reply);
            }
            else
            {
                var simVal = (ushort)Math.Clamp(Math.Round(ComputeSimValue(lo, hi, 2460, violate)), 0, ushort.MaxValue);
                volts = [simVal, 2465, 2470, 2475];
            }

            for (var i = 0; i < Math.Min(4, volts.Length); i++)
                result.Measurements.Add(Measurement.Number($"POC_Volt_{startIdx + i}", volts[i], resolvedUnit, lo, hi, format: "0"));
            result.JudgeFromMeasurements();
            return;
        }

        if (lvType.Equals("LvdsConnect", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("LvdsDisConnect", StringComparison.OrdinalIgnoreCase))
        {
            var route = LegacyLvdsRouteRegex().Match(command);
            var indexText = route.Groups[1].Success ? route.Groups[1].Value : route.Groups[2].Value;
            if (!int.TryParse(indexText, out var index) || index is < 0 or > 2)
                throw new TestSetupException($"Invalid legacy LVDS card selector '{command}'.");

            if (!ctx.Simulated)
            {
                var cards = ctx.Hub.Bench?.Station(ctx.StationIndex)?.LegacyLvdsCards;
                if (cards is null || index >= cards.Count)
                    throw new TestSetupException($"LVDS card {index} has no verified endpoint for this station.");
                var instance = ctx.Hub.GetLvdsInstance(index);
                if (lvType.Equals("LvdsDisConnect", StringComparison.OrdinalIgnoreCase))
                {
                    if (instance > 0)
                    {
                        var code = NativeWorkerProxy.IsSupported
                            ? NativeWorkerProxy.Lvds.LvdsDisconnect(instance)
                            : LvdsNativeClient.LvdsDisconnect(instance);
                        if (code != 0) throw new IOException($"LVDS disconnection failed ({code}).");
                        ctx.Hub.SetLvdsInstance(index, -1);
                    }
                }
                else if (instance <= 0 || (NativeWorkerProxy.IsSupported ? NativeWorkerProxy.Lvds.LvdsIsConnected(instance) : LvdsNativeClient.LvdsIsConnected(instance)) != 1)
                {
                    if (instance > 0)
                    {
                        var code = NativeWorkerProxy.IsSupported
                            ? NativeWorkerProxy.Lvds.LvdsDisconnect(instance)
                            : LvdsNativeClient.LvdsDisconnect(instance);
                        if (code != 0) throw new IOException($"Could not close the previous LVDS instance ({code}).");
                        ctx.Hub.SetLvdsInstance(index, -1);
                    }
                    var endpoint = cards[index];
                    // The SDK option syntax is defined in the bundled LVDS 0610 vendor header.
                    if (!System.Net.IPAddress.TryParse(endpoint.LocalIp, out var local) ||
                        !System.Net.IPAddress.TryParse(endpoint.ServerIp, out var server))
                        throw new TestSetupException($"Invalid LVDS endpoint for card {index}.");
                    instance = NativeWorkerProxy.IsSupported
                        ? NativeWorkerProxy.Lvds.LvdsConnect($"--serverIp {server} --localIp {local}")
                        : LvdsNativeClient.LvdsConnect($"--serverIp {server} --localIp {local}");
                    if (instance <= 0) throw new IOException($"LVDS connection to {server} failed ({instance}).");
                    ctx.Hub.SetLvdsInstance(index, instance);
                }
            }
            result.Measurements.Add(Measurement.Text(lvType, command, null, !violate));
            result.JudgeFromMeasurements();
            return;
        }
        var act = LvdsActionRegex().Match(lvType);
        var cardIdx = act.Success && int.TryParse(act.Groups[2].Value, out var idx) ? idx : 1;
        if (!ctx.Simulated)
        {
            try
            {
                // 实例 ID 只在创建它的进程里有效：发布版的 LVDS 调用统一走 native-worker 子进程，与其他 LVDS 步骤一致
                if (lvType.StartsWith("LvdsOpen", StringComparison.OrdinalIgnoreCase))
                {
                    var id = NativeWorkerProxy.IsSupported
                        ? NativeWorkerProxy.Lvds.LvdsConnect($"card={cardIdx}")
                        : LvdsNativeClient.LvdsConnect($"card={cardIdx}");
                    if (id < 0) throw new TestSetupException($"LvdsConnect(card={cardIdx}) failed ({id})");
                    ctx.Hub.SetLvdsInstance(cardIdx, id);
                    result.Measurements.Add(Measurement.Text(lvType, command.Length > 0 ? command : $"Card{cardIdx} Connected", null, true));
                    result.JudgeFromMeasurements($"{lvType} completed");
                    return;
                }
                if (lvType.StartsWith("LvdsPlay", StringComparison.OrdinalIgnoreCase))
                {
                    var id = ctx.Hub.GetLvdsInstance(cardIdx);
                    if (id < 0) throw new TestSetupException($"LVDS card {cardIdx} is not connected");
                    var rc = NativeWorkerProxy.IsSupported
                        ? NativeWorkerProxy.Lvds.LvdsStartComparison(id, "mode=play")
                        : LvdsNativeClient.LvdsStartComparison(id, "mode=play");
                    if (rc < 0) throw new TestSetupException($"LvdsStartComparison failed ({rc})");
                    result.Measurements.Add(Measurement.Text(lvType, command.Length > 0 ? command : $"Card{cardIdx} Playing", null, true));
                    result.JudgeFromMeasurements($"{lvType} completed");
                    return;
                }
                if (lvType.StartsWith("LvdsStop", StringComparison.OrdinalIgnoreCase))
                {
                    var id = ctx.Hub.GetLvdsInstance(cardIdx);
                    if (id < 0) throw new TestSetupException($"LVDS card {cardIdx} is not connected");
                    var rc = NativeWorkerProxy.IsSupported
                        ? NativeWorkerProxy.Lvds.LvdsStopComparison(id)
                        : LvdsNativeClient.LvdsStopComparison(id);
                    if (rc != 0) throw new TestSetupException($"LvdsStopComparison failed ({rc})");
                    result.Measurements.Add(Measurement.Text(lvType, command.Length > 0 ? command : $"Card{cardIdx} Stopped", null, true));
                    result.JudgeFromMeasurements($"{lvType} completed");
                    return;
                }
                if (lvType.StartsWith("LvdsClose", StringComparison.OrdinalIgnoreCase))
                {
                    var id = ctx.Hub.GetLvdsInstance(cardIdx);
                    if (id >= 0)
                    {
                        if (NativeWorkerProxy.IsSupported) NativeWorkerProxy.Lvds.LvdsDisconnect(id);
                        else LvdsNativeClient.LvdsDisconnect(id);
                        ctx.Hub.SetLvdsInstance(cardIdx, -1);
                    }
                    result.Measurements.Add(Measurement.Text(lvType, command.Length > 0 ? command : $"Card{cardIdx} Closed", null, true));
                    result.JudgeFromMeasurements($"{lvType} completed");
                    return;
                }
                if (lvType.Equals("LvdsGet", StringComparison.OrdinalIgnoreCase))
                {
                    var id = ctx.Hub.GetLvdsInstance(cardIdx);
                    if (id < 0) throw new TestSetupException($"LVDS card {cardIdx} is not connected");
                    LvdsNativeClient.LvdsImageStatus status;
                    var rc = NativeWorkerProxy.IsSupported
                        ? NativeWorkerProxy.Lvds.LvdsGetImageCompareStatus(id, 0, out status)
                        : LvdsNativeClient.LvdsGetImageCompareStatus(id, 0, out status);
                    if (rc < 0) throw new TestSetupException($"LvdsGetImageCompareStatus failed ({rc})");
                    if (aiJudges is { Count: > 0 })
                    {
                        var first = (aiJudges[0] as JsonObject)!;
                        var minParts = first.GetString("min").Split('|', StringSplitOptions.TrimEntries);
                        var maxParts = first.GetString("max").Split('|', StringSplitOptions.TrimEntries);
                        var unitParts = first.GetString("unit").Split('|', StringSplitOptions.TrimEntries);
                        string[] labels = ["Width", "Height", "FPS"];
                        double[] actuals = [status.Width, status.Height, status.Fps];
                        for (var i = 0; i < Math.Max(minParts.Length, maxParts.Length) && i < actuals.Length; i++)
                        {
                            double? lo = i < minParts.Length && double.TryParse(minParts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ? a : null;
                            double? hi = i < maxParts.Length && double.TryParse(maxParts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ? b : null;
                            result.Measurements.Add(Measurement.Number($"{command}.{labels[i]}", actuals[i], i < unitParts.Length ? unitParts[i] : "", lo, hi, format: "0.##"));
                        }
                    }
                    else
                    {
                        result.Measurements.Add(Measurement.Number($"{command}.FPS", status.Fps, "fps", 58, 62, format: "0.##"));
                    }
                    result.JudgeFromMeasurements("LVDS video timing verified");
                    return;
                }
                if (lvType.Equals("SavePicture", StringComparison.OrdinalIgnoreCase))
                {
                    if (minText.Contains('/') && maxText.Contains('/'))
                        throw new TestSetupException("SavePicture RGB pixel measurement is not supported by lvds_api.dll in hardware mode");
                    var id = ctx.Hub.GetLvdsInstance(cardIdx);
                    if (id < 0) throw new TestSetupException($"LVDS card {cardIdx} is not connected");
                    var rc = NativeWorkerProxy.IsSupported
                        ? NativeWorkerProxy.Lvds.LvdsCaptureImage(id, command)
                        : LvdsNativeClient.LvdsCaptureImage(id, command);
                    if (rc < 0) throw new TestSetupException($"LvdsCaptureImage failed ({rc})");
                    result.Measurements.Add(Measurement.Text(lvType, command.Length > 0 ? command : $"Card{cardIdx} Captured", null, true));
                    result.JudgeFromMeasurements($"{lvType} completed");
                    return;
                }
                throw new TestSetupException($"LVDS step '{lvType}' has no verified hardware interface in hardware mode");
            }
            catch (DllNotFoundException e)
            {
                throw new TestSetupException($"LVDS native library (lvds_api.dll) is missing: {e.Message}");
            }
        }

        if (lvType.Equals("LvdsGet", StringComparison.OrdinalIgnoreCase))
        {
            if (aiJudges is { Count: > 0 })
            {
                var first = (aiJudges[0] as JsonObject)!;
                var minParts = first.GetString("min").Split('|', StringSplitOptions.TrimEntries);
                var maxParts = first.GetString("max").Split('|', StringSplitOptions.TrimEntries);
                var unitParts = first.GetString("unit").Split('|', StringSplitOptions.TrimEntries);
                string[] labels = ["Width", "Height", "FPS"];
                for (var i = 0; i < Math.Max(minParts.Length, maxParts.Length); i++)
                {
                    double? lo = i < minParts.Length && double.TryParse(minParts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ? a : null;
                    double? hi = i < maxParts.Length && double.TryParse(maxParts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ? b : null;
                    var val = ComputeSimValue(lo, hi, i == 2 ? 60 : 1920, violate && i == 2);
                    var lbl = i < labels.Length ? $"{command}.{labels[i]}" : $"{command}.{i + 1}";
                    result.Measurements.Add(Measurement.Number(lbl, val, i < unitParts.Length ? unitParts[i] : "", lo, hi, format: "0.##"));
                }
            }
            else
            {
                result.Measurements.Add(Measurement.Number($"{command}.FPS", violate ? 0 : 60, "fps", 58, 62, format: "0.##"));
            }
            result.JudgeFromMeasurements("LVDS video timing verified");
            return;
        }

        if (lvType.Equals("SavePicture", StringComparison.OrdinalIgnoreCase) && minText.Contains('/') && maxText.Contains('/'))
        {
            var loRgb = minText.Split('/');
            var hiRgb = maxText.Split('/');
            string[] channels = ["R", "G", "B"];
            for (var i = 0; i < 3 && i < loRgb.Length && i < hiRgb.Length; i++)
            {
                double? lo = double.TryParse(loRgb[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ? a : null;
                double? hi = double.TryParse(hiRgb[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ? b : null;
                var val = ComputeSimValue(lo, hi, 128, violate && i == 0);
                result.Measurements.Add(Measurement.Number($"{command}.{channels[i]}", val, "px", lo, hi, format: "0"));
            }
            result.JudgeFromMeasurements("Picture RGB threshold verified");
            return;
        }

        result.Measurements.Add(Measurement.Text(lvType, command.Length > 0 ? command : $"Card{cardIdx} OK", null, !violate));
        result.JudgeFromMeasurements($"{lvType} completed");
    }

    private static List<Measurement> BuildLvdsResultMeasurements(string prefix, int card, int channel, JsonArray? aiJudges,
        LvdsNativeClient.LvdsImageStatus status, int errorCount)
    {
        var list = new List<Measurement>();
        if (aiJudges is { Count: > 0 } && aiJudges[0] is JsonObject j)
        {
            var sig = j.GetString("signal", prefix);
            var metricNames = sig.Contains('|') ? sig[(sig.IndexOf('|') + 1)..].Split('|', StringSplitOptions.TrimEntries) : ["rgb_cnt_pixel", "width", "height", "fps"];
            var baseName = sig.Contains('|') ? sig[..sig.IndexOf('|')] : $"{prefix}_J{card + 1}_CH{channel}";
            var minParts = j.GetString("min").Split('|', StringSplitOptions.TrimEntries);
            var maxParts = j.GetString("max").Split('|', StringSplitOptions.TrimEntries);
            var unitParts = j.GetString("unit").Split('|', StringSplitOptions.TrimEntries);
            var factor = j.GetDouble("factor", 1);
            var offset = j.GetDouble("offset", 0);
            for (var i = 0; i < metricNames.Length; i++)
            {
                var m = metricNames[i].Trim().ToLowerInvariant();
                double rawVal = m switch
                {
                    "rgb_cnt_pixel" or "rgb_pixel_total" => status.StatisticsPixelCount,
                    "width" => status.Width,
                    "height" => status.Height,
                    "fps" => status.Fps,
                    "count" or "err_count" => Math.Max(0, errorCount),
                    _ => status.Fps
                };
                var val = rawVal * factor + offset;
                double? lo = i < minParts.Length && double.TryParse(minParts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ? a : null;
                double? hi = i < maxParts.Length && double.TryParse(maxParts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ? b : null;
                var u = i < unitParts.Length ? unitParts[i] : "";
                list.Add(Measurement.Number($"{baseName}_{metricNames[i]}", val, u, lo, hi, format: "0.##"));
            }
            return list;
        }
        list.Add(Measurement.Number($"{prefix}_J{card + 1}_CH{channel}_rgb_cnt_pixel", status.StatisticsPixelCount, "pixel", null, null, format: "0"));
        list.Add(Measurement.Number($"{prefix}_J{card + 1}_CH{channel}_width", status.Width, "pixel", null, null, format: "0"));
        list.Add(Measurement.Number($"{prefix}_J{card + 1}_CH{channel}_height", status.Height, "pixel", null, null, format: "0"));
        list.Add(Measurement.Number($"{prefix}_J{card + 1}_CH{channel}_fps", status.Fps, "fps", 55, 65, format: "0"));
        return list;
    }
}
