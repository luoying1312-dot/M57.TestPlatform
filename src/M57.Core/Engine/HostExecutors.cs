using System.Diagnostics;
using System.IO.Ports;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using M57.Core.Comm.Agent;
using M57.Core.Comm.DoIp;
using M57.Core.Models;

namespace M57.Core.Engine;

/// <summary>agent：通用 Agent 命令执行器。按 Limits 判定返回结果；参数 each 支持同一命令多组参数循环执行。</summary>
public sealed class AgentExecutor : ITestExecutor
{
    private const string ExecutorKey = "agent";
    private const int ResponseGraceMs = 15_000;

    public string Key => ExecutorKey;
    public bool RequiresAgent(TestItemDefinition item) => true;

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var agent = ctx.RequireAgent();
        var cmd = item.Command ?? throw new TestSetupException("No Agent command is configured for this test item");
        var baseParams = (JsonObject)item.Params.DeepClone();
        baseParams.Remove("each");
        var variants = InvocationOverrides(item.Params);

        foreach (var variant in variants)
        {
            ct.ThrowIfCancellationRequested();
            var p = (JsonObject)baseParams.DeepClone();
            foreach (var kv in variant) p[kv.Key] = kv.Value?.DeepClone();
            var label = variants.Count > 1 && variant.Count > 0 ? $"[{variant.First().Value}] " : "";
            await RunOnceAsync(agent, cmd, p, label, item, result, ctx, ct).ConfigureAwait(false);
        }
        result.JudgeFromMeasurements();
    }

    private static List<JsonObject> InvocationOverrides(JsonObject parameters) =>
        parameters["each"] is JsonArray { Count: > 0 } each ? each.OfType<JsonObject>().ToList() : [new JsonObject()];

    internal static int ResolveStepTimeoutMs(TestItemDefinition item)
    {
        if (item.Category != TestCategory.PT || item.TimeoutMs != TestItemDefinition.DefaultTimeoutMs ||
            !string.Equals(item.Executor, ExecutorKey, StringComparison.OrdinalIgnoreCase))
            return item.TimeoutMs;

        var defaultDuration = item.Params.GetDouble("duration_s", 0);
        var hasTimedInvocation = false;
        long totalMs = 1_000; // Allow time to assemble the result after the final Agent response.
        foreach (var variant in InvocationOverrides(item.Params))
        {
            var duration = variant.ContainsKey("duration_s") ? variant.GetDouble("duration_s", 0) : defaultDuration;
            hasTimedInvocation |= double.IsFinite(duration) && duration > 0;
            totalMs += ResponseBudgetMs(duration);
        }
        return hasTimedInvocation ? (int)Math.Min(totalMs, int.MaxValue) : item.TimeoutMs;
    }

    private static int ResponseBudgetMs(double duration) =>
        double.IsFinite(duration) && duration > 0
            ? (int)Math.Min(Math.Ceiling(duration * 1_000) + ResponseGraceMs, int.MaxValue)
            : ResponseGraceMs;

    public static int EffectiveTimeout(TestItemDefinition item, JsonObject p) =>
        Math.Max(item.TimeoutMs, ResponseBudgetMs(p.GetDouble("duration_s", 0)));

    private static async Task RunOnceAsync(AgentClient agent, string cmd, JsonObject p, string label,
        TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var raw = new RawExchange { Channel = "Agent", Request = $"{cmd} {p.ToJsonString()}" };
        var sw = Stopwatch.StartNew();
        AgentResponse resp;
        try
        {
            resp = await agent.SendAsync(cmd, p, EffectiveTimeout(item, p),
                progress => ctx.Info(item.Id, $"{label} in progress {progress.Result?.ToJsonString()}"), ct).ConfigureAwait(false);
        }
        catch (TimeoutException e)
        {
            raw.Response = "<Timeout>";
            raw.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            result.Raw.Add(raw);
            result.Measurements.Add(Measurement.Text(label + "Command Response", "Timeout", "ok", false));
            result.Message = e.Message;
            return;
        }
        raw.Response = $"{resp.Status} {resp.Result?.ToJsonString()}{(resp.ErrorMsg is null ? "" : " error=" + resp.ErrorMsg)}";
        raw.ElapsedMs = sw.Elapsed.TotalMilliseconds;
        result.Raw.Add(raw);

        if (!resp.IsOk)
        {
            result.Measurements.Add(Measurement.Text(label + "Command Response", $"{resp.Status}: {resp.ErrorMsg}", "ok", false));
            return;
        }
        var data = resp.Result ?? new JsonObject();
        if (data["pass"] is JsonValue pv && pv.TryGetValue<bool>(out var pass) && !pass)
            result.Measurements.Add(Measurement.Text(label + "Agent Evaluation", "false", "true", false));
        if (item.Limits.Count == 0)
        {
            result.Measurements.Add(Measurement.Text(label + "Command Response", "ok", "ok", true));
            return;
        }
        foreach (var limit in item.Limits)
            result.Measurements.Add(Evaluate(limit, data, label));
    }

    /// <summary>按判定条件评估结果字段。</summary>
    public static Measurement Evaluate(Criterion limit, JsonObject data, string label = "")
    {
        var name = label + (limit.Label ?? limit.Field);
        var node = data.GetPath(limit.Field);
        if (node is null)
            return Measurement.Text(name, "<Field missing from result>", limit.Expect, limit.Judge ? false : null);
        if (limit.Expect is not null)
        {
            var text = node is JsonValue ? node.ToString() : node.ToJsonString();
            var same = string.Equals(text, limit.Expect, StringComparison.OrdinalIgnoreCase);
            return Measurement.Text(name, text, limit.Expect, limit.Judge ? same : null);
        }
        if (node.TryGetNumber(out var number))
            return Measurement.Number(name, number, limit.Unit, limit.Min, limit.Max, limit.Judge);
        return Measurement.Text(name, node is JsonValue ? node.ToString() : node.ToJsonString(), null, null);
    }
}

