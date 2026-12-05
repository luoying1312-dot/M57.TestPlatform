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
/// script.uds：表格脚本里的 UDS / UDS_Judge_F / UDS_Judge_S 步骤。
/// 发送任意 UDS 请求，核对肯定响应，再按判定表从响应里取数值或字符串做判定。
/// </summary>
public sealed class ScriptUdsExecutor : ITestExecutor
{
    public string Key => ScriptFormat.UdsExecutor;

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        if (!ctx.Simulated && item.Params.GetBool("synthetic_data", false))
            throw new TestSetupException($"Not executable in hardware mode: {item.Params.GetString("synthetic_reason", "uses synthetic placeholder data")}");

        byte[] request;
        BytePattern expect;
        try
        {
            request = ScriptFormat.ParseHex(item.Params.GetString("request"));
            var expectText = item.Params.GetString("expect");
            // 期望的响应可以带 XX 通配符；没填时只要求是肯定响应（服务号 + 0x40）
            expect = BytePattern.Parse(expectText.Length > 0 ? expectText : (request[0] + 0x40).ToString("X2"));
        }
        catch (FormatException e)
        {
            throw new TestSetupException("Invalid script parameters: " + e.Message);
        }

        // 否定响应由 UdsClient 抛出 UdsNegativeResponseException，执行引擎记为 FAIL
        var udsNode = item.Params.GetInt("node", 0);
        var startThenResult = item.Params.GetBool("uds_start_then_result", false);
        var retryCount = Math.Max(1, item.Params.GetInt("retry_count", 1));
        var retryDelayMs = Math.Max(0, item.Params.GetInt("retry_delay_ms", 0));

        byte[]? resultRequest = null;
        BytePattern? startExpect = null;
        if (startThenResult)
        {
            var resReqText = item.Params.GetString("result_request");
            var startExpText = item.Params.GetString("start_expect");
            if (resReqText.Length > 0) resultRequest = ScriptFormat.ParseHex(resReqText);
            if (startExpText.Length > 0) startExpect = BytePattern.Parse(startExpText);
        }

        async Task<byte[]> SendOnceAsync(byte[] txReq, BytePattern simPattern)
        {
            if (item.Params.GetBool("node_required", false))
            {
                // 原有台架工作簿的 UDS2 / UDS3：各节点走台架配置里自己的 DoCAN 通道，不借用产品的诊断连接
                if (ctx.Simulated)
                {
                    var simResp = SimulatedData.Build(simPattern, item.Params["judges"] as JsonArray, 0, ctx.Hub.SimulateFailure?.Invoke(item) == true);
                    var cfg = ctx.Hub.Bench?.FindStationNode(udsNode, ctx.StationIndex);
                    var raw = new RawExchange
                    {
                        Time = DateTime.Now,
                        Channel = udsNode == Bench.BenchConfig.LegacyDcanNode ? "DCAN(U)" : $"UDS{udsNode}",
                        Request = ScriptFormat.Hex(txReq),
                        Response = ScriptFormat.Hex(simResp) + " (simulated)",
                        TxCanId = cfg is { IsUsable: true } ? (uint)cfg.RequestId : null,
                        RxCanId = cfg is { IsUsable: true } ? (uint)cfg.ResponseId : null,
                    };
                    result.Raw.Add(raw);
                    ctx.Hub.NotifyUdsExchange(raw);
                    return simResp;
                }
                var reserveRelay = item.Params.GetString("legacy_can_reserve_relay");
                if (reserveRelay.Length > 0 &&
                    ctx.Hub.Bench?.Station(ctx.StationIndex)?.DmcManual?.OperateCanRelay(reserveRelay, null, ct) != true)
                    throw new TestSetupException($"{reserveRelay} relay is not selected. Run {reserveRelay}-T before sending.");
                var uds = ctx.Hub.RequireNodeUds(udsNode, ctx.Profile, ctx.Project);
                if (item.Params.GetBool("legacy_can_reserve_start", false))
                {
                    // The original Initial sheet opens Extended and MCU EOL sessions before testing C004.
                    // A preceding forwarded 10 01 may have returned the ECU to default session.
                    await uds.SessionControlAsync(0x03, ct).ConfigureAwait(false);
                    await uds.SessionControlAsync(0x60, ct).ConfigureAwait(false);
                }
                return await uds.RequestAsync(txReq, ct, result.Raw).ConfigureAwait(false);
            }
            return await ctx.RequireUds().RequestAsync(txReq, ct, result.Raw).ConfigureAwait(false);
        }

