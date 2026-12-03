using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using M57.Core.Bench;
using M57.Core.Comm.Can;
using M57.Core.Comm.Fengke;
using M57.Core.Comm.Instruments;
using M57.Core.Comm.Uds;
using M57.Core.Data;
using M57.Core.Diagnostics;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Tests;

/// <summary>针对项目全面代码审核修复项的专项回归测试。</summary>
public sealed class AuditFixRegressionTests
{
    [Fact]
    public void Measurement_number_rejects_infinity_and_nan_on_one_sided_or_open_limits()
    {
        Assert.Equal(false, Measurement.Number("inf_min", double.PositiveInfinity, "V", 0, null).Pass);
        Assert.Equal(false, Measurement.Number("ninf_max", double.NegativeInfinity, "V", null, 100).Pass);
        Assert.Equal(false, Measurement.Number("nan_open", double.NaN, "V", null, null, judge: true).Pass);
        Assert.Equal(false, Measurement.Number("inf_open", double.PositiveInfinity, "V", null, null, judge: true).Pass);
        Assert.Null(Measurement.Number("nan_record_only", double.NaN, "C", null, null, judge: false).Pass);
        Assert.Equal(true, Measurement.Number("ok", 12.5, "V", 10, 15).Pass);
    }

    [Fact]
    public void FigKey_expressions_do_not_treat_hex_strings_as_scientific_numbers_and_support_short_circuit()
    {
        var vars = new Dictionary<string, JsonNode?>
        {
            ["hex1"] = JsonValue.Create("00E1"),
            ["hex0"] = JsonValue.Create("0000"),
            ["hex9"] = JsonValue.Create("00E9"),
            ["x"] = null,
            ["a"] = JsonValue.Create(10),
            ["b"] = JsonValue.Create(0),
        };
        var expr = new FigKeyExpressions(k => vars.GetValueOrDefault(k));

        // 禁止把 "00E1" 当科学计数法 0 与 "0000" 误判相等
        Assert.False(expr.IsTrue("${hex1} == ${hex0}"));
        Assert.False(expr.IsTrue("${hex1} == ${hex9}"));
        Assert.True(expr.IsTrue("${hex1} == '00E1'"));
        Assert.False(FigKeyExpressions.Equal(JsonValue.Create("00E1"), JsonValue.Create("0000")));
        Assert.False(FigKeyExpressions.Equal(JsonValue.Create("010"), JsonValue.Create("10")));

        // 严格布尔相等
        Assert.False(expr.IsTrue("true == 'hello'"));
        Assert.False(expr.IsTrue("true == '0'"));
        Assert.True(expr.IsTrue("true == 'true'"));
        Assert.True(expr.IsTrue("true == 1"));
        Assert.True(expr.IsTrue("false == 0"));

        // 短路求值
        Assert.False(expr.IsTrue("!isNull(${x}) && ${x} > 0"));
        Assert.False(expr.IsTrue("${b} != 0 && (${a} / ${b}) > 1"));
        Assert.True(expr.IsTrue("isNull(${x}) || (${a} / ${b}) > 1"));

        // 除零与非有限中间值必须报错而非静默判 PASS
        Assert.Throws<TestSetupException>(() => expr.IsTrue("${a} / ${b} > 0"));

        // 深层嵌套递归保护（防止 StackOverflowException）
        var deep = new string('(', 100) + "1" + new string(')', 100);
        Assert.Throws<TestSetupException>(() => expr.Evaluate(deep));
    }

    [Fact]
    public void ScriptFormat_parse_hex_rejects_odd_tokens_and_supports_newlines()
    {
        Assert.Throws<FormatException>(() => ScriptFormat.ParseHex("0x1 0x2"));
        Assert.Throws<FormatException>(() => ScriptFormat.ParseHex("1 2"));
        Assert.Equal(new byte[] { 0x22, 0xF1, 0x89 }, ScriptFormat.ParseHex("22 F1\r\n89"));
        Assert.Equal(new byte[] { 0x10, 0x03 }, ScriptFormat.ParseHex("0x10,\n0x03"));
    }