/// <summary>host.ping：上位机到板端的 Ping 连通性测试（EE-ETH-03）。</summary>
public sealed class HostPingExecutor : ITestExecutor
{
    public string Key => "host.ping";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var target = item.Params.GetString("target_ip");
        if (string.IsNullOrWhiteSpace(target))
            target = ctx.Simulated ? "127.0.0.1" : ctx.Hub.ResolveAgentEndpoint(ctx.Profile, ctx.Project).Host;
        var count = Math.Max(1, item.Params.GetInt("count", 10));
        var maxRtt = item.Params.GetDouble("max_rtt_ms", 5);
        using var ping = new Ping();
        var times = new List<long>();
        var lost = 0;
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var reply = await ping.SendPingAsync(target, 1000).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success) times.Add(reply.RoundtripTime); else lost++;
            }
            catch (PingException) { lost++; }
            if (i < count - 1) await Task.Delay(100, ct).ConfigureAwait(false);
        }
        result.Raw.Add(new RawExchange { Channel = "Host", Request = $"ping {target} x{count}", Response = $"Received {times.Count}, lost {lost}" });
        result.Measurements.Add(Measurement.Number("Packet Loss", 100.0 * lost / count, "%", null, 0, true, "0.0"));
        result.Measurements.Add(Measurement.Number("Average RTT", times.Count > 0 ? times.Average() : double.NaN, "ms", null, maxRtt, true, "0.0"));
        result.JudgeFromMeasurements($"Ping to {target} succeeded");
    }
}

/// <summary>
/// host.iperf：以太网吞吐 / 丢包测试。Agent 侧启动 iperf3 server，上位机运行 iperf3 client 并解析 JSON 结果。
/// mode: tcp_up / tcp_down / bidir / udp。
/// </summary>
public sealed class HostIperfExecutor : ITestExecutor
{
    public string Key => "host.iperf";
    public bool RequiresAgent(TestItemDefinition item) => true;

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var p = item.Params;
        var mode = p.GetString("mode", "tcp_up");
        var duration = Math.Max(1, p.GetInt("duration_s", 10));
        var minMbps = p.GetDouble("min_mbps", double.NaN);
        var maxLoss = p.GetDouble("max_loss_percent", double.NaN);
        double mbps, loss = 0;