        List<Measurement> BuildMeasurements(byte[] resp, out bool allPassed)
        {
            var list = new List<Measurement>();
            var shown = resp.Length > 24 ? ScriptFormat.Hex(resp.AsSpan(0, 24)) + " …" : ScriptFormat.Hex(resp);
            var matched = expect.Matches(resp);
            list.Add(Measurement.Text("Response", shown, expect + " …", matched));
            allPassed = matched;
            if (matched && item.Params["judges"] is JsonArray judges)
            {
                foreach (var node in judges)
                {
                    if (node is not JsonObject judge) continue;
                    var measurement = Evaluate(judge, resp);
                    if (judge.GetString("tag").Equals("RTC_S", StringComparison.OrdinalIgnoreCase) &&
                        measurement.Numeric is double rtcSeconds)
                        ctx.Hub.RecordRtcSample(rtcSeconds);
                    if (measurement.Pass == false) allPassed = false;
                    list.Add(measurement);
                }
            }
            return list;
        }

        if (startThenResult && resultRequest is not null)
        {
            if (ctx.Simulated)
            {
                var startPattern = startExpect ?? BytePattern.Parse("71 01");
                _ = await SendOnceAsync(request, startPattern).ConfigureAwait(false);
                var simRes = await SendOnceAsync(resultRequest, expect).ConfigureAwait(false);
                foreach (var m in BuildMeasurements(simRes, out _)) result.Measurements.Add(m);
                result.JudgeFromMeasurements(result.Measurements.Count > 1 ? "Positive response and all checks passed" : "Received a positive response");
                return;
            }

            // 1) Send 31 01 XX YY ... start routine (with retry on transient NRC/timeout)
            byte[] startResp = Array.Empty<byte>();
            Exception? startErr = null;
            for (var attempt = 1; attempt <= retryCount; attempt++)
            {
                try
                {
                    startResp = await SendOnceAsync(request, startExpect ?? BytePattern.Parse("71 01")).ConfigureAwait(false);
                    startErr = null;
                    if (startExpect is null || startExpect.Matches(startResp)) break;
                }
                catch (Exception e) when (e is Comm.Uds.UdsNegativeResponseException or TimeoutException)
                {
                    startErr = e;
                    if (attempt >= retryCount) throw;
                }
                if (attempt < retryCount && retryDelayMs > 0)
                    await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
            }
            if (startErr is not null) throw startErr;
            if (startExpect is not null && !startExpect.Matches(startResp))
            {
                var shownStart = startResp.Length > 24 ? ScriptFormat.Hex(startResp.AsSpan(0, 24)) + " …" : ScriptFormat.Hex(startResp);
                result.Measurements.Add(Measurement.Text("Start Response", shownStart, startExpect + " …", false));
                result.JudgeFromMeasurements();
                return;
            }

            // 2) Wait settle delay then poll 31 03 XX YY up to retryCount attempts
            List<Measurement>? lastMeasures = null;
            for (var attempt = 1; attempt <= retryCount; attempt++)
            {
                if (retryDelayMs > 0)
                    await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
                try
                {
                    var resp = await SendOnceAsync(resultRequest, expect).ConfigureAwait(false);
                    lastMeasures = BuildMeasurements(resp, out var allPassed);
                    if (allPassed) break;
                }
                catch (Exception e) when (e is Comm.Uds.UdsNegativeResponseException or TimeoutException)
                {
                    if (attempt >= retryCount) throw;
                }
            }
            if (lastMeasures is not null)
                foreach (var m in lastMeasures) result.Measurements.Add(m);
            result.JudgeFromMeasurements(result.Measurements.Count > 1 ? "Positive response and all checks passed" : "Received a positive response");
            return;
        }

        var skipLegacySleepExtras = IsOriginalSleepWorkbookUds(item);

        if (!ctx.Simulated && !skipLegacySleepExtras && IsLegacySleepDefaultSessionRequest(request, item))
        {
            // Stop both scripted CAN keepalives and the separate diagnostic-client keepalives.
            ctx.Hub.ScriptCan?.StopCyclic(0);
            ctx.Hub.StopDiagnosticTesterPresent();
        }

