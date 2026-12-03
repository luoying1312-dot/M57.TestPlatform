using System.Diagnostics;
using System.Text.Json.Nodes;
using M57.Core.Comm.Uds;
using M57.Core.Diagnostics;
using M57.Core.Models;

namespace M57.Core.Engine;

/// <summary>测试执行器：负责填充 <see cref="TestResult"/>（状态、测量值、原始数据）。</summary>
public interface ITestExecutor
{
    string Key { get; }
    bool RequiresAgent(TestItemDefinition item) => false;
    Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct);
}

/// <summary>uds.session：0x10 诊断会话控制，验证肯定响应（DV-BOOT-02）。</summary>
public sealed class UdsSessionExecutor : ITestExecutor
{
    public string Key => "uds.session";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var session = (byte)item.Params.GetInt("session", 0x03);
        var resp = await ctx.RequireUds().SessionControlAsync(session, ct, result.Raw).ConfigureAwait(false);
        var ok = resp.Length >= 2 && resp[0] == 0x50 && resp[1] == session;
        result.Measurements.Add(Measurement.Text("Session Control Response", UdsClient.Hex(resp), $"50 {session:X2} ...", ok));
        result.JudgeFromMeasurements($"Entered session 0x{session:X2}");
    }
}

/// <summary>uds.unlock：扩展会话 + Security Access Level 1 + TesterPresent（DV Step 3）。</summary>
public sealed class UdsUnlockExecutor : ITestExecutor
{
    public string Key => "uds.unlock";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var uds = ctx.RequireUds();
        await uds.SessionControlAsync(0x03, ct, result.Raw).ConfigureAwait(false);
        result.Measurements.Add(Measurement.Text("Extended Session (10 03)", "Positive response", "50 03", true));
        await uds.SecurityAccessAsync((byte)ctx.Profile.Diag.SecuritySeedSubFunction, SeedKey.Level1, ct, result.Raw).ConfigureAwait(false);
        result.Measurements.Add(Measurement.Text("Security Access Level 1 (27 01/02)", "Unlocked", "67 02", true));
        uds.StartTesterPresent();
        result.Measurements.Add(Measurement.Text("Tester Present (3E 80)", $"Sent every {uds.TesterPresentIntervalMs} ms", null, null));
        result.JudgeFromMeasurements("Extended session established and Security Access Level 1 unlocked");
    }
}

/// <summary>uds.floats：读取电压（0x0367）或温度（0x0366）DID 并逐路判定。</summary>
public sealed class UdsFloatsExecutor : ITestExecutor
{
    public string Key => "uds.floats";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var source = item.Params.GetString("source", "voltages");
        var names = (item.Params["names"] as JsonArray)?.Select(n => n?.ToString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var uds = ctx.RequireUds();
        var big = ctx.Profile.Diag.FloatBigEndian;
        if (source == "temperatures")
        {
            result.Section = "temperature";
            var data = await uds.ReadDidAsync(ctx.Profile.TemperatureDid, ct, result.Raw).ConfigureAwait(false);
            var specs = ctx.Profile.Temperatures.Where(t => names is null || names.Contains(t.Name));
            result.Measurements.AddRange(DidParsers.ParseTemperatures(data, specs, big));
        }
        else
        {
            result.Section = "voltage";
            var data = await uds.ReadDidAsync(ctx.Profile.VoltageDid, ct, result.Raw).ConfigureAwait(false);
            var specs = ctx.Profile.Voltages.Where(r => names is null || names.Contains(r.Name));
            result.Measurements.AddRange(DidParsers.ParseVoltages(data, specs, big));
        }
        if (result.Measurements.Count == 0) throw new TestSetupException("The names parameter did not match any measurement");
        result.JudgeFromMeasurements("All measurements are within specification");
    }
}

