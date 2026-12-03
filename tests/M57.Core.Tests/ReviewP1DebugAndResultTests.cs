using System.Net;
using System.Net.Sockets;
using ClosedXML.Excel;
using M57.Core.Data;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Tests;

/// <summary>
/// 调试授权、停止/关窗后的会话屏障，以及共享收尾前后的最终结果。全部离线。
/// </summary>
public sealed class ReviewP1DebugAndResultTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "m57-p1-" + Guid.NewGuid().ToString("N"));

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

    private sealed class RecordingStore : ResultStore
    {
        public RecordingStore(string path) : base(path) { }
        public List<string> SavedOveralls { get; } = [];
        public int FailuresRemaining { get; set; }

        public override void SaveRun(RunRecord run)
        {
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new IOException("simulated result store failure");
            }
            SavedOveralls.Add(run.Overall);
            base.SaveRun(run);
        }
    }

    [Fact]
    public async Task Debug_commands_are_denied_without_a_trusted_administrator_and_cleanup_still_runs()
    {
        await using var hub = new DeviceHub();
        var engine = new TestEngine(hub);
        var session = engine.OpenDebugSession();
        var hits = 0;

        var denied = await engine.RunDebugCommandAsync(session, NoTrustedAdministratorAuthorization.Instance, () =>
        {
            Interlocked.Increment(ref hits);
            return Task.FromResult(1);
        });
        Assert.False(denied.Accepted);
        Assert.True(denied.Denied);
        Assert.Equal(NoTrustedAdministratorAuthorization.Reason, denied.Reason);
        Assert.Equal(0, hits);

        var cleanup = 0;
        var release = await engine.ReleaseDebugSessionAsync(session, () =>
        {
            Interlocked.Increment(ref cleanup);
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(2));
        Assert.True(release.ReadyToResume);
        Assert.Equal(1, cleanup);
    }

    [Theory]
    [InlineData("operator")]
    [InlineData("admin-label")]
    public async Task Injected_operator_or_untrusted_label_cannot_run_a_debug_command(string label)
    {
        await using var hub = new DeviceHub();
        var engine = new TestEngine(hub);
        var session = engine.OpenDebugSession();
        var hits = 0;
        var auth = new CallbackDebugAuthorization(() =>
            $"Signed-in label '{label}' is not a trusted administrator credential.");

        var result = await engine.RunDebugCommandAsync(session, auth, () =>
        {
            Interlocked.Increment(ref hits);
            return Task.FromResult(0);
        });

        Assert.True(result.Denied);
        Assert.Contains(label, result.Reason, StringComparison.Ordinal);
        Assert.Equal(0, hits);
        Assert.Equal(0, Volatile.Read(ref hits));
    }

    [Fact]
    public async Task Granted_debug_session_rejects_the_next_command_when_authorization_is_revoked_but_cleanup_runs()
    {
        await using var hub = new DeviceHub();
        var engine = new TestEngine(hub);
        var allow = true;
        var auth = new CallbackDebugAuthorization(() => allow ? null : "Administrator grant was revoked.");
        var session = engine.OpenDebugSession();
        var hits = 0;

        var first = await engine.RunDebugCommandAsync(session, auth, () =>
        {
            Interlocked.Increment(ref hits);
            return Task.FromResult("armed");
        });
        Assert.True(first.Accepted);
        Assert.Equal(1, hits);

        allow = false;
        var second = await engine.RunDebugCommandAsync(session, auth, () =>
        {
            Interlocked.Increment(ref hits);
            return Task.FromResult("late");
        });
        Assert.True(second.Denied);
        Assert.Contains("revoked", second.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, hits);

        var cleanup = 0;
        var release = await engine.ReleaseDebugSessionAsync(session, () =>
        {
            Interlocked.Increment(ref cleanup);
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(2));
        Assert.True(release.ReadyToResume);
        Assert.Equal(1, cleanup);
        Assert.Equal(1, hits);
    }

    [Fact]
    public async Task Stop_rejects_a_queued_command_and_does_not_resume_the_automatic_run_until_cleanup_finishes()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE, UseSimulation = true, ReportPdf = false, ReportExcel = false };
        var releaseStep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var autoHits = 0;
        var driverHits = 0;
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.hold", async (_, result, _, _) =>
        {
            stepStarted.TrySetResult();
            await releaseStep.Task;
            result.Status = TestStatus.Pass;
        }));
        registry.Register(new DelegateExecutor("test.next", (_, result, _, _) =>
        {
            Interlocked.Increment(ref autoHits);
            result.Status = TestStatus.Pass;
            return Task.CompletedTask;
        }));

        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        var engine = new TestEngine(hub, registry);
        var runTask = engine.RunAsync(profile, project,
        [
            new TestItemDefinition { Id = "HOLD", Name = "Hold", Executor = "test.hold", TimeoutMs = 30_000 },
            new TestItemDefinition { Id = "NEXT", Name = "Next", Executor = "test.next", TimeoutMs = 5_000 },
        ], RunMode.EeBatch);

        await stepStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pauseTask = engine.PauseForDebugAsync();
        releaseStep.TrySetResult();
        Assert.True(await pauseTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(engine.IsPaused);

        var auth = new CallbackDebugAuthorization(() => null);
        var session = engine.OpenDebugSession();
        var holdCommand = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commandEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = engine.RunDebugCommandAsync(session, auth, async () =>
        {
            Interlocked.Increment(ref driverHits);
            commandEntered.TrySetResult();
            await holdCommand.Task;
            return 1;
        });
        await commandEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = engine.RunDebugCommandAsync(session, auth, () =>
        {
            Interlocked.Increment(ref driverHits);
            return Task.FromResult(2);
        });

        var cleanupHits = 0;
        var timed = await engine.ReleaseDebugSessionAsync(session, () =>
        {
            Interlocked.Increment(ref cleanupHits);
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(200));

        Assert.False(timed.ReadyToResume);
        Assert.Contains("deadline expired", timed.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stays paused", timed.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, cleanupHits);
        Assert.Equal(1, Volatile.Read(ref driverHits));
        Assert.Equal(0, Volatile.Read(ref autoHits));
        Assert.True(engine.IsPaused);
        Assert.False(second.IsCompleted);

        holdCommand.TrySetResult();
        var firstResult = await first.WaitAsync(TimeSpan.FromSeconds(5));
        var secondResult = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(firstResult.Accepted);
        Assert.False(secondResult.Accepted);
        Assert.Equal(1, Volatile.Read(ref driverHits));
        Assert.Equal(0, Volatile.Read(ref autoHits));
        Assert.True(engine.IsPaused);

        var released = await engine.ReleaseDebugSessionAsync(session, () =>
        {
            Interlocked.Increment(ref cleanupHits);
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(2));
        Assert.True(released.ReadyToResume);
        Assert.Equal(1, cleanupHits);
        Assert.True(engine.IsPaused);
        Assert.Equal(0, Volatile.Read(ref autoHits));

        engine.Resume();
        var run = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref autoHits));
        Assert.Equal("PASS", run.Overall);
    }

    [Fact]
    public async Task Debug_cleanup_failure_keeps_the_reason_and_does_not_report_ready()
    {
        await using var hub = new DeviceHub();
        var engine = new TestEngine(hub);
        var session = engine.OpenDebugSession();
        var release = await engine.ReleaseDebugSessionAsync(session, () =>
            throw new IOException("CAN close failed"), TimeSpan.FromSeconds(2));
        Assert.False(release.ReadyToResume);
        Assert.Contains("CAN close failed", release.Reason, StringComparison.Ordinal);
        Assert.IsType<IOException>(release.Error);
    }

    [Fact]
    public async Task Automatic_run_does_not_consult_debug_authorization()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE, UseSimulation = true, ReportPdf = false, ReportExcel = false };
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.pass", (_, result, _, _) =>
        {
            result.Status = TestStatus.Pass;
            return Task.CompletedTask;
        }));
        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        var run = await new TestEngine(hub, registry).RunAsync(profile, project,
            [new TestItemDefinition { Id = "P", Name = "Pass", Executor = "test.pass", TimeoutMs = 2000 }],
            RunMode.EeBatch);
        Assert.Equal("PASS", run.Overall);
        Assert.Null(run.PersistenceError);
    }

    [Fact]
    public async Task Initial_save_failure_keeps_measurements_and_the_same_run_can_be_retried()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var db = Path.Combine(_tempDir, "initial.db");
        var store = new RecordingStore(db) { FailuresRemaining = 1 };
        var project = new TestProject
        {
            ProductId = profile.Id,
            TestKind = TestKind.EE,
            UseSimulation = true,
            ReportPdf = false,
            ReportExcel = false,
        };
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.pass", (_, result, _, _) =>
        {
            result.Status = TestStatus.Pass;
            result.Message = "dut pass";
            return Task.CompletedTask;
        }));
        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        var engine = new TestEngine(hub, registry, store);
        var run = await engine.RunAsync(profile, project,
            [new TestItemDefinition { Id = "P", Name = "Pass", Executor = "test.pass", TimeoutMs = 2000 }],
            RunMode.EeBatch);

        Assert.Equal("PASS", run.Overall);
        Assert.Equal("dut pass", Assert.Single(run.Results).Message);
        Assert.False(run.Persisted);
        Assert.Contains("simulated result store failure", run.PersistenceError, StringComparison.Ordinal);
        Assert.Empty(store.SavedOveralls);
        Assert.Empty(store.ListRuns());

        store.SaveRun(run);
        var loaded = store.LoadRun(run.RunId);
        Assert.NotNull(loaded);
        Assert.Equal("PASS", loaded!.Overall);
        Assert.Equal("dut pass", Assert.Single(loaded.Results).Message);
        Assert.Equal(["PASS"], store.SavedOveralls);
    }

    [Fact]
    public async Task Shared_success_persists_once_and_notifies_after_the_report()
    {
        var (manager, profile, project, store) = await CreateStationAsync("success.db", excel: true);
        await using var _ = manager;
        var finished = new List<RunRecord>();
        manager.StationFinished += (_, run) =>
        {
            Assert.True(run.Persisted);
            Assert.Null(run.PersistenceError);
            Assert.Equal("PASS", store.LoadRun(run.RunId)!.Overall);
            var file = Assert.Single(Directory.GetFiles(project.ReportDirectory, "*.xlsx"));
            Assert.Equal("PASS", ReadOverall(file));
            finished.Add(run);
        };

        var runs = await manager.RunDvAsync(profile, project, [PassItem()]);
        var run = Assert.Single(runs);
        Assert.Equal("PASS", run.Overall);
        Assert.Equal(["PASS"], store.SavedOveralls);
        Assert.Equal("PASS", Assert.Single(finished).Overall);
    }

    [Fact]
    public async Task Shared_cleanup_failure_never_commits_a_pass_and_the_report_matches_the_final_fail()
    {
        var (manager, profile, project, store) = await CreateStationAsync("cleanup.db", excel: true);
        await using var _ = manager;
        foreach (var station in project.Stations.Skip(1)) station.Enabled = false;
        project.UseSimulation = false;
        project.Stations[0].EcuIp = "127.0.0.1";

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        project.Uts.NiMaxInstruments.Clear();
        project.Uts.Cmw100Name = $"127.0.0.1:{port}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            using var reader = new StreamReader(client.GetStream());
            using var writer = new StreamWriter(client.GetStream()) { NewLine = "\n", AutoFlush = true };
            while (await reader.ReadLineAsync(deadline.Token) is { } line)
            {
                if (line.Equals("SYST:ERR?", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("+0,\"No error\"");
                else if (line.EndsWith(":STATe?", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("ON");
                    break;
                }
            }
        }, deadline.Token);

        RunRecord? notified = null;
        manager.StationFinished += (_, run) =>
        {
            Assert.Equal("FAIL", store.LoadRun(run.RunId)!.Overall);
            var file = Assert.Single(Directory.GetFiles(project.ReportDirectory, "*.xlsx"));
            Assert.Equal("FAIL", ReadOverall(file));
            notified = run;
        };

        var cmw = new TestItemDefinition
        {
            Id = "CMW-ON-01",
            Name = "CMW100 RF On",
            Category = TestCategory.DV,
            Group = "RF_TX",
            Executor = ScriptFormat.LabViewExecutor,
            Params = new() { ["lv_type"] = "VS_W", ["lv_command"] = "RF on|SOURce:GPRF:GEN1:STATe ON" },
        };
        var runs = await manager.RunDvAsync(profile, project, [cmw], deadline.Token);
        await server;

        var run = Assert.Single(runs);
        Assert.Equal("FAIL", run.Overall);
        Assert.Contains(run.Results, result => result.ItemId == "cmw100.cleanup" && result.Status == TestStatus.Error);
        Assert.Equal(["FAIL"], store.SavedOveralls);
        Assert.DoesNotContain("PASS", store.SavedOveralls);
        Assert.Equal("FAIL", notified!.Overall);
        Assert.Null(run.PersistenceError);
    }

    [Fact]
    public async Task Final_save_failure_after_shared_cleanup_leaves_no_pass_and_can_be_retried()
    {
        var (manager, profile, project, store) = await CreateStationAsync("final-fail.db", excel: false);
        await using var _ = manager;
        store.FailuresRemaining = 1;
        RunRecord? notified = null;
        manager.StationFinished += (_, run) => notified = run;

        var runs = await manager.RunDvAsync(profile, project, [PassItem()]);
        var run = Assert.Single(runs);
        Assert.Equal("PASS", run.Overall);
        Assert.Equal("dut pass", Assert.Single(run.Results).Message);
        Assert.False(run.Persisted);
        Assert.Contains("simulated result store failure", run.PersistenceError, StringComparison.Ordinal);
        Assert.Empty(store.ListRuns());
        Assert.Empty(store.SavedOveralls);
        Assert.Same(run, notified);
        Assert.False(notified!.Persisted);

        store.SaveRun(run);
        var loaded = store.LoadRun(run.RunId);
        Assert.Equal("PASS", loaded!.Overall);
        Assert.Equal("dut pass", Assert.Single(loaded.Results).Message);
        Assert.Equal(["PASS"], store.SavedOveralls);
    }

    [Fact]
    public async Task Stale_in_sequence_report_is_regenerated_from_the_final_result_without_changing_measurements()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var reportDir = Path.Combine(_tempDir, "stale-reports");
        Directory.CreateDirectory(reportDir);
        var project = new TestProject
        {
            ProductId = profile.Id,
            TestKind = TestKind.DV,
            ReportDirectory = reportDir,
            ReportExcel = true,
            ReportPdf = false,
        };
        await using var hub = new DeviceHub();
        var engine = new TestEngine(hub);
        var run = new RunRecord
        {
            ProductName = profile.DisplayName,
            Mode = RunMode.DvPvAuto,
            TestKind = nameof(TestKind.DV),
            StartTime = new DateTime(2026, 12, 2, 8, 0, 0),
            EndTime = new DateTime(2026, 12, 2, 8, 1, 0),
            Results =
            [
                new TestResult { ItemId = "P", Name = "Pass", Status = TestStatus.Pass, Message = "dut pass" },
            ],
        };
        var early = ReportServiceExport(run, project);
        run.ReportExport = new ReportExportSnapshot
        {
            ReportDone = true,
            ExportedResultCount = run.Results.Count,
            ExportedOverall = run.Overall,
            ExportedAborted = run.Aborted,
            ExportedMis = run.Mis,
            Files = early,
        };
        Assert.Equal("PASS", ReadOverall(Assert.Single(early)));

        run.Results.Add(new TestResult
        {
            ItemId = "cmw100.cleanup",
            Name = "CMW100 cleanup",
            Group = "Cleanup",
            Status = TestStatus.Error,
            Message = "generator stayed on",
        });
        engine.PublishFinalReport(run, project);

        Assert.Equal("FAIL", run.Overall);
        Assert.Equal("dut pass", run.Results[0].Message);
        Assert.Equal(TestStatus.Pass, run.Results[0].Status);
        var finalFile = Assert.Single(Directory.GetFiles(reportDir, "*.xlsx"));
        Assert.Equal("FAIL", ReadOverall(finalFile));
    }

    [Fact]
    public async Task Closing_lease_rejects_a_new_owner_and_a_stale_release_cannot_clean_the_new_session()
    {
        await using var hub = new DeviceHub();
        var engine = new TestEngine(hub);
        var oldSession = engine.OpenDebugSession();
        var cleaned = 0;
        var first = await engine.ReleaseDebugSessionAsync(oldSession, () =>
        {
            Interlocked.Increment(ref cleaned);
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(2));
        Assert.True(first.ReadyToResume);
        Assert.Equal(1, cleaned);

        var next = engine.OpenDebugSession();
        var stale = await engine.ReleaseDebugSessionAsync(oldSession, () =>
        {
            Interlocked.Increment(ref cleaned);
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(2));
        Assert.False(stale.ReadyToResume);
        Assert.Contains("no longer the owner", stale.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, cleaned);
        Assert.True(engine.IsDebugSessionCurrent(next.Id));
        Assert.Throws<InvalidOperationException>(() => engine.OpenDebugSession());

        var released = await engine.ReleaseDebugSessionAsync(next, () =>
        {
            Interlocked.Increment(ref cleaned);
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(2));
        Assert.True(released.ReadyToResume);
        Assert.Equal(2, cleaned);
    }

    [Fact]
    public async Task Cleanup_failure_keeps_the_lease_and_a_later_release_can_finish_it()
    {
        await using var hub = new DeviceHub();
        var engine = new TestEngine(hub);
        var session = engine.OpenDebugSession();
        var failed = await engine.ReleaseDebugSessionAsync(session, () =>
            throw new IOException("CAN close failed"), TimeSpan.FromSeconds(2));
        Assert.False(failed.ReadyToResume);
        Assert.Contains("CAN close failed", failed.Reason, StringComparison.Ordinal);
        Assert.True(engine.HoldsDebugLease);
        Assert.Throws<InvalidOperationException>(() => engine.OpenDebugSession());

        var hits = 0;
        var retry = await engine.ReleaseDebugSessionAsync(session, () =>
        {
            Interlocked.Increment(ref hits);
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(2));
        Assert.True(retry.ReadyToResume);
        Assert.Equal(1, hits);
        Assert.False(engine.HoldsDebugLease);
        var again = engine.OpenDebugSession();
        Assert.True(engine.IsDebugSessionCurrent(again.Id));
    }

    [Fact]
    public async Task Release_deadline_covers_the_station_lock_and_a_retry_does_not_clean_twice()
    {
        await using var hub = new DeviceHub();
        var engine = new TestEngine(hub);
        var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = engine.RunUnderDebugLockAsync(async () =>
        {
            entered.TrySetResult();
            await releaseLock.Task;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var session = engine.OpenDebugSession();
        var hits = 0;
        var timed = await engine.ReleaseDebugSessionAsync(session, () =>
        {
            Interlocked.Increment(ref hits);
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(200));

        Assert.False(timed.ReadyToResume);
        Assert.Contains("station lock", timed.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cleanup has not run", timed.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stays paused", timed.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, hits);
        Assert.Throws<InvalidOperationException>(() => engine.OpenDebugSession());

        releaseLock.TrySetResult();
        await hold.WaitAsync(TimeSpan.FromSeconds(2));
        var retry = await engine.ReleaseDebugSessionAsync(session, () =>
        {
            Interlocked.Increment(ref hits);
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(2));
        Assert.True(retry.ReadyToResume);
        Assert.Equal(1, hits);
        Assert.False(engine.HoldsDebugLease);
    }

    [Fact]
    public async Task Repeated_release_joins_the_cleanup_already_running_past_its_deadline()
    {
        await using var hub = new DeviceHub();
        var engine = new TestEngine(hub);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = engine.OpenDebugSession();
        var hits = 0;
        var first = engine.ReleaseDebugSessionAsync(session, async () =>
        {
            Interlocked.Increment(ref hits);
            started.TrySetResult();
            await gate.Task;
        }, TimeSpan.FromMilliseconds(800));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var timed = await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(timed.ReadyToResume);
        Assert.Contains("still running", timed.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("will not be started again", timed.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, hits);
        Assert.Throws<InvalidOperationException>(() => engine.OpenDebugSession());

        var extra = 0;
        var second = engine.ReleaseDebugSessionAsync(session, () =>
        {
            Interlocked.Increment(ref extra);
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(3));
        await Task.Delay(50);
        Assert.Equal(0, extra);
        Assert.False(second.IsCompleted);
        gate.TrySetResult();
        var done = await second.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(done.ReadyToResume);
        Assert.Equal(1, hits);
        Assert.Equal(0, extra);
    }

    [Fact]
    public async Task Unstopped_driver_blocks_cleanup_until_it_leaves_and_resume_waits_for_the_same_lease()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject { ProductId = profile.Id, TestKind = TestKind.EE, UseSimulation = true, ReportPdf = false, ReportExcel = false };
        var releaseStep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var autoHits = 0;
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.hold", async (_, result, _, _) =>
        {
            stepStarted.TrySetResult();
            await releaseStep.Task;
            result.Status = TestStatus.Pass;
        }));
        registry.Register(new DelegateExecutor("test.next", (_, result, _, _) =>
        {
            Interlocked.Increment(ref autoHits);
            result.Status = TestStatus.Pass;
            return Task.CompletedTask;
        }));

        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        var engine = new TestEngine(hub, registry);
        var runTask = engine.RunAsync(profile, project,
        [
            new TestItemDefinition { Id = "HOLD", Name = "Hold", Executor = "test.hold", TimeoutMs = 30_000 },
            new TestItemDefinition { Id = "NEXT", Name = "Next", Executor = "test.next", TimeoutMs = 5_000 },
        ], RunMode.EeBatch);
        await stepStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pauseTask = engine.PauseForDebugAsync();
        releaseStep.TrySetResult();
        Assert.True(await pauseTask.WaitAsync(TimeSpan.FromSeconds(5)));

        var session = engine.OpenDebugSession();
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.RegisterUnstoppedStep("DRV-1", "Stuck driver", stuck.Task);
        engine.Resume();
        await Task.Delay(50);
        Assert.True(engine.IsPaused);
        Assert.Equal(0, Volatile.Read(ref autoHits));

        var cleanup = 0;
        var blocked = await engine.ReleaseDebugSessionAsync(session, () =>
        {
            Interlocked.Increment(ref cleanup);
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(2));
        Assert.False(blocked.ReadyToResume);
        Assert.Contains("Stuck driver", blocked.Reason, StringComparison.Ordinal);
        Assert.Contains("Cleanup has not run", blocked.Reason, StringComparison.Ordinal);
        Assert.Equal(0, cleanup);
        Assert.True(engine.HoldsDebugLease);
        engine.Resume();
        Assert.True(engine.IsPaused);
        Assert.Equal(0, Volatile.Read(ref autoHits));

        stuck.TrySetResult();
        var released = await engine.ReleaseDebugSessionAsync(session, () =>
        {
            Interlocked.Increment(ref cleanup);
            return Task.CompletedTask;
        }, TimeSpan.FromSeconds(2));
        Assert.True(released.ReadyToResume);
        Assert.Equal(1, cleanup);
        Assert.True(engine.IsPaused);
        engine.Resume();
        var run = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref autoHits));
        Assert.Equal("PASS", run.Overall);
    }

    [Fact]
    public async Task Idle_station_holding_a_lease_does_not_start_hardware_preparation()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject
        {
            ProductId = profile.Id,
            TestKind = TestKind.DV,
            UseSimulation = true,
            ReportPdf = false,
            ReportExcel = false,
        };
        project.EnsureStations();
        foreach (var station in project.Stations.Skip(1)) station.Enabled = false;
        await using var manager = new StationManager(project.Stations);
        var engine = manager.Stations[0].Engine;
        var session = engine.OpenDebugSession();
        var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RunDvAsync(profile, project, [PassItem()]));
        Assert.Contains("hardware preparation", blocked.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(manager.Stations[0].Hub.Simulated);
        Assert.False(manager.IsRunning);

        var directHits = 0;
        engine.Registry.Register(new DelegateExecutor("test.pass", (_, result, _, _) =>
        {
            Interlocked.Increment(ref directHits);
            result.Status = TestStatus.Pass;
            result.Message = "dut pass";
            return Task.CompletedTask;
        }));
        var direct = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.RunAsync(profile, project, [PassItem()], RunMode.DvPvAuto));
        Assert.Contains("hardware preparation", direct.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, directHits);

        var release = await engine.ReleaseDebugSessionAsync(session, () => Task.CompletedTask, TimeSpan.FromSeconds(2));
        Assert.True(release.ReadyToResume);
        var runs = await manager.RunDvAsync(profile, project, [PassItem()]);
        Assert.Equal("PASS", Assert.Single(runs).Overall);
        Assert.True(manager.Stations[0].Hub.Simulated);
        Assert.Equal(1, directHits);
    }

    [Fact]
    public async Task Shared_report_stays_provisional_until_final_publish_and_a_failed_publish_leaves_no_pass_file()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var reportDir = Path.Combine(_tempDir, "provisional-reports");
        var db = Path.Combine(_tempDir, "provisional.db");
        var store = new RecordingStore(db);
        var project = new TestProject
        {
            ProductId = profile.Id,
            TestKind = TestKind.DV,
            UseSimulation = true,
            ReportDirectory = reportDir,
            ReportExcel = true,
            ReportPdf = false,
        };
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.pass", (_, result, _, _) =>
        {
            result.Status = TestStatus.Pass;
            result.Message = "dut pass";
            return Task.CompletedTask;
        }));
        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        hub.SharedBench = new SharedBenchCoordinator(null, null);
        var engine = new TestEngine(hub, registry, store) { ReportExportFault = (_, provisional) => provisional ? null : new IOException("final disk full") };
        var logs = new List<string>();
        engine.Log += entry => logs.Add(entry.Level + ":" + entry.Message);

        var run = await engine.RunAsync(profile, project,
        [
            PassItem(),
            new TestItemDefinition { Id = "DV-RPT-01", Name = "Generate Report", Executor = TestEngine.ReportExecutorKey, Category = TestCategory.DV, TimeoutMs = 2000 },
        ], RunMode.DvPvAuto);

        Assert.Equal("PASS", run.Overall);
        Assert.Equal("dut pass", run.Results[0].Message);
        Assert.True(run.FinalizationDeferred);
        Assert.Empty(Directory.GetFiles(reportDir, "*.xlsx"));
        var pending = Assert.Single(Directory.GetFiles(reportDir, "*.pending"));
        Assert.EndsWith(".xlsx.pending", pending, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("PASS", ReadOverall(pending));
        Assert.Contains("Provisional", ReadLabel(pending, "Report Standing"), StringComparison.Ordinal);
        Assert.Contains("not final", run.Results.Single(result => result.ItemId == "DV-RPT-01").Message, StringComparison.OrdinalIgnoreCase);

        run.Results.Add(new TestResult
        {
            ItemId = "cmw100.cleanup",
            Name = "CMW100 cleanup",
            Group = "Cleanup",
            Status = TestStatus.Error,
            Message = "generator stayed on",
        });
        store.FailuresRemaining = 1;
        Assert.False(RunFinalizer.TryPersist(store, run, _ => { }));
        Assert.Equal("FAIL", run.Overall);
        Assert.Equal("dut pass", run.Results[0].Message);
        Assert.Contains("simulated result store failure", run.PersistenceError, StringComparison.Ordinal);

        engine.PublishFinalReport(run, project);
        Assert.Empty(Directory.GetFiles(reportDir, "*.xlsx"));
        Assert.Equal(pending, Assert.Single(Directory.GetFiles(reportDir, "*.pending")));
        Assert.Contains(logs, line => line.Contains("Could not publish the final report", StringComparison.Ordinal) && line.Contains("final disk full", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("Final results were not saved", StringComparison.Ordinal) && line.Contains("simulated result store failure", StringComparison.Ordinal));

        engine.ReportExportFault = null;
        engine.PublishFinalReport(run, project);
        Assert.Empty(Directory.GetFiles(reportDir, "*.pending"));
        var finalFile = Assert.Single(Directory.GetFiles(reportDir, "*.xlsx"));
        Assert.Equal("FAIL", ReadOverall(finalFile));
        Assert.Contains("Not saved", ReadLabel(finalFile, "Result Archive"), StringComparison.Ordinal);
        Assert.Contains("simulated result store failure", ReadLabel(finalFile, "Result Archive"), StringComparison.Ordinal);
        Assert.DoesNotContain(ReadRows(finalFile), row => row.Contains("pseudo", StringComparison.OrdinalIgnoreCase));

        store.SaveRun(run);
        var loaded = store.LoadRun(run.RunId);
        Assert.NotNull(loaded);
        Assert.Equal(run.RunId, loaded!.RunId);
        Assert.Equal("FAIL", loaded.Overall);
        Assert.Equal("dut pass", Assert.Single(loaded.Results, result => result.ItemId == "P").Message);
        Assert.Equal(["FAIL"], store.SavedOveralls);
        Assert.DoesNotContain("PASS", store.SavedOveralls);
    }

    [Fact]
    public async Task Shared_sequence_publishes_one_final_report_for_the_same_run_after_cleanup()
    {
        var (manager, profile, project, store) = await CreateStationAsync("shared-report.db", excel: true);
        await using var _ = manager;
        var runs = await manager.RunDvAsync(profile, project,
        [
            PassItem(),
            new TestItemDefinition { Id = "DV-RPT-01", Name = "Generate Report", Executor = TestEngine.ReportExecutorKey, Category = TestCategory.DV, TimeoutMs = 2000 },
        ]);
        var run = Assert.Single(runs);
        Assert.Equal("PASS", run.Overall);
        Assert.Equal(["PASS"], store.SavedOveralls);
        Assert.Equal(run.RunId, store.LoadRun(run.RunId)!.RunId);
        Assert.Empty(Directory.GetFiles(project.ReportDirectory, "*.pending"));
        var file = Assert.Single(Directory.GetFiles(project.ReportDirectory, "*.xlsx"));
        Assert.Equal("PASS", ReadOverall(file));
        Assert.Contains("not final", run.Results.Single(result => result.ItemId == "DV-RPT-01").Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Provisional_export_failure_does_not_leave_a_final_pass_before_shared_cleanup()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var reportDir = Path.Combine(_tempDir, "provisional-fail");
        var project = new TestProject
        {
            ProductId = profile.Id,
            TestKind = TestKind.DV,
            UseSimulation = true,
            ReportDirectory = reportDir,
            ReportExcel = true,
            ReportPdf = false,
        };
        var registry = new ExecutorRegistry();
        registry.Register(new DelegateExecutor("test.pass", (_, result, _, _) =>
        {
            result.Status = TestStatus.Pass;
            result.Message = "dut pass";
            return Task.CompletedTask;
        }));
        await using var hub = new DeviceHub();
        await hub.StartSimulationAsync(profile);
        hub.SharedBench = new SharedBenchCoordinator(null, null);
        var engine = new TestEngine(hub, registry)
        {
            ReportExportFault = (_, provisional) => provisional ? new IOException("provisional disk full") : null,
        };
        var run = await engine.RunAsync(profile, project,
        [
            PassItem(),
            new TestItemDefinition { Id = "DV-RPT-01", Name = "Generate Report", Executor = TestEngine.ReportExecutorKey, Category = TestCategory.DV, TimeoutMs = 2000 },
        ], RunMode.DvPvAuto);

        Assert.Equal(TestStatus.Warn, run.Results.Single(result => result.ItemId == "DV-RPT-01").Status);
        Assert.Contains("provisional disk full", run.Results.Single(result => result.ItemId == "DV-RPT-01").Message, StringComparison.Ordinal);
        Assert.Equal("dut pass", run.Results[0].Message);
        if (Directory.Exists(reportDir))
        {
            Assert.Empty(Directory.GetFiles(reportDir, "*.xlsx"));
            Assert.Empty(Directory.GetFiles(reportDir, "*.pending"));
        }

        run.Results.Add(new TestResult { ItemId = "cmw100.cleanup", Name = "CMW100 cleanup", Status = TestStatus.Error, Message = "generator stayed on" });
        engine.ReportExportFault = null;
        engine.PublishFinalReport(run, project);
        var file = Assert.Single(Directory.GetFiles(reportDir, "*.xlsx"));
        Assert.Equal("FAIL", ReadOverall(file));
        Assert.Equal("dut pass", run.Results[0].Message);
    }

    private async Task<(StationManager Manager, ProductProfile Profile, TestProject Project, RecordingStore Store)> CreateStationAsync(string dbName, bool excel)
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var project = new TestProject
        {
            ProductId = profile.Id,
            TestKind = TestKind.DV,
            UseSimulation = true,
            ReportDirectory = Path.Combine(_tempDir, Path.GetFileNameWithoutExtension(dbName) + "-reports"),
            ReportExcel = excel,
            ReportPdf = false,
        };
        project.EnsureStations();
        foreach (var station in project.Stations.Skip(1)) station.Enabled = false;
        var store = new RecordingStore(Path.Combine(_tempDir, dbName));
        var manager = new StationManager(project.Stations, store);
        manager.Stations[0].Engine.Registry.Register(new DelegateExecutor("test.pass", (_, result, _, _) =>
        {
            result.Status = TestStatus.Pass;
            result.Message = "dut pass";
            return Task.CompletedTask;
        }));
        await manager.PrepareAsync(profile, project);
        return (manager, profile, project, store);
    }

    private static TestItemDefinition PassItem() => new()
    {
        Id = "P",
        Name = "Pass",
        Executor = "test.pass",
        Category = TestCategory.DV,
        TimeoutMs = 2000,
    };

    private static List<string> ReportServiceExport(RunRecord run, TestProject project) =>
        M57.Core.Reports.ReportService.Export(run, M57.Core.Reports.ReportService.ResolveDirectory(project.ReportDirectory), project.ReportPdf, project.ReportExcel);

    private static string ReadOverall(string path) => ReadLabel(path, "Overall Result");

    private static string ReadLabel(string path, string label)
    {
        using var stream = File.OpenRead(path);
        using var wb = new XLWorkbook(stream);
        var overview = wb.Worksheet("Summary");
        return overview.RowsUsed()
            .First(row => string.Equals(row.Cell(1).GetString().Trim(), label, StringComparison.Ordinal))
            .Cell(2).GetString();
    }

    private static List<string> ReadRows(string path)
    {
        using var stream = File.OpenRead(path);
        using var wb = new XLWorkbook(stream);
        return wb.Worksheet("Summary").RowsUsed().Select(row => row.Cell(1).GetString() + "=" + row.Cell(2).GetString()).ToList();
    }
}
