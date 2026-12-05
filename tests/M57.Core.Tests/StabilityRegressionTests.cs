using System.Net;
using System.Net.Sockets;
using M57.Core.Comm.Instruments;
using M57.Core.Data;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Reports;
using M57.Core.Scripts;

namespace M57.Core.Tests;

/// <summary>针对引擎超时/取消语义、外部进程、日志边界、原子保存与文件名清理的离线回归测试。</summary>
public sealed class StabilityRegressionTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "m57-stability-" + Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(_tempDir, true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private sealed class DelegateExecutor(string key, Func<TestItemDefinition, TestResult, TestContext, CancellationToken, Task> body) : ITestExecutor
    {
        public string Key => key;
        public Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct) =>
            body(item, result, ctx, ct);
    }

    [Fact]
    public async Task TestEngine_and_ScriptDebugRunner_mark_external_cancellation_as_Aborted()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE, UseSimulation = true };
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.wait", async (_, result, _, ct) =>
        {
            await Task.Delay(5000, ct);
            result.Status = TestStatus.Pass;
        }));

        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);

        var engine = new TestEngine(hub, registry);
        var item = new TestItemDefinition { Id = "T-CANCEL", Name = "Cancelable", Executor = "test.wait", TimeoutMs = 5000 };

        using var engineCts = new CancellationTokenSource(50);
        var run = await engine.RunAsync(profile, project, new[] { item }, RunMode.Selected, cancellationToken: engineCts.Token);
        Assert.True(run.Aborted);
        Assert.Single(run.Results);
        Assert.Equal(TestStatus.Aborted, run.Results[0].Status);

        using var debugCts = new CancellationTokenSource(50);
        var debugResult = await ScriptDebugRunner.RunAsync(hub, registry, profile, project, item, ct: debugCts.Token);
        Assert.Equal(TestStatus.Aborted, debugResult.Status);
    }

    [Fact]
    public async Task TestEngine_and_ScriptDebugRunner_mark_TimeoutMs_and_internal_OCE_as_Fail_not_Aborted()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE, UseSimulation = true };
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.hang", async (_, result, _, ct) =>
        {
            await Task.Delay(5000, ct);
            result.Status = TestStatus.Pass;
        }));
        registry.Register(new DelegateExecutor("test.internal_oce", (_, _, _, _) =>
            throw new OperationCanceledException("internal timeout")));
        registry.Register(new DelegateExecutor("test.ignores_timeout", async (_, result, _, _) =>
        {
            await Task.Delay(100);
            result.Status = TestStatus.Pass;
        }));

        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        var engine = new TestEngine(hub, registry);

        var timeoutItem = new TestItemDefinition { Id = "T-TIMEOUT", Name = "Timeout", Executor = "test.hang", TimeoutMs = 60 };
        var internalOceItem = new TestItemDefinition { Id = "T-OCE", Name = "InternalOCE", Executor = "test.internal_oce", TimeoutMs = 5000 };
        var lateItem = new TestItemDefinition { Id = "T-LATE", Name = "Late completion", Executor = "test.ignores_timeout", TimeoutMs = 60 };

        var run = await engine.RunAsync(profile, project, new[] { timeoutItem, internalOceItem, lateItem }, RunMode.Selected);
        Assert.False(run.Aborted);
        Assert.Equal(3, run.Results.Count);
        Assert.Equal(TestStatus.Fail, run.Results[0].Status);
        Assert.Contains("timed out", run.Results[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TestStatus.Fail, run.Results[1].Status);
        Assert.Equal(TestStatus.Fail, run.Results[2].Status);
        Assert.Contains("timed out", run.Results[2].Message, StringComparison.OrdinalIgnoreCase);

        foreach (var item in new[] { timeoutItem, lateItem })
        {
            var debugTimeout = await ScriptDebugRunner.RunAsync(hub, registry, profile, project, item);
            Assert.Equal(TestStatus.Fail, debugTimeout.Status);
            Assert.Contains("timed out", debugTimeout.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task HostIperfExecutor_RunProcessAsync_preserves_exit_code_and_bounded_stderr()
    {
        if (!OperatingSystem.IsWindows()) return;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HostIperfExecutor.RunProcessAsync("pwsh", "-NoProfile -NonInteractive -Command \"[Console]::Error.WriteLine('boom-stderr'); exit 7\"", 5000, CancellationToken.None));

        Assert.Contains("code 7", ex.Message);
        Assert.Contains("boom-stderr", ex.Message);
    }

    [Fact]
    public void FileLogger_Flush_and_Dispose_are_bounded_and_idempotent_and_ResultStore_parses_timestamps()
    {
        var logDir = Path.Combine(_tempDir, "logs");
        var now = new DateTime(2026, 11, 16, 10, 0, 0);
        var logger = new FileLogger(logDir);
        logger.Write(new LogEntry(now, "I1", "INFO", "hello"));
        Assert.True(logger.Flush(TimeSpan.FromSeconds(2)));
        logger.Dispose();
        logger.Dispose();
        // Dispose 后再次 Flush 不应死等
        Assert.True(logger.Flush(TimeSpan.FromSeconds(2)));

        var dbPath = Path.Combine(_tempDir, "results.db");
        var store = new ResultStore(dbPath);
        store.SaveRun(new RunRecord
        {
            RunId = "ts-check-1",
            ProductId = ProfileFactory.Core8M,
            ProductName = "M57 8M",
            StartTime = now,
            EndTime = now.AddSeconds(12),
        });
        var runs = store.ListRuns();
        var item = Assert.Single(runs);
        Assert.Equal(now, item.StartTime);
        Assert.Equal(now.AddSeconds(12), item.EndTime);
    }

    [Fact]
    public void ScriptDocument_Save_replaces_atomically_keeps_backup_and_rejects_xlsm()
    {
        var doc = new ScriptDocument();
        var sheet = new ScriptSheet { Name = "TestGroup" };
        sheet.Columns.AddRange(new[] { "Part Group", "Sequence", "TEST?" });
        sheet.Rows.Add(new List<string> { "G1", "1", "√" });
        doc.Sheets.Add(sheet);

        var xlsxPath = Path.Combine(_tempDir, "script.xlsx");
        doc.Save(xlsxPath);
        Assert.True(File.Exists(xlsxPath));
        Assert.False(File.Exists(xlsxPath + ".bak"));

        sheet.Rows[0][0] = "G1_UPDATED";
        doc.Save(xlsxPath);
        Assert.True(File.Exists(xlsxPath));
        Assert.True(File.Exists(xlsxPath + ".bak"));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp.xlsx"));

        var reloaded = ScriptDocument.Load(xlsxPath);
        Assert.Equal("G1_UPDATED", reloaded.Find("TestGroup")!.Rows[0][0]);

        var xlsmPath = Path.Combine(_tempDir, "macro.xlsm");
        Assert.Throws<NotSupportedException>(() => doc.Save(xlsmPath));
    }

    [Fact]
    public async Task Scpi_power_confirmation_checks_completion_error_and_measured_voltage()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var transcript = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
            using var reader = new StreamReader(socket.GetStream());
            using var writer = new StreamWriter(socket.GetStream()) { AutoFlush = true };
            var lines = new List<string>();
            while (await reader.ReadLineAsync(timeout.Token) is { } command)
            {
                lines.Add(command);
                if (command == "*OPC?") await writer.WriteLineAsync("1");
                else if (command == "SYST:ERR?") await writer.WriteLineAsync("+0,\"No error\"");
                else if (command == "MEAS:VOLT?")
                {
                    await writer.WriteLineAsync("12.0");
                    return lines;
                }
            }
            return lines;
        });

        using var bench = new ScpiBench(new InstrumentConfig
        {
            PowerSupplyAddress = $"127.0.0.1:{port}",
            PowerSupplySetCommand = "VOLT {0}",
            PowerSupplyOnCommand = "OUTP ON",
            PowerSupplyCompletionQuery = "*OPC?",
            PowerSupplyErrorQuery = "SYST:ERR?",
            PowerSupplyVoltageReadbackQuery = "MEAS:VOLT?",
            PowerSupplyVoltageToleranceV = 0.1,
            SettleMs = 0,
        });
        await bench.SetVoltageAsync(13.8, timeout.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => bench.SetOutputAsync(true, timeout.Token));
        Assert.Equal(new[] { "VOLT 13.8", "*OPC?", "SYST:ERR?", "OUTP ON", "*OPC?", "SYST:ERR?", "MEAS:VOLT?" }, await transcript);
    }

    [Fact]
    public void ReportService_BuildFileName_sanitizes_windows_invalid_chars_consistently()
    {
        var run = new RunRecord
        {
            Mode = RunMode.DvPvAuto,
            ProductName = "M57:8M/Core*?",
            Mis = "MIS<01>\"A|B\\",
            Station = "Station 1:A",
            StartTime = new DateTime(2026, 11, 16, 10, 30, 0),
        };

        var name = ReportService.BuildFileName(run);
        Assert.Equal("M578MCore_MIS01AB_20261116_103000_Station-1A", name);
    }

    [Fact]
    public async Task TestEngine_and_ScriptDebugRunner_unblock_when_executor_ignores_CancellationToken_and_release_debug_lock()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE, UseSimulation = true };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextRuns = 0;
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.uninterruptible", async (_, result, _, _) =>
        {
            await release.Task;
            result.Status = TestStatus.Pass;
        }));
        registry.Register(new DelegateExecutor("test.quick_pass", (_, result, _, _) =>
        {
            Interlocked.Increment(ref nextRuns);
            result.Status = TestStatus.Pass;
            result.Message = "ok";
            return Task.CompletedTask;
        }));

        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        // 取消后最多再等执行器 100 ms（正式运行默认 10 s），这个执行器永远不会自己停下来
        var grace = TimeSpan.FromMilliseconds(100);
        var engine = new TestEngine(hub, registry) { StepStopGrace = grace };

        try
        {
            var stuckItem = new TestItemDefinition { Id = "T-STUCK", Name = "Stuck", Executor = "test.uninterruptible", TimeoutMs = 80 };
            var nextItem = new TestItemDefinition { Id = "T-NEXT", Name = "Next", Executor = "test.quick_pass", TimeoutMs = 1000 };

            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var timeoutRes = await engine.RunUnderDebugLockAsync(
                () => ScriptDebugRunner.RunAsync(hub, registry, profile, project, stuckItem, ct: guard.Token, stopGrace: grace),
                guard.Token);
            Assert.Equal(TestStatus.Fail, timeoutRes.Status);
            Assert.Contains("timed out", timeoutRes.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("did not stop", timeoutRes.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(hub.HasUnstoppedStep);

            // 旧执行器尚未退出时，调锁已释放不死锁，但设备仍被占用，后续步骤不得并发启动
            var blockedRes = await engine.RunUnderDebugLockAsync(
                () => ScriptDebugRunner.RunAsync(hub, registry, profile, project, nextItem, ct: guard.Token, stopGrace: grace),
                guard.Token);
            Assert.Equal(TestStatus.Error, blockedRes.Status);
            Assert.Equal(0, Volatile.Read(ref nextRuns));

            // 放行旧执行器后，设备占有自动解除，调试和自动运行恢复正常
            release.TrySetResult();
            await SpinUntilAsync(() => !hub.HasUnstoppedStep, TimeSpan.FromSeconds(2));

            var release2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            registry.Register(new DelegateExecutor("test.uninterruptible2", async (_, result, _, _) =>
            {
                await release2.Task;
                result.Status = TestStatus.Pass;
            }));
            try
            {
                using var userPause = new CancellationTokenSource(80);
                var stuckLong = new TestItemDefinition { Id = "T-STUCK2", Name = "Stuck2", Executor = "test.uninterruptible2", TimeoutMs = 10_000 };
                var pauseRes = await engine.RunUnderDebugLockAsync(
                    () => ScriptDebugRunner.RunAsync(hub, registry, profile, project, stuckLong, ct: userPause.Token, stopGrace: grace),
                    CancellationToken.None);
                Assert.Equal(TestStatus.Aborted, pauseRes.Status);
                Assert.True(hub.HasUnstoppedStep);
            }
            finally
            {
                release2.TrySetResult();
            }
            await SpinUntilAsync(() => !hub.HasUnstoppedStep, TimeSpan.FromSeconds(2));

            var nextRes = await engine.RunUnderDebugLockAsync(
                () => ScriptDebugRunner.RunAsync(hub, registry, profile, project, nextItem, ct: guard.Token, stopGrace: grace),
                guard.Token);
            Assert.Equal(TestStatus.Pass, nextRes.Status);
            Assert.Equal(1, Volatile.Read(ref nextRuns));

            var release3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            registry.Register(new DelegateExecutor("test.uninterruptible3", async (_, result, _, _) =>
            {
                await release3.Task;
                result.Status = TestStatus.Pass;
            }));
            try
            {
                var stuckAuto = new TestItemDefinition { Id = "T-STUCK3", Name = "Stuck3", Executor = "test.uninterruptible3", TimeoutMs = 80 };
                var autoRun = await engine.RunAsync(profile, project, new[] { stuckAuto, nextItem }, RunMode.Selected).WaitAsync(guard.Token);
                Assert.Equal(2, autoRun.Results.Count);
                Assert.Equal(TestStatus.Fail, autoRun.Results[0].Status);
                Assert.Contains("did not stop", autoRun.Results[0].Message, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(TestStatus.Aborted, autoRun.Results[1].Status);
                Assert.Equal(1, Volatile.Read(ref nextRuns));
            }
            finally
            {
                release3.TrySetResult();
            }
        }
        finally
        {
            release.TrySetResult();
        }
    }

    private static async Task SpinUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public void AdminPasswordStore_initializes_verifies_changes_and_stores_salted_hash()
    {
        var store = new AdminPasswordStore(Path.Combine(_tempDir, "auth"), restrictAcl: false);
        Assert.Equal(AdminCredentialState.NotConfigured, store.GetState());
        Assert.False(store.HasPassword());
        Assert.Equal(AdminAuthResult.NotConfigured, store.Verify("123456"));

        Assert.Equal(AdminAuthResult.InvalidFormat, store.SetInitialPassword("12345"));
        Assert.Equal(AdminAuthResult.InvalidFormat, store.SetInitialPassword("    "));

        Assert.Equal(AdminAuthResult.Success, store.SetInitialPassword("Init#2026"));
        Assert.Equal(AdminCredentialState.Configured, store.GetState());
        Assert.True(store.HasPassword());
        Assert.Equal(AdminAuthResult.Success, store.Verify("Init#2026"));
        Assert.Equal(AdminAuthResult.WrongPassword, store.Verify("wrong"));

        // 已设置后禁止再次通过初始设置覆盖
        Assert.Equal(AdminAuthResult.AlreadyConfigured, store.SetInitialPassword("Other#2026"));
        Assert.Equal(AdminAuthResult.Success, store.Verify("Init#2026"));

        // 磁盘文件不得包含明文密码
        var raw = File.ReadAllText(store.FilePath);
        Assert.DoesNotContain("Init#2026", raw, StringComparison.Ordinal);
        Assert.Contains("PBKDF2-SHA256", raw, StringComparison.Ordinal);

        // 修改密码：旧密码错拒绝，旧密码对生效且旧密码失效
        Assert.Equal(AdminAuthResult.WrongPassword, store.ChangePassword("wrong", "New#2026"));
        Assert.Equal(AdminAuthResult.Success, store.ChangePassword("Init#2026", "New#2026"));
        Assert.Equal(AdminAuthResult.WrongPassword, store.Verify("Init#2026"));
        Assert.Equal(AdminAuthResult.Success, store.Verify("New#2026"));
    }

    [Fact]
    public void AdminPasswordStore_corrupt_file_is_not_replaced_by_initial_password()
    {
        var store = new AdminPasswordStore(Path.Combine(_tempDir, "corrupt"), restrictAcl: false);
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        File.WriteAllText(store.FilePath, "{ not json");
        Assert.Equal(AdminCredentialState.Corrupt, store.GetState());
        Assert.False(store.HasPassword());
        Assert.Equal(AdminAuthResult.CredentialCorrupt, store.Verify("Whatever#1"));

        var before = File.ReadAllBytes(store.FilePath);
        Assert.Equal(AdminAuthResult.CredentialCorrupt, store.SetInitialPassword("New#2026"));
        Assert.Equal(before, File.ReadAllBytes(store.FilePath));

        const string illegal = """{"Version":1,"Algorithm":"PBKDF2-SHA256","Iterations":1000,"Salt":"not-base64","Hash":"also-bad"}""";
        File.WriteAllText(store.FilePath, illegal);
        Assert.Equal(AdminCredentialState.Corrupt, store.GetState());
        Assert.Equal(AdminAuthResult.CredentialCorrupt, store.SetInitialPassword("New#2026"));
        Assert.Equal(illegal, File.ReadAllText(store.FilePath));
    }

    [Fact]
    public void AdminPasswordStore_locks_out_after_five_failures_until_clock_advances()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var store = new AdminPasswordStore(Path.Combine(_tempDir, "lock"), restrictAcl: false, () => now);
        Assert.Equal(AdminAuthResult.Success, store.SetInitialPassword("Secret#1"));

        Assert.Equal(AdminAuthResult.WrongPassword, store.Verify("wrong"));
        Assert.Equal(AdminAuthResult.Success, store.Verify("Secret#1"));

        for (var attempt = 0; attempt < 4; attempt++)
            Assert.Equal(AdminAuthResult.WrongPassword, store.Verify("wrong"));
        Assert.False(store.IsLockedOut(out _));
        Assert.Equal(AdminAuthResult.LockedOut, store.Verify("wrong"));
        Assert.True(store.IsLockedOut(out var remaining));
        Assert.InRange(remaining, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
        Assert.Equal(AdminAuthResult.LockedOut, store.Verify("Secret#1"));

        now = now.AddSeconds(31);
        Assert.False(store.IsLockedOut(out _));
        Assert.Equal(AdminAuthResult.Success, store.Verify("Secret#1"));
    }

    [Fact]
    public void AdminSession_requires_elevation_to_initialize_and_tracks_authentication()
    {
        var store = new AdminPasswordStore(Path.Combine(_tempDir, "session"), restrictAcl: false);
        var blocked = new AdminSession(store, () => false);
        Assert.Equal(AdminAuthResult.ElevationRequired, blocked.InitializeAndLogin("Secret#1"));
        Assert.False(blocked.IsAuthenticated);
        Assert.Equal(AdminCredentialState.NotConfigured, store.GetState());

        var session = new AdminSession(store, () => true);
        var changes = 0;
        session.Changed += (_, _) => changes++;
        Assert.Equal(AdminAuthResult.Success, session.InitializeAndLogin("Secret#1"));
        Assert.True(session.IsAuthenticated);
        session.Logout();
        Assert.False(session.IsAuthenticated);
        Assert.Equal(AdminAuthResult.Success, session.Login("Secret#1"));
        Assert.True(session.IsAuthenticated);
        session.Logout();
        Assert.False(session.IsAuthenticated);
        Assert.Equal(4, changes);
    }
}
