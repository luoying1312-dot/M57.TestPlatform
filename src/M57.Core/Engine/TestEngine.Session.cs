using M57.Core.Models;
using M57.Core.Reports;

namespace M57.Core.Engine;

public sealed partial class TestEngine
{
    private enum DebugLeasePhase { None, Open, Closing }

    private readonly object _debugSync = new();
    private long _debugSessionSerial;
    private long _debugSessionId;
    private DebugLeasePhase _debugPhase;
    private int _debugInFlight;
    private TaskCompletionSource? _debugIdle;
    private Task<DebugReleaseResult>? _releasePipeline;
    private long _releasePipelineSession;
    private long _cleanedSessionId;
    private int _releaseWaitPhase;

    /// <summary>工位仍持有调试租约（已打开或正在关闭，清理尚未成功）。</summary>
    public bool HoldsDebugLease
    {
        get { lock (_debugSync) return _debugPhase != DebugLeasePhase.None; }
    }

    public bool IsDebugSessionCurrent(long sessionId)
    {
        lock (_debugSync) return _debugPhase == DebugLeasePhase.Open && _debugSessionId == sessionId && sessionId != 0;
    }

    /// <summary>打开调试会话。已有租约或仍有调试命令在途时拒绝，避免两条命令叠在同一工位上。</summary>
    public DebugSession OpenDebugSession()
    {
        lock (_debugSync)
        {
            if (_debugPhase != DebugLeasePhase.None || _debugInFlight != 0)
                throw new InvalidOperationException("This station still has a debug session or a debug command in flight.");
            var id = ++_debugSessionSerial;
            if (id == 0) id = ++_debugSessionSerial;
            _debugSessionId = id;
            _debugPhase = DebugLeasePhase.Open;
            return new DebugSession(this, id);
        }
    }

