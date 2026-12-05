using System.Diagnostics;
using M57.Core.Comm.Uds;
using M57.Core.Data;
using M57.Core.Models;
using M57.Core.Reports;
using M57.Core.Scripts;

namespace M57.Core.Engine;

/// <summary>
/// 执行调度引擎：按顺序执行测试项，支持失败继续 / 失败中止、暂停 / 恢复 / 中止、
/// 进度上报、结果入库与报告自动生成。
/// </summary>
public sealed partial class TestEngine
{
    public const string ReportExecutorKey = "report.generate";

    private readonly DeviceHub _hub;
    private readonly ExecutorRegistry _registry;
    private readonly ResultStore? _store;
    private readonly SemaphoreSlim _stepLock = new(1, 1);
    private readonly object _pauseSync = new();
    private CancellationTokenSource? _cts;
    private TaskCompletionSource _resumeGate = CompletedGate();
    private volatile bool _paused;
    private bool _stopRequested;
    private int _running;

    public TestEngine(DeviceHub hub, ExecutorRegistry? registry = null, ResultStore? store = null)
    {
        _hub = hub;
        _registry = registry ?? ExecutorRegistry.CreateDefault();
        _store = store;
    }

    public bool IsRunning => Volatile.Read(ref _running) != 0;
    public bool IsPaused => _paused;
    /// <summary>测试注入：返回非 null 时本次报告导出按失败处理。第二个参数为 true 表示暂定产物。</summary>
    internal Func<RunRecord, bool, Exception?>? ReportExportFault { get; set; }
    /// <summary>步骤超时或中止后，等执行器响应取消、停下来的时长（见 <see cref="StepExecution"/>）。</summary>
    public TimeSpan StepStopGrace { get; init; } = StepExecution.DefaultStopGrace;
    public RunMode CurrentMode { get; private set; }
    /// <summary>正在执行（或最近一次执行）的记录，供界面在运行中读取 MIS 等信息。</summary>
    public RunRecord? CurrentRun { get; private set; }
    public ExecutorRegistry Registry => _registry;

    public event Action<LogEntry>? Log;
    public event Action<TestItemDefinition>? ItemStarted;
    public event Action<TestItemDefinition, TestResult>? ItemFinished;
    /// <summary>(已完成数, 总数)。</summary>
    public event Action<int, int>? ProgressChanged;
    public event Action<RunRecord>? RunFinished;
    public event Action<IReadOnlyList<string>>? ReportsGenerated;

    private static TaskCompletionSource CompletedGate()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    private void Write(string itemId, string level, string message) =>
        Log?.Invoke(new LogEntry(DateTime.Now, itemId, level, message));