        List<Measurement>? finalMeasures = null;
        var maxAttempts = ctx.Simulated ? 1 : retryCount;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (attempt > 1 && retryDelayMs > 0)
                await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
            try
            {
                var resp = await SendOnceAsync(request, expect).ConfigureAwait(false);
                finalMeasures = BuildMeasurements(resp, out var allPassed);
                if (allPassed) break;
            }
            catch (Exception e) when (e is Comm.Uds.UdsNegativeResponseException or TimeoutException)
            {
                if (attempt >= maxAttempts) throw;
            }
        }
        if (finalMeasures is not null)
            foreach (var m in finalMeasures) result.Measurements.Add(m);
        result.JudgeFromMeasurements(result.Measurements.Count > 1 ? "Positive response and all checks passed" : "Received a positive response");

        if (!ctx.Simulated && result.Status == TestStatus.Pass && !skipLegacySleepExtras)
        {
            await ApplyLegacyPostUdsSettleAsync(request, item, result, SendOnceAsync, ct).ConfigureAwait(false);
        }
    }

    internal static bool IsOriginalSleepWorkbookUds(TestItemDefinition item) =>
        item.Params.GetString("src_sheet").Equals("Sleep", StringComparison.OrdinalIgnoreCase) &&
        item.Params.GetBool("node_required", false) &&
        item.Params.GetInt("node", 0) == Bench.BenchConfig.LegacyDcanNode;

    internal static bool IsLegacyCameraCloseRequest(ReadOnlySpan<byte> request) =>
        request.Length == 7 &&
        request[0] == 0x31 && request[1] == 0x01 &&
        request[2] == 0xC0 && request[3] == 0x0C &&
        request[4] == 0x01 && request[5] is >= 0x05 and <= 0x09 &&
        request[6] == 0x00;

    internal static bool IsLegacySleepDefaultSessionRequest(ReadOnlySpan<byte> request, TestItemDefinition item) =>
        request.Length == 2 && request[0] == 0x10 && request[1] == 0x01 &&
        (item.Group.Contains("Sleep", StringComparison.OrdinalIgnoreCase) ||
         item.Group.Contains("CurrentQ", StringComparison.OrdinalIgnoreCase) ||
         item.Name.Contains("Sleep", StringComparison.OrdinalIgnoreCase) ||
         item.Params.GetString("src_function").Equals("Sleep", StringComparison.OrdinalIgnoreCase));

    private static async Task ApplyLegacyPostUdsSettleAsync(
        byte[] request,
        TestItemDefinition item,
        TestResult result,
        Func<byte[], BytePattern, Task<byte[]>> sendOnceAsync,
        CancellationToken ct)
    {
        // LabVIEW paces camera close routines (AVM/DMS/OMS1/OMS2/NGX) ~220 ms apart and the SoC
        // must finish shutting down each camera pipeline before Sleep (10 01) + IGON OFF,
        // otherwise the ECU stays partially awake (~76 mA) during CurrentQ.
        if (IsLegacyCameraCloseRequest(request))
        {
            var camId = request[5];
            var pollReq = new byte[] { 0x31, 0x03, 0xC0, 0x0C };
            var pollExpect = BytePattern.Parse("71 03 C0 0C");
            string lastPollText = "no-reply";
            for (var poll = 0; poll < 3; poll++)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                try
                {
                    var st = await sendOnceAsync(pollReq, pollExpect).ConfigureAwait(false);
                    lastPollText = ScriptFormat.Hex(st);
                    if (st.Length >= 8 && st[0] == 0x71 && st[1] == 0x03 && st[2] == 0xC0 && st[3] == 0x0C &&
                        st[5] == 0x01 && st[6] == camId && st[7] == 0x00)
                        break;
                }
                catch (Exception e) when (e is Comm.Uds.UdsNegativeResponseException or TimeoutException)
                {
                    lastPollText = e.Message;
                    break;
                }
            }
            result.Measurements.Add(Measurement.Text($"CamClose_0x{camId:X2}", lastPollText, null, null));
            return;
        }

        // Match Sleep sheet R20 (Wait_500 after DCAN(U)::Sleep 10 01) so the ECU processes
        // default-session sleep transition before Sleep-T cuts IGON_CDCU.
        if (IsLegacySleepDefaultSessionRequest(request, item))
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    /// <summary>按一条判定规则从响应里取值并判定。</summary>
    public static Measurement Evaluate(JsonObject judge, byte[] response)
    {
        var name = judge.GetString("name", "Evaluation");
        DataSpec spec;
        try { spec = DataSpec.Parse(judge.GetString("data")); }
        catch (FormatException e) { return Measurement.Text(name, "Invalid data extraction rule: " + e.Message, null, false); }

        var tag = judge.GetString("tag").Trim();
        var upperTag = tag.ToUpperInvariant();

        if (judge.GetString("kind") == "F")
        {
            double raw;
            if (upperTag == "I16_F")
            {
                if (!TryDecodeI16Fixed(spec, response, out raw))
                    return Measurement.Text(name, $"The response has only {response.Length} bytes. Cannot extract {spec}.", null, false);
            }
            else if (upperTag.StartsWith("CN|", StringComparison.Ordinal))
            {
                if (!TryDecodeGnssCn(spec, response, tag, out raw))
                    return Measurement.Text(name, $"Cannot decode GNSS CN ({tag}) from {response.Length}-byte response.", null, false);
            }
            else if (upperTag.StartsWith("ASC|", StringComparison.Ordinal))
            {
                if (!TryDecodeAsciiCommaField(spec, response, tag, out raw))
                    return Measurement.Text(name, $"Cannot parse ASCII field ({tag}) from response.", null, false);
            }
            else if (upperTag.StartsWith("M|", StringComparison.Ordinal))
            {
                if (!TryDecodeV2xRssiAvg(spec, response, tag, out raw))
                    return Measurement.Text(name, $"Cannot parse V2X RSSI ({tag}) from response.", null, false);
            }
            else if (upperTag.StartsWith("CC|", StringComparison.Ordinal))
            {
                if (!TryDecodeAsciiNumberAt(spec, response, tag, out raw))
                    return Measurement.Text(name, $"Cannot parse CC field ({tag}) from response.", null, false);
            }
            else if (upperTag == "RTC_S")
            {
                if (!spec.TrySliceClamped(response, out var rtcSlice) || rtcSlice.Length < 2)
                    return Measurement.Text(name, $"The response has only {response.Length} bytes. Cannot extract {spec}.", null, false);
                raw = rtcSlice[0] * 60.0 + rtcSlice[1];
            }
            else if (!TryDecodeNumeric(spec, response, judge.GetBool("signed", false), out raw))
            {
                return Measurement.Text(name, $"The response has only {response.Length} bytes. Cannot extract {spec}.", null, false);
            }
            var value = raw * judge.GetDouble("factor", 1) + judge.GetDouble("offset", 0);
            double? min = judge["min"].TryGetNumber(out var lo) ? lo : null;
            double? max = judge["max"].TryGetNumber(out var hi) ? hi : null;
            var unit = judge.GetString("unit");
            return Measurement.Number(name, value, unit.Length > 0 ? unit : null, min, max);
        }

        var expected = judge.GetString("expected").Trim();
        if (upperTag == "ASC" && expected.Equals("bool", StringComparison.OrdinalIgnoreCase))
        {
            if (!spec.TrySliceClamped(response, out var ascSlice))
                return Measurement.Text(name, $"The response has only {response.Length} bytes. Cannot extract {spec}.", null, false);
            var ascText = System.Text.Encoding.ASCII.GetString(ascSlice).Trim('\0', ' ');
            var validAscii = !string.IsNullOrWhiteSpace(ascText) && ascText.All(c => c >= 0x20 && c <= 0x7E);
            return Measurement.Text(name, validAscii ? ascText : "(empty/non-ASCII)", "ASCII", validAscii);
        }
        if (expected.Equals("bool", StringComparison.OrdinalIgnoreCase))
        {
            if (!spec.TrySlice(response, out var boolSlice) && !spec.TrySliceClamped(response, out boolSlice))
                return Measurement.Text(name, $"The response has only {response.Length} bytes. Cannot extract {spec}.", null, false);
            var nonEmpty = boolSlice.Length > 0 && boolSlice.Any(b => b != 0x00) && boolSlice.Any(b => b != 0xFF);
            var display = spec.Format == "Ascii"
                ? System.Text.Encoding.ASCII.GetString(boolSlice).Trim('\0', ' ')
                : ScriptFormat.Hex(boolSlice);
            return Measurement.Text(name, display, "non-zero", nonEmpty);
        }

        if (!spec.TryText(response, out var text))
            return Measurement.Text(name, $"The response has only {response.Length} bytes. Cannot extract {spec}.", null, false);
        if (expected.Length == 0) return Measurement.Text(name, text);        // 期望值为空：仅记录不判定
        // 十六进制比较时忽略空格与大小写（“F1 89”“f189” 视为相同）；ASCII 只忽略大小写
        var same = spec.Format == "Ascii"
            ? string.Equals(text, expected, StringComparison.OrdinalIgnoreCase)
            : string.Equals(text.Replace(" ", ""), expected.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
        return Measurement.Text(name, text, expected, same);
    }

    private static bool TryDecodeI16Fixed(DataSpec spec, byte[] response, out double value)
    {
        value = double.NaN;
        if (!spec.TrySlice(response, out var s) || s.Length != 4) return false;
        var intPart = System.Buffers.Binary.BinaryPrimitives.ReadInt16BigEndian(s.AsSpan(0, 2));
        var fracPart = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(s.AsSpan(2, 2));
        value = intPart < 0 ? intPart - fracPart / 100.0 : intPart + fracPart / 100.0;
        return true;
    }

    private static bool TryDecodeGnssCn(DataSpec spec, byte[] response, string tag, out double value)
    {
        value = double.NaN;
        if (!spec.TrySliceClamped(response, out var s) || s.Length < 3) return false;
        var prns = tag.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Skip(1)
            .Select(t => int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : -1)
            .Where(n => n >= 0)
            .ToArray();
        var count = s[0];
        if (count > 0 && 1 + 2 * count <= s.Length)
        {
            foreach (var targetPrn in prns)
            {
                for (var i = 0; i < count; i++)
                {
                    if (s[1 + i] == targetPrn)
                    {
                        value = s[1 + count + i];
                        return true;
                    }
                }
            }
            var maxCn = 0;
            for (var i = 0; i < count; i++)
                if (s[1 + count + i] > maxCn) maxCn = s[1 + count + i];
            value = maxCn;
            return true;
        }
        return false;
    }

    private static bool TryDecodeAsciiCommaField(DataSpec spec, byte[] response, string tag, out double value)
    {
        value = double.NaN;
        if (!spec.TrySliceClamped(response, out var s)) return false;
        var parts = tag.Split('|', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) || idx < 0)
            return false;
        var text = System.Text.Encoding.ASCII.GetString(s);
        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.Contains(',')) continue;
            var colon = line.IndexOf(':');
            if (colon >= 0) line = line[(colon + 1)..];
            var tokens = line.Split(',', StringSplitOptions.TrimEntries);
            if (idx < tokens.Length &&
                double.TryParse(tokens[idx].Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return true;
        }
        return false;
    }

    private static bool TryDecodeV2xRssiAvg(DataSpec spec, byte[] response, string tag, out double value)
    {
        value = double.NaN;
        if (!spec.TrySliceClamped(response, out var s)) return false;
        var parts = tag.Split('|', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) || idx < 0)
            return false;
        var text = System.Text.Encoding.ASCII.GetString(s);
        double[]? minVals = null, maxVals = null;
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var body = line[(colon + 1)..];
            if (line.Contains("Min RSSI", StringComparison.OrdinalIgnoreCase))
                minVals = Regex.Matches(body, @"[+-]?\d+(?:\.\d+)?").Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray();
            else if (line.Contains("Max RSSI", StringComparison.OrdinalIgnoreCase))
                maxVals = Regex.Matches(body, @"[+-]?\d+(?:\.\d+)?").Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray();
        }
        if (minVals is not null && maxVals is not null && idx < minVals.Length && idx < maxVals.Length)
        {
            value = (minVals[idx] + maxVals[idx]) / 2.0;
            return true;
        }
        return false;
    }

    private static bool TryDecodeAsciiNumberAt(DataSpec spec, byte[] response, string tag, out double value)
    {
        value = double.NaN;
        if (!spec.TrySliceClamped(response, out var s)) return false;
        var parts = tag.Split('|', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) || idx < 0)
            return false;
        var text = System.Text.Encoding.ASCII.GetString(s);
        var nums = Regex.Matches(text, @"[+-]?\d+(?:\.\d+)?")
            .Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture))
            .ToArray();
        if (idx < nums.Length)
        {
            value = nums[idx];
            return true;
        }
        return false;
    }

    private static bool TryDecodeNumeric(DataSpec spec, byte[] response, bool signed, out double raw)
    {
        if (!signed || spec.Format is not ("Byte" or "Hex"))
            return spec.TryNumber(response, out raw);
        raw = double.NaN;
        if (!spec.TrySlice(response, out var s) || s.Length == 0 || s.Length > 8) return false;
        ulong n = 0;
        foreach (var b in s) n = (n << 8) | b;
        var bits = s.Length * 8;
        if (bits < 64 && (n & (1UL << (bits - 1))) != 0)
            raw = unchecked((long)(n | (ulong.MaxValue << bits)));
        else
            raw = unchecked((long)n);
        return true;
    }
}