    /// <summary>
    /// 在工位锁内执行调试命令。排队前和获锁后都再核对会话与授权。
    /// 会话已停止、授权被拒绝时直接返回，不调用 <paramref name="action"/>。
    /// </summary>
    public async Task<DebugCommandResult<T>> RunDebugCommandAsync<T>(
        DebugSession session,
        IDebugAuthorization authorization,
        Func<Task<T>> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(action);
        if (!ReferenceEquals(session.Engine, this))
            return DebugCommandResult<T>.Reject("Debug session belongs to another station.");

        var denial = authorization.GetDenialReason();
        if (!string.IsNullOrWhiteSpace(denial))
            return DebugCommandResult<T>.Reject(denial, denied: true);
        if (!TryEnterDebugFlight(session.Id))
            return DebugCommandResult<T>.Reject("Debug session is no longer accepting commands.");

        try
        {
            await _stepLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!IsDebugSessionCurrent(session.Id))
                    return DebugCommandResult<T>.Reject("Debug session ended before the command acquired the station.");
                denial = authorization.GetDenialReason();
                if (!string.IsNullOrWhiteSpace(denial))
                    return DebugCommandResult<T>.Reject(denial, denied: true);
                return DebugCommandResult<T>.Ok(await action().ConfigureAwait(false));
            }
            finally
            {
                _stepLock.Release();
            }
        }
        finally
        {
            ExitDebugFlight();
        }
    }

    /// <summary>
    /// 把租约标成正在关闭并保留到清理成功。后续获取会被拒绝。
    /// 期限覆盖在途命令、工位锁和清理本身：超时不表示可以恢复。
    /// 清理一旦开始就继续跑完；重复释放只会等待同一次清理，不会再启动一次。
    /// 超时或清理失败时原因留在返回值里，租约仍在。
    /// </summary>
    public async Task<DebugReleaseResult> ReleaseDebugSessionAsync(
        DebugSession session,
        Func<Task>? cleanup,
        TimeSpan idleTimeout,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!ReferenceEquals(session.Engine, this))
            return new DebugReleaseResult(false, "Debug session belongs to another station.");
        if (idleTimeout <= TimeSpan.Zero)
            return new DebugReleaseResult(false, "Debug release requires a positive deadline so a stuck command stays visible.");
        if (TryGetCompletedRelease(session.Id, out var already))
            return already;
        if (!TryBeginClosing(session.Id, out var reject))
            return new DebugReleaseResult(false, reject);

        var pipeline = JoinOrStartRelease(session.Id, cleanup);
        var finished = await Task.WhenAny(pipeline, Task.Delay(idleTimeout, ct)).ConfigureAwait(false);
        if (pipeline.IsCompleted)
            return await pipeline.ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return new DebugReleaseResult(false, "Debug release was cancelled before the in-flight command finished. The station stays paused.");
        return new DebugReleaseResult(false, TimeoutMessage(idleTimeout));
    }

    /// <summary>共享收尾之后发布最终报告。暂定产物和已经过期的正式报告都会重写；写入失败时不把旧的 PASS 当成最终文件。</summary>
    internal void PublishFinalReport(RunRecord run, TestProject project)
    {
        if (run.Mode == RunMode.Selected) return;
        var snap = run.ReportExport;
        var reportDone = snap is { ReportDone: true };
        var stale = reportDone && IsReportStale(run, snap!);
        if (reportDone && !stale) return;
        if (!project.ReportPdf && !project.ReportExcel) return;

        if (snap is { Provisional: true })
            Write("", "INFO", "Publishing the final report. The in-sequence file was provisional and is not the archived result.");
        else if (stale)
            Write("", "INFO", "Run results changed after in-sequence report export; regenerating final report to match saved results.");
        var files = TryExport(run, project, provisional: false, out var error);
        if (files.Count == 0 && error.Length > 0)
        {
            Write("", "ERROR", "Could not publish the final report: " + error + " A provisional or older file is not the final result.");
            if (!string.IsNullOrEmpty(run.PersistenceError))
                Write("", "ERROR", "Final results were not saved: " + run.PersistenceError);
            return;
        }
        if (files.Count > 0 && snap is not null)
            RemoveOwnedIntermediateReports(project, snap.Files, files);

        if (files.Count > 0)
        {
            run.ReportExport = new ReportExportSnapshot
            {
                ReportDone = true,
                Provisional = false,
                ExportedResultCount = run.Results.Count,
                ExportedOverall = run.Overall,
                ExportedAborted = run.Aborted,
                ExportedMis = run.Mis,
                ExportedPersistenceError = run.PersistenceError,
                Files = files.ToList(),
            };
        }
    }

    /// <summary>共享收尾完成后再发完成日志和 <see cref="RunFinished"/>，避免先宣布 PASS。</summary>
    internal void AnnounceFinished(RunRecord run)
    {
        var elapsed = run.EndTime >= run.StartTime ? run.EndTime - run.StartTime : TimeSpan.Zero;
        Write("", run.Overall == "SKIP" ? "WARN" : run.Overall,
            $"===== Finished: {run.Overall}, PASS {run.PassCount} / FAIL {run.FailCount} / WARN {run.WarnCount} / SKIP {run.SkipCount}, elapsed {elapsed.TotalSeconds:0.0} s =====");
        if (!string.IsNullOrEmpty(run.PersistenceError))
            Write("", "ERROR", "Final results were not saved: " + run.PersistenceError);
        RunFinished?.Invoke(run);
    }

    private static bool IsReportStale(RunRecord run, ReportExportSnapshot snap) =>
        snap.Provisional ||
        run.Results.Count != snap.ExportedResultCount ||
        !string.Equals(run.Overall, snap.ExportedOverall, StringComparison.Ordinal) ||
        run.Aborted != snap.ExportedAborted ||
        !string.Equals(run.Mis, snap.ExportedMis, StringComparison.Ordinal) ||
        !string.Equals(snap.ExportedPersistenceError ?? "", run.PersistenceError ?? "", StringComparison.Ordinal);

    /// <summary>
    /// 只删除本次运行记在快照里、并且仍位于该工程报告目录中的中间文件。
    /// 不碰目录外的路径，也不删最终报告本身。
    /// </summary>
    private void RemoveOwnedIntermediateReports(TestProject project, IReadOnlyList<string> previous, IReadOnlyList<string> finalFiles)
    {
        string root;
        try
        {
            root = Path.GetFullPath(ReportService.ResolveDirectory(project.ReportDirectory));
        }
        catch (Exception e)
        {
            Write("", "WARN", "Could not resolve the report directory while removing an intermediate report: " + e.Message);
            return;
        }
        if (!root.EndsWith(Path.DirectorySeparatorChar))
            root += Path.DirectorySeparatorChar;
        var finalSet = new HashSet<string>(finalFiles, StringComparer.OrdinalIgnoreCase);
        foreach (var oldFile in previous)
        {
            if (string.IsNullOrWhiteSpace(oldFile) || finalSet.Contains(oldFile)) continue;
            string full;
            try { full = Path.GetFullPath(oldFile); }
            catch (Exception e)
            {
                Write("", "WARN", $"Could not resolve intermediate report path: {e.Message}");
                continue;
            }
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || Directory.Exists(full) || !File.Exists(full))
                continue;
            try { File.Delete(full); }
            catch (Exception delEx) { Write("", "WARN", $"Could not remove stale intermediate report {Path.GetFileName(full)}: {delEx.Message}"); }
        }
    }

    private bool TryGetCompletedRelease(long sessionId, out DebugReleaseResult result)
    {
        lock (_debugSync)
        {
            if (_cleanedSessionId == sessionId && _debugPhase == DebugLeasePhase.None)
            {
                result = DebugReleaseResult.Ready();
                return true;
            }
        }
        result = new DebugReleaseResult(false, "");
        return false;
    }

    private bool TryBeginClosing(long sessionId, out string reason)
    {
        lock (_debugSync)
        {
            if (_debugPhase == DebugLeasePhase.None || _debugSessionId != sessionId)
            {
                reason = "Debug session is no longer the owner. Cleanup was not run.";
                return false;
            }
            _debugPhase = DebugLeasePhase.Closing;
            reason = "";
            return true;
        }
    }

    private bool IsClosingOwner(long sessionId)
    {
        lock (_debugSync) return _debugPhase == DebugLeasePhase.Closing && _debugSessionId == sessionId;
    }

    private void ClearDebugLease(long sessionId)
    {
        lock (_debugSync)
        {
            if (_debugPhase != DebugLeasePhase.Closing || _debugSessionId != sessionId) return;
            _debugSessionId = 0;
            _debugPhase = DebugLeasePhase.None;
            _cleanedSessionId = sessionId;
        }
    }

    private Task<DebugReleaseResult> JoinOrStartRelease(long sessionId, Func<Task>? cleanup)
    {
        TaskCompletionSource<DebugReleaseResult> created;
        lock (_debugSync)
        {
            if (_releasePipelineSession == sessionId && _releasePipeline is { IsCompleted: false })
                return _releasePipeline;
            if (_releasePipelineSession == sessionId && _releasePipeline is { IsCompletedSuccessfully: true } done &&
                done.Result.ReadyToResume && _debugPhase == DebugLeasePhase.None && _cleanedSessionId == sessionId)
                return done;
            created = new TaskCompletionSource<DebugReleaseResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _releasePipelineSession = sessionId;
            _releasePipeline = created.Task;
            Volatile.Write(ref _releaseWaitPhase, 0);
        }
        _ = PublishReleaseAsync(created, sessionId, cleanup);
        return created.Task;
    }

    private async Task PublishReleaseAsync(TaskCompletionSource<DebugReleaseResult> created, long sessionId, Func<Task>? cleanup)
    {
        try
        {
            created.TrySetResult(await ReleasePipelineAsync(sessionId, cleanup).ConfigureAwait(false));
        }
        catch (Exception e)
        {
            created.TrySetResult(new DebugReleaseResult(false,
                "Debug release failed: " + e.GetType().Name + ": " + e.Message + " The station stays paused.", e));
        }
    }

    private string TimeoutMessage(TimeSpan idleTimeout)
    {
        var seconds = $"{idleTimeout.TotalSeconds:0.###}s";
        return Volatile.Read(ref _releaseWaitPhase) switch
        {
            2 => $"A debug cleanup was still running when the {seconds} release deadline expired. " +
                 "The station stays paused so the automatic run cannot resume. " +
                 "Retry stop or close after cleanup finishes; cleanup is still running and will not be started again.",
            1 => $"The station lock was still held when the {seconds} release deadline expired. " +
                 "The station stays paused so the automatic run cannot resume. " +
                 "Retry stop or close after the lock is released; cleanup has not run.",
            _ => $"A debug command was still running when the {seconds} release deadline expired. " +
                 "The station stays paused so the automatic run cannot resume. " +
                 "Retry stop or close after the command finishes; cleanup has not run.",
        };
    }

    private async Task<DebugReleaseResult> ReleasePipelineAsync(long sessionId, Func<Task>? cleanup)
    {
        try
        {
            Volatile.Write(ref _releaseWaitPhase, 0);
            await WaitForDebugFlightAsync().ConfigureAwait(false);
            if (!IsClosingOwner(sessionId))
                return new DebugReleaseResult(false, "Debug session is no longer the owner. Cleanup was not run.");
            if (_hub.TryGetUnstoppedStep(out var occupied))
                return UnstoppedReleaseResult(occupied);

            Volatile.Write(ref _releaseWaitPhase, 1);
            await _stepLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (!IsClosingOwner(sessionId))
                    return new DebugReleaseResult(false, "Debug session is no longer the owner. Cleanup was not run.");
                if (_hub.TryGetUnstoppedStep(out occupied))
                    return UnstoppedReleaseResult(occupied);
                if (cleanup is null)
                {
                    ClearDebugLease(sessionId);
                    return DebugReleaseResult.Ready();
                }

                Volatile.Write(ref _releaseWaitPhase, 2);
                try
                {
                    await cleanup().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    return new DebugReleaseResult(false,
                        "Debug cleanup failed: " + e.GetType().Name + ": " + e.Message + " The station stays paused.",
                        e);
                }

                if (!IsClosingOwner(sessionId))
                    return new DebugReleaseResult(false, "Debug session changed before cleanup finished. The station stays paused.");
                ClearDebugLease(sessionId);
                return DebugReleaseResult.Ready();
            }
            finally
            {
                _stepLock.Release();
            }
        }
        finally
        {
            Volatile.Write(ref _releaseWaitPhase, 0);
        }
    }

    private static DebugReleaseResult UnstoppedReleaseResult(string occupied) =>
        new(false,
            $"Debug release refused because {occupied} is still running and still owns the station. " +
            "The station stays paused. Cleanup has not run.");

    private bool TryEnterDebugFlight(long sessionId)
    {
        lock (_debugSync)
        {
            if (_debugPhase != DebugLeasePhase.Open || _debugSessionId != sessionId) return false;
            _debugInFlight++;
            return true;
        }
    }

    private void ExitDebugFlight()
    {
        TaskCompletionSource? idle = null;
        lock (_debugSync)
        {
            if (_debugInFlight > 0) _debugInFlight--;
            if (_debugInFlight == 0)
            {
                idle = _debugIdle;
                _debugIdle = null;
            }
        }
        idle?.TrySetResult();
    }

    private Task WaitForDebugFlightAsync()
    {
        lock (_debugSync)
        {
            if (_debugInFlight == 0) return Task.CompletedTask;
            _debugIdle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _debugIdle.Task;
        }
    }
}