        if (ctx.Simulated)
        {
            // 仿真：按链路速率估算，不启动外部进程
            var link = p.GetDouble("link_mbps", 100);
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(duration, 2)), ct).ConfigureAwait(false);
            var rng = Random.Shared;
            mbps = mode == "bidir" ? link * (1.84 + rng.NextDouble() * 0.06) : mode == "udp" ? Math.Min(link, 100) * 0.999 : link * (0.92 + rng.NextDouble() * 0.04);
            loss = mode == "udp" ? 0.002 : 0;
            result.Raw.Add(new RawExchange { Channel = "Host", Request = $"iperf3 (simulation) mode={mode} t={duration}s", Response = $"{mbps:0.0} Mbps" });
        }
        else
        {
            var agent = ctx.RequireAgent();
            var start = await agent.SendAsync("perf_eth_iperf", new JsonObject { ["action"] = "start_server", ["port"] = p.GetInt("port", 5201) }, 5000, null, ct).ConfigureAwait(false);
            if (!start.IsOk) throw new TestSetupException("Agent could not start the iperf3 server: " + start.ErrorMsg);
            var tooling = ctx.Project.Tooling;
            var host = ctx.Hub.ResolveAgentEndpoint(ctx.Profile, ctx.Project).Host;
            var useSwitch = p.GetString("tool", tooling.IperfTool).Equals(ToolingConfig.FkSwitch, StringComparison.OrdinalIgnoreCase);
            if (useSwitch && !string.IsNullOrWhiteSpace(tooling.SwitchTargetIp)) host = tooling.SwitchTargetIp.Trim();
            var args = $"-c {host} -p {p.GetInt("port", 5201)} -t {duration} -J" + mode switch
            {
                "tcp_down" => " -R",
                "bidir" => " --bidir",
                "udp" => $" -u -b {p.GetString("bandwidth", "100M")}",
                _ => "",
            };
            string json;
            if (useSwitch)
            {
                // 丰柯打流交换机：由交换机的 DUT 口作为 iperf3 客户端向被测板打流
                var boundSwitch = ctx.Hub.Station is not null
                    ? Scripts.ScriptLabViewExecutor.ResolveSwitchPortAddress(ctx)
                    : tooling.SwitchAddress;
                var fallbackSwitch = !string.IsNullOrWhiteSpace(boundSwitch) ? boundSwitch : tooling.SwitchAddress;
                var address = p.GetString("switch", fallbackSwitch);
                using var sw = new Comm.Fengke.FkSwitchClient();
                await Task.Run(() => sw.Connect(address), ct).ConfigureAwait(false);
                var output = await sw.RunAsync("iperf3 " + args, text => ExtractJson(text) is not null, (duration + 30) * 1000, ct).ConfigureAwait(false);
                json = ExtractJson(output)!;
                result.Raw.Add(new RawExchange { Channel = "FKSwitch", Request = $"[{address}] iperf3 {args}", Response = json.Length > 600 ? json[..600] + " ..." : json });
            }
            else
            {
                json = await RunProcessAsync(p.GetString("iperf_path", "iperf3.exe"), args, (duration + 20) * 1000, ct).ConfigureAwait(false);
                result.Raw.Add(new RawExchange { Channel = "Host", Request = "iperf3 " + args, Response = json.Length > 600 ? json[..600] + " ..." : json });
            }
            (mbps, loss) = ParseIperf(json, mode);
        }

        result.Measurements.Add(Measurement.Number(mode == "bidir" ? "Combined Uplink and Downlink Throughput" : "Throughput", mbps, "Mbps",
            double.IsNaN(minMbps) ? null : minMbps, null, !double.IsNaN(minMbps), "0.0"));
        if (mode == "udp")
            result.Measurements.Add(Measurement.Number("Packet Loss", loss, "%", null, double.IsNaN(maxLoss) ? null : maxLoss, !double.IsNaN(maxLoss), "0.0000"));
        result.JudgeFromMeasurements("Throughput meets the requirements");
    }

    /// <summary>
    /// 从交换机终端输出里取出完整的 iperf3 JSON（前后可能夹着命令回显和提示符）；还没输出完整时返回 null。
    /// </summary>
    public static string? ExtractJson(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        var candidate = text[start..(end + 1)];
        try
        {
            using var doc = JsonDocument.Parse(candidate);
            var root = doc.RootElement;
            return root.TryGetProperty("end", out _) || root.TryGetProperty("error", out _) ? candidate : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>解析 iperf3 -J 输出，返回 (Mbps, 丢包率%)。</summary>
    public static (double Mbps, double LossPercent) ParseIperf(string json, string mode)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err)) throw new InvalidOperationException("iperf3 error: " + err.GetString());
        var end = root.GetProperty("end");
        static double Bps(JsonElement e, string name) =>
            e.TryGetProperty(name, out var s) && s.TryGetProperty("bits_per_second", out var b) ? b.GetDouble() : 0;
        if (mode == "udp")
        {
            var sum = end.GetProperty("sum");
            return (sum.GetProperty("bits_per_second").GetDouble() / 1e6,
                sum.TryGetProperty("lost_percent", out var lp) ? lp.GetDouble() : 0);
        }
        var total = Bps(end, "sum_received");
        if (mode == "bidir") total += Bps(end, "sum_received_bidir_reverse");
        return (total / 1e6, 0);
    }

    public static async Task<string> RunProcessAsync(string file, string args, int timeoutMs, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        Process process;
        try { process = Process.Start(psi) ?? throw new TestSetupException($"Could not start {Path.GetFileName(file)}"); }
        catch (System.ComponentModel.Win32Exception)
        { throw new TestSetupException($"{file} was not found. Install iperf3 and set the iperf_path test parameter."); }
        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeoutMs > 0) timeout.CancelAfter(timeoutMs);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = ReadBoundedAsync(process.StandardError, 2048, timeout.Token);
            try
            {
                await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
                var output = await stdoutTask.ConfigureAwait(false);
                var stderr = await stderrTask.ConfigureAwait(false);
                if (process.ExitCode != 0 && (string.IsNullOrWhiteSpace(output) || ExtractJson(output) is null))
                {
                    var detail = string.IsNullOrWhiteSpace(stderr) ? "" : $": {stderr}";
                    throw new InvalidOperationException($"{Path.GetFileName(file)} exited with code {process.ExitCode}{detail}");
                }
                return output;
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { /* ignore */ }
                await ObserveCleanupAsync(process, stdoutTask, stderrTask).ConfigureAwait(false);
                if (ct.IsCancellationRequested) throw;
                var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "";
                var detail = string.IsNullOrWhiteSpace(stderr) ? "" : $": {stderr}";
                throw new TimeoutException($"{Path.GetFileName(file)} timed out after {timeoutMs} ms{detail}");
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new System.Text.StringBuilder(Math.Min(maxChars, 256));
        var buffer = new char[1024];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0) break;
            if (sb.Length < maxChars)
            {
                var take = Math.Min(read, maxChars - sb.Length);
                sb.Append(buffer, 0, take);
            }
        }
        return sb.ToString().Trim();
    }

    private static async Task ObserveCleanupAsync(Process process, Task stdoutTask, Task stderrTask)
    {
        using var cleanupCts = new CancellationTokenSource(2000);
        try { await process.WaitForExitAsync(cleanupCts.Token).ConfigureAwait(false); } catch { /* ignore */ }
        try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(cleanupCts.Token).ConfigureAwait(false); } catch { /* ignore */ }
    }
}