/// <summary>仿真模式下替被测件生成响应数据：先按期望的响应模板填充，再让判定表里的每一项都取到合格的值。</summary>
public static class SimulatedData
{
    /// <param name="pattern">期望的响应模板（通配字节填 00）。</param>
    /// <param name="judges">判定规则；为 null 时只按模板生成。</param>
    /// <param name="minLength">最短长度（CAN 帧为 8 或 64）。</param>
    /// <param name="violate">true 时让第一条有判据的规则取到不合格的值。</param>
    public static byte[] Build(BytePattern pattern, JsonArray? judges, int minLength, bool violate)
    {
        var data = pattern.Fill(minLength);
        if (judges is null) return data;
        foreach (var node in judges)
        {
            if (node is not JsonObject judge) continue;
            DataSpec spec;
            try { spec = DataSpec.Parse(judge.GetString("data")); }
            catch (FormatException) { continue; }
            var from = spec.Start - 1;
            var length = spec.Length == 0 ? 1 : spec.Length;
            if (from + length > data.Length) Array.Resize(ref data, from + length);

            if (judge.GetString("kind") == "F")
            {
                double? min = judge["min"].TryGetNumber(out var lo) ? lo : null;
                double? max = judge["max"].TryGetNumber(out var hi) ? hi : null;
                var target = min is not null && max is not null ? (min.Value + max.Value) / 2 : min ?? max ?? 0;
                if (violate && (min is not null || max is not null))
                {
                    target = max is not null ? max.Value + Math.Max(1, Math.Abs(max.Value)) : min!.Value - Math.Max(1, Math.Abs(min.Value));
                    violate = false;
                }
                var factor = judge.GetDouble("factor", 1);
                var raw = factor == 0 ? 0 : (target - judge.GetDouble("offset", 0)) / factor;
                var tag = judge.GetString("tag").Trim().ToUpperInvariant();
                if (tag == "I16_F" && length == 4)
                {
                    var intPart = (short)Math.Clamp(Math.Truncate(raw), short.MinValue, short.MaxValue);
                    var fracPart = (ushort)Math.Clamp(Math.Round(Math.Abs(raw - intPart) * 100.0), 0, ushort.MaxValue);
                    System.Buffers.Binary.BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(from, 2), intPart);
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(from + 2, 2), fracPart);
                }
                else if (tag.StartsWith("CN|", StringComparison.Ordinal) && length >= 3)
                {
                    var prn = tag.Split('|').Skip(1).Select(t => int.TryParse(t, out var n) ? n : 28).FirstOrDefault(28);
                    data[from] = 1;
                    data[from + 1] = (byte)Math.Clamp(prn, 0, 255);
                    data[from + 2] = (byte)Math.Clamp(Math.Round(raw), 0, 255);
                }
                else if (tag == "RTC_S" && length >= 2)
                {
                    var totalSec = (int)Math.Clamp(Math.Round(raw), 0, 3599);
                    data[from] = (byte)(totalSec / 60);
                    data[from + 1] = (byte)(totalSec % 60);
                }
                else if (spec.Format == "Float" && length == 4) System.Buffers.Binary.BinaryPrimitives.WriteSingleBigEndian(data.AsSpan(from, 4), (float)raw);
                else if (spec.Format == "Float" && length == 8) System.Buffers.Binary.BinaryPrimitives.WriteDoubleBigEndian(data.AsSpan(from, 8), raw);
                else if (judge.GetBool("signed", false) && length <= 8)
                {
                    var minSigned = -(1L << (length * 8 - 1));
                    var maxSigned = (1L << (length * 8 - 1)) - 1;
                    var signedVal = (long)Math.Clamp(Math.Round(raw), minSigned, maxSigned);
                    var n = unchecked((ulong)signedVal);
                    for (var i = length - 1; i >= 0; i--) { data[from + i] = (byte)n; n >>= 8; }
                }
                else if (length <= 8)
                {
                    var limit = length >= 8 ? ulong.MaxValue : (1UL << (length * 8)) - 1;
                    var n = (ulong)Math.Clamp(Math.Round(raw), 0, (double)limit);
                    for (var i = length - 1; i >= 0; i--) { data[from + i] = (byte)n; n >>= 8; }
                }
            }
            else
            {
                var expected = judge.GetString("expected").Trim();
                if (expected.Length == 0) continue;
                byte[] bytes;
                if (expected.Equals("bool", StringComparison.OrdinalIgnoreCase))
                {
                    bytes = Enumerable.Repeat((byte)'1', Math.Max(1, length)).ToArray();
                    if (violate) { Array.Fill(bytes, (byte)0x00); violate = false; }
                    Array.Copy(bytes, 0, data, from, Math.Min(bytes.Length, data.Length - from));
                    continue;
                }
                if (spec.Format == "Ascii") bytes = System.Text.Encoding.ASCII.GetBytes(expected);
                else
                {
                    try { bytes = ScriptFormat.ParseHex(expected); }
                    catch (FormatException) { continue; }
                }
                Array.Copy(bytes, 0, data, from, Math.Min(bytes.Length, data.Length - from));
                if (violate && bytes.Length > 0)
                {
                    data[from] ^= 0xFF;
                    violate = false;
                }
            }
        }
        return data;
    }
}