/// <summary>uds.versions：读取 SW/HW 版本并与 Master File 核对（DV Step 4）。</summary>
public sealed class UdsVersionsExecutor : ITestExecutor
{
    public string Key => "uds.versions";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "version";
        var uds = ctx.RequireUds();
        var dids = item.Params["dids"] as JsonArray ?? throw new TestSetupException("The dids parameter is unconfigured");
        var unconfigured = 0;
        foreach (var node in dids.OfType<JsonObject>())
        {
            var did = node.GetInt("did", 0);
            var key = did.ToString("X4");
            var name = $"{node.GetString("name", "DID")} ({key})";
            var judge = node.GetBool("judge", false);
            string value;
            try
            {
                var data = await uds.ReadDidAsync(did, ct, result.Raw).ConfigureAwait(false);
                value = node.GetString("type", "ascii") switch
                {
                    "bootloader" => DidParsers.ParseBootloaderVersion(data),
                    "internalVersion" => DidParsers.InternalVersionSummary(data),
                    "mis" => FormatMis(data, ctx),
                    "hex" => UdsClient.Hex(data),
                    _ => DidParsers.Ascii(data),
                };
            }
            catch (UdsNegativeResponseException e)
            {
                // 部分 DID 在当前软件版本尚未实现（接口表备注：计划 PI 26.12 开发）
                result.Measurements.Add(Measurement.Text(name, $"<NRC 0x{e.Nrc:X2}>", judge ? "Positive response" : "Record only", judge ? false : null));
                continue;
            }

            if (did == 0xF189) ctx.Run.SoftwareVersion = value;
            if (!judge)
            {
                result.Measurements.Add(Measurement.Text(name, value, "Record only", null));
                continue;
            }
            ctx.Project.MasterFile.TryGetValue(key, out var expected);
            if (string.IsNullOrWhiteSpace(expected))
            {
                unconfigured++;
                result.Measurements.Add(Measurement.Text(name, value, "Master File is unconfigured", null));
            }
            else
            {
                var same = string.Equals(expected.Trim(), value, StringComparison.OrdinalIgnoreCase);
                result.Measurements.Add(Measurement.Text(name, value, expected.Trim(), same));
            }
        }
        result.JudgeFromMeasurements("Versions match the Master File");
        if (result.Status == TestStatus.Pass && unconfigured > 0)
        {
            result.Status = TestStatus.Warn;
            result.Message = $"Recorded {unconfigured} versions without evaluation because the expected Master File values are missing";
        }
    }

    private static string FormatMis(byte[] data, TestContext ctx)
    {
        var (panel, serial) = DidParsers.ParseMis(data);
        ctx.Run.Mis = string.IsNullOrEmpty(serial) ? panel : $"{panel}-{serial}";
        return ctx.Run.Mis;
    }
}

/// <summary>uds.bootcounter：读取 Boot Counter 初始值 / 结束值并计算差值（DV Step 5 / 11）。</summary>
public sealed class UdsBootCounterExecutor : ITestExecutor
{
    public const string StateKey = "bootcounter.start";
    public string Key => "uds.bootcounter";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "bootcounter";
        var mode = item.Params.GetString("mode", "start");
        var names = ctx.Profile.BootCounters;
        var data = await ctx.RequireUds().ReadDidAsync(ctx.Profile.BootCounterDid, ct, result.Raw).ConfigureAwait(false);
        var values = DidParsers.ParseBootCounters(data, names);
        result.Measurements.Add(Measurement.Text("Data Length", $"{data.Length} bytes", null, null));

        if (mode != "end")
        {
            ctx.State[StateKey] = values;
            foreach (var n in names)
                result.Measurements.Add(new Measurement { Name = n, Value = values[n].ToString(), Numeric = values[n], Expected = "Record only" });
            result.Status = TestStatus.Pass;
            result.Message = $"Recorded initial Boot Counters (boot_okay_cnt = {values[names[0]]})";
            return;
        }

        if (!ctx.State.TryGetValue(StateKey, out var startObj) || startObj is not Dictionary<string, ulong> start)
        {
            foreach (var n in names)
                result.Measurements.Add(new Measurement { Name = n, Value = values[n].ToString(), Numeric = values[n], Expected = "Record only" });
            result.Status = TestStatus.Warn;
            result.Message = "Read the initial Boot Counters before calculating deltas";
            return;
        }

        for (var i = 0; i < names.Count; i++)
        {
            var n = names[i];
            var delta = (long)values[n] - (long)start[n];
            var m = new Measurement
            {
                Name = "Δ " + n,
                Value = $"{start[n]} → {values[n]} (Δ={delta})",
                Numeric = delta,
                Expected = i == 0 ? "Record only" : "Δ = 0",
                Pass = i == 0 ? null : delta == 0,
            };
            result.Measurements.Add(m);
        }
        result.JudgeFromMeasurements("All fail_cnt_xxx deltas are zero. No unexpected resets occurred.");
    }
}