/// <summary>doip.activation：重新建立 DoIP 连接并验证路由激活（EE-ETH-05）。</summary>
public sealed class DoIpActivationExecutor : ITestExecutor
{
    public string Key => "doip.activation";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await ctx.Hub.ConnectEcuAsync(ctx.Profile, ctx.Project, ct).ConfigureAwait(false);
            result.Raw.Add(new RawExchange { Channel = "DoIP", Request = "Routing Activation Request (0x0005)", Response = "Routing Activation Response (0x0006) code=0x10", ElapsedMs = sw.Elapsed.TotalMilliseconds });
            result.Measurements.Add(Measurement.Text("Routing Activation", "Success", "Response code 0x10", true));
            result.Measurements.Add(Measurement.Number("Activation Time", sw.Elapsed.TotalMilliseconds, "ms", null, null, false, "0"));
        }
        catch (Exception e) when (e is DoIpException or System.Net.Sockets.SocketException or IOException)
        {
            result.Measurements.Add(Measurement.Text("Routing Activation", "Failed: " + e.Message, "Response code 0x10", false));
        }
        result.JudgeFromMeasurements($"DoIP routing activation succeeded ({ctx.Hub.EcuEndpoint})");
    }
}

/// <summary>按测试序列建立 Agent 或 ECU 连接。</summary>
public sealed class SequenceConnectionExecutor : ITestExecutor
{
    public string Key => SequenceConnection.Executor;
    public bool RequiresAgent(TestItemDefinition item) => item.Command == "Agent";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var agent = item.Command == "Agent";

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(item.TimeoutMs);
        var token = deadline.Token;
        var device = agent ? "Agent" : "ECU";
        string lastError = "";
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (agent) await ctx.Hub.ConnectAgentAsync(ctx.Profile, ctx.Project, token).ConfigureAwait(false);
                    else await ctx.Hub.ConnectEcuAsync(ctx.Profile, ctx.Project, token).ConfigureAwait(false);

                    var endpoint = agent ? ctx.Hub.AgentEndpoint : ctx.Hub.EcuEndpoint;
                    result.Measurements.Add(Measurement.Text(device, endpoint));
                    if (agent)
                    {
                        ctx.Run.AgentVersion = ctx.Hub.Agent.Version;
                        var expected = ctx.Profile.Agent.ExpectedVersion;
                        if (expected.Length > 0 && expected != ctx.Run.AgentVersion)
                            ctx.Warn(item.Id, $"Agent version {ctx.Run.AgentVersion} does not match expected version {expected}");
                    }
                    result.Status = TestStatus.Pass;
                    result.Message = $"{device} connected to {endpoint}";
                    return;
                }
                catch (Exception e) when (e is IOException or TimeoutException or System.Net.Sockets.SocketException or DoIpException)
                {
                    lastError = e.Message;
                    await Task.Delay(500, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result.Status = TestStatus.Fail;
            result.Message = $"{device} connection timed out ({item.TimeoutMs / 1000.0:0.###} s) {lastError}";
        }
    }
}

/// <summary>dv.poweron：上电并等待 DoIP 就绪（DV Step 1，超时默认 80 s）。</summary>
public sealed class DvPowerOnExecutor : ITestExecutor
{
    public string Key => "dv.poweron";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var timeoutSec = item.Params.GetInt("timeout_s", ctx.Profile.Diag.BootTimeoutSec);
        var voltage = item.Params.GetDouble("voltage", 14.0);
        var psu = ctx.Hub.PowerSupply;
        var shared = ctx.Hub.SharedBench;
        if (ctx.IsStationItem)
        {
            ctx.Info(item.Id, "A single-station run checks DoIP readiness on the powered ECU");
            result.Measurements.Add(Measurement.Text("Shared Supply Power-On", "Skipped"));
        }
        else if (shared is not null && item.Params.GetBool("power_cycle", true))
        {
            // 多工位共享一台程控电源：上电只做一次，其余工位等待同一次上电完成
            await ctx.Hub.DisconnectEcuAsync().ConfigureAwait(false);
            await shared.PowerCycleAsync(ctx.StationIndex, voltage, item.Params.GetInt("off_ms", 1000), ct).ConfigureAwait(false);
            if (shared.HasPowerSupply)
            {
                ctx.Info(item.Id, $"Shared power supply set to {voltage:0.0} V. Waiting for DoIP readiness ({timeoutSec} s timeout).");
                result.Measurements.Add(Measurement.Text("Power-On", $"{voltage:0.0} V (shared supply)", null, null));
            }
            else
            {
                ctx.Warn(item.Id, "The programmable supply is unconfigured. The DUT is assumed to be powered manually.");
                result.Measurements.Add(Measurement.Text("Power-On", "Manual (no programmable supply configured)", null, null));
            }
        }
        else if (psu is not null && item.Params.GetBool("power_cycle", true))
        {
            await ctx.Hub.DisconnectEcuAsync().ConfigureAwait(false);
            await psu.SetOutputAsync(false, ct).ConfigureAwait(false);
            await Task.Delay(item.Params.GetInt("off_ms", 1000), ct).ConfigureAwait(false);
            await psu.SetVoltageAsync(voltage, ct).ConfigureAwait(false);
            await psu.SetOutputAsync(true, ct).ConfigureAwait(false);
            ctx.Info(item.Id, $"Programmable power supply set to {voltage:0.0} V. Waiting for DoIP readiness ({timeoutSec} s timeout).");
            result.Measurements.Add(Measurement.Text("Power-On", $"{voltage:0.0} V", null, null));
        }
        else
        {
            ctx.Warn(item.Id, "The programmable supply is unconfigured. The DUT is assumed to be powered manually.");
            result.Measurements.Add(Measurement.Text("Power-On", "Manual (no programmable supply configured)", null, null));
        }