/// <summary>
/// script.unavailable：原有台架工作簿里缺资料的步骤（缺 DBC、设备通道、节点参数，或工作簿自身缺行）。
/// 默认不勾选；被选中执行时报错并写明原因和来源行，不会判为通过。
/// </summary>
public sealed class ScriptUnavailableExecutor : ITestExecutor
{
    public string Key => ScriptFormat.UnavailableExecutor;

    public Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var p = item.Params;
        throw new TestSetupException($"Not executable: {p.GetString("reason", "missing bench data")} " +
                                     $"({p.GetString("src_sheet")} row {p.GetInt("src_row", 0)}, Type {p.GetString("src_type")})");
    }
}

/// <summary>
/// 在当前设备连接上单独执行一步（脚本编辑器里的“发送选中行”）。不入库、不出报告，
/// 异常和判定结果的处理方式与正式执行一致。
/// </summary>
public static class ScriptDebugRunner
{
    /// <summary>
    /// 判断单步执行前是否需要先建立产品级 DoIP / 诊断 ECU 连接：
    /// 仅 <c>uds.*</c> 或未指定节点通道（非 DoCAN UDS2/UDS3）的 <c>script.uds</c> 才需要按需连接，
    /// 避免在 CAN / Wait / I/O / 独立节点步骤调试时强制建立长连接。
    /// </summary>
    public static bool RequiresEcuConnection(TestItemDefinition item) =>
        item.Executor.StartsWith("uds.", StringComparison.OrdinalIgnoreCase) ||
        (string.Equals(item.Executor, ScriptFormat.UdsExecutor, StringComparison.OrdinalIgnoreCase) &&
         !item.Params.GetBool("node_required", false));

