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
    private static void ExecuteLin(Match linMatch, string command, string minText, string frameText, bool violate,
        TestResult result, TestContext ctx, CancellationToken ct)
    {
        var chText = linMatch.Groups[1].Success
            ? linMatch.Groups[1].Value
            : linMatch.Groups[2].Success ? linMatch.Groups[2].Value : "1";
        if (!int.TryParse(chText, out var channel) || channel is < 1 or > 4)
            throw new TestSetupException($"Invalid LIN channel '{chText}' in '{linMatch.Value}'. Expected 1..4.");
        if (!ctx.Simulated)
        {
            if (ctx.Hub.Bench?.Station(ctx.StationIndex)?.LegacyLinChannels?.GetValueOrDefault(channel) is not { Master: false } ||
                string.IsNullOrWhiteSpace(frameText))
                throw new TestSetupException($"LIN{channel} requires a configured LIN slave channel and a CAN-Diag response frame.");
            var message = CanMessage.Parse(frameText);
            if (message.Id > 0x3F || message.Data.Length is < 1 or > 8)
                throw new TestSetupException($"Invalid slave response frame for LIN{channel}.");
            ct.ThrowIfCancellationRequested();
            var adapter = ctx.Hub.RequireScriptLin(channel, ctx.Project);
            var frame = new LinFrame((byte)message.Id, message.Data, MsgType: FkNative.LinMsgTypeSlaveWrite);
            if (!adapter.StartSchedule([(frame, 0u)]))
                throw new IOException($"LIN{channel} could not register the slave response with FKVCI.");
            result.Measurements.Add(Measurement.Text($"LIN{channel} configured", message.ToString(), null, true));
            result.JudgeFromMeasurements("LIN slave response registered");
            return;
        }
        var lin = ctx.Hub.RequireScriptLin(channel, ctx.Project);

        var idTokens = minText.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ids = new List<byte>();
        foreach (var tok in idTokens)
        {
            var clean = tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? tok[2..] : tok;
            if (byte.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id))
                ids.Add((byte)(id & 0x3F));
        }
        if (ids.Count == 0) ids.Add(0x20);

        var simFail = ctx.Simulated && violate;
        foreach (var id in ids)
        {
            var tx = new LinFrame(id, [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08], EnhancedChecksum: true);
            var rx = lin.Transmit(tx);
            result.Raw.Add(new RawExchange
            {
                Channel = $"LIN{channel}",
                Request = $"ID=0x{tx.LinId:X2} PID=0x{tx.Pid:X2} CS=0x{tx.Checksum:X2}",
                Response = simFail ? " (error)" : $"RX {ScriptFormat.Hex(rx.Data)} (PID=0x{rx.Pid:X2})",
            });
            result.Measurements.Add(Measurement.Text($"{(command.Length > 0 ? command : "LIN")} 0x{id:X2}", ScriptFormat.Hex(rx.Data), null, !simFail));
        }
        result.JudgeFromMeasurements($"LIN{channel} exchanged {ids.Count} frame(s)");
    }

    private static void ExecuteSsh(Match sshMatch, string command, TestResult result, TestContext ctx)
    {
        var slot = int.TryParse(sshMatch.Groups[1].Value, out var s) ? s : 1;
        var op = sshMatch.Groups[2].Value.ToUpperInvariant();
        var ssh = ctx.Hub.RequireScriptSsh(slot);

        if (op == "INIT")
        {
            var host = slot switch
            {
                1 => ResolveSwitchIp(ctx),
                2 => ctx.Project.Uts.Eth2SwitchIp,
                3 => ctx.Project.Uts.Eth3SwitchIp,
                4 => ctx.Project.Uts.Eth4SwitchIp,
                _ => ctx.Project.Uts.PcIp1,
            };
            if (!ctx.Simulated && string.IsNullOrWhiteSpace(host))
                throw new TestSetupException($"SSH{slot} target IP is not configured");
            var user = ctx.Project.Uts.SshUsername;
            if (string.IsNullOrWhiteSpace(user))
            {
                if (!ctx.Simulated) throw new TestSetupException($"SSH{slot} user is not configured");
                user = "simulator";
            }
            var password = ctx.Simulated ? "" : Environment.GetEnvironmentVariable("M57_LABVIEW_SSH_PASSWORD") ?? "";
            var ok = ssh.Connect(host, 22, user, password, Math.Max(1000, ctx.Project.Uts.SshTimeoutMs) / 1000);
            result.Measurements.Add(Measurement.Text($"SSH{slot} Connect", host, null, ok));
        }
        else if (op == "STOP")
        {
            ssh.StopAsyncCommand();
            ssh.Close();
            result.Measurements.Add(Measurement.Text($"SSH{slot} Stop", "Closed", null, true));
        }
        else
        {
            if (!ctx.Simulated && !ssh.IsConnected)
                throw new TestSetupException($"SSH{slot} is not connected (run SSH{slot}_Init first)");
            if (!ctx.Simulated && string.IsNullOrWhiteSpace(command))
                throw new TestSetupException($"SSH{slot}_W command is empty");
            var outText = ssh.ExecuteCommand(command);
            var shown = outText.Length > 80 ? outText[..80] + "…" : outText;
            result.Measurements.Add(Measurement.Text($"SSH{slot} Cmd", string.IsNullOrWhiteSpace(shown) ? command : shown.Replace('\n', ' '), null, true));
        }
        result.JudgeFromMeasurements();
    }

    /// <summary>TSN (1000M T1 交换机 iperf3) 实测打流吞吐量与丢包率上报数据。</summary>
    public sealed record TsnTrafficReport(
        int StationIndex,
        int Slot,
        string Label,
        DateTime StartedAt,
        DateTime FinishedAt,
        bool IsRunning,
        double TargetMbps,
        double AvgMbps,
        double LossPct,
        IReadOnlyList<(double OffsetSec, double Mbps)> Samples);

    /// <summary>当 TSNS 启动打流或 TSNR 下载解析完 iperf3 逐秒吞吐量日志时触发，供实时监控面板绘制通道以太网打流曲线。</summary>
    public static event Action<TsnTrafficReport>? TsnTrafficReported;

    private static readonly ConcurrentDictionary<(int Station, int Slot), (string Endpoint, string RemoteLog, DateTime StartedAt, string Label, double TargetMbps)> TsnActiveLogs = new();

    internal static void ClearTsnActiveLogs(int stationIndex)
    {
        foreach (var key in TsnActiveLogs.Keys)
        {
            if (key.Station == stationIndex)
                TsnActiveLogs.TryRemove(key, out _);
        }
    }

    internal static (List<(double OffsetSec, double Mbps)> Samples, double AvgMbps) ParseIperf3Throughput(string content)
    {
        var samples = new List<(double OffsetSec, double Mbps)>();
        if (string.IsNullOrWhiteSpace(content)) return (samples, double.NaN);

        var intervalRegex = new Regex(
            @"\[\s*\d+\s*\]\s+(\d+(?:\.\d+)?)\s*-\s*(\d+(?:\.\d+)?)\s*sec\s+\S+\s+\S+\s+(\d+(?:\.\d+)?)\s+(G|M|K)?bits/sec(.*)$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);

        double? receiverMbps = null;
        double? senderMbps = null;
        foreach (Match m in intervalRegex.Matches(content))
        {
            if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t0) ||
                !double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t1) ||
                !double.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                continue;

            var prefix = m.Groups[4].Value.ToUpperInvariant();
            var mbps = prefix switch
            {
                "G" => val * 1000.0,
                "M" => val,
                "K" => val / 1000.0,
                _ => val / 1_000_000.0,
            };
            var tail = m.Groups[5].Value;
            if (tail.Contains("receiver", StringComparison.OrdinalIgnoreCase))
            {
                receiverMbps = mbps;
                continue;
            }
            if (tail.Contains("sender", StringComparison.OrdinalIgnoreCase))
            {
                senderMbps = mbps;
                continue;
            }
            // 逐秒区间行（如 0.00-1.00 sec, 1.00-2.00 sec），排除总汇总行（如 0.00-10.00 sec）
            var span = t1 - t0;
            if (span is > 0.1 and <= 2.5)
                samples.Add((t1, mbps));
        }

        var avg = receiverMbps ?? senderMbps ?? (samples.Count > 0 ? samples.Average(s => s.Mbps) : double.NaN);
        return (samples, avg);
    }

    private static double ParseTargetBandwidthMbps(string cmd)
    {
        var m = Regex.Match(cmd, @"-b\s+(\d+(?:\.\d+)?)\s*([GMK])?", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            return double.NaN;
        return m.Groups[2].Value.ToUpperInvariant() switch
        {
            "G" => val * 1000.0,
            "K" => val / 1000.0,
            _ => val,
        };
    }

    private static async Task ExecuteEthernetOrSwitchAsync(string lvType, string command, string tsnCmd, double? min, double? max, string unit, bool violate, TestResult result, TestContext ctx, CancellationToken ct)
    {
        if (lvType.StartsWith("Eth", StringComparison.OrdinalIgnoreCase) && !lvType.StartsWith("ETH_", StringComparison.OrdinalIgnoreCase) && IpRegex().Match(command) is { Success: true } ipMatch)
        {
            var ip = ipMatch.Value;
            var isBoolUnit = unit.Equals("bool", StringComparison.OrdinalIgnoreCase);
            if (!ctx.Simulated)
            {
                var countMatch = Regex.Match(command, @"-(?:n|c)\s+(\d+)", RegexOptions.IgnoreCase);
                var timeoutMatch = Regex.Match(command, @"-w\s+(\d+)", RegexOptions.IgnoreCase);
                var attempts = countMatch.Success && int.TryParse(countMatch.Groups[1].Value, out var n) ? Math.Clamp(n, 2, 10) : 3;
                var pingTimeoutMs = timeoutMatch.Success && int.TryParse(timeoutMatch.Groups[1].Value, out var w) ? Math.Clamp(w, 200, 3000) : 1000;
                attempts = Math.Max(attempts, 3);
                pingTimeoutMs = Math.Max(pingTimeoutMs, 500);

                var (ok, rttMs, detail) = await ExecuteMultiHomedPingAsync(lvType, ip, ctx.StationIndex, attempts, pingTimeoutMs, ct).ConfigureAwait(false);
                if (isBoolUnit)
                    result.Measurements.Add(Measurement.Number(command, ok ? 1 : 0, "bool", min ?? 1, max ?? 1, format: "0"));
                else
                    result.Measurements.Add(Measurement.Number($"Ping {ip}", ok ? rttMs : -1, "ms", 0, 1500));
                if (!ok)
                {
                    result.Status = TestStatus.Fail;
                    result.Message = $"Ping {ip} failed ({detail})";
                    return;
                }
                result.JudgeFromMeasurements($"Ping {ip} succeeded ({detail})");
                return;
            }
            else
            {
                if (isBoolUnit)
                    result.Measurements.Add(Measurement.Number(command, violate ? 0 : 1, "bool", min ?? 1, max ?? 1, format: "0"));
                else
                    result.Measurements.Add(Measurement.Number($"Ping {ip}", violate ? 9999 : 0.8, "ms", 0, 1000));
            }
            result.JudgeFromMeasurements($"Ping {ip} succeeded");
            return;
        }

        if (!ctx.Simulated)
        {
            var tsnStartMatch = Regex.Match(lvType, @"^TSNS(\d+)$", RegexOptions.IgnoreCase);
            var tsnReadMatch = Regex.Match(lvType, @"^TSNR(\d+)$", RegexOptions.IgnoreCase);
            var endpoints = ctx.Hub.Bench?.Station(ctx.StationIndex)?.LegacySwitchEndpoints;
            if (tsnStartMatch.Success && endpoints is { Count: > 0 })
            {
                var slot = int.Parse(tsnStartMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                var key = $"TestIP_{slot}";
                if (!endpoints.TryGetValue(key, out var endpoint))
                    throw new TestSetupException($"{lvType} requires '{key}' in SwitchConfig.");
                var rawCmd = !string.IsNullOrWhiteSpace(tsnCmd) ? tsnCmd : command;
                if (string.IsNullOrWhiteSpace(rawCmd))
                    throw new TestSetupException($"{lvType} command is empty.");
                var safeTag = Regex.Replace(command.Length > 0 ? command : lvType, @"[^A-Za-z0-9_\-]", "_");
                var remoteLog = $"/tmp/Module{ctx.StationIndex + 1}_{DateTime.Now:yyyy-MM-dd_HHmmss}_{safeTag}.txt";
                var fullCmd = rawCmd.Contains("--logfile", StringComparison.OrdinalIgnoreCase)
                    ? rawCmd
                    : $"{rawCmd} --logfile {remoteLog}";
                // 进程内调用与 worker 共用同一套实例复用逻辑：每个地址一个实例，TSNR 和在线探测接着用
                var startedAt = DateTime.Now;
                var label = command.Length > 0 ? command : lvType;
                var targetMbps = ParseTargetBandwidthMbps(rawCmd);
                if (NativeWorkerProxy.IsSupported)
                    NativeWorkerProxy.NwSwitch.SwitchSend(endpoint, fullCmd);
                else
                    NativeWorkerHost.SwitchSend(FkSwitchInstanceCache.Shared, endpoint, fullCmd);
                TsnActiveLogs[(ctx.StationIndex, slot)] = (endpoint, remoteLog, startedAt, label, targetMbps);
                TsnTrafficReported?.Invoke(new TsnTrafficReport(
                    ctx.StationIndex, slot, label, startedAt, startedAt, IsRunning: true,
                    targetMbps, double.NaN, double.NaN, Array.Empty<(double, double)>()));
                result.Measurements.Add(Measurement.Text(label, "1", null, true));
                result.JudgeFromMeasurements($"{lvType} sent to {endpoint}");
                return;
            }
            if (tsnReadMatch.Success && endpoints is { Count: > 0 })
            {
                var slot = int.Parse(tsnReadMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                if (!TsnActiveLogs.TryGetValue((ctx.StationIndex, slot), out var job))
                    throw new TestSetupException($"{lvType} requires TSNS{slot} to be executed first.");
                var localTmp = Path.Combine(Path.GetTempPath(), $"tsn_m{ctx.StationIndex + 1}_s{slot}_{Guid.NewGuid():N}.txt");
                try
                {
                    if (NativeWorkerProxy.IsSupported)
                        NativeWorkerProxy.NwSwitch.SwitchDownload(job.Endpoint, job.RemoteLog, localTmp);
                    else
                        NativeWorkerHost.SwitchDownload(FkSwitchInstanceCache.Shared, job.Endpoint, job.RemoteLog, localTmp);
                    var content = File.Exists(localTmp) ? await File.ReadAllTextAsync(localTmp, ct).ConfigureAwait(false) : "";
                    // 原始打流输出随结果带回，测试数据目录按 CCU 模板存到 Module{N}\Module{N}_{命令}\（解析失败也保留，便于排查）
                    result.Raw.Add(new RawExchange
                    {
                        Time = DateTime.Now,
                        Channel = Cycle.FigKeyLog.IperfLogChannel,
                        Request = Path.GetFileName(job.RemoteLog),
                        Response = content.Length > 0 ? content : $"(no iperf3 output downloaded from {job.RemoteLog})",
                    });
                    var lossMatches = Regex.Matches(content, @"\(\s*(\d+(?:\.\d+)?)%\s*\)");
                    if (lossMatches.Count == 0 || !double.TryParse(lossMatches[^1].Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var lossPct))
                        throw new InvalidDataException($"Could not parse iperf3 packet loss from {job.RemoteLog}.");
                    var (samples, avgMbps) = ParseIperf3Throughput(content);
                    TsnTrafficReported?.Invoke(new TsnTrafficReport(
                        ctx.StationIndex, slot, job.Label, job.StartedAt, DateTime.Now, IsRunning: false,
                        job.TargetMbps, avgMbps, lossPct, samples));
                    if (!double.IsNaN(avgMbps))
                    {
                        result.Raw.Add(new RawExchange
                        {
                            Channel = $"ETH-P{slot + 4}",
                            Request = job.Label,
                            Response = $"Avg {avgMbps:0.0} Mbps, Loss {lossPct:0.##}% ({samples.Count} samples)",
                        });
                    }
                    var lbl = command.Length > 0 ? $"{command} ({lvType})" : lvType;
                    result.Measurements.Add(Measurement.Number(lbl, lossPct, unit.Length > 0 ? unit : "%", min, max, format: "0.##"));
                    result.JudgeFromMeasurements();
                    return;
                }
                finally
                {
                    TsnActiveLogs.TryRemove((ctx.StationIndex, slot), out _);
                    try { if (File.Exists(localTmp)) File.Delete(localTmp); } catch { }
                }
            }
            throw new TestSetupException($"{lvType} has no verified hardware acquisition or command completion interface");
        }

        if (lvType.Equals("ETH_Result", StringComparison.OrdinalIgnoreCase) ||
            lvType.StartsWith("TSNR", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("iperf result", StringComparison.OrdinalIgnoreCase))
        {
            var nominal = unit.Contains("Mbits", StringComparison.OrdinalIgnoreCase) ? 940.0 : 0.0;
            var val = ComputeSimValue(min, max, nominal, violate);
            var label = command.Length > 0 ? $"{command} ({lvType})" : lvType;
            result.Measurements.Add(Measurement.Number(label, val, unit, min, max, format: "0.##"));
            result.JudgeFromMeasurements();
            return;
        }

        result.Measurements.Add(Measurement.Text(lvType, command.Length > 0 ? command : "Started", null, !violate));
        result.JudgeFromMeasurements($"{lvType} completed");
    }

    private static readonly ConcurrentDictionary<int, byte> SleepQuietStations = new();

    /// <summary>
    /// 标记/解除指定工位进入休眠静音态：静音期间暂停主界面后台 4s 以太网 Ping 探测，
    /// 避免周期性 ICMP/以太网帧持续唤醒处于休眠等待中的 DUT。
    /// </summary>
    public static void SetStationSleepQuiet(int stationIndex, bool quiet)
    {
        if (quiet) SleepQuietStations[stationIndex] = 1;
        else SleepQuietStations.TryRemove(stationIndex, out _);
    }

    public static bool IsStationSleepQuiet(int stationIndex) =>
        SleepQuietStations.ContainsKey(stationIndex);

    public static void ClearAllSleepQuiet() => SleepQuietStations.Clear();

    /// <summary>查询指定工位 T1 交换机通道当前是否正在执行 TSNS/iperf3 后台任务（避免在线探测干扰测速）。</summary>
    public static bool IsTsnJobActive(int stationIndex, int slot) =>
        TsnActiveLogs.ContainsKey((stationIndex, slot));

    /// <summary>探测指定工位 100M TX 以太网（EthP7 绑定源网口）是否在线。</summary>
    public static async Task<bool> ProbeStationTxOnlineAsync(string targetIp, int stationIndex, int timeoutMs = 300, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetIp)) return false;
        var (ok, _, _) = await ExecuteMultiHomedPingAsync("EthP7", targetIp, stationIndex, 1, timeoutMs, ct).ConfigureAwait(false);
        return ok;
    }

    /// <summary>通过交换机端口探测指定工位 1000M T1 以太网目标 IP 是否在线。</summary>
    public static bool ProbeStationSwitchT1Online(string switchEndpoint, string targetIp)
    {
        if (string.IsNullOrWhiteSpace(switchEndpoint) || string.IsNullOrWhiteSpace(targetIp))
            return false;
        try
        {
            return NativeWorkerProxy.IsSupported
                ? NativeWorkerProxy.NwSwitchProbe.SwitchPing(switchEndpoint, targetIp)
                : NativeWorkerHost.SwitchPing(FkSwitchInstanceCache.Shared, switchEndpoint, targetIp);
        }
        catch
        {
            return false;
        }
    }

    internal static List<string> ResolvePingSourceCandidates(string lvType, string targetIp, int stationIndex, IReadOnlyList<string> localIpv4s)
    {
        var result = new List<string>();
        var lastDot = targetIp.LastIndexOf('.');
        if (lastDot <= 0) return result;
        var subnetPrefix = targetIp[..(lastDot + 1)];
        var sameSubnet = localIpv4s.Where(ip => ip.StartsWith(subnetPrefix, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToList();
        if (sameSubnet.Count == 0) return result;

        // pc-134 multi-homed 172.20.20.x NIC layout: EthP7 -> .231..236 (stations 0..5), EthP8 -> .241..246 (stations 0..5).
        int? preferredLastOctet = null;
        if (lvType.Equals("EthP7", StringComparison.OrdinalIgnoreCase) && stationIndex is >= 0 and <= 5)
            preferredLastOctet = 231 + stationIndex;
        else if (lvType.Equals("EthP8", StringComparison.OrdinalIgnoreCase) && stationIndex is >= 0 and <= 5)
            preferredLastOctet = 241 + stationIndex;

        if (preferredLastOctet is int octet)
        {
            var preferred = $"{subnetPrefix}{octet}";
            if (sameSubnet.Contains(preferred, StringComparer.Ordinal))
                result.Add(preferred);
        }

        // If no preferred station-bound NIC matched, try remaining local NICs on the same /24 subnet.
        if (result.Count == 0)
            result.AddRange(sameSubnet);
        else
        {
            foreach (var ip in sameSubnet)
                if (!result.Contains(ip, StringComparer.Ordinal)) result.Add(ip);
        }
        return result;
    }

    private static async Task<(bool Ok, double RttMs, string Detail)> ExecuteMultiHomedPingAsync(
        string lvType, string targetIp, int stationIndex, int attempts, int timeoutMs, CancellationToken ct)
    {
        var localIpv4s = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(ni => ni.OperationalStatus == OperationalStatus.Up && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
            .Where(u => u.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .Select(u => u.Address.ToString())
            .ToList();

        var sources = ResolvePingSourceCandidates(lvType, targetIp, stationIndex, localIpv4s);
        if (sources.Count > 0 && OperatingSystem.IsWindows())
        {
            // When multiple NICs share the same /24 (e.g. 172.20.20.231..236 & .241..246), pin -S <srcIp>.
            var maxSources = sources.Count > 1 && (lvType.Equals("EthP7", StringComparison.OrdinalIgnoreCase) || lvType.Equals("EthP8", StringComparison.OrdinalIgnoreCase))
                ? Math.Min(sources.Count, 2)
                : 1;
            var errors = new List<string>();
            for (var sIdx = 0; sIdx < maxSources; sIdx++)
            {
                var srcIp = sources[sIdx];
                var (ok, rtt, note) = await RunWindowsSourcePingAsync(srcIp, targetIp, attempts, timeoutMs, ct).ConfigureAwait(false);
                if (ok) return (true, rtt, $"src={srcIp}, {note}");
                errors.Add($"src={srcIp}: {note}");
            }
            return (false, -1, string.Join("; ", errors));
        }

        using var ping = new Ping();
        PingReply? lastReply = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            lastReply = await ping.SendPingAsync(targetIp, timeoutMs).ConfigureAwait(false);
            if (lastReply.Status == IPStatus.Success)
                return (true, lastReply.RoundtripTime, $"RTT={lastReply.RoundtripTime}ms");
            if (attempt < attempts) await Task.Delay(200, ct).ConfigureAwait(false);
        }
        return (false, -1, $"{attempts} attempts: {lastReply?.Status}");
    }

    private static async Task<(bool Ok, double RttMs, string Note)> RunWindowsSourcePingAsync(
        string sourceIp, string targetIp, int attempts, int timeoutMs, CancellationToken ct)
    {
        using var proc = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ping.exe",
                Arguments = $"-S {sourceIp} -n {attempts} -w {timeoutMs} {targetIp}",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        };
        proc.Start();
        using var killCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        killCts.CancelAfter(Math.Max(4000, attempts * (timeoutMs + 1000) + 2000));
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(killCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(killCts.Token);
        try
        {
            await proc.WaitForExitAsync(killCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
            return (false, -1, "ping.exe timeout");
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
            throw;
        }
        var output = await stdoutTask.ConfigureAwait(false);
        _ = await stderrTask.ConfigureAwait(false);
        var ttlMatch = Regex.Match(output, @"TTL\s*=\s*\d+", RegexOptions.IgnoreCase);
        if (ttlMatch.Success)
        {
            var timeMatch = Regex.Match(output, @"(?:time|时间)\s*[=<]\s*(\d+)\s*ms", RegexOptions.IgnoreCase);
            var rtt = timeMatch.Success && double.TryParse(timeMatch.Groups[1].Value, out var ms) ? ms : 1.0;
            return (true, rtt, $"RTT={rtt:0}ms");
        }
        return (false, -1, $"exit={proc.ExitCode}");
    }
}