        var sw = Stopwatch.StartNew();
        string lastError = "";
        var attempts = 0;
        while (sw.Elapsed.TotalSeconds < timeoutSec)
        {
            ct.ThrowIfCancellationRequested();
            attempts++;
            try
            {
                await ctx.Hub.ConnectEcuAsync(ctx.Profile, ctx.Project, ct).ConfigureAwait(false);
                result.Raw.Add(new RawExchange { Channel = "DoIP", Request = "Routing Activation Request (0x0005)", Response = $"Activation succeeded on attempt {attempts}", ElapsedMs = sw.Elapsed.TotalMilliseconds });
                result.Measurements.Add(Measurement.Number("DoIP Readiness Time", sw.Elapsed.TotalSeconds, "s", null, timeoutSec, true, "0.0"));
                result.JudgeFromMeasurements($"DoIP ready after {sw.Elapsed.TotalSeconds:0.0} s");
                if (ctx.IsStationItem)
                {
                    result.Status = TestStatus.Warn;
                    result.Message += ". Shared supply power-on was skipped for the single-station run.";
                }
                return;
            }
            catch (Exception e) when (e is DoIpException or System.Net.Sockets.SocketException or IOException)
            {
                lastError = e.Message;
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
        result.Measurements.Add(Measurement.Text("DoIP Ready", $"Timeout ({timeoutSec} s)", "Activation succeeded", false));
        result.Status = TestStatus.Fail;
        result.Message = $"DoIP readiness timed out after {timeoutSec} s and {attempts} attempts: {lastError}";
    }
}

/// <summary>dv.cansignals：设置前置 CAN 信号（BCM_ON2C、VehicleSpeed），并用 DID 0x0328 复核车速条件（DV Step 2）。</summary>
public sealed class DvCanSignalsExecutor : ITestExecutor
{
    public string Key => "dv.cansignals";
    public bool RequiresAgent(TestItemDefinition item) => true;

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var signals = item.Params["signals"] as JsonArray ?? new JsonArray();
        if (ctx.Hub.AgentConnected)
        {
            var p = new JsonObject { ["signals"] = signals.DeepClone() };
            var resp = await ctx.Hub.Agent.SendAsync("can_signal_inject", p, item.TimeoutMs, null, ct).ConfigureAwait(false);
            result.Raw.Add(new RawExchange { Channel = "Agent", Request = "can_signal_inject " + p.ToJsonString(), Response = $"{resp.Status} {resp.Result?.ToJsonString()}" });
            result.Measurements.Add(Measurement.Text("CAN Signal Injection", resp.IsOk ? $"Sent {signals.Count} signals" : "Failed: " + resp.ErrorMsg, "Transmission succeeded", resp.IsOk));
        }
        else
        {
            result.Status = TestStatus.Skipped;
            result.Message = "Agent is disconnected. CAN preconditions skipped.";
            return;
        }

        if (ctx.Hub.EcuConnected)
        {
            try
            {
                var data = await ctx.Hub.Uds!.ReadDidAsync(0x0328, ct, result.Raw).ConfigureAwait(false);
                var ok = data.Length >= 1 && data[0] == 0x00;
                result.Measurements.Add(Measurement.Text("Vehicle Speed Check (DID 0328)", ok ? "0x00 OK" : $"0x{(data.Length > 0 ? data[0] : 0xFF):X2} NOK", "0x00 (vehicle speed ≤ 3 km/h)", ok));
            }
            catch (Exception e) when (e is Comm.Uds.UdsNegativeResponseException or TimeoutException)
            {
                result.Measurements.Add(Measurement.Text("Vehicle Speed Check (DID 0328)", "Could not read: " + e.Message, null, null));
            }
        }
        result.JudgeFromMeasurements("CAN preconditions applied");
    }
}