    /// <param name="stopGrace">步骤超时或中止后等执行器停下来的时长，默认 <see cref="StepExecution.DefaultStopGrace"/>。</param>
    public static async Task<TestResult> RunAsync(DeviceHub hub, ExecutorRegistry registry, ProductProfile profile, TestProject project,
        TestItemDefinition item, Action<LogEntry>? log = null, CancellationToken ct = default, TimeSpan? stopGrace = null)
    {
        var ctx = CreateContext(hub, profile, project, log);
        var run = FigKeyRun.Attach([item], ctx);
        if (run is null) return await RunAsync(ctx, registry, item, ct, stopGrace).ConfigureAwait(false);
        var results = await RunFigKeyAsync(ctx, registry, [item], ct, stopGrace: stopGrace).ConfigureAwait(false);
        if (results.FirstOrDefault(result => result.ItemId == item.Id) is { } selected &&
            !results.Any(result => result.ItemId != item.Id && result.Status is TestStatus.Error or TestStatus.Fail))
            return selected;
        return results.FirstOrDefault(result => result.Status is TestStatus.Error or TestStatus.Fail or TestStatus.Aborted)
            ?? new TestResult { ItemId = item.Id, Name = item.Name, Status = TestStatus.Skipped, Message = "FigKey step skipped." };
    }

