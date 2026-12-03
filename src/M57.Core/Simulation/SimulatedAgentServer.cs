using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using M57.Core.Comm.Agent;

namespace M57.Core.Simulation;

/// <summary>
/// 仿真下位机 Agent：监听回环端口，按附录 A 的 JSON 帧格式应答各测试命令。
/// 长时压测命令按 <see cref="MaxSimulatedSeconds"/> 压缩执行时间，并周期推送 running 进度帧。
/// </summary>
public sealed class SimulatedAgentServer : IAsyncDisposable
{
    private readonly SimulatedEcu _ecu;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<TcpClient> _clients = new();
    private readonly Random _rng = new(1957);
    private double _stressLevel;

    public int Port { get; }
    public string Version { get; set; } = "1.0.0-sim";
    public double MaxSimulatedSeconds { get; set; } = 2.5;
    public int MaxLineBytes { get; set; } = AgentProtocol.DefaultMaxLineBytes;
    public string? SharedSecret { get; set; } = AgentProtocol.ResolveSharedSecret();
    public bool RequireAuth => !string.IsNullOrEmpty(SharedSecret);
    /// <summary>让指定命令返回失败（演示用）。</summary>
    public HashSet<string> FailCommands { get; } = new(StringComparer.OrdinalIgnoreCase);

    public SimulatedAgentServer(SimulatedEcu ecu, int port = 0)
    {
        _ecu = ecu;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ecu.PowerChanged += on => { if (!on) DropClients(); };
        _ = Task.Run(AcceptLoopAsync);
    }