/// <summary>instrument.current：在各供电电压下记录整机电流并判定（DV Step 10）。</summary>
public sealed class InstrumentCurrentExecutor : ITestExecutor
{
    public string Key => "instrument.current";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        result.Section = "current";
        if (ctx.IsStationItem)
        {
            result.Status = TestStatus.Skipped;
            result.Message = "The current sweep uses the shared supply and is skipped for single-station runs";
            return;
        }
        var shared = ctx.Hub.SharedBench;
        var canMeasure = shared is not null
            ? shared.HasMeter && shared.HasPowerSupply
            : ctx.Hub.CurrentMeter is not null && ctx.Hub.PowerSupply is not null;
        if (ctx.Run.Mode == RunMode.DvPvAuto && (ctx.Profile.Currents.Count == 0 || !canMeasure))
        {
            result.Status = TestStatus.Skipped;
            result.Message = "Current logging skipped. Current specifications or instrument settings are missing.";
            return;
        }
        if (shared is not null)
        {
            await MeasureSharedAsync(shared, item, result, ctx, ct).ConfigureAwait(false);
            return;
        }
        var meter = ctx.Hub.CurrentMeter ?? throw new TestSetupException("Configure a current measurement instrument in Project Settings");
        var psu = ctx.Hub.PowerSupply;
        var settle = ctx.Simulated ? 150 : ctx.Project.Instruments.SettleMs;
        double? current = null;
        var nominal = item.Params.GetDouble("restore_voltage", 14.0);
        Exception? measureError = null;
        try
        {
            foreach (var spec in ctx.Profile.Currents)
            {
                ct.ThrowIfCancellationRequested();
                if (psu is not null && current != spec.Voltage)
                {
                    await psu.SetVoltageAsync(spec.Voltage, ct).ConfigureAwait(false);
                    await Task.Delay(settle, ct).ConfigureAwait(false);
                    current = spec.Voltage;
                }
                var ma = await meter.MeasureCurrentmAAsync(ct).ConfigureAwait(false);
                result.Raw.Add(new RawExchange { Channel = "Instrument", Request = $"Set {spec.Voltage:0.0} V and measure current", Response = $"{ma:0.0} mA" });
                result.Measurements.Add(Measurement.Number($"{spec.Label} @ {spec.Voltage:0.#} V", ma, "mA", spec.MinmA, spec.MaxmA, true, "0.0"));
            }
        }
        catch (Exception ex)
        {
            measureError = ex;
            throw;
        }
        finally
        {
            if (psu is not null)
            {
                try
                {
                    await psu.SetVoltageAsync(nominal, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception restoreEx) when (measureError is not null)
                {
                    ctx.Log(new LogEntry(DateTime.Now, item.Id, "WARN", $"Failed to restore nominal voltage {nominal:0.#} V after current measurement error: {restoreEx.Message}"));
                }
            }
        }
        result.JudgeFromMeasurements("System current is within specification at all voltages");
    }

    /// <summary>
    /// 多工位共享电源：等所有工位到达本步骤后统一扫描。电流表测到的是全部供电工位的总电流，
    /// 因此按“单台规格 × 供电工位数”判定总电流，并记录折算到单工位的平均值。
    /// </summary>
    private static async Task MeasureSharedAsync(SharedBenchCoordinator shared, TestItemDefinition item, TestResult result,
        TestContext ctx, CancellationToken ct)
    {
        var settle = ctx.Simulated ? 150 : ctx.Project.Instruments.SettleMs;
        ctx.Info(item.Id, "Waiting for the other stations to reach current logging before changing the shared supply voltage");
        var sweep = await shared.MeasureSweepAsync(ctx.StationIndex, ctx.Profile.Currents.Select(c => c.Voltage).ToList(),
            settle, item.Params.GetDouble("restore_voltage", 14.0), ct).ConfigureAwait(false);
        var n = sweep.PoweredStations;
        if (sweep.ChannelmA is { } perChannel)
        {
            // 分路采集（丰柯静态电流采集模块）：优先使用工位显式绑定的采集器通道，否则按首通道 + 工位序号连续顺延
            var boundCollector = ctx.Hub.Bench?.Station(ctx.StationIndex)?.CollectorChannel is int bc && bc >= 1
                ? bc
                : ctx.Project.Uts.GetStationBinding(ctx.StationIndex)?.CollectorChannel ?? 0;
            var channel = boundCollector >= 1 && (boundCollector != ctx.StationIndex + 1 || sweep.FirstStationChannel == 0)
                ? boundCollector - 1
                : sweep.FirstStationChannel + ctx.StationIndex;
            result.Measurements.Add(Measurement.Text("Current Input", $"Input {channel + 1}", null, null));
            foreach (var spec in ctx.Profile.Currents)
            {
                if (!perChannel.TryGetValue(spec.Voltage, out var values)) continue;
                var name = $"{spec.Label} @ {spec.Voltage:0.#} V";
                if (channel >= values.Count || double.IsNaN(values[channel]))
                {
                    result.Measurements.Add(Measurement.Text(name, "<No data for this input>", $"{spec.MinmA:0.#} ~ {spec.MaxmA:0.#} mA", false));
                    continue;
                }
                result.Raw.Add(new RawExchange { Channel = "FKCollector", Request = $"Shared supply at {spec.Voltage:0.0} V. Measuring input {channel + 1}.", Response = $"{values[channel]:0.000} mA" });
                result.Measurements.Add(Measurement.Number(name, values[channel], "mA", spec.MinmA, spec.MaxmA, true, "0.000"));
            }
            result.JudgeFromMeasurements("System current for this station is within specification");
            return;
        }
        result.Measurements.Add(Measurement.Text("Stations Powered by Shared Supply", n.ToString(), null, null));
        foreach (var spec in ctx.Profile.Currents)
        {
            if (!sweep.TotalmA.TryGetValue(spec.Voltage, out var total)) continue;
            result.Raw.Add(new RawExchange { Channel = "Instrument", Request = $"Shared supply at {spec.Voltage:0.0} V. Measuring total current.", Response = $"{total:0.0} mA ({n} stations)" });
            var m = Measurement.Number($"{spec.Label} @ {spec.Voltage:0.#} V Total Current", total, "mA", spec.MinmA * n, spec.MaxmA * n, true, "0.0");
            m.Expected = $"{spec.MinmA * n:0.#} ~ {spec.MaxmA * n:0.#} mA ({n} × {spec.MinmA:0.#} ~ {spec.MaxmA:0.#})";
            result.Measurements.Add(m);
            result.Measurements.Add(Measurement.Number($"{spec.Label} @ {spec.Voltage:0.#} V Average per Station", total / n, "mA", spec.MinmA, spec.MaxmA, false, "0.0"));
        }
        result.JudgeFromMeasurements($"Shared supply total current is within specification for {n} stations");
    }
}