    /// <summary>暂停（当前项执行完后生效）。DV/PV 全自动模式不允许暂停。</summary>
    public bool Pause()
    {
        lock (_pauseSync)
        {
            if (!IsRunning || _paused || CurrentMode == RunMode.DvPvAuto) return false;
            _paused = true;
            _resumeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Write("", "INFO", "Pause requested. The run will pause after the current item.");
        return true;
    }

    public void Resume()
    {
        if (HoldsDebugLease)
        {
            Write("", "WARN", "Resume ignored because this station still holds a debug session. The automatic run stays paused until that session's cleanup finishes.");
            return;
        }
        TaskCompletionSource gate;
        lock (_pauseSync)
        {
            if (!_paused) return;
            _paused = false;
            gate = _resumeGate;
        }
        gate.TrySetResult();
        Write("", "INFO", "Test resumed");
    }

    /// <summary>
    /// 请求在任意运行模式（包括 DV/PV 多工位并行）下安全暂停当前工位以便单独 Debug，
    /// 并等待当前正在执行的步骤彻底完成后再返回。
    /// 若工位未运行或已处于暂停状态，返回 false。
    /// </summary>
    public async Task<bool> PauseForDebugAsync(CancellationToken ct = default)
    {
        TaskCompletionSource gate;
        lock (_pauseSync)
        {
            if (!IsRunning || _paused) return false;
            _paused = true;
            gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _resumeGate = gate;
        }
        Write("", "INFO", "Single-station debug pause requested. Waiting for current step to settle.");
        try
        {
            await _stepLock.WaitAsync(ct).ConfigureAwait(false);
            _stepLock.Release();
        }
        catch
        {
            var rolledBack = false;
            lock (_pauseSync)
            {
                if (_paused && ReferenceEquals(_resumeGate, gate))
                {
                    _paused = false;
                    rolledBack = true;
                }
            }
            if (rolledBack)
            {
                gate.TrySetResult();
                Write("", "INFO", "Test resumed");
            }
            throw;
        }
        lock (_pauseSync)
        {
            return IsRunning && _paused && ReferenceEquals(_resumeGate, gate);
        }
    }

    /// <summary>在确保主循环不占用 DeviceHub 的锁保护下执行单步调试操作。</summary>
    public async Task<T> RunUnderDebugLockAsync<T>(Func<Task<T>> action, CancellationToken ct = default)
    {
        await _stepLock.WaitAsync(ct).ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        finally { _stepLock.Release(); }
    }

    /// <summary>在确保主循环不占用 DeviceHub 的锁保护下执行无返回值调试操作（如连接/断开 ECU）。</summary>
    public async Task RunUnderDebugLockAsync(Func<Task> action, CancellationToken ct = default)
    {
        await _stepLock.WaitAsync(ct).ConfigureAwait(false);
        try { await action().ConfigureAwait(false); }
        finally { _stepLock.Release(); }
    }

    private (bool Paused, Task ResumeTask) ReadPauseState()
    {
        lock (_pauseSync) return (_paused, _resumeGate.Task);
    }

    /// <summary>立即中止。</summary>
    public void Stop()
    {
        if (!IsRunning) return;
        CancellationTokenSource? cts;
        lock (_pauseSync)
        {
            _stopRequested = true;
            cts = _cts;
        }
        Write("", "WARN", "Operator requested abort");
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        Resume();
    }

    /// <param name="profile">产品配置。</param>
    /// <param name="project">测试工程。</param>
    /// <param name="items">按顺序执行的测试项。</param>
    /// <param name="mode">执行模式。</param>
    /// <param name="station">DV 多工位并行时的工位（单 DUT 为 null）。</param>
    /// <param name="cancellationToken">整个测试批次的中止信号。</param>
    /// <param name="cycle">循环测试批次和轮次，单轮时为 null。</param>
    public async Task<RunRecord> RunAsync(ProductProfile profile, TestProject project,
        IReadOnlyList<TestItemDefinition> items, RunMode mode, StationConfig? station = null,
        CancellationToken cancellationToken = default, TestCycle? cycle = null)
    {
        if (HoldsDebugLease)
            throw new InvalidOperationException("This station holds a debug session. Release it before starting a run so hardware preparation does not start.");
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("A test is already running");
        CurrentMode = mode;
        var dv = station is not null || mode == RunMode.DvPvAuto || project.TestKind == TestKind.DV;
        var run = new RunRecord
        {
            ProductId = profile.Id,
            ProductName = profile.DisplayName,
            Mode = mode,
            Cycle = cycle,
            TestKind = dv ? nameof(TestKind.DV) : project.TestKind.ToString(),
            Station = station?.Name ?? "",
            Operator = project.Operator,
            Simulated = _hub.Simulated,
            AgentVersion = dv ? "" : _hub.Agent.Version,
            SdkVersion = project.SdkVersion,
            Mcm6cVersion = project.Mcm6cVersion,
            StartTime = DateTime.Now,
        };
        CurrentRun = run;

        void OnCanError(string message) => Write("", "ERROR", message);
        var abortReason = "";
        var unstoppedStepReason = "";
        var exportedResultCount = -1;
        var exportedOverall = "";
        var exportedAborted = false;
        var exportedMis = "";
        var ctsSubscribed = false;
        CancellationToken ct = default;
        TestContext? ctx = null;
        FigKeyRun? figKey = null;
        var runClock = Stopwatch.StartNew();
        try
        {
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bool cancelImmediately;
            lock (_pauseSync)
            {
                _cts = linked;
                cancelImmediately = _stopRequested;
            }
            if (cancelImmediately) linked.Cancel();
            ct = linked.Token;
            ctx = new TestContext
            {
                Hub = _hub, Profile = profile, Project = project, Run = run, Log = e => Log?.Invoke(e), StationIndex = station?.Index ?? 0,
            };
            _hub.ConfigureInstruments(project.Instruments, project.Tooling);
            figKey = FigKeyRun.Attach(items, ctx);
            if (figKey is not null)
            {
                await figKey.PrepareAsync(ct).ConfigureAwait(false);
                items = figKey.Sequence.Phase(FigKeyPhase.Setup).Concat(items).ToArray();
            }

            _hub.ScriptCanError += OnCanError;
            ctsSubscribed = true;
            Write("", "INFO", $"===== Starting {ModeName(mode, run.TestKind)} for {profile.DisplayName}{(station is null ? "" : ", " + station.Name)}, {items.Count} items{(_hub.Simulated ? " (simulation)" : "")} =====");
            var done = 0;
            ProgressChanged?.Invoke(0, items.Count);
            IDisposable? sharedGroupLock = null;
            var sharedGroupLockKind = SharedInstrumentLockKind.None;
            string? sharedGroupLockName = null;
            var dmcManual = !_hub.Simulated ? _hub.Bench?.Station(ctx.StationIndex)?.DmcManual : null;
            // 分组切换时不再复位 IO 继电器（继电器状态按脚本走）；只在本次运行结束时，若跑过 IO/AIRBAG/A2B 组则统一复位一次
            string? activeIoGroup = null;
            void CloseActiveIoGroup(CancellationToken cleanupCt)
            {
                if (activeIoGroup is null) return;
                activeIoGroup = null;
                if (dmcManual is null || string.IsNullOrWhiteSpace(dmcManual.Port) || dmcManual.ModuleId < 0) return;
                try { dmcManual.CloseIoRelaysToIdle(cleanupCt); }
                catch (Exception ex) { Write("", "WARN", $"IO relay cleanup after test group failed: {ex.Message}"); }
            }
            void ReleaseSharedGroupLock()
            {
                sharedGroupLock?.Dispose();
                sharedGroupLock = null;
                sharedGroupLockKind = SharedInstrumentLockKind.None;
                sharedGroupLockName = null;
            }
            // 共享信号源分组（AM/FM/FM87/FM108）组间同步：所有工位做完当前组才一起进入下一组
            string? syncedGroup = null;
            try
            {
            foreach (var item in items)
            {
                if (abortReason.Length == 0 && !ct.IsCancellationRequested)
                {
                    var (isPaused, resumeTask) = ReadPauseState();
                    if (isPaused) ReleaseSharedGroupLock();
                    try { await resumeTask.WaitAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                }
                if (abortReason.Length == 0 && !ct.IsCancellationRequested && _hub.SharedBench is { } syncBench &&
                    SharedBenchCoordinator.NeedsGroupBoundarySync(syncedGroup, item.Group))
                {
                    ReleaseSharedGroupLock();
                    try { await syncBench.PassGroupBoundaryAsync(ctx.StationIndex, syncedGroup, item.Group, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                }
                syncedGroup = item.Group;
                if (abortReason.Length == 0 && !ct.IsCancellationRequested && _hub.SharedBench is { } stepBench &&
                    SharedBenchCoordinator.NeedsStepSync(item))
                {
                    // 同步分组里关信号源的步骤：等所有工位都测完再关
                    ReleaseSharedGroupLock();
                    try { await stepBench.SyncAllStationsAsync(ctx.StationIndex, $"{item.Group} {item.Name}", ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                }
                if (Bench.DmcManualConfig.IsIoRelayTestGroup(item.Group) && abortReason.Length == 0 && !ct.IsCancellationRequested)
                    activeIoGroup = item.Group;
                TestResult result;
                if (ct.IsCancellationRequested || abortReason.Length > 0)
                {
                    ReleaseSharedGroupLock();
                    result = NewResult(item);
                    result.Status = TestStatus.Aborted;
                    result.Message = ct.IsCancellationRequested
                        ? "Aborted by operator"
                        : unstoppedStepReason.Length > 0
                            ? $"Aborted because previous step {unstoppedStepReason} is still running in the background and still owns the device"
                            : $"Aborted after critical item {abortReason} failed";
                }
                else if (item.Executor == ReportExecutorKey)
                {
                    ReleaseSharedGroupLock();
                    ItemStarted?.Invoke(item);
                    var reportClock = Stopwatch.StartNew();
                    result = NewResult(item);
                    run.Results.Add(result);
                    run.EndTime = DateTime.Now;
                    result.Status = TestStatus.Pass;     // 先置为 PASS，使报告中该步骤显示正确
                    // 共享台架还要等收尾才知道最终结论。这里只写暂定产物，不留下可被当成最终 PASS 的正式文件。
                    var provisional = _hub.SharedBench is not null;
                    var files = TryExport(run, project, provisional, out var error);
                    if (files.Count > 0)
                    {
                        exportedResultCount = run.Results.Count;
                        exportedOverall = run.Overall;
                        exportedAborted = run.Aborted;
                        exportedMis = run.Mis;
                        run.ReportExport = new ReportExportSnapshot
                        {
                            ReportDone = true,
                            Provisional = provisional,
                            ExportedResultCount = exportedResultCount,
                            ExportedOverall = exportedOverall,
                            ExportedAborted = exportedAborted,
                            ExportedMis = exportedMis,
                            ExportedPersistenceError = run.PersistenceError,
                            Files = files.ToList(),
                        };
                    }
                    result.Status = files.Count > 0 ? TestStatus.Pass : TestStatus.Warn;
                    result.Message = files.Count > 0
                        ? (provisional ? "Provisional report written (not final): " : "Report generated: ") + string.Join("; ", files.Select(Path.GetFileName))
                        : "Could not generate report: " + error;
                    result.DurationMs = reportClock.Elapsed.TotalMilliseconds;
                    run.Results.Remove(result);
                }
                else
                {
                    var holdingLock = false;
                    var stepStopped = true;
                    try
                    {
                        if (_hub.TryGetUnstoppedStep(out var occupiedBy))
                        {
                            ReleaseSharedGroupLock();
                            ItemStarted?.Invoke(item);
                            result = NewResult(item);
                            result.Status = TestStatus.Error;
                            result.Message = $"Cannot start step while previous step {occupiedBy} is still running in the background and still owns the device.";
                            unstoppedStepReason = occupiedBy;
                            abortReason = occupiedBy;
                        }
                        else
                        {
                            var requiredKind = _hub.SharedBench is not null && !_hub.Simulated
                                ? SharedBenchCoordinator.GetGroupLockKind(item)
                                : SharedInstrumentLockKind.None;
                            if (requiredKind != SharedInstrumentLockKind.None)
                            {
                                if (sharedGroupLock is null || sharedGroupLockKind != requiredKind ||
                                    !string.Equals(sharedGroupLockName, item.Group, StringComparison.OrdinalIgnoreCase))
                                {
                                    ReleaseSharedGroupLock();
                                    sharedGroupLock = await _hub.SharedBench!.AcquireGroupLockAsync(requiredKind, ctx.StationIndex, ct).ConfigureAwait(false);
                                    sharedGroupLockKind = requiredKind;
                                    sharedGroupLockName = item.Group;
                                }
                            }
                            else
                            {
                                ReleaseSharedGroupLock();
                            }

                            await _stepLock.WaitAsync(ct).ConfigureAwait(false);
                            holdingLock = true;
                            while (!ct.IsCancellationRequested)
                            {
                                var (isPausedNow, resumeTaskNow) = ReadPauseState();
                                if (!isPausedNow) break;
                                holdingLock = false;
                                _stepLock.Release();
                                ReleaseSharedGroupLock();
                                await resumeTaskNow.WaitAsync(ct).ConfigureAwait(false);
                                if (requiredKind != SharedInstrumentLockKind.None)
                                {
                                    sharedGroupLock = await _hub.SharedBench!.AcquireGroupLockAsync(requiredKind, ctx.StationIndex, ct).ConfigureAwait(false);
                                    sharedGroupLockKind = requiredKind;
                                    sharedGroupLockName = item.Group;
                                }
                                await _stepLock.WaitAsync(ct).ConfigureAwait(false);
                                holdingLock = true;
                            }
                            ct.ThrowIfCancellationRequested();
                            ItemStarted?.Invoke(item);
                            Write(item.Id, "RUNNING", item.Name);
                            (result, stepStopped) = await ExecuteItemAsync(item, ctx, ct).ConfigureAwait(false);
                            if (!stepStopped)
                            {
                                if (sharedGroupLock is not null)
                                {
                                    _hub.HoldResourceUntilUnstoppedStepsComplete(sharedGroupLock);
                                    sharedGroupLock = null;
                                    sharedGroupLockKind = SharedInstrumentLockKind.None;
                                    sharedGroupLockName = null;
                                }
                                unstoppedStepReason = string.IsNullOrWhiteSpace(item.Name) ? item.Id : $"{item.Id} ({item.Name})";
                                abortReason = item.Id;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        ReleaseSharedGroupLock();
                        result = NewResult(item);
                        result.Status = TestStatus.Aborted;
                        result.Message = "Aborted by operator";
                    }
                    finally
                    {
                        if (holdingLock)
                            _stepLock.Release();
                    }
                    if (!stepStopped)
                        Write(item.Id, "ERROR", "Step did not stop after cancellation and still owns its devices. Remaining steps aborted to prevent concurrent device access.");
                }

                run.Results.Add(result);
                done++;
                Write(item.Id, StatusLevel(result.Status), $"{StatusText(result.Status)}  {result.Message}  ({result.DurationMs:0} ms)");
                ItemFinished?.Invoke(item, result);
                ProgressChanged?.Invoke(done, items.Count);

                if (abortReason.Length == 0 && result.Status is TestStatus.Fail or TestStatus.Error)
                {
                    var policy = item.Category switch
                    {
                        TestCategory.EE => project.EePolicy,
                        TestCategory.PT => project.PtPolicy,
                        _ => FailPolicy.Skip,
                    };
                    if (figKey is not null ? FigKeyRun.ShouldStop(item, result) : item.AbortOnFail || policy == FailPolicy.Abort)
                    {
                        abortReason = item.Id;
                        Write(item.Id, "ERROR", item.AbortOnFail ? "Critical step failed. Remaining tests aborted." : "Abort-on-failure policy triggered. Remaining tests aborted.");
                    }
                }
            }
            }
            finally
            {
                CloseActiveIoGroup(CancellationToken.None);
                ReleaseSharedGroupLock();
            }
        }
        catch (OperationCanceledException) when (figKey is not null && ct.IsCancellationRequested) { }
        catch (Exception error) when (figKey is not null)
        {
            abortReason = "FigKey";
            run.Results.Add(new TestResult { ItemId = "figkey.prepare", Name = "FigKey Sequence", StartTime = DateTime.Now,
                Status = TestStatus.Error, Message = error.Message });
            Write("figkey.prepare", "ERROR", error.Message);
        }
        finally
        {
            try
            {
                if (figKey is not null)
                {
                    try
                    {
                        await figKey.FinishAsync(run.Results.Any(result => result.Status is TestStatus.Fail or TestStatus.Error),
                            async item => (await ExecuteItemAsync(item, ctx!, CancellationToken.None).ConfigureAwait(false)).Result,
                            (item, result) =>
                            {
                                run.Results.Add(result);
                                Write(item.Id, StatusLevel(result.Status), $"{StatusText(result.Status)}  {result.Message}");
                                ItemFinished?.Invoke(item, result);
                            }).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        run.Results.Add(new TestResult { ItemId = "figkey.cleanup", Name = "FigKey Cleanup",
                            Group = "Cleanup", Status = TestStatus.Error, Message = error.Message });
                        Write("figkey.cleanup", "ERROR", error.Message);
                    }
                }
                if (ctsSubscribed) _hub.ScriptCanError -= OnCanError;
                run.Aborted = ct.IsCancellationRequested || abortReason.Length > 0;
                // 多工位共享台架时，CMW100 由 StationManager 在全部工位结束后统一关闭，避免提前中断其他工位射频测试
                if (_hub.SharedBench is null)
                {
                    try { await _hub.CloseCmw100Async().ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        run.Results.Add(new TestResult { ItemId = "cmw100.cleanup", Name = "CMW100 cleanup",
                            Group = "Cleanup", Status = TestStatus.Error, Message = error.Message });
                        Write("cmw100.cleanup", "ERROR", error.Message);
                    }
                }
                run.EndTime = DateTime.Now;
                runClock.Stop();
                if (_hub.HasUnstoppedStep)
                {
                    Write("", "WARN", "Skipped leaving diagnostic session because a previous step is still running in the background.");
                }
                else
                {
                    try { await LeaveDiagnosticSessionAsync().ConfigureAwait(false); }
                    catch (Exception error) { Write("", "WARN", "Could not leave diagnostic session: " + error.Message); }
                }
                // 脚本开始的周期报文不能在执行结束后继续往总线上发
                try
                {
                    var cyclic = await _hub.CloseScriptCanAsync().ConfigureAwait(false);
                    if (cyclic > 0) Write("", "INFO", $"Stopped {cyclic} active cyclic messages from the script");
                }
                catch (Exception error) { Write("", "WARN", "Could not close script CAN channels: " + error.Message); }
                if (!_hub.Simulated && _hub.Bench?.Station(ctx?.StationIndex ?? (station?.Index ?? 0))?.DmcManual is { } dmcEnd)
                {
                    try { dmcEnd.StopPwmOutputs(CancellationToken.None); }
                    catch (Exception error)
                    {
                        var msg = "Could not stop PWM outputs: " + error.Message;
                        run.Results.Add(new TestResult
                        {
                            ItemId = "pwm.cleanup",
                            Name = "DMC PWM cleanup",
                            Group = "Cleanup",
                            Status = TestStatus.Error,
                            Message = msg,
                            StartTime = DateTime.Now,
                        });
                        Write("pwm.cleanup", "ERROR", msg);
                    }
                }

                // 共享台架还要在 StationManager 里收尾。这里若先写入 PASS，收尾失败后的第二次保存一旦失败，库里会留下过期 PASS。
                var deferFinalization = _hub.SharedBench is not null;
                run.FinalizationDeferred = deferFinalization;
                if (!deferFinalization)
                {
                    RunFinalizer.TryPersist(_store, run, message => Write("", "ERROR", message));
                    PublishFinalReport(run, project);
                    Write("", run.Overall == "SKIP" ? "WARN" : run.Overall,
                        $"===== Finished: {run.Overall}, PASS {run.PassCount} / FAIL {run.FailCount} / WARN {run.WarnCount} / SKIP {run.SkipCount}, elapsed {runClock.Elapsed.TotalSeconds:0.0} s =====");
                    if (!string.IsNullOrEmpty(run.PersistenceError))
                        Write("", "ERROR", "Final results were not saved: " + run.PersistenceError);
                }
            }
            finally
            {
                CancellationTokenSource? cts;
                TaskCompletionSource gate;
                lock (_pauseSync)
                {
                    _paused = false;
                    _stopRequested = false;
                    gate = _resumeGate;
                    cts = _cts;
                    _cts = null;
                }
                gate.TrySetResult();
                cts?.Dispose();
                Interlocked.Exchange(ref _running, 0);
            }
            if (!run.FinalizationDeferred)
                RunFinished?.Invoke(run);
        }
        return run;
    }

    private static TestResult NewResult(TestItemDefinition item) => new()
    {
        ItemId = item.Id, Name = item.Name, Category = item.Category, Group = item.Group, StartTime = DateTime.Now,
    };

    /// <summary>执行一步；脚本设定了重测次数时按 <see cref="StepRetry"/> 规则重测。</summary>
    private async Task<(TestResult Result, bool Stopped)> ExecuteItemAsync(TestItemDefinition item, TestContext ctx, CancellationToken ct)
    {
        var outcome = await StepRetry.RunAsync(item, c => ExecuteItemOnceAsync(item, ctx, c),
            message => Write(item.Id, "INFO", message), ct).ConfigureAwait(false);
        var result = outcome.Result;
        if (item.WarnOnly && result.Status is TestStatus.Fail or TestStatus.Error)
        {
            result.Status = TestStatus.Warn;
            result.Message = "[Warning] " + result.Message;
        }
        return (result, outcome.Stopped);
    }

    private async Task<(TestResult Result, bool Stopped)> ExecuteItemOnceAsync(TestItemDefinition item, TestContext ctx, CancellationToken ct)
    {
        var result = NewResult(item);
        result.Status = TestStatus.Running;
        var sw = Stopwatch.StartNew();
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
                throw new TestSetupException($"Cannot start step while previous step {occupiedBy} is still running in the background and still owns the device.");
            var executor = _registry.Find(item.Executor)
                           ?? throw new TestSetupException($"Unregistered executor: {item.Executor}");
            if (ctx.IsDv && executor.RequiresAgent(item))
            {
                result.Status = TestStatus.Skipped;
                result.Message = "DV/PV runs without Agent. Item skipped.";
            }
            else
            {
                // 超时 / 中止后先等执行器停下来再进入下一步；停不下来的执行器继续占有设备并换一个结果对象
                var executionTask = executor.ExecuteAsync(item, result, ctx, stepCt);
                stopped = await StepExecution.WaitAsync(executionTask, stepCt, StepStopGrace).ConfigureAwait(false);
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
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result.Status = TestStatus.Aborted;
            result.Message = "Aborted by operator";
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
        catch (TestSetupException e)
        {
            result.Status = TestStatus.Error;
            result.Message = e.Message;
        }
        catch (UdsNegativeResponseException e)
        {
            result.Status = TestStatus.Fail;
            result.Message = e.Message;
        }
        catch (TimeoutException e)
        {
            result.Status = TestStatus.Fail;
            result.Message = e.Message;
        }
        catch (Exception e)
        {
            result.Status = TestStatus.Error;
            result.Message = $"{e.GetType().Name}: {e.Message}";
        }
        if (!stopped)
        {
            result.Message += StepExecution.StillRunningNote(StepStopGrace);
            Write(item.Id, "WARN", $"{item.Name}: the executor is still running after cancellation; device remains occupied until it exits");
        }
        result.DurationMs = sw.Elapsed.TotalMilliseconds;
        return (result, stopped);
    }

    private List<string> TryExport(RunRecord run, TestProject project, bool provisional, out string error)
    {
        error = "";
        if (!project.ReportPdf && !project.ReportExcel) return new List<string>();
        var fault = ReportExportFault?.Invoke(run, provisional);
        if (fault is not null)
        {
            error = fault.Message;
            return new List<string>();
        }
        try
        {
            var files = ReportService.Export(run, ReportService.ResolveDirectory(project.ReportDirectory), project.ReportPdf, project.ReportExcel, provisional);
            foreach (var f in files)
                Write("", "INFO", (provisional ? "Provisional report written (not final): " : "Report generated: ") + f);
            if (files.Count > 0 && !provisional) ReportsGenerated?.Invoke(files);
            return files;
        }
        catch (Exception e)
        {
            error = e.Message;
            return new List<string>();
        }
    }

    /// <summary>执行结束后停止 TesterPresent 并回到默认会话（尽力而为）。</summary>
    private async Task LeaveDiagnosticSessionAsync()
    {
        var uds = _hub.Uds;
        if (uds is null || !uds.IsConnected || uds.CurrentSession == 0x01) return;
        uds.StopTesterPresent();
        try
        {
            await uds.SessionControlAsync(0x01).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Write("", "WARN", "Could not return to default diagnostic session: " + e.Message);
        }
    }

    /// <param name="mode">执行模式。</param>
    /// <param name="testKind">测试类型（EE / EMC / DV）。EMC 与 EE 共用测试项，只是名称不同。</param>
    public static string ModeName(RunMode mode, string? testKind = null) => mode switch
    {
        RunMode.EeBatch => testKind == nameof(TestKind.EMC) ? "EMC Batch" : "EE TEST Batch",
        RunMode.PtBatch => "Performance Test Batch",
        RunMode.DvPvAuto => "Automatic DV/PV",
        _ => "Run Selected Items",
    };

    public static string StatusText(TestStatus s) => s switch
    {
        TestStatus.Pass => "PASS",
        TestStatus.Fail => "FAIL",
        TestStatus.Warn => "WARN",
        TestStatus.Skipped => "SKIP",
        TestStatus.Aborted => "ABORT",
        TestStatus.Error => "ERROR",
        TestStatus.Running => "RUNNING",
        _ => "—",
    };

    internal static string StatusLevel(TestStatus s) => s switch
    {
        TestStatus.Pass => "PASS",
        TestStatus.Fail or TestStatus.Error => "FAIL",
        TestStatus.Warn or TestStatus.Aborted or TestStatus.Skipped => "WARN",
        _ => "INFO",
    };
}