/// <summary>DTC 读取与比对的公共逻辑。</summary>
internal static class DtcHelper
{
    public static async Task ReadAndCompareAsync(TestResult result, TestContext ctx, CancellationToken ct)
    {
        var mask = (byte)ctx.Profile.Diag.DtcStatusMask;
        var dtcs = await ctx.RequireUds().ReadDtcByStatusMaskAsync(mask, ct, result.Raw).ConfigureAwait(false);
        var allowed = ctx.AllowedDtcs();
        result.Measurements.Add(Measurement.Text("DTC Count", dtcs.Count.ToString(), null, null));
        foreach (var d in dtcs)
        {
            var isAllowed = allowed.Contains(d.Code);
            result.Measurements.Add(new Measurement
            {
                Name = "DTC " + d.Hex,
                Value = $"{DtcCatalog.Describe(d.Code)} [status 0x{d.Status:X2}]",
                Expected = isAllowed ? "Allowed DTC" : "Unexpected DTC",
                Pass = isAllowed,
            });
        }
        var bad = dtcs.Count(d => !allowed.Contains(d.Code));
        result.JudgeFromMeasurements(dtcs.Count == 0 ? "No DTCs" : $"All {dtcs.Count} DTCs are on the allowed list");
        if (bad > 0) result.Message = $"Found {bad} unexpected DTCs: " +
            string.Join(", ", dtcs.Where(d => !allowed.Contains(d.Code)).Select(d => DtcCatalog.Describe(d.Code)));
    }
}

/// <summary>uds.dtc.read：0x19 0x02 读取 DTC 并与 Allowed DTC 列表比对（DV-DTC-01/02）。</summary>
public sealed class UdsDtcReadExecutor : ITestExecutor
{
    public string Key => "uds.dtc.read";

    public Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "dtc";
        return DtcHelper.ReadAndCompareAsync(result, ctx, ct);
    }
}

/// <summary>uds.dtc.clear：0x14 清除全部 DTC 后再次读取验证（DV Step 8）。</summary>
public sealed class UdsDtcClearExecutor : ITestExecutor
{
    public string Key => "uds.dtc.clear";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "dtc";
        var resp = await ctx.RequireUds().ClearAllDtcAsync(ct, result.Raw).ConfigureAwait(false);
        result.Measurements.Add(Measurement.Text("Clear DTCs (14 FF FF FF)", UdsClient.Hex(resp), "54", resp.Length >= 1 && resp[0] == 0x54));
        await Task.Delay(item.Params.GetInt("settle_ms", 500), ct).ConfigureAwait(false);
        await DtcHelper.ReadAndCompareAsync(result, ctx, ct).ConfigureAwait(false);
    }
}

/// <summary>uds.faults：例程 0x31 读取主动故障 / Fault Storage（DV Step 9）。</summary>
public sealed class UdsFaultsExecutor : ITestExecutor
{
    public string Key => "uds.faults";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "fault";
        var diag = ctx.Profile.Diag;
        var rid = item.Params.GetInt("rid", diag.FaultRoutineId);
        var recordSize = item.Params.GetInt("record_size", diag.FaultRecordSize);
        var allowed = (item.Params["allowed_faults"] as JsonArray)?
            .Select(n => n?.ToString().Replace(" ", "").ToUpperInvariant() ?? "").ToHashSet() ?? new HashSet<string>();
        var uds = ctx.RequireUds();
        await ctx.EnsureUnlockedAsync(result, ct).ConfigureAwait(false);

        var start = await uds.RoutineControlAsync(0x01, rid, null, ct, result.Raw).ConfigureAwait(false);
        result.Measurements.Add(Measurement.Text($"StartRoutine 0x{rid:X4}", UdsClient.Hex(start), "RoutineInfo = 10", start.Length >= 1 && start[0] == 0x10));
        var data = await uds.RoutineControlAsync(0x03, rid, null, ct, result.Raw).ConfigureAwait(false);
        var parsed = DidParsers.ParseFaultRoutine(data, recordSize);
        result.Measurements.Add(Measurement.Text("Indication", parsed.IndicationText, "no data (no active faults)",
            parsed.Indication == 0x02 ? true : parsed.Indication == 0x00 ? false : null));
        result.Measurements.Add(Measurement.Text("Fault Count", parsed.Faults.Count.ToString(), null, null));
        for (var i = 0; i < parsed.Faults.Count; i++)
        {
            var known = allowed.Contains(parsed.Faults[i]);
            result.Measurements.Add(Measurement.Text($"Fault #{i + 1}", parsed.Faults[i], known ? "Known Fault" : "Unexpected Fault", known));
        }
        result.JudgeFromMeasurements(parsed.Faults.Count == 0 ? "No active faults" : "All active faults are known");
    }
}