/// <summary>ee.powerloss：异常掉电恢复，循环掉电/上电并验证 Agent 可连接、文件系统完整（EE-P-03）。</summary>
public sealed class PowerLossExecutor : ITestExecutor
{
    public string Key => "ee.powerloss";
    public bool RequiresAgent(TestItemDefinition item) => true;

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var psu = ctx.Hub.PowerSupply ?? throw new TestSetupException("Configure a programmable power supply in Project Settings to run power cycling");
        ctx.RequireAgent();
        var cycles = Math.Max(1, item.Params.GetInt("cycles", 5));
        var bootTimeout = item.Params.GetInt("boot_timeout_s", ctx.Profile.Diag.BootTimeoutSec);
        var ecuWasConnected = ctx.Hub.EcuConnected;
        for (var i = 1; i <= cycles; i++)
        {
            ct.ThrowIfCancellationRequested();
            await psu.SetOutputAsync(false, ct).ConfigureAwait(false);
            await Task.Delay(item.Params.GetInt("off_ms", 1000), ct).ConfigureAwait(false);
            await psu.SetOutputAsync(true, ct).ConfigureAwait(false);
            var sw = Stopwatch.StartNew();
            var connected = false;
            while (sw.Elapsed.TotalSeconds < bootTimeout && !connected)
            {
                try
                {
                    await ctx.Hub.ConnectAgentAsync(ctx.Profile, ctx.Project, ct).ConfigureAwait(false);
                    connected = true;
                }
                catch (Exception e) when (e is TimeoutException or System.Net.Sockets.SocketException or IOException)
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
            }
            if (!connected)
            {
                result.Measurements.Add(Measurement.Text($"Cycle {i}", "Agent could not reconnect", "Agent reachable", false));
                break;
            }
            var fs = await ctx.Hub.Agent.SendAsync("ee_fs_check", null, 10000, null, ct).ConfigureAwait(false);
            var fsOk = fs.IsOk && fs.Result?["fs_ok"]?.ToString().Equals("true", StringComparison.OrdinalIgnoreCase) == true;
            result.Raw.Add(new RawExchange { Channel = "Agent", Request = $"cycle {i}: ee_fs_check", Response = $"{fs.Status} {fs.Result?.ToJsonString()}", ElapsedMs = sw.Elapsed.TotalMilliseconds });
            result.Measurements.Add(Measurement.Text($"Cycle {i}", $"Agent reconnected in {sw.Elapsed.TotalSeconds:0.0} s. File system: {(fsOk ? "intact" : "error")}", "Agent reachable and file system intact", fsOk));
            ctx.Info(item.Id, $"Power cycle {i}/{cycles} complete");
        }
        if (ecuWasConnected)
        {
            try { await ctx.Hub.ConnectEcuAsync(ctx.Profile, ctx.Project, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { ctx.Warn(item.Id, "Could not reconnect the ECU diagnostic channel: " + e.Message); }
        }
        result.JudgeFromMeasurements($"Recovered successfully after all {cycles} power cycles");
    }
}

/// <summary>host.uart：PC 串口（FT234XD）发送测试串，Agent 侧回环，验证收发一致（EE-UART-01/02）。</summary>
public sealed class HostUartExecutor : ITestExecutor
{
    public string Key => "host.uart";
    public bool RequiresAgent(TestItemDefinition item) => true;

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var agent = ctx.RequireAgent();
        var com = item.Params.GetString("com_port");
        var bauds = (item.Params["bauds"] as JsonArray)?.Select(n => n!.GetValue<int>()).ToList() ?? new List<int> { 115200 };
        if (!ctx.Simulated && string.IsNullOrWhiteSpace(com))
            throw new TestSetupException("Set the PC serial port in com_port, such as COM5");
        const string pattern = "M57-UART-LOOPBACK-0123456789-ABCDEFGHIJKLMNOPQRSTUVWXYZ\n";
        foreach (var baud in bauds)
        {
            ct.ThrowIfCancellationRequested();
            var p = new JsonObject { ["port"] = item.Params.GetString("uart_dev", "/dev/ttyS0"), ["baud"] = baud, ["mode"] = "echo", ["duration_ms"] = 3000 };
            var resp = await agent.SendAsync("ee_uart_loopback", p, item.TimeoutMs, null, ct).ConfigureAwait(false);
            result.Raw.Add(new RawExchange { Channel = "Agent", Request = "ee_uart_loopback " + p.ToJsonString(), Response = $"{resp.Status} {resp.Result?.ToJsonString()}" });
            if (!resp.IsOk)
            {
                result.Measurements.Add(Measurement.Text($"{baud} bps Loopback", "Agent could not start loopback: " + resp.ErrorMsg, "TX and RX match", false));
                continue;
            }
            if (ctx.Simulated)
            {
                result.Measurements.Add(Measurement.Text($"{baud} bps Loopback", "TX and RX match (simulated serial port)", "TX and RX match", true));
                continue;
            }
            try
            {
                using var port = new SerialPort(com, baud, Parity.None, 8, StopBits.One) { ReadTimeout = 2000, WriteTimeout = 2000, NewLine = "\n" };
                port.Open();
                port.DiscardInBuffer();
                port.Write(pattern);
                var echo = await Task.Run(() => port.ReadLine(), ct).ConfigureAwait(false);
                var same = echo.TrimEnd('\r') == pattern.TrimEnd('\n');
                result.Measurements.Add(Measurement.Text($"{baud} bps Loopback", same ? "TX and RX match" : $"Mismatch: {echo}", "TX and RX match", same));
            }
            catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
            {
                result.Measurements.Add(Measurement.Text($"{baud} bps Loopback", "Serial port error: " + e.Message, "TX and RX match", false));
            }
        }
        result.JudgeFromMeasurements("UART loopback data matches");
    }
}