    [Fact]
    public void Dbc_guards_invalid_signal_lengths_and_skips_vector_independent_sentinel()
    {
        var invalidZero = new DbcSignal("Zero", 0, 0, true, false, 1, 0, "");
        var invalidWide = new DbcSignal("Wide", 0, 65, true, false, 1, 0, "");
        var invalidNeg = new DbcSignal("Neg", -1, 8, true, false, 1, 0, "");
        var payload = new byte[8];
        Assert.False(invalidZero.TryDecodeRaw(payload, out _));
        Assert.False(invalidWide.TryDecodeRaw(payload, out _));
        Assert.False(invalidNeg.TryDecodeRaw(payload, out _));

        var dbc = DbcFile.Parse([
            "BO_ 3221225472 VECTOR__INDEPENDENT_SIG_MSG: 0 Vector__XXX",
            " SG_ OrphanSig : 0|8@1+ (1,0) [0|255] \"\" Vector__XXX",
            "BO_ 256 ValidMsg: 8 ECU",
            " SG_ Speed : 0|16@1+ (0.1,0) [0|500] \"km/h\" Vector__XXX",
        ]);
        Assert.False(dbc.Messages.ContainsKey(0));
        Assert.True(dbc.Messages.ContainsKey(256));
    }

    [Fact]
    public void DidParsers_rejects_non_positive_record_size()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DidParsers.ParseFaultRoutine(new byte[] { 1, 2, 3, 4 }, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => DidParsers.ParseFaultRoutine(new byte[] { 1, 2, 3, 4 }, -4));
    }

    [Fact]
    public async Task IsoTp_rejects_malformed_first_frame_oversized_length_and_fails_fast_on_cf_sequence_mismatch()
    {
        var bus = "isotp-audit-" + Guid.NewGuid().ToString("N");
        using var testerCan = new VirtualCanAdapter();
        using var ecuCan = new VirtualCanAdapter();
        testerCan.Open(new CanBusConfig { Channel = bus });
        ecuCan.Open(new CanBusConfig { Channel = bus });

        var rxFromTester = new ConcurrentQueue<CanFrame>();
        ecuCan.FrameReceived += f => rxFromTester.Enqueue(f);

        await using var isoTp = new IsoTpTransport(testerCan, txId: 0x700, rxId: 0x708)
        {
            MaxPayloadBytes = 1024,
            NCrMs = 2000,
        };

        // 1 字节畸形首帧不会导致 IndexOutOfRangeException
        ecuCan.Send(new CanFrame(0x708, new byte[] { 0x10 }));

        // 32 位超限首帧不会触发 OOM，且应发送 FC Overflow (0x32)
        ecuCan.Send(new CanFrame(0x708, new byte[] { 0x10, 0x00, 0x7F, 0xFF, 0xFF, 0xFF, 0x62, 0xF1 }));
        await Task.Delay(80);
        Assert.Contains(rxFromTester, f => f.Id == 0x700 && f.Data.Length >= 1 && f.Data[0] == 0x32);

        // 连续帧序号错误立即以 IOException 快速失败，无需苦等完整超时
        ecuCan.Send(new CanFrame(0x708, new byte[] { 0x10, 0x10, 0x62, 0xF1, 0x89, 0x01, 0x02, 0x03 }));
        ecuCan.Send(new CanFrame(0x708, new byte[] { 0x25, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A })); // 期望 0x21，实际 0x25
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<IOException>(() => isoTp.ReceiveAsync(3000, CancellationToken.None));
        Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected fast failure, took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task UdsClient_respects_internal_nrc78_handling_and_waits_up_to_p2star()
    {
        await using var transport = new SlowInternalPendingTransport(delayMs: 180);
        await using var uds = new UdsClient(transport)
        {
            P2ClientMs = 60,
            P2StarClientMs = 600,
        };

        var resp = await uds.RequestAsync(new byte[] { 0x31, 0x01, 0x0A, 0x42 });
        Assert.Equal(new byte[] { 0x71, 0x01, 0x0A, 0x42 }, resp);
    }

    [Fact]
    public void FkNative_vci_can_data_is_blittable_80_bytes()
    {
        Assert.Equal(80, Marshal.SizeOf<FkNative.VciCanData>());
        Assert.Equal(16, (int)Marshal.OffsetOf<FkNative.VciCanData>(nameof(FkNative.VciCanData.Data)));
        Assert.False(RuntimeHelpers.IsReferenceOrContainsReferences<FkNative.VciCanData>());
    }

    [Fact]
    public async Task DmcManualConfig_rolls_back_output_off_on_voltage_mismatch_and_ignores_canceled_token_on_disable()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var commands = new ConcurrentQueue<string>();
        var outputOn = false;
        var measuredVolts = 0.0;
        var currentLimit = 3.0;
        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch (OperationCanceledException) { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    using (var stream = client.GetStream())
                    using (var reader = new StreamReader(stream, Encoding.ASCII))
                    using (var writer = new StreamWriter(stream, Encoding.ASCII) { AutoFlush = true, NewLine = "\n" })
                    {
                        while (await reader.ReadLineAsync() is { } line)
                        {
                            var cmd = line.Trim();
                            commands.Enqueue(cmd);
                            if (cmd == "*IDN?") await writer.WriteLineAsync("ITECH Electronics,IT6726C,SN123,1.0");
                            else if (cmd == "OUTP?") await writer.WriteLineAsync(outputOn ? "1" : "0");
                            else if (cmd == "OUTP ON") { outputOn = true; measuredVolts = 5.0; } // 故意回读超差（期望 13.5V）
                            else if (cmd == "OUTP OFF") { outputOn = false; measuredVolts = 0.0; }
                            else if (cmd == "VOLT?") await writer.WriteLineAsync("13.50");
                            else if (cmd == "VOLT:PROT?") await writer.WriteLineAsync("18.00");
                            else if (cmd == "VOLT:PROT:STAT?") await writer.WriteLineAsync("1");
                            else if (cmd == "CURR?") await writer.WriteLineAsync(currentLimit.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
                            else if (cmd.StartsWith("CURR "))
                                currentLimit = double.Parse(cmd[5..], System.Globalization.CultureInfo.InvariantCulture);
                            else if (cmd == "MEAS:VOLT?") await writer.WriteLineAsync(measuredVolts.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
                            else if (cmd == "MEAS:CURR?") await writer.WriteLineAsync("0.10");
                        }
                    }
                });
            }
        });

        try
        {
            var dmc = new DmcManualConfig
            {
                PowerAddress = $"127.0.0.1:{port}",
                MaxManualCurrentAmps = 10,
                PwmOutputs = new Dictionary<string, DmcPwmOutput>(StringComparer.OrdinalIgnoreCase)
                {
                    ["PWM_Out"] = new DmcPwmOutput("COM1", 1, 1)
                }
            };

            // PWM 非法数值与错误名称必须报错
            Assert.Throws<ArgumentOutOfRangeException>(() => dmc.SetPwmOutput("PWM_Out", double.NaN, 50, CancellationToken.None));
            Assert.Throws<ArgumentOutOfRangeException>(() => dmc.SetPwmOutput("PWM_Out", 1000, 150, CancellationToken.None));
            Assert.Throws<InvalidOperationException>(() => dmc.SetPwmOutput("WrongChannelName", 1000, 50, CancellationToken.None));

            // 上电回读超差必须自动发 OUTP OFF 回退并恢复原限流值
            await Assert.ThrowsAsync<IOException>(() =>
                dmc.EnablePowerAsync(13.5, 5.0, 10, 0.5, [dmc], _ => { }, CancellationToken.None));
            Assert.False(outputOn);
            Assert.Contains("OUTP OFF", commands);
            Assert.Equal(3.0, currentLimit, 2);

            // DisablePowerAsync 即使收到已取消的 CancellationToken 也必须执行 OUTP OFF 完成断电
            outputOn = true;
            measuredVolts = 13.5;
            using var canceledCts = new CancellationTokenSource();
            canceledCts.Cancel();
            var status = await dmc.DisablePowerAsync(2.5, canceledCts.Token);
            Assert.False(status.OutputOn);
            Assert.False(outputOn);
            Assert.Equal(2.5, currentLimit, 2);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task SharedBench_canceling_single_station_sweep_rolls_back_arrival_and_round()
    {
        var meter = new StubMeter();
        var bench = new SharedBenchCoordinator(null, meter);
        bench.BeginRun([0, 1]);

        using var stepCts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            bench.MeasureSweepAsync(0, [12.0], 1, 13.5, stepCts.Token));

        // 工位 0 重新参与第 0 轮扫描，与工位 1 正常会合且仅执行一次真实测量
        var t0 = bench.MeasureSweepAsync(0, [12.0], 1, 13.5, CancellationToken.None);
        var t1 = bench.MeasureSweepAsync(1, [12.0], 1, 13.5, CancellationToken.None);
        var results = await Task.WhenAll(t0, t1);
        Assert.Equal(1, bench.SweepCount);
        Assert.Equal(123.0, results[0].TotalmA[12.0]);
        Assert.Equal(123.0, results[1].TotalmA[12.0]);
    }

    [Fact]
    public async Task ResultStore_handles_concurrent_station_saves_without_busy_errors_and_atomic_write_works()
    {
        var dir = Path.Combine(Path.GetTempPath(), "m57-audit-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new ResultStore(Path.Combine(dir, "results.db"), maxRetainedRuns: 20);
            var tasks = Enumerable.Range(0, 6).Select(st => Task.Run(() =>
            {
                for (var i = 0; i < 10; i++)
                {
                    var run = new RunRecord
                    {
                        RunId = $"ST{st}_R{i}_{Guid.NewGuid():N}",
                        ProductId = "8M_CORE",
                        ProductName = "8M Core",
                        Station = $"Station {st + 1}",
                        Simulated = true,
                        StartTime = DateTime.Now,
                        EndTime = DateTime.Now,
                    };
                    run.Results.Add(new TestResult { ItemId = "T1", Name = "Step 1", Status = TestStatus.Pass, Message = "OK" });
                    store.SaveRun(run);
                }
            })).ToArray();
            await Task.WhenAll(tasks);

            var list = store.ListRuns(100);
            Assert.NotEmpty(list);

            // 原子配置写入覆盖测试且不残留 .tmp
            var projectPath = Path.Combine(dir, "test.m57test");
            var proj = new TestProject { Operator = "TesterA" };
            ConfigStore.SaveProject(proj, projectPath);
            proj.Operator = "TesterB";
            ConfigStore.SaveProject(proj, projectPath);
            var loaded = ConfigStore.LoadProject(projectPath);
            Assert.Equal("TesterB", loaded.Operator);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task FkCurrentCollector_fails_fast_on_timeout_without_waiting_full_window()
    {
        var bus = "collector-fast-timeout-" + Guid.NewGuid().ToString("N");
        using var can = new VirtualCanAdapter();
        using var collector = new FkCurrentCollector(can, new CanBusConfig { Channel = bus })
        {
            ModuleCount = 1,
            TimeoutMs = 80,
            WindowMs = 2000, // 若超时后还空等 WindowMs，耗时将超过 2 秒
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => collector.ReadSnapshotAsync());
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Expected fast timeout without waiting WindowMs, took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void NativeWorkerHost_doip_handler_rejects_unknown_op_and_shutdown_is_idempotent()
    {
        Assert.Throws<InvalidOperationException>(() =>
            M57.Core.Comm.Rsu.NativeWorkerHost.HandleDoIp(new JsonObject { ["op"] = "unknown_op" }));
        var isConn = M57.Core.Comm.Rsu.NativeWorkerHost.HandleDoIp(new JsonObject { ["op"] = "is_connected", ["id"] = -1 });
        Assert.True(isConn["ok"]?.GetValue<bool>() == true);
        Assert.Equal(0, isConn["connected"]?.GetValue<int>());
        var disc = M57.Core.Comm.Rsu.NativeWorkerHost.HandleDoIp(new JsonObject { ["op"] = "disconnect", ["id"] = -1 });
        Assert.True(disc["ok"]?.GetValue<bool>() == true);
        M57.Core.Comm.Rsu.NativeWorkerHost.ShutdownAllWorkers();
        M57.Core.Comm.Rsu.NativeWorkerHost.ShutdownAllWorkers();
    }

    [Fact]
    public void PowerCycle_rejects_overflowing_dwell_hours()
    {
        var dir = Path.Combine(Path.GetTempPath(), "m57-audit-cycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "overflow_cycle.xlsx");
            using (var wb = new ClosedXML.Excel.XLWorkbook())
            {
                var ws = wb.AddWorksheet("Sheet1");
                ws.Cell(1, 1).Value = "Cycle";
                ws.Cell(1, 2).Value = "Cycle No.";
                ws.Cell(1, 3).Value = "Step";
                ws.Cell(1, 4).Value = "Voltage";
                ws.Cell(1, 5).Value = "ACC";
                ws.Cell(1, 6).Value = "IG1";
                ws.Cell(1, 7).Value = "VBAT1";
                ws.Cell(1, 8).Value = "VBAT2";
                ws.Cell(1, 9).Value = "Work";
                ws.Cell(1, 10).Value = "Time";
                ws.Cell(2, 10).Value = "Hour";
                ws.Cell(2, 11).Value = "Minute";

                ws.Cell(3, 1).Value = 1;
                ws.Cell(3, 2).Value = 1;
                ws.Cell(3, 3).Value = "1.1";
                ws.Cell(3, 4).Value = 13.5;
                ws.Cell(3, 5).Value = "ON";
                ws.Cell(3, 6).Value = "ON";
                ws.Cell(3, 7).Value = "ON";
                ws.Cell(3, 8).Value = "ON";
                ws.Cell(3, 9).Value = "ON";
                ws.Cell(3, 10).Value = 1e12; // 会导致 TimeSpan.FromMinutes 溢出
                ws.Cell(3, 11).Value = 0;
                wb.SaveAs(path);
            }
            var ex = Assert.Throws<ScriptFormatException>(() => M57.Core.Cycle.PowerCycleLoader.Load(path));
            Assert.Contains("365 days", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task DoIp_worker_queued_request_that_times_out_is_not_dispatched_to_child_process()
    {
        var dir = Path.Combine(Path.GetTempPath(), "m57-doip-queue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var logFile = Path.Combine(dir, "received.log");
        var scriptFile = Path.Combine(dir, "fake_doip_worker.ps1");
        File.WriteAllText(scriptFile, """
            param([string]$LogPath)
            $marker = '@@M57-NATIVE-WORKER@@'
            $nextId = 1
            while ($null -ne ($line = [Console]::In.ReadLine())) {
                if ([string]::IsNullOrWhiteSpace($line)) { continue }
                $req = $line | ConvertFrom-Json
                $seq = $req.seq
                $op = $req.op
                if ($op -eq 'connect') {
                    $id = $nextId++
                    $resp = @{ ok = $true; status = 0; id = $id; desc = ''; seq = $seq } | ConvertTo-Json -Compress
                    [Console]::Out.WriteLine($marker + $resp)
                    [Console]::Out.Flush()
                } elseif ($op -eq 'request_sync') {
                    $bytes = [Convert]::FromBase64String($req.data)
                    $hex = ($bytes | ForEach-Object { $_.ToString('X2') }) -join ''
                    [System.IO.File]::AppendAllText($LogPath, "$($req.id):$hex`n")
                    if ($bytes.Length -gt 0 -and $bytes[0] -eq 0x10) {
                        Start-Sleep -Milliseconds 900
                    }
                    $rsp = [byte[]]@(0x50, 0x03)
                    $resp = @{ ok = $true; status = 0; length = $rsp.Length; data = [Convert]::ToBase64String($rsp); desc = ''; seq = $seq } | ConvertTo-Json -Compress
                    [Console]::Out.WriteLine($marker + $resp)
                    [Console]::Out.Flush()
                } elseif ($op -eq 'disconnect') {
                    $resp = @{ ok = $true; status = 0; seq = $seq } | ConvertTo-Json -Compress
                    [Console]::Out.WriteLine($marker + $resp)
                    [Console]::Out.Flush()
                } elseif ($op -eq 'is_connected') {
                    $resp = @{ ok = $true; connected = 1; seq = $seq } | ConvertTo-Json -Compress
                    [Console]::Out.WriteLine($marker + $resp)
                    [Console]::Out.Flush()
                }
            }
            """);

        var pwsh = ResolvePwshPath();
        var proxy = new M57.Core.Comm.Rsu.NativeWorkerProxy("doip", () => new System.Diagnostics.ProcessStartInfo
        {
            FileName = pwsh,
            Arguments = $"-NoProfile -NonInteractive -File \"{scriptFile}\" -LogPath \"{logFile}\"",
        }, TimeSpan.FromSeconds(10));

        try
        {
            await using var station1 = new FkDoIpTransport { WorkerProxyOverride = proxy, ResponseTimeoutMs = 3000, PendingTimeoutMs = 3000 };
            await using var station2 = new FkDoIpTransport { WorkerProxyOverride = proxy, ResponseTimeoutMs = 250, PendingTimeoutMs = 250 };
            await station1.ConnectAsync("127.0.0.1", 13400);
            await station2.ConnectAsync("127.0.0.1", 13400);

            // 工位 1 占用 DoIP 子进程 900 ms
            await station1.SendAsync([0x10, 0x03], false, CancellationToken.None);
            var st1Task = station1.ReceiveAsync(4000, CancellationToken.None);

            // 等待工位 1 已进入子进程后再发起工位 2 的写入/复位请求（0x11 0x01），并在 250 ms 超时
            await Task.Delay(120);
            await station2.SendAsync([0x11, 0x01], false, CancellationToken.None);
            await Assert.ThrowsAsync<TimeoutException>(() => station2.ReceiveAsync(250, CancellationToken.None));

            // 工位 1 正常完成；稍等确认工位 2 已过期请求绝未被下发到子进程
            var st1Resp = await st1Task;
            Assert.Equal(new byte[] { 0x50, 0x03 }, st1Resp);
            await Task.Delay(200);

            var dispatched = File.Exists(logFile) ? File.ReadAllLines(logFile) : [];
            Assert.Contains(dispatched, l => l.EndsWith(":1003", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(dispatched, l => l.EndsWith(":1101", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            proxy.DisposeCurrentWorker();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task DoIp_worker_exit_marks_transport_disconnected_and_fires_connection_changed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "m57-doip-exit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var scriptFile = Path.Combine(dir, "crash_doip_worker.ps1");
        File.WriteAllText(scriptFile, """
            $marker = '@@M57-NATIVE-WORKER@@'
            while ($null -ne ($line = [Console]::In.ReadLine())) {
                if ([string]::IsNullOrWhiteSpace($line)) { continue }
                $req = $line | ConvertFrom-Json
                if ($req.op -eq 'connect') {
                    $resp = @{ ok = $true; status = 0; id = 1; desc = ''; seq = $req.seq } | ConvertTo-Json -Compress
                    [Console]::Out.WriteLine($marker + $resp)
                    [Console]::Out.Flush()
                } elseif ($req.op -eq 'request_sync') {
                    # 模拟子进程在请求处理期间异常退出
                    exit 1
                }
            }
            """);

        var pwsh = ResolvePwshPath();
        var proxy = new M57.Core.Comm.Rsu.NativeWorkerProxy("doip", () => new System.Diagnostics.ProcessStartInfo
        {
            FileName = pwsh,
            Arguments = $"-NoProfile -NonInteractive -File \"{scriptFile}\"",
        }, TimeSpan.FromSeconds(10));

        try
        {
            var changes = new List<bool>();
            await using var transport = new FkDoIpTransport { WorkerProxyOverride = proxy };
            transport.ConnectionChanged += state => changes.Add(state);

            await transport.ConnectAsync("127.0.0.1", 13400);
            Assert.True(transport.IsConnected);

            // 触发子进程异常退出：请求报错后 IsConnected 必须变为 false 且触发断线事件
            await transport.SendAsync([0x22, 0xF1, 0x89], false, CancellationToken.None);
            await Assert.ThrowsAnyAsync<Exception>(() => transport.ReceiveAsync(3000, CancellationToken.None));
            Assert.False(transport.IsConnected);
            Assert.Contains(false, changes);

            // 场景 2：无请求期间子进程被外部杀死，读取 IsConnected 也必须立刻感知断开
            changes.Clear();
            await transport.ConnectAsync("127.0.0.1", 13400);
            Assert.True(transport.IsConnected);
            proxy.DisposeCurrentWorker();
            Assert.False(transport.IsConnected);
            Assert.Contains(false, changes);
        }
        finally
        {
            proxy.DisposeCurrentWorker();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task SharedBench_power_cycle_canceled_after_output_off_never_re_enables_output()
    {
        var offReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var psu = new RecordingPowerSupply(offReached);
        var bench = new SharedBenchCoordinator(psu, null);
        using var runCts = new CancellationTokenSource();
        bench.BeginRun([0, 1], runCts.Token);

        var cycleTask = bench.PowerCycleAsync(0, 13.5, offMs: 600, runCts.Token);
        await offReached.Task.WaitAsync(TimeSpan.FromSeconds(3));
        runCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cycleTask);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bench.WaitForOperationsAsync());

        Assert.Equal(["OFF"], psu.Events.ToArray());
        Assert.Equal(0, bench.PowerCycleCount);
    }

    [Fact]
    public async Task SharedBench_power_on_failure_attempts_off_rollback_and_keeps_both_exceptions()
    {
        var logs = new List<string>();
        var psu = new FaultInjectingSupply
        {
            OnFailure = new IOException("output on rejected after dispatch"),
            FailRollbackOff = true,
        };
        var bench = new SharedBenchCoordinator(psu, psu);
        bench.Log += logs.Add;
        bench.BeginRun([0]);

        var ex = await Assert.ThrowsAsync<AggregateException>(() => bench.PowerCycleAsync(0, 13.5, 0, CancellationToken.None));
        Assert.Contains(ex.InnerExceptions, e => e is IOException && e.Message == "output on rejected after dispatch");
        Assert.Contains(ex.InnerExceptions, e => e is IOException && e.Message == "off rollback failed");
        Assert.Equal(["OFF", "VOLT:13.5", "ON", "OFF"], psu.Events.ToArray());
        Assert.Equal(0, bench.PowerCycleCount);
        Assert.Contains(logs, line => line.Contains("rollback failed", StringComparison.Ordinal) && line.Contains("not physically confirmed", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("kept OFF", StringComparison.Ordinal));

        var restored = new FaultInjectingSupply { OnFailure = new InvalidOperationException("output on failed") };
        var restoredBench = new SharedBenchCoordinator(restored, null);
        var restoredLogs = new List<string>();
        restoredBench.Log += restoredLogs.Add;
        restoredBench.BeginRun([0]);
        var original = await Assert.ThrowsAsync<InvalidOperationException>(() => restoredBench.PowerCycleAsync(0, 12, 0, CancellationToken.None));
        Assert.Equal("output on failed", original.Message);
        Assert.Equal(["OFF", "VOLT:12", "ON", "OFF"], restored.Events.ToArray());
        Assert.Contains(restoredLogs, line => line.Contains("not physically confirmed", StringComparison.Ordinal));
        Assert.DoesNotContain(restoredLogs, line => line.Contains("kept OFF", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SharedBench_canceled_power_on_keeps_rollback_failure_for_cleanup()
    {
        using var runCts = new CancellationTokenSource();
        var psu = new FaultInjectingSupply
        {
            OnFailure = new OperationCanceledException("on dispatched then canceled"),
            BeforeOnFailure = () => runCts.Cancel(),
            FailRollbackOff = true,
        };
        var bench = new SharedBenchCoordinator(psu, null);
        var logs = new List<string>();
        bench.Log += logs.Add;
        bench.BeginRun([0], runCts.Token);

        var ex = await Assert.ThrowsAsync<AggregateException>(() => bench.PowerCycleAsync(0, 13.5, 0, CancellationToken.None));
        Assert.Contains(ex.InnerExceptions, e => e is OperationCanceledException);
        Assert.Contains(ex.InnerExceptions, e => e is IOException && e.Message == "off rollback failed");
        Assert.Equal(["OFF", "VOLT:13.5", "ON", "OFF"], psu.Events.ToArray());
        Assert.Equal(0, bench.PowerCycleCount);
        Assert.DoesNotContain(logs, line => line.Contains("kept OFF", StringComparison.Ordinal));

        var cleanup = StationManager.SelectSharedOperationFailure(bench.WaitForOperationsAsync(), runCts.Token, ex);
        var kept = Assert.IsType<AggregateException>(cleanup);
        Assert.Contains(kept.Flatten().InnerExceptions, e => e is OperationCanceledException);
        Assert.Contains(kept.Flatten().InnerExceptions, e => e is IOException && e.Message == "off rollback failed");
    }

    [Fact]
    public async Task SharedBench_sweep_restore_failure_is_kept_with_the_measurement_exception()
    {
        var supply = new FaultInjectingSupply { FailMeter = true, FailRestore = true, RestoreVoltage = 14 };
        var bench = new SharedBenchCoordinator(supply, supply);
        var logs = new List<string>();
        bench.Log += logs.Add;
        bench.BeginRun([0]);

        var ex = await Assert.ThrowsAsync<AggregateException>(() =>
            bench.MeasureSweepAsync(0, [9, 16], 0, 14, CancellationToken.None));
        Assert.Contains(ex.InnerExceptions, e => e is InvalidOperationException && e.Message == "meter failed");
        Assert.Contains(ex.InnerExceptions, e => e is IOException && e.Message == "restore voltage rejected");
        Assert.Equal(0, bench.SweepCount);
        Assert.Contains(logs, line => line.Contains("not physically confirmed", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains("voltage restored", StringComparison.OrdinalIgnoreCase));

        var operation = bench.WaitForOperationsAsync();
        var observed = await Assert.ThrowsAsync<AggregateException>(() => operation);
        var cleanup = StationManager.SelectSharedOperationFailure(operation, CancellationToken.None, observed);
        var kept = Assert.IsType<AggregateException>(cleanup);
        Assert.Contains(kept.InnerExceptions, e => e.Message == "meter failed");
        Assert.Contains(kept.InnerExceptions, e => e.Message == "restore voltage rejected");
    }

    [Fact]
    public async Task CycleRunner_final_tdms_failure_marks_overall_error_instead_of_pass()
    {
        var dir = Path.Combine(Path.GetTempPath(), "m57-cycle-tdms-err-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var profile = ProfileFactory.Create(ProfileFactory.Core8M);
            var project = new TestProject { UseSimulation = true };
            var group = new M57.Core.Cycle.PowerCycleGroup { Id = "1", Repeat = 1 };
            group.Phases.Add(new M57.Core.Cycle.PowerCyclePhase
            {
                Row = 3, Cycle = "1", Step = "1.1", Voltage = 13.5, Work = true,
                Dwell = TimeSpan.FromMilliseconds(50),
                Lines = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["VBAT1"] = true },
            });
            var plan = new M57.Core.Cycle.PowerCyclePlan
            {
                Name = "tdms_err.xlsx",
                DeclaredLines = ["VBAT1"],
            };
            plan.Groups.Add(group);
            var sequences = new M57.Core.Cycle.CycleSequences
            {
                Steps =
                [
                    new M57.Core.Cycle.CyclePlanStep(
                        M57.Core.Cycle.CycleStage.Work,
                        new TestItemDefinition
                        {
                            Id = "W1", Name = "Wait", Group = "Main", Executor = ScriptFormat.WaitExecutor,
                            Params = new JsonObject { ["seconds"] = 0.01 },
                        })
                ]
            };

            await using var hub = new DeviceHub();
            await hub.StartSimulationAsync(profile);
            var station = new M57.Core.Cycle.CycleStation(0, "DUT1", hub);
            var runner = new M57.Core.Cycle.CycleRunner(profile, project, null, new SimulatedRelayBoard(), ExecutorRegistry.CreateDefault());

            var envCalls = 0;
            var options = new M57.Core.Cycle.CycleOptions
            {
                Rounds = 1,
                DefaultIntervalSec = 1,
                TimeScale = 10,
                SettleMs = 0,
                LogRoot = dir,
                SaveTdms = true,
                Environment = () =>
                {
                    envCalls++;
                    // 前几次采样正常，收尾最终 TDMS 采样注入故障
                    if (envCalls >= 2) throw new IOException("Simulated final TDMS sensor read failure");
                    return new M57.Core.Cycle.EnvironmentReading(25, 50, 20, 1);
                },
            };

            var summary = await runner.RunAsync(plan, sequences, [station], options);
            Assert.Equal("ERROR", summary.Overall);
            Assert.Contains("TDMS", summary.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static string ResolvePwshPath()
    {
        const string pwsh7 = @"C:\Program Files\PowerShell\7\pwsh.exe";
        return File.Exists(pwsh7) ? pwsh7 : "pwsh";
    }

    private sealed class FaultInjectingSupply : IPowerSupply, ICurrentMeter
    {
        private int _offCount;
        public ConcurrentQueue<string> Events { get; } = new();
        public Exception? OnFailure { get; init; }
        public Action? BeforeOnFailure { get; init; }
        public bool FailRollbackOff { get; init; }
        public bool FailMeter { get; init; }
        public bool FailRestore { get; init; }
        public double RestoreVoltage { get; init; }

        public Task SetVoltageAsync(double volts, CancellationToken ct = default)
        {
            Events.Enqueue($"VOLT:{volts:0.#}");
            if (FailRestore && Math.Abs(volts - RestoreVoltage) < 0.001)
                throw new IOException("restore voltage rejected");
            return Task.CompletedTask;
        }

        public Task SetOutputAsync(bool on, CancellationToken ct = default)
        {
            if (!on)
            {
                var n = Interlocked.Increment(ref _offCount);
                Events.Enqueue("OFF");
                if (n > 1 && FailRollbackOff)
                    throw new IOException("off rollback failed");
                return Task.CompletedTask;
            }

            Events.Enqueue("ON");
            BeforeOnFailure?.Invoke();
            if (OnFailure is not null) throw OnFailure;
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<double> MeasureCurrentmAAsync(CancellationToken ct = default)
        {
            if (FailMeter) throw new InvalidOperationException("meter failed");
            return Task.FromResult(10.0);
        }

        public void Dispose() { }
    }

    private sealed class RecordingPowerSupply(TaskCompletionSource offReached) : IPowerSupply
    {
        public ConcurrentQueue<string> Events { get; } = new();
        public Task SetVoltageAsync(double volts, CancellationToken ct = default)
        {
            Events.Enqueue($"VOLT:{volts:0.#}");
            return Task.CompletedTask;
        }
        public Task SetOutputAsync(bool on, CancellationToken ct = default)
        {
            Events.Enqueue(on ? "ON" : "OFF");
            if (!on) offReached.TrySetResult();
            return Task.CompletedTask;
        }
        public void Dispose() { }
    }

    private sealed class SlowInternalPendingTransport(int delayMs) : IUdsTransport
    {
        private byte[] _lastReq = [];
        public string Name => "MockNative";
        public bool IsConnected => true;
        public bool HandlesResponsePendingInternally => true;
        public event Action<bool>? ConnectionChanged { add { } remove { } }
        public void DiscardPending() { }
        public Task SendAsync(byte[] uds, bool functional, CancellationToken ct)
        {
            _lastReq = (byte[])uds.Clone();
            return Task.CompletedTask;
        }
        public async Task<byte[]> ReceiveAsync(int timeoutMs, CancellationToken ct)
        {
            if (delayMs > timeoutMs) throw new TimeoutException($"timeout {timeoutMs}ms < {delayMs}ms");
            await Task.Delay(delayMs, ct);
            var resp = (byte[])_lastReq.Clone();
            resp[0] = (byte)(resp[0] + 0x40);
            return resp;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubMeter : ICurrentMeter
    {
        public Task<double> MeasureCurrentmAAsync(CancellationToken ct = default) => Task.FromResult(123.0);
        public void Dispose() { }
    }
}