/// <summary>uds.load：读取 A 核（0x0326）/ R 核（0x0327）处理器负载。</summary>
public sealed class UdsLoadExecutor : ITestExecutor
{
    public string Key => "uds.load";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var uds = ctx.RequireUds();
        var max = item.Params.GetDouble("max_avg_percent", double.NaN);
        var list = DidParsers.ParseACoreLoad(await uds.ReadDidAsync(0x0326, ct, result.Raw).ConfigureAwait(false));
        list.AddRange(DidParsers.ParseRCoreLoad(await uds.ReadDidAsync(0x0327, ct, result.Raw).ConfigureAwait(false)));
        if (!double.IsNaN(max))
        {
            foreach (var m in list.Where(m => m.Name.Contains("Average")))
            {
                m.Max = max;
                m.Pass = m.Numeric <= max;
            }
        }
        result.Measurements.AddRange(list);
        result.JudgeFromMeasurements("Processor load recorded");
    }
}

/// <summary>uds.rtt：UDS 请求-响应往返时延统计（PT-ETH-06）。</summary>
public sealed class UdsRttExecutor : ITestExecutor
{
    public string Key => "uds.rtt";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var uds = ctx.RequireUds();
        var samples = Math.Max(1, item.Params.GetInt("samples", 100));
        var maxAvg = item.Params.GetDouble("max_avg_ms", 50);
        var did = item.Params.GetInt("did", 0xF186);
        var times = new List<double>(samples);
        var trace = new List<RawExchange>();
        for (var i = 0; i < samples; i++)
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();
            await uds.ReadDidAsync(did, ct, i == 0 ? result.Raw : trace).ConfigureAwait(false);
            times.Add(sw.Elapsed.TotalMilliseconds);
            trace.Clear();
        }
        result.Measurements.Add(Measurement.Number("Average RTT", times.Average(), "ms", null, maxAvg, true, "0.00"));
        result.Measurements.Add(Measurement.Number("Maximum RTT", times.Max(), "ms", null, null, false, "0.00"));
        result.Measurements.Add(Measurement.Number("Minimum RTT", times.Min(), "ms", null, null, false, "0.00"));
        result.Measurements.Add(Measurement.Number("Sample Count", samples, null, null, null, false, "0"));
        result.JudgeFromMeasurements($"Average RTT across {samples} samples: {times.Average():0.00} ms");
    }
}

/// <summary>uds.tempmonitor：以 1 Hz 持续读取温度，验证刷新无中断（EE-TEMP-05）。</summary>
public sealed class UdsTempMonitorExecutor : ITestExecutor
{
    public string Key => "uds.tempmonitor";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "temperature";
        var uds = ctx.RequireUds();
        var seconds = Math.Max(2, item.Params.GetInt("duration_s", 10));
        var failures = 0;
        var maxGap = 0.0;
        var last = Stopwatch.StartNew();
        List<Measurement>? latest = null;
        for (var i = 0; i < seconds; i++)
        {
            var tick = Stopwatch.StartNew();
            try
            {
                var data = await uds.ReadDidAsync(ctx.Profile.TemperatureDid, ct, i == 0 ? result.Raw : null).ConfigureAwait(false);
                latest = DidParsers.ParseTemperatures(data, ctx.Profile.Temperatures, ctx.Profile.Diag.FloatBigEndian);
                if (i > 0) maxGap = Math.Max(maxGap, last.Elapsed.TotalMilliseconds);
                last.Restart();
            }
            catch (Exception e) when (e is TimeoutException or UdsNegativeResponseException) { failures++; }
            var remain = 1000 - (int)tick.ElapsedMilliseconds;
            if (remain > 0 && i < seconds - 1) await Task.Delay(remain, ct).ConfigureAwait(false);
        }
        result.Measurements.Add(Measurement.Number("Read Failures", failures, "times", null, 0, true, "0"));
        result.Measurements.Add(Measurement.Number("Maximum Refresh Interval", maxGap, "ms", null, 1500, true, "0"));
        if (latest is not null) result.Measurements.AddRange(latest);
        result.JudgeFromMeasurements($"Refreshed at 1 Hz for {seconds} s without interruption");
    }
}