/// <summary>host.usb：USB 调试口枚举与插拔稳定性（EE-USB-01/02），以 PC 串口号是否出现作为识别依据。</summary>
public sealed class HostUsbExecutor : ITestExecutor
{
    public string Key => "host.usb";

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var com = item.Params.GetString("com_port");
        var cycles = item.Params.GetInt("replug_cycles", 0);
        if (ctx.Simulated)
        {
            result.Measurements.Add(Measurement.Text("USB Device Enumeration", "FT234XD detected (simulation)", "Detected", true));
            if (cycles > 0) result.Measurements.Add(Measurement.Number("Successful Reconnects", cycles, "times", cycles, null, true, "0"));
            result.JudgeFromMeasurements("USB debug port detected");
            return;
        }
        if (string.IsNullOrWhiteSpace(com)) throw new TestSetupException("Set com_port to the PC serial port for the FT234XD");
        bool Present() => SerialPort.GetPortNames().Contains(com, StringComparer.OrdinalIgnoreCase);

        if (cycles <= 0)
        {
            var ok = Present();
            result.Measurements.Add(Measurement.Text("USB Device Enumeration", ok ? $"{com} detected" : $"{com} not found", "Detected", ok));
        }
        else
        {
            ctx.Info(item.Id, $"Disconnect and reconnect the USB debug cable {cycles} times ({item.TimeoutMs / 1000} s timeout)");
            var sw = Stopwatch.StartNew();
            var count = 0;
            var last = Present();
            while (count < cycles && sw.ElapsedMilliseconds < item.TimeoutMs)
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
                var now = Present();
                if (now && !last) { count++; ctx.Info(item.Id, $"Reconnect {count} detected"); }
                last = now;
            }
            result.Measurements.Add(Measurement.Number("Successful Reconnects", count, "times", cycles, null, true, "0"));
        }
        result.JudgeFromMeasurements("USB debug port detected");
    }
}

/// <summary>执行器注册表（插件层）：按键值查找执行器，可在运行时扩展。</summary>
public sealed class ExecutorRegistry
{
    private readonly Dictionary<string, ITestExecutor> _map = new(StringComparer.OrdinalIgnoreCase);

    public static ExecutorRegistry CreateDefault()
    {
        var r = new ExecutorRegistry();
        r.Register(new SequenceConnectionExecutor());
        r.Register(new AgentExecutor());
        r.Register(new HostPingExecutor());
        r.Register(new HostIperfExecutor());
        r.Register(new HostUartExecutor());
        r.Register(new HostUsbExecutor());
        r.Register(new DoIpActivationExecutor());
        r.Register(new PowerLossExecutor());
        r.Register(new DvPowerOnExecutor());
        r.Register(new DvCanSignalsExecutor());
        r.Register(new InstrumentCurrentExecutor());
        r.Register(new UdsSessionExecutor());
        r.Register(new UdsUnlockExecutor());
        r.Register(new UdsFloatsExecutor());
        r.Register(new UdsVersionsExecutor());
        r.Register(new UdsBootCounterExecutor());
        r.Register(new UdsDtcReadExecutor());
        r.Register(new UdsDtcClearExecutor());
        r.Register(new UdsFaultsExecutor());
        r.Register(new UdsLoadExecutor());
        r.Register(new UdsRttExecutor());
        r.Register(new UdsTempMonitorExecutor());
        r.Register(new Scripts.ScriptUdsExecutor());       // 表格脚本的通用步骤
        r.Register(new Scripts.ScriptWaitExecutor());
        r.Register(new Scripts.FigKeyExecutor());
        r.Register(new Scripts.ScriptCanExecutor());
        r.Register(new Scripts.ScriptCanOffExecutor());
        r.Register(new Scripts.ScriptDbcExecutor());       // 原有台架工作簿的 CANDBC 步骤
        r.Register(new Scripts.ScriptLabViewExecutor());   // LabVIEW 扩展步骤（RSU/ADO/PWM/Current/Voltage/DMM/AI/LVDS/Eth/SSH/LIN）
        r.Register(new Scripts.ScriptUnavailableExecutor());
        return r;
    }

    public void Register(ITestExecutor executor) => _map[executor.Key] = executor;

    public ITestExecutor? Find(string key) => _map.TryGetValue(key, out var e) ? e : null;

    public IEnumerable<string> Keys => _map.Keys;
}