    internal static TestContext CreateContext(DeviceHub hub, ProductProfile profile, TestProject project, Action<LogEntry>? log = null) =>
        new()
        {
            Hub = hub, Profile = profile, Project = project, Log = log ?? (_ => { }), StationIndex = hub.Station?.Index ?? 0,
            Run = new RunRecord { ProductId = profile.Id, ProductName = profile.DisplayName, Mode = RunMode.Selected, TestKind = project.TestKind.ToString(), Simulated = hub.Simulated },
        };

    public static async Task<IReadOnlyList<TestResult>> RunFigKeySelectionAsync(DeviceHub hub, ExecutorRegistry registry, ProductProfile profile,
        TestProject project, IReadOnlyList<TestItemDefinition> items, Action<LogEntry>? log = null, CancellationToken ct = default,
        Func<TestItemDefinition, TestResult, CancellationToken, Task>? afterStep = null)
    {
        var ctx = CreateContext(hub, profile, project, log);
        _ = FigKeyRun.Attach(items, ctx) ?? throw new TestSetupException("Please select FigKey sequence steps.");
        return await RunFigKeyAsync(ctx, registry, items, ct, afterStep).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<TestResult>> RunFigKeyAsync(TestContext ctx, ExecutorRegistry registry,
        IReadOnlyList<TestItemDefinition> items, CancellationToken ct, Func<TestItemDefinition, TestResult, CancellationToken, Task>? afterStep = null,
        TimeSpan? stopGrace = null)
    {
        var run = ctx.FigKeyRun!;
        var failed = false;
        var selectedIds = items.Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            await run.PrepareAsync(ct).ConfigureAwait(false);
            foreach (var step in run.Sequence.Phase(FigKeyPhase.Setup).Where(s => !selectedIds.Contains(s.Id)).Concat(items))
            {
                var result = await RunAsync(ctx, registry, step, ct, stopGrace).ConfigureAwait(false);
                ctx.Run.Results.Add(result);
                if (result.Status == TestStatus.Aborted) break;
                if (ctx.Hub.HasUnstoppedStep)
                {
                    failed = true;
                    break;
                }
                if (afterStep is not null && selectedIds.Contains(step.Id))
                    await afterStep(step, result, ct).ConfigureAwait(false);
                if (result.Status is TestStatus.Fail or TestStatus.Error)
                {
                    failed = true;
                    if (FigKeyRun.ShouldStop(step, result)) break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ctx.Run.Results.Add(new TestResult { ItemId = items[0].Id, Name = items[0].Name, Status = TestStatus.Aborted, Message = "FigKey run cancelled." });
        }
        catch (Exception error)
        {
            failed = true;
            ctx.Run.Results.Add(new TestResult { ItemId = items[0].Id, Name = items[0].Name, Status = TestStatus.Error, Message = error.Message });
        }
        finally
        {
            await run.FinishAsync(failed, step => RunAsync(ctx, registry, step, CancellationToken.None),
                (_, result) => ctx.Run.Results.Add(result)).ConfigureAwait(false);
        }
        return ctx.Run.Results;
    }

    internal static async Task<TestResult> RunAsync(TestContext ctx, ExecutorRegistry registry, TestItemDefinition item, CancellationToken ct,
        TimeSpan? stopGrace = null)
    {
        // 与 TestEngine 相同的重测规则：第一次 PASS 即停，FAIL 则重测到设定次数，以最后一次为准
        var outcome = await StepRetry.RunAsync(item, c => RunOnceAsync(ctx, registry, item, c, stopGrace),
            message => ctx.Info(item.Id, message), ct).ConfigureAwait(false);
        return outcome.Result;
    }

    private static async Task<(TestResult Result, bool Stopped)> RunOnceAsync(TestContext ctx, ExecutorRegistry registry, TestItemDefinition item, CancellationToken ct,
        TimeSpan? stopGrace)
    {
        var grace = stopGrace ?? StepExecution.DefaultStopGrace;
        var result = new TestResult { ItemId = item.Id, Name = item.Name, Category = item.Category, Group = item.Group, StartTime = DateTime.Now, Status = TestStatus.Running };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var timeoutMs = AgentExecutor.ResolveStepTimeoutMs(item);
        using var timeoutCts = timeoutMs > 0
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        if (timeoutCts is not null)
            timeoutCts.CancelAfter(timeoutMs);
        var stepCt = timeoutCts?.Token ?? ct;
        var stopped = true;
        try
        {
            if (ctx.Hub.TryGetUnstoppedStep(out var occupiedBy))
                throw new TestSetupException($"Cannot start step while previous step {occupiedBy} is still running in the background and still owns the station devices. Wait for it to exit or reset the station.");
            var executor = registry.Find(item.Executor) ?? throw new TestSetupException($"Unregistered executor: {item.Executor}");
            // 与 TestEngine 相同：超时 / 中止后先等执行器停下来，停不下来时保留其对设备的占用并换一个结果对象
            var executionTask = executor.ExecuteAsync(item, result, ctx, stepCt);
            stopped = await StepExecution.WaitAsync(executionTask, stepCt, grace).ConfigureAwait(false);
            if (!stopped)
            {
                ctx.Hub.RegisterUnstoppedStep(item.Id, item.Name, executionTask);
                result = StepExecution.Detach(result);
            }
            ct.ThrowIfCancellationRequested();
            stepCt.ThrowIfCancellationRequested();
            if (timeoutCts is not null && sw.ElapsedMilliseconds >= timeoutMs)
                throw new TimeoutException($"Step timed out after {timeoutMs} ms");
            if (result.Status == TestStatus.Running) result.JudgeFromMeasurements();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result.Status = TestStatus.Aborted;
            result.Message = "Cancelled";
        }
        catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true })
        {
            result.Status = TestStatus.Fail;
            result.Message = $"Step timed out after {timeoutMs} ms";
        }
        catch (OperationCanceledException e)
        {
            result.Status = TestStatus.Fail;
            result.Message = string.IsNullOrWhiteSpace(e.Message)
                ? "Step canceled internally"
                : e.Message;
        }
        catch (TestSetupException e) { result.Status = TestStatus.Error; result.Message = e.Message; }
        catch (Comm.Uds.UdsNegativeResponseException e) { result.Status = TestStatus.Fail; result.Message = e.Message; }
        catch (TimeoutException e) { result.Status = TestStatus.Fail; result.Message = e.Message; }
        catch (Exception e) { result.Status = TestStatus.Error; result.Message = $"{e.GetType().Name}: {e.Message}"; }
        if (!stopped)
        {
            result.Message += StepExecution.StillRunningNote(grace);
            ctx.Warn(item.Id, $"{item.Name}: the executor is still running after cancellation; later steps may share its devices");
        }
        result.DurationMs = sw.Elapsed.TotalMilliseconds;
        return (result, stopped);
    }
}

/// <summary>script.wait：表格脚本里的 Wait 步骤，延时指定秒数（可被中止）。</summary>
public sealed class ScriptWaitExecutor : ITestExecutor
{
    public string Key => ScriptFormat.WaitExecutor;

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var seconds = Math.Max(0, item.Params.GetDouble("seconds", 0));
        await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
        result.Measurements.Add(Measurement.Number("Wait", seconds, "s", null, null, judge: false));
        result.Status = TestStatus.Pass;
        result.Message = $"Waited {seconds:0.###} s";
    }
}