    private void DropClients()
    {
        lock (_clients)
        {
            foreach (var c in _clients) { try { c.Dispose(); } catch { /* ignore */ } }
            _clients.Clear();
        }
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                if (!_ecu.IsBooted) { client.Dispose(); continue; }
                client.NoDelay = true;
                lock (_clients) _clients.Add(client);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var writeLock = new SemaphoreSlim(1, 1);
        try
        {
            var stream = client.GetStream();
            var reader = new BoundedLineReader(stream, MaxLineBytes);
            var authenticated = !RequireAuth;
            string? pendingClientNonce = null;
            string? pendingServerNonce = null;

            async Task WriteAsync(JsonObject obj)
            {
                var bytes = Encoding.UTF8.GetBytes(obj.ToJsonString() + "\n");
                await writeLock.WaitAsync().ConfigureAwait(false);
                try { await stream.WriteAsync(bytes).ConfigureAwait(false); }
                finally { writeLock.Release(); }
            }

            while (!_cts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0) continue;
                if (JsonNode.Parse(line) is not JsonObject req) continue;

                var id = req["id"]?.GetValue<long>() ?? 0;
                var cmd = req["cmd"]?.ToString() ?? "";
                var p = req["params"] as JsonObject ?? new JsonObject();

                if (cmd == AgentProtocol.AuthChallengeCommand)
                {
                    pendingClientNonce = p["client_nonce"]?.ToString();
                    if (string.IsNullOrWhiteSpace(pendingClientNonce))
                    {
                        await WriteAsync(Frame(id, "error", null, "Authentication nonce is missing")).ConfigureAwait(false);
                        continue;
                    }
                    pendingServerNonce = AgentProtocol.GenerateNonce();
                    var challenge = new JsonObject
                    {
                        ["server_nonce"] = pendingServerNonce,
                        ["auth_required"] = RequireAuth,
                        ["algorithm"] = "hmac-sha256",
                    };
                    if (RequireAuth)
                        challenge["server_proof"] = AgentProtocol.ComputeProof(SharedSecret!, pendingClientNonce, pendingServerNonce, fromServer: true);
                    await WriteAsync(Frame(id, "ok", challenge, null)).ConfigureAwait(false);
                    continue;
                }

                if (cmd == AgentProtocol.AuthVerifyCommand)
                {
                    if (!RequireAuth)
                    {
                        authenticated = true;
                        await WriteAsync(Frame(id, "ok", new JsonObject { ["authenticated"] = true }, null)).ConfigureAwait(false);
                        continue;
                    }
                    var ok = AgentProtocol.VerifyProof(
                        SharedSecret!,
                        pendingClientNonce ?? "",
                        pendingServerNonce ?? "",
                        p["proof"]?.ToString());
                    pendingClientNonce = null;
                    pendingServerNonce = null;
                    authenticated = ok;
                    await WriteAsync(ok
                        ? Frame(id, "ok", new JsonObject { ["authenticated"] = true }, null)
                        : Frame(id, "error", null, "Authentication failed")).ConfigureAwait(false);
                    continue;
                }

                if (!authenticated)
                {
                    await WriteAsync(Frame(id, "error", null, "Authentication required")).ConfigureAwait(false);
                    continue;
                }

                // 每条命令独立处理，支持长时命令与监控查询并行
                _ = Task.Run(async () =>
                {
                    JsonObject resp;
                    try
                    {
                        var result = await ExecuteAsync(cmd, p, progress => WriteAsync(Frame(id, "running", progress, null))).ConfigureAwait(false);
                        resp = FailCommands.Contains(cmd)
                            ? Frame(id, "error", result, $"Simulated fault injection failed: {cmd}")
                            : Frame(id, "ok", result, null);
                    }
                    catch (NotSupportedException e) { resp = Frame(id, "error", null, e.Message); }
                    try { await WriteAsync(resp).ConfigureAwait(false); } catch { /* 连接已断开 */ }
                    if (cmd == "agent_restart")
                    {
                        await Task.Delay(100).ConfigureAwait(false);
                        client.Dispose();
                    }
                });
            }
        }
        catch { /* 客户端断开或帧超限 */ }
        finally
        {
            lock (_clients) _clients.Remove(client);
            client.Dispose();
        }
    }

    private static JsonObject Frame(long id, string status, JsonObject? result, string? error)
    {
        var obj = new JsonObject
        {
            ["id"] = id,
            ["status"] = status,
            ["result"] = result ?? new JsonObject(),
            ["timestamp"] = DateTimeOffset.Now.ToString("o"),
        };
        if (error is not null) obj["error_msg"] = error;
        return obj;
    }

    private double Jitter(double center, double spread) => center + (_rng.NextDouble() * 2 - 1) * spread;

    private static double Num(JsonObject p, string key, double fallback) =>
        p[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : fallback;

    private static string Str(JsonObject p, string key, string fallback) => p[key]?.ToString() ?? fallback;

    /// <summary>模拟耗时命令：压缩时长并推送进度。</summary>
    private async Task RunTimedAsync(JsonObject p, Func<JsonObject, Task> progress, Func<double, JsonObject> sample)
    {
        var seconds = Math.Min(Num(p, "duration_s", 2), MaxSimulatedSeconds);
        var steps = Math.Max(1, (int)(seconds / 0.25));
        _stressLevel = 1;
        try
        {
            for (var i = 1; i <= steps; i++)
            {
                await Task.Delay(250, _cts.Token).ConfigureAwait(false);
                var frame = sample(i / (double)steps);
                frame["progress"] = Math.Round(100.0 * i / steps, 1);
                await progress(frame).ConfigureAwait(false);
            }
        }
        finally { _stressLevel = 0; }
    }

    private async Task<JsonObject> ExecuteAsync(string cmd, JsonObject p, Func<JsonObject, Task> progress)
    {
        await Task.Delay(_rng.Next(20, 80)).ConfigureAwait(false);     // 模拟板端执行耗时
        switch (cmd)
        {
            // ---------- Agent 管理 ----------
            case "agent_version":
                return new JsonObject { ["version"] = Version, ["sdk_version"] = "M57_R1.26.0501", ["product"] = _ecu.Profile.Id };
            case "agent_restart":
                return new JsonObject { ["restarting"] = true };
            case "mon_snapshot":
            {
                var can = new JsonArray();
                for (var i = 0; i < _ecu.Profile.CanChannelCount; i++) can.Add(Math.Round(Jitter(18 + 6 * i + 30 * _stressLevel, 4), 1));
                return new JsonObject
                {
                    ["can_load"] = can,
                    ["eth_tx_mbps"] = Math.Round(Jitter(12 + 60 * _stressLevel, 5), 1),
                    ["eth_rx_mbps"] = Math.Round(Jitter(8 + 55 * _stressLevel, 4), 1),
                    ["ddr_bw_gbps"] = Math.Round(Jitter(3.2 + 5 * _stressLevel, 0.3), 2),
                    ["cpu_load"] = Math.Round(Jitter(28 + 65 * _stressLevel, 5), 1),
                    ["npu_load"] = Math.Round(Jitter(40 + 50 * _stressLevel, 6), 1),
                };
            }
            case "can_signal_inject":
                return new JsonObject { ["sent"] = (p["signals"] as JsonArray)?.Count ?? 0, ["pass"] = true };
            case "boot_status_poll":
                return new JsonObject { ["ready"] = _ecu.IsBooted };
            case "power_control":
                return new JsonObject { ["pass"] = true };

            // ---------- EE TEST ----------
            case "ee_power_seq_check":
                return Str(p, "mode", "power_on") == "power_on"
                    ? new JsonObject { ["boot_ok"] = true, ["rails_in_window"] = true, ["sequence_ms"] = Math.Round(Jitter(186, 8)) }
                    : new JsonObject { ["peripherals_closed"] = true, ["clean_shutdown"] = true, ["sequence_ms"] = Math.Round(Jitter(240, 10)) };
            case "ee_fs_check":
                return new JsonObject { ["fs_ok"] = true, ["fstype"] = "ext4" };
            case "ee_power_inrush":
                return new JsonObject { ["supported"] = true, ["vbat_current_ma"] = Math.Round(Jitter(312, 12), 1) };
            case "ee_i2c_scan":
            {
                var found = (p["expected"] as JsonArray)?.DeepClone() as JsonArray ?? new JsonArray();
                return new JsonObject { ["found"] = found, ["missing"] = new JsonArray(), ["missing_count"] = 0 };
            }
            case "ee_i2c_read":
                return new JsonObject { ["value"] = Str(p, "expect_value", "0x00"), ["match"] = true };
            case "ee_i2c_write":
                return new JsonObject { ["readback"] = Str(p, "data", "0x00"), ["match"] = true };
            case "ee_pmic_status":
                return new JsonObject { ["fault"] = false, ["ocp"] = false, ["uvp"] = false, ["status_reg"] = "0x00" };
            case "ee_i2c_stretch_test":
                return new JsonObject { ["timeout_handled"] = true, ["stretch_ms"] = Num(p, "stretch_ms", 40) };
            case "ee_spi_loopback":
            case "ee_spi_reg_rw":
                return new JsonObject { ["match"] = true, ["speed_hz"] = Num(p, "speed_hz", 1_000_000) };
            case "ee_flash_jedec":
                return new JsonObject { ["jedec_id"] = Str(p, "expect_id", "C86017") };
            case "ee_flash_rw":
                return new JsonObject { ["match_percent"] = 100 };
            case "ee_can_loopback":
                return new JsonObject { ["tx"] = 100, ["rx"] = 100, ["error_frames"] = 0 };
            case "ee_can_fd_test":
                return new JsonObject { ["rx_ok"] = true, ["payload"] = 64, ["brs"] = true, ["error_frames"] = 0 };
            case "ee_can_cross":
                return new JsonObject { ["match"] = true, ["frames"] = 100 };
            case "ee_can_bus_error":
                return new JsonObject { ["bus_error"] = 0, ["tx_err_cnt"] = 0, ["rx_err_cnt"] = 0 };
            case "ee_can_wake":
                return new JsonObject { ["sleep_ok"] = true, ["wake_ok"] = true, ["wake_ms"] = Math.Round(Jitter(35, 5)) };
            case "ee_eth_phy":
                return new JsonObject { ["link_up"] = true, ["speed_mbps"] = Num(p, "expect_speed", 100), ["bmsr"] = "0x796D" };
            case "ee_eth_mac":
                return new JsonObject { ["mac"] = "02:4C:50:00:00:CA", ["oui_match"] = true };
            case "ee_gmsl_lock_check":
                return new JsonObject { ["locked"] = true, ["lock_time_ms"] = Math.Round(Jitter(420, 60)) };
            case "ee_csi_stream":
                return new JsonObject { ["fps"] = Math.Round(Jitter(30, 0.4), 2), ["non_zero"] = true, ["frames"] = 150 };
            case "ee_poc_status":
                return new JsonObject { ["fault"] = false, ["voltage_v"] = Math.Round(Jitter(12.02, 0.05), 2) };
            case "ee_emmc_info":
                return new JsonObject { ["capacity_gb"] = 7.28, ["mode"] = "HS400", ["cid"] = "9D0149533038473" };
            case "ee_emmc_rw_test":
                return new JsonObject { ["md5_match"] = true, ["match_percent"] = 100, ["size_mb"] = Num(p, "size_mb", 128) };
            case "ee_fs_mount":
                return new JsonObject { ["fstype"] = "ext4", ["rw"] = true };
            case "ee_emmc_badblocks":
                return new JsonObject { ["bad_blocks"] = 0 };
            case "ee_emmc_enhanced":
                return new JsonObject { ["pslc"] = true };
            case "ee_uart_loopback":
                return new JsonObject { ["match"] = true, ["baud"] = Num(p, "baud", 115200) };
            case "ee_uss_init":
                return new JsonObject { ["ack"] = true };
            case "ee_uss_devid":
                return new JsonObject { ["device_id"] = "0x5244", ["match"] = true };
            case "ee_uss_addr":
                return new JsonObject { ["responding"] = 12 };
            case "ee_uss_range":
                return new JsonObject { ["valid"] = true, ["sensors"] = 12 };
            case "ee_temp_read":
                return new JsonObject { ["cpu"] = 55.2, ["npu"] = 51.8, ["pcb"] = 41.0 };

            // ---------- 性能测试 ----------
            case "perf_cpu_stress":
            case "perf_sys_stress":
            {
                double maxTemp = 0;
                await RunTimedAsync(p, progress, t =>
                {
                    var temp = Jitter(58 + 22 * t, 0.8);
                    maxTemp = Math.Max(maxTemp, temp);
                    return new JsonObject { ["cpu_usage"] = Math.Round(Jitter(99, 0.8), 1), ["cpu_temp"] = Math.Round(temp, 1), ["freq_mhz"] = 1800 };
                }).ConfigureAwait(false);
                return new JsonObject
                {
                    ["cpu_usage_avg"] = 99.1, ["cpu_temp_max"] = Math.Round(maxTemp, 1), ["temp_max"] = Math.Round(maxTemp, 1),
                    ["power_w_est"] = Math.Round(Jitter(5.6, 0.2), 2), ["errors"] = 0,
                };
            }
            case "perf_npu_benchmark":
            {
                await RunTimedAsync(p, progress, t => new JsonObject { ["fps"] = Math.Round(Jitter(182, 4), 1), ["npu_temp"] = Math.Round(55 + 15 * t, 1) }).ConfigureAwait(false);
                return new JsonObject { ["fps"] = Math.Round(Jitter(182, 3), 1), ["npu_temp_max"] = Math.Round(Jitter(71, 1), 1), ["power_w"] = Math.Round(Jitter(2.4, 0.1), 2) };
            }
            case "perf_ddr_bandwidth":
            {
                await RunTimedAsync(p, progress, _ => new JsonObject { ["read_gbps"] = Math.Round(Jitter(8.4, 0.3), 2) }).ConfigureAwait(false);
                return new JsonObject { ["read_gbps"] = Math.Round(Jitter(8.4, 0.2), 2), ["write_gbps"] = Math.Round(Jitter(6.9, 0.2), 2), ["copy_gbps"] = Math.Round(Jitter(5.1, 0.2), 2), ["latency_ns"] = Math.Round(Jitter(92, 4), 1) };
            }
            case "perf_ddr_memtest":
            {
                await RunTimedAsync(p, progress, t => new JsonObject { ["tested_mb"] = Math.Round(3800 * t), ["errors"] = 0 }).ConfigureAwait(false);
                return new JsonObject { ["errors"] = 0, ["tested_mb"] = 3800 };
            }
            case "perf_eth_iperf":
                return new JsonObject { ["server_started"] = true, ["port"] = 5201 };
            case "perf_can_load":
            {
                var load = Num(p, "load_percent", 50);
                await RunTimedAsync(p, progress, _ => new JsonObject { ["actual_load"] = Math.Round(Jitter(load, 0.6), 1), ["error_frames"] = 0 }).ConfigureAwait(false);
                return new JsonObject { ["actual_load"] = Math.Round(Jitter(load, 0.4), 1), ["error_frames"] = 0, ["lost"] = 0 };
            }
            case "perf_can_multi":
            {
                await RunTimedAsync(p, progress, _ => new JsonObject { ["error_frames_total"] = 0 }).ConfigureAwait(false);
                return new JsonObject { ["error_frames_total"] = 0, ["ifaces"] = (p["ifaces"] as JsonArray)?.Count ?? 6 };
            }
            case "perf_can_dlc_sweep":
                return new JsonObject { ["rx_errors"] = 0, ["lost"] = 0, ["frames"] = 9000 };
            case "perf_can_wake_load":
                return new JsonObject { ["lost"] = 0, ["wake_ok"] = true };
            case "perf_emmc_fio":
            {
                var rw = Str(p, "rw", "write");
                await RunTimedAsync(p, progress, _ => new JsonObject { ["throughput_mbs"] = rw == "read" ? 231 : 52 }).ConfigureAwait(false);
                return rw switch
                {
                    "read" => new JsonObject { ["throughput_mbs"] = Math.Round(Jitter(232, 6), 1), ["iops"] = 232 },
                    "randrw" => new JsonObject { ["throughput_mbs"] = Math.Round(Jitter(18, 1), 1), ["iops"] = Math.Round(Jitter(4600, 150)) },
                    _ => new JsonObject { ["throughput_mbs"] = Math.Round(Jitter(52, 2), 1), ["iops"] = 52 },
                };
            }
            case "perf_qspi_read":
                return new JsonObject { ["throughput_mbs"] = Math.Round(Jitter(21.5, 0.8), 1) };
            default:
                throw new NotSupportedException($"Unknown command: {cmd}");
        }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        DropClients();
        return ValueTask.CompletedTask;
    }
}
