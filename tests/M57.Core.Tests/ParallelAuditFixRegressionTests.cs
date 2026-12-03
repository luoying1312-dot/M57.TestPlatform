using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using M57.Core.Bench;
using M57.Core.Comm.Can;
using M57.Core.Comm.DoIp;
using M57.Core.Comm.Instruments;
using M57.Core.Comm.Uds;
using M57.Core.Cycle;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Tests;

/// <summary>
/// 独立审查三项修复的离线回归测试：
/// 1) DmcManualConfig 手动供电全链路回退、独立有界超时与恢复异常保留；
/// 2) DoIpClient 接收队列帧数/累计字节数有界限制、过载清理与重连；
/// 3) FigKeyLog.Dispose 与 NonCycleLogSession.Close 完整清理、错误聚合与幂等性。
/// </summary>
public sealed class ParallelAuditFixRegressionTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "m57-parallel-audit-" + Guid.NewGuid().ToString("N"));
    private readonly List<DeviceHub> _hubs = new();

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var hub in _hubs)
        {
            try { await hub.DisposeAsync(); } catch { }
        }
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ==================== 1. P1 手动供电失败回退 ====================

    private sealed class FakeScpiSupply : IScpiSession
    {
        public bool OutputOn { get; set; }
        public double SetpointVolts { get; set; } = 13.5;
        public double MeasuredVolts { get; set; }
        public double MeasuredAmps { get; set; } = 0.12;
        public double CurrentLimit { get; set; } = 3.0;
        public double OvpVolts { get; set; } = 18.0;
        public bool OvpEnabled { get; set; } = true;
        public ConcurrentQueue<string> Commands { get; } = new();
        public Func<string, CancellationToken, Task>? OnWriteAsync { get; set; }
        public Func<string, CancellationToken, Task<string>>? OnQueryAsync { get; set; }

        public async Task WriteAsync(string command, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Commands.Enqueue(command);
            if (OnWriteAsync is not null)
                await OnWriteAsync(command, ct).ConfigureAwait(false);

            if (command == "OUTP ON")
            {
                OutputOn = true;
                MeasuredVolts = SetpointVolts;
            }
            else if (command == "OUTP OFF")
            {
                OutputOn = false;
                MeasuredVolts = 0.0;
            }
            else if (command.StartsWith("CURR ", StringComparison.Ordinal))
            {
                CurrentLimit = double.Parse(command[5..], CultureInfo.InvariantCulture);
            }
            else if (command.StartsWith("VOLT ", StringComparison.Ordinal))
            {
                SetpointVolts = double.Parse(command[5..], CultureInfo.InvariantCulture);
            }
        }

        public async Task<string> QueryAsync(string command, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Commands.Enqueue(command);
            if (OnQueryAsync is not null)
                return await OnQueryAsync(command, ct).ConfigureAwait(false);

            return command switch
            {
                "*IDN?" => "ITECH Electronics,IT6726C,SN0001,1.0",
                "OUTP?" => OutputOn ? "1" : "0",
                "VOLT?" => SetpointVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "VOLT:PROT?" => OvpVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "VOLT:PROT:STAT?" => OvpEnabled ? "1" : "0",
                "CURR?" => CurrentLimit.ToString("0.00", CultureInfo.InvariantCulture),
                "MEAS:VOLT?" => MeasuredVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "MEAS:CURR?" => MeasuredAmps.ToString("0.00", CultureInfo.InvariantCulture),
                _ => throw new InvalidOperationException($"Unexpected SCPI query: {command}")
            };
        }

        public void Dispose() { }
    }

    private static DmcManualConfig CreateDmcConfig(TimeSpan? recoveryTimeout = null) => new()
    {
        PowerAddress = "127.0.0.1:5025",
        MaxManualCurrentAmps = 10.0,
        PowerRecoveryTimeout = recoveryTimeout ?? TimeSpan.FromSeconds(3),
    };

    [Fact]
    public async Task DmcManualConfig_EnablePowerAsync_succeeds_and_reserves_original_limit()
    {
        var supply = new FakeScpiSupply { SetpointVolts = 13.5, CurrentLimit = 3.0 };
        var dmc = CreateDmcConfig();
        double? reserved = null;

        var status = await dmc.EnablePowerAsync(supply, 13.5, 5.0, 0, 0.5, prev => reserved = prev, CancellationToken.None);

        Assert.True(status.OutputOn);
        Assert.Equal(13.5, status.SetpointVolts, 2);
        Assert.Equal(13.5, status.MeasuredVolts, 2);
        Assert.Equal(3.0, reserved);
        Assert.Equal(5.0, supply.CurrentLimit, 2);
        Assert.DoesNotContain("OUTP OFF", supply.Commands);
    }

    [Fact]
    public async Task DmcManualConfig_EnablePowerAsync_rolls_back_when_current_limit_readback_fails()
    {
        var supply = new FakeScpiSupply { SetpointVolts = 13.5, CurrentLimit = 3.0 };
        var failFirstCurrReadback = true;
        var sawTargetCurrWrite = false;
        supply.OnWriteAsync = (cmd, _) =>
        {
            if (cmd == "CURR 5") sawTargetCurrWrite = true;
            return Task.CompletedTask;
        };
        supply.OnQueryAsync = (cmd, _) =>
        {
            if (cmd == "CURR?" && sawTargetCurrWrite && failFirstCurrReadback)
            {
                failFirstCurrReadback = false;
                throw new IOException("CURR? readback timeout");
            }
            return Task.FromResult(cmd switch
            {
                "*IDN?" => "ITECH Electronics,IT6726C,SN0001,1.0",
                "OUTP?" => supply.OutputOn ? "1" : "0",
                "VOLT?" => supply.SetpointVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "VOLT:PROT?" => supply.OvpVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "VOLT:PROT:STAT?" => "1",
                "CURR?" => supply.CurrentLimit.ToString("0.00", CultureInfo.InvariantCulture),
                "MEAS:VOLT?" => supply.MeasuredVolts.ToString("0.00", CultureInfo.InvariantCulture),
                _ => "0"
            });
        };

        var dmc = CreateDmcConfig();
        double? reserved = null;
        var ex = await Assert.ThrowsAsync<IOException>(() =>
            dmc.EnablePowerAsync(supply, 13.5, 5.0, 0, 0.5, prev => reserved = prev, CancellationToken.None));

        Assert.Contains("CURR? readback timeout", ex.Message);
        Assert.Equal(3.0, reserved);
        Assert.False(supply.OutputOn);
        Assert.Equal(3.0, supply.CurrentLimit, 2);
        Assert.Contains("OUTP OFF", supply.Commands);
        Assert.Contains("CURR 3", supply.Commands);
    }

    [Fact]
    public async Task DmcManualConfig_EnablePowerAsync_rolls_back_when_output_verification_fails_after_outp_on()
    {
        var supply = new FakeScpiSupply { SetpointVolts = 13.5, CurrentLimit = 2.5 };
        supply.OnWriteAsync = (cmd, _) =>
        {
            if (cmd == "OUTP ON")
            {
                supply.OutputOn = true;
                supply.MeasuredVolts = 4.0; // 超出容差
                return Task.CompletedTask;
            }
            return Task.CompletedTask;
        };
        // 覆盖默认 OUTP ON 分支，确保 MeasuredVolts 保持为 4.0
        var fake = new FakeScpiWithCustomOn();
        var dmc = CreateDmcConfig();

        var ex = await Assert.ThrowsAsync<IOException>(() =>
            dmc.EnablePowerAsync(fake, 13.5, 5.0, 0, 0.5, _ => { }, CancellationToken.None));

        Assert.Contains("expected 13.5 V", ex.Message);
        Assert.False(fake.OutputOn);
        Assert.Equal(2.5, fake.CurrentLimit, 2);
        Assert.Contains("OUTP OFF", fake.Commands);
        Assert.Contains("CURR 2.5", fake.Commands);
    }

    private sealed class FakeScpiWithCustomOn : IScpiSession
    {
        public bool OutputOn { get; private set; }
        public double MeasuredVolts { get; private set; }
        public double CurrentLimit { get; private set; } = 2.5;
        public List<string> Commands { get; } = new();

        public Task WriteAsync(string command, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Commands.Add(command);
            if (command == "OUTP ON")
            {
                OutputOn = true;
                MeasuredVolts = 4.0;
            }
            else if (command == "OUTP OFF")
            {
                OutputOn = false;
                MeasuredVolts = 0.0;
            }
            else if (command.StartsWith("CURR ", StringComparison.Ordinal))
            {
                CurrentLimit = double.Parse(command[5..], CultureInfo.InvariantCulture);
            }
            return Task.CompletedTask;
        }

        public Task<string> QueryAsync(string command, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Commands.Add(command);
            return Task.FromResult(command switch
            {
                "*IDN?" => "ITECH Electronics,IT6726C,SN0001,1.0",
                "OUTP?" => OutputOn ? "1" : "0",
                "VOLT?" => "13.50",
                "VOLT:PROT?" => "18.00",
                "VOLT:PROT:STAT?" => "1",
                "CURR?" => CurrentLimit.ToString("0.00", CultureInfo.InvariantCulture),
                "MEAS:VOLT?" => MeasuredVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "MEAS:CURR?" => "0.10",
                _ => "0"
            });
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task DmcManualConfig_EnablePowerAsync_rolls_back_on_cancellation_during_final_readback()
    {
        using var cts = new CancellationTokenSource();
        var supply = new FakeScpiSupply { SetpointVolts = 13.5, CurrentLimit = 3.0 };
        var outpQueries = 0;
        supply.OnQueryAsync = (cmd, token) =>
        {
            if (cmd == "OUTP?")
            {
                outpQueries++;
                // 第1次 VerifyUnpowered, 第2次 RequireOutputOff, 第3次 EnableOutputAsync, 第4次为最终 ReadPowerAsync
                if (outpQueries == 4)
                    cts.Cancel();
            }
            token.ThrowIfCancellationRequested();
            return Task.FromResult(cmd switch
            {
                "*IDN?" => "ITECH Electronics,IT6726C,SN0001,1.0",
                "OUTP?" => supply.OutputOn ? "1" : "0",
                "VOLT?" => supply.SetpointVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "VOLT:PROT?" => supply.OvpVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "VOLT:PROT:STAT?" => "1",
                "CURR?" => supply.CurrentLimit.ToString("0.00", CultureInfo.InvariantCulture),
                "MEAS:VOLT?" => supply.MeasuredVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "MEAS:CURR?" => supply.MeasuredAmps.ToString("0.00", CultureInfo.InvariantCulture),
                _ => "0"
            });
        };

        var dmc = CreateDmcConfig();
        double? reserved = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            dmc.EnablePowerAsync(supply, 13.5, 1.5, 0, 0.5, prev => reserved = prev, cts.Token));

        Assert.Equal(3.0, reserved);
        Assert.False(supply.OutputOn);
        Assert.Equal(3.0, supply.CurrentLimit, 2);
        Assert.Contains("OUTP OFF", supply.Commands);
        Assert.Contains("CURR 3", supply.Commands);
    }

    [Fact]
    public async Task DmcManualConfig_EnablePowerAsync_does_not_raise_current_limit_when_off_fails_and_preserves_both_errors()
    {
        // 原限流 8.0A，手动目标限流 1.5A：若 OUTP OFF 失败，绝不可将限流提高回 8.0A
        var supply = new FakeScpiSupply { SetpointVolts = 13.5, CurrentLimit = 8.0 };
        supply.OnWriteAsync = (cmd, _) =>
        {
            if (cmd == "OUTP OFF")
                throw new IOException("OFF command failed on bus");
            return Task.CompletedTask;
        };
        supply.OnQueryAsync = (cmd, _) =>
        {
            if (cmd == "MEAS:VOLT?" && supply.OutputOn)
                throw new TimeoutException("Primary voltage verify failed");
            return Task.FromResult(cmd switch
            {
                "*IDN?" => "ITECH Electronics,IT6726C,SN0001,1.0",
                "OUTP?" => supply.OutputOn ? "1" : "0",
                "VOLT?" => supply.SetpointVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "VOLT:PROT?" => supply.OvpVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "VOLT:PROT:STAT?" => "1",
                "CURR?" => supply.CurrentLimit.ToString("0.00", CultureInfo.InvariantCulture),
                "MEAS:VOLT?" => supply.MeasuredVolts.ToString("0.00", CultureInfo.InvariantCulture),
                _ => "0"
            });
        };

        var dmc = CreateDmcConfig();
        double? reserved = null;
        var ex = await Assert.ThrowsAsync<DmcPowerRollbackException>(() =>
            dmc.EnablePowerAsync(supply, 13.5, 1.5, 0, 0.5, prev => reserved = prev, CancellationToken.None));

        Assert.Equal(8.0, reserved);
        Assert.False(ex.OutputVerifiedOff);
        Assert.IsType<TimeoutException>(ex.PrimaryError);
        Assert.IsType<IOException>(ex.RollbackError);
        Assert.Contains(ex.InnerExceptions, e => e is TimeoutException);
        Assert.Contains(ex.InnerExceptions, e => e is IOException);
        Assert.Equal(1.5, supply.CurrentLimit, 2); // 绝未恢复到更高限流 8.0A
        Assert.DoesNotContain("CURR 8", supply.Commands);
    }

    [Fact]
    public async Task DmcManualConfig_EnablePowerAsync_preserves_limit_restore_error_even_when_off_was_verified()
    {
        var supply = new FakeScpiSupply { SetpointVolts = 13.5, CurrentLimit = 6.0 };
        var currWrites = 0;
        supply.OnWriteAsync = (cmd, _) =>
        {
            if (cmd.StartsWith("CURR ", StringComparison.Ordinal))
            {
                currWrites++;
                if (currWrites == 2)
                    throw new IOException("Restore CURR failed");
            }
            return Task.CompletedTask;
        };
        supply.OnQueryAsync = (cmd, _) =>
        {
            if (cmd == "MEAS:VOLT?" && supply.OutputOn)
                throw new IOException("Primary MEAS:VOLT? failed");
            return Task.FromResult(cmd switch
            {
                "*IDN?" => "ITECH Electronics,IT6726C,SN0001,1.0",
                "OUTP?" => supply.OutputOn ? "1" : "0",
                "VOLT?" => supply.SetpointVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "VOLT:PROT?" => supply.OvpVolts.ToString("0.00", CultureInfo.InvariantCulture),
                "VOLT:PROT:STAT?" => "1",
                "CURR?" => supply.CurrentLimit.ToString("0.00", CultureInfo.InvariantCulture),
                "MEAS:VOLT?" => supply.MeasuredVolts.ToString("0.00", CultureInfo.InvariantCulture),
                _ => "0"
            });
        };

        var dmc = CreateDmcConfig();
        var ex = await Assert.ThrowsAsync<DmcPowerRollbackException>(() =>
            dmc.EnablePowerAsync(supply, 13.5, 2.0, 0, 0.5, _ => { }, CancellationToken.None));

        Assert.True(ex.OutputVerifiedOff);
        Assert.False(supply.OutputOn);
        Assert.Contains("Primary MEAS:VOLT? failed", ex.PrimaryError.Message);
        Assert.Contains("Restore CURR failed", ex.RollbackError.Message);
    }

    [Fact]
    public async Task DmcManualConfig_EnablePowerAsync_uses_bounded_rollback_timeout_on_stalled_off_and_works_over_tcp_scpi()
    {
        // 验证假 SCPI TCP 服务器路径：主路径报错后回退挂起，必须在独立有界时间内结束并保留双异常
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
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
                        var outputOn = false;
                        var currentLimit = 5.0;
                        while (await reader.ReadLineAsync() is { } line)
                        {
                            var cmd = line.Trim();
                            if (cmd == "*IDN?") await writer.WriteLineAsync("ITECH Electronics,IT6726C,SN123,1.0");
                            else if (cmd == "OUTP?") await writer.WriteLineAsync(outputOn ? "1" : "0");
                            else if (cmd == "VOLT?") await writer.WriteLineAsync("13.50");
                            else if (cmd == "VOLT:PROT?") await writer.WriteLineAsync("18.00");
                            else if (cmd == "VOLT:PROT:STAT?") await writer.WriteLineAsync("1");
                            else if (cmd == "CURR?") await writer.WriteLineAsync(currentLimit.ToString("0.00", CultureInfo.InvariantCulture));
                            else if (cmd.StartsWith("CURR ", StringComparison.Ordinal))
                                currentLimit = double.Parse(cmd[5..], CultureInfo.InvariantCulture);
                            else if (cmd == "OUTP ON")
                            {
                                outputOn = true;
                            }
                            else if (cmd == "MEAS:VOLT?")
                            {
                                await writer.WriteLineAsync(outputOn ? "5.00" : "0.00"); // 回读超差触发回退
                            }
                            else if (cmd == "OUTP OFF")
                            {
                                // 故意卡住（不改状态、等回退有界超时）
                                await Task.Delay(2000, serverCts.Token);
                            }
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
                MaxManualCurrentAmps = 10.0,
                PowerRecoveryTimeout = TimeSpan.FromMilliseconds(250),
            };
            using var outerCts = new CancellationTokenSource();
            var started = DateTime.UtcNow;
            var ex = await Assert.ThrowsAsync<DmcPowerRollbackException>(() =>
                dmc.EnablePowerAsync(13.5, 2.0, 0, 0.5, [dmc], _ => { }, outerCts.Token));
            var elapsed = DateTime.UtcNow - started;

            Assert.False(ex.OutputVerifiedOff);
            Assert.IsType<IOException>(ex.PrimaryError);
            Assert.True(ex.RollbackError is OperationCanceledException);
            Assert.True(elapsed < TimeSpan.FromSeconds(3), $"Bounded rollback took too long: {elapsed}");
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    // ==================== 2. P2 DoIP 接收上限 ====================

    [Fact]
    public async Task DoIpClient_rejects_non_positive_receive_bounds()
    {
        await using var client = new DoIpClient();
        Assert.Throws<ArgumentOutOfRangeException>(() => client.MaxReceiveFrames = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => client.MaxReceiveFrames = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => client.MaxReceiveBytes = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => client.MaxReceiveBytes = -64);
    }

    [Fact]
    public async Task DoIpClient_fails_session_and_releases_backlog_on_frame_limit_overflow_and_reconnects_cleanly()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var sessionCount = 0;
        var session1Closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session2Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            // 会话 1：连续发送 4 帧 DiagnosticMessage（客户端限制 3 帧），第 4 帧应触发过载失败
            using (var client1 = await listener.AcceptTcpClientAsync())
            await using (var stream1 = client1.GetStream())
            {
                sessionCount++;
                var (reqType, _) = await DoIpFrame.ReadAsync(stream1, CancellationToken.None);
                Assert.Equal(DoIpPayloadType.RoutingActivationRequest, reqType);
                await stream1.WriteAsync(DoIpFrame.Build(0x02, DoIpPayloadType.RoutingActivationResponse,
                    [0x0E, 0x80, 0x07, 0x56, 0x10]));

                for (byte i = 1; i <= 4; i++)
                {
                    await stream1.WriteAsync(DoIpFrame.Build(0x02, DoIpPayloadType.DiagnosticMessage,
                        [0x07, 0x56, 0x0E, 0x80, 0x62, 0xF1, 0x90, i]));
                }
                await session1Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            // 会话 2：重连后恢复正常请求/响应及心跳
            using (var client2 = await listener.AcceptTcpClientAsync())
            await using (var stream2 = client2.GetStream())
            {
                sessionCount++;
                var (reqType, _) = await DoIpFrame.ReadAsync(stream2, CancellationToken.None);
                Assert.Equal(DoIpPayloadType.RoutingActivationRequest, reqType);
                await stream2.WriteAsync(DoIpFrame.Build(0x02, DoIpPayloadType.RoutingActivationResponse,
                    [0x0E, 0x80, 0x07, 0x56, 0x10]));

                // 先发一次心跳检查，再收一条诊断请求并回复（不依赖客户端先发诊断帧还是先回心跳帧的时序）
                await stream2.WriteAsync(DoIpFrame.Build(0x02, DoIpPayloadType.AliveCheckRequest, []));
                bool gotAlive = false, gotDiag = false;
                while (!gotAlive || !gotDiag)
                {
                    var (t, _) = await DoIpFrame.ReadAsync(stream2, CancellationToken.None);
                    if (t == DoIpPayloadType.AliveCheckResponse)
                        gotAlive = true;
                    else if (t == DoIpPayloadType.DiagnosticMessage)
                    {
                        gotDiag = true;
                        await stream2.WriteAsync(DoIpFrame.Build(0x02, DoIpPayloadType.DiagnosticMessage,
                            [0x07, 0x56, 0x0E, 0x80, 0x62, 0xF1, 0x90, 0xAA]));
                    }
                }
                await session2Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

        await using var doip = new DoIpClient
        {
            MaxReceiveFrames = 3,
            MaxReceiveBytes = 4096,
        };
        var disconnects = 0;
        doip.ConnectionChanged += connected =>
        {
            if (!connected)
            {
                Interlocked.Increment(ref disconnects);
                session1Closed.TrySetResult();
            }
        };

        await doip.ConnectAsync("127.0.0.1", port);
        // 等待后台接收循环处理完 4 帧并触发过载断开
        await session1Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(doip.IsConnected);
        Assert.Equal(1, Volatile.Read(ref disconnects));
        Assert.Equal(0, doip.QueuedReceiveFrames);
        Assert.Equal(0, doip.QueuedReceiveBytes);
        Assert.NotNull(doip.LastError);
        Assert.Contains("overflow", doip.LastError, StringComparison.OrdinalIgnoreCase);

        var recvEx = await Assert.ThrowsAsync<DoIpException>(() => doip.ReceiveAsync(1000, CancellationToken.None));
        Assert.Contains("overflow", recvEx.Message, StringComparison.OrdinalIgnoreCase);
        var sendEx = await Assert.ThrowsAsync<DoIpException>(() => doip.SendAsync([0x22, 0xF1, 0x90], false, CancellationToken.None));
        Assert.Contains("overflow", sendEx.Message, StringComparison.OrdinalIgnoreCase);

        // 重复 CloseAsync 不触发重复清理或二次 ConnectionChanged(false)
        await doip.CloseAsync();
        Assert.Equal(1, Volatile.Read(ref disconnects));

        // 重新初始化并重连：队列与错误状态已清空，可正常通信
        await doip.ConnectAsync("127.0.0.1", port);
        Assert.True(doip.IsConnected);
        Assert.Null(doip.LastError);
        Assert.Equal(0, doip.QueuedReceiveFrames);
        Assert.Equal(0, doip.QueuedReceiveBytes);

        await doip.SendAsync([0x22, 0xF1, 0x90], false, CancellationToken.None);
        var resp = await doip.ReceiveAsync(2000, CancellationToken.None);
        Assert.Equal(new byte[] { 0x62, 0xF1, 0x90, 0xAA }, resp);
        session2Done.TrySetResult();

        await doip.CloseAsync();
        await serverTask;
        Assert.Equal(2, sessionCount);
    }

    [Fact]
    public async Task DoIpClient_fails_session_and_releases_backlog_on_byte_limit_overflow()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var sessionClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var (reqType, _) = await DoIpFrame.ReadAsync(stream, CancellationToken.None);
            Assert.Equal(DoIpPayloadType.RoutingActivationRequest, reqType);
            await stream.WriteAsync(DoIpFrame.Build(0x02, DoIpPayloadType.RoutingActivationResponse,
                [0x0E, 0x80, 0x07, 0x56, 0x10]));

            // 第 1 帧负载 400 字节（合法），第 2 帧负载 400 字节（累计 800 > 512 上限）
            var payload = new byte[4 + 400];
            payload[0] = 0x07;
            payload[1] = 0x56;
            payload[2] = 0x0E;
            payload[3] = 0x80;
            Array.Fill(payload, (byte)0x5A, 4, 400);
            await stream.WriteAsync(DoIpFrame.Build(0x02, DoIpPayloadType.DiagnosticMessage, payload));
            await stream.WriteAsync(DoIpFrame.Build(0x02, DoIpPayloadType.DiagnosticMessage, payload));
            await sessionClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        });

        await using var doip = new DoIpClient
        {
            MaxReceiveFrames = 64,
            MaxReceiveBytes = 512,
        };
        doip.ConnectionChanged += connected => { if (!connected) sessionClosed.TrySetResult(); };
        await doip.ConnectAsync("127.0.0.1", port);

        await sessionClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(doip.IsConnected);
        Assert.Equal(0, doip.QueuedReceiveFrames);
        Assert.Equal(0, doip.QueuedReceiveBytes);
        var ex = await Assert.ThrowsAsync<DoIpException>(() => doip.ReceiveAsync(1000, CancellationToken.None));
        Assert.Contains("overflow", ex.Message, StringComparison.OrdinalIgnoreCase);

        await doip.CloseAsync();
        await serverTask;
    }

    // ==================== 3. P2 日志关闭与资源释放 ====================

    private sealed class FaultInjectingStream : Stream
    {
        private readonly FileStream _inner;
        private readonly bool _throwOnWriteStop;
        private readonly bool _throwOnDispose;
        public bool DisposeAttempted { get; private set; }
        public bool InnerDisposed { get; private set; }

        public FaultInjectingStream(string path, FileMode mode, bool throwOnWriteStop, bool throwOnDispose)
        {
            _inner = new FileStream(path, mode, FileAccess.Write, FileShare.Read);
            _throwOnWriteStop = throwOnWriteStop;
            _throwOnDispose = throwOnDispose;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_throwOnWriteStop)
            {
                var text = FigKeyLog.Gbk.GetString(buffer, offset, count);
                if (text.Contains("Test Stop:", StringComparison.Ordinal))
                    throw new IOException("Simulated WriteStop disk error");
            }
            _inner.Write(buffer, offset, count);
        }

        protected override void Dispose(bool disposing)
        {
            DisposeAttempted = true;
            if (disposing)
            {
                _inner.Dispose();
                InnerDisposed = true;
            }
            base.Dispose(disposing);
            if (disposing && _throwOnDispose)
                throw new IOException($"Simulated dispose failure for {_inner.Name}");
        }
    }

    private sealed class TrackingDisposable(Action? onDispose = null, Exception? fault = null) : IDisposable
    {
        public int DisposeCount { get; private set; }

        public void Dispose()
        {
            DisposeCount++;
            onDispose?.Invoke();
            if (fault is not null)
                throw fault;
        }
    }

    [Fact]
    public void FigKeyLog_Dispose_closes_all_remaining_writers_and_aggregates_errors_when_first_writer_throws()
    {
        var streams = new Dictionary<string, FaultInjectingStream>(StringComparer.OrdinalIgnoreCase);
        var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" } };
        var stations = new[]
        {
            new CycleStation(0, "DUT-01", hub),
            new CycleStation(1, "DUT-02", hub),
        };
        var started = new DateTime(2026, 12, 1, 9, 0, 0);
        var log = new FigKeyLog(
            Path.Combine(_tempDir, "FigKeyDisposeTest"),
            started,
            stations,
            TestDataFormat.Template,
            slotDuts: null,
            enableCanLog: true,
            enableTdms: true,
            canDeviceIndex: 9,
            streamFactory: (path, mode) =>
            {
                var fileName = Path.GetFileName(path);
                // 首个 writer（Info 文件）与首个 CAN writer 在 Dispose 时抛异常
                var failDispose = fileName.EndsWith("_Info.txt", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("Module1-CAN1-", StringComparison.OrdinalIgnoreCase);
                var s = new FaultInjectingStream(path, mode, throwOnWriteStop: false, throwOnDispose: failDispose);
                streams[path] = s;
                return s;
            });

        log.WriteCanFrame(stations[0], 1, true, new CanFrame(0x100, [0x01, 0x02], false, false, false), started);
        log.WriteCanFrame(stations[1], 1, true, new CanFrame(0x101, [0x03, 0x04], false, false, false), started);
        log.WriteUdsExchange(stations[0], new RawExchange { Request = "22 F1 90", Response = "62 F1 90 01", Time = started });

        var agg = Assert.Throws<AggregateException>(() => log.Dispose());
        Assert.Equal(2, agg.InnerExceptions.Count);
        Assert.All(agg.InnerExceptions, e => Assert.IsType<IOException>(e));

        // 尽管 Info 与首个 CAN writer 抛出异常，其余所有 writer 均已被尝试关闭且底层句柄已释放
        Assert.True(streams.Count >= 6);
        Assert.All(streams.Values, s => Assert.True(s.InnerDisposed));

        // 验证 TDMS 文件也被释放（可独占重新打开）
        using (var tdmsLockCheck = new FileStream(log.TdmsPath!, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.NotNull(tdmsLockCheck);
        }

        // 重复 Dispose 安全不抛出也不重复关闭
        log.Dispose();
    }

    [Fact]
    public void NonCycleLogSession_Close_runs_dispose_when_WriteStop_throws_aggregates_errors_and_is_idempotent()
    {
        var streams = new Dictionary<string, FaultInjectingStream>(StringComparer.OrdinalIgnoreCase);
        var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" } };
        var station = new CycleStation(0, "DUT-NC-01", hub);
        var stations = new[] { station };
        var started = new DateTime(2026, 12, 1, 10, 0, 0);

        var log = new FigKeyLog(
            Path.Combine(_tempDir, "NonCycleCloseTest"),
            started,
            stations,
            TestDataFormat.Template,
            slotDuts: ["DUT-NC-01"],
            enableCanLog: true,
            enableTdms: true,
            canDeviceIndex: 9,
            streamFactory: (path, mode) =>
            {
                var fileName = Path.GetFileName(path);
                var failWriteStop = fileName.EndsWith("_Info.txt", StringComparison.OrdinalIgnoreCase);
                var failDispose = fileName.StartsWith("Module1_", StringComparison.OrdinalIgnoreCase)
                    && fileName.EndsWith("_Data.csv", StringComparison.OrdinalIgnoreCase);
                var s = new FaultInjectingStream(path, mode, throwOnWriteStop: failWriteStop, throwOnDispose: failDispose);
                streams[path] = s;
                return s;
            });

        var subscription = new TrackingDisposable(fault: new InvalidOperationException("Subscription unsubscribe failed"));
        var session = new NonCycleLogSession(log, stations, subscription);

        var agg = Assert.Throws<AggregateException>(() => session.Close(() => new EnvironmentReading(25.0, 50.0, double.NaN, double.NaN)));
        // 聚合了 subscription.Dispose、WriteStop 和 Data.csv Dispose 三个实际错误
        Assert.Equal(3, agg.InnerExceptions.Count);
        Assert.Contains(agg.InnerExceptions, e => e.Message.Contains("Subscription unsubscribe failed"));
        Assert.Contains(agg.InnerExceptions, e => e.Message.Contains("Simulated WriteStop disk error"));
        Assert.Contains(agg.InnerExceptions, e => e.Message.Contains("Simulated dispose failure"));

        // WriteStop 失败后依然关闭了订阅和全部文件 writer
        Assert.Equal(1, subscription.DisposeCount);
        Assert.All(streams.Values, s => Assert.True(s.InnerDisposed));
        using (var failLockCheck = new FileStream(log.FailPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.NotNull(failLockCheck);
        }

        // 重复 Close 和 Dispose 均安全且不会再次调用订阅释放或 WriteStop
        session.Close(() => EnvironmentReading.Missing);
        session.Dispose();
        Assert.Equal(1, subscription.DisposeCount);
    }

    [Fact]
    public void NonCycleLogSession_Close_WriteStop_only_failure_still_disposes_log_and_allows_safe_reclose()
    {
        var streams = new Dictionary<string, FaultInjectingStream>(StringComparer.OrdinalIgnoreCase);
        var hub = new DeviceHub { Station = new StationConfig { Index = 0, Name = "Station 1" } };
        var station = new CycleStation(0, "DUT-NC-02", hub);
        var started = new DateTime(2026, 12, 1, 11, 0, 0);

        var log = new FigKeyLog(
            Path.Combine(_tempDir, "NonCycleWriteStopOnlyTest"),
            started,
            [station],
            TestDataFormat.Template,
            slotDuts: ["DUT-NC-02"],
            enableCanLog: true,
            enableTdms: false,
            canDeviceIndex: 9,
            streamFactory: (path, mode) =>
            {
                var failWriteStop = Path.GetFileName(path).EndsWith("_Info.txt", StringComparison.OrdinalIgnoreCase);
                var s = new FaultInjectingStream(path, mode, throwOnWriteStop: failWriteStop, throwOnDispose: false);
                streams[path] = s;
                return s;
            });

        var subscription = new TrackingDisposable();
        var session = new NonCycleLogSession(log, [station], subscription);

        var ex = Assert.Throws<IOException>(() => session.Close(() => EnvironmentReading.Missing));
        Assert.Contains("Simulated WriteStop disk error", ex.Message);
        Assert.Equal(1, subscription.DisposeCount);
        Assert.All(streams.Values, s => Assert.True(s.InnerDisposed));

        // 即使首次 WriteStop 抛出，_log 已安全释放，再次 Dispose / Close 不会抛 ObjectDisposedException
        session.Dispose();
        session.Close(() => EnvironmentReading.Missing);
        Assert.Equal(1, subscription.DisposeCount);
    }
}
