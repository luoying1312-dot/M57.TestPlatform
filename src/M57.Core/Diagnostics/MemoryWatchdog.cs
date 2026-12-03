using System.Diagnostics;
using System.Runtime;

namespace M57.Core.Diagnostics;

/// <summary>进程资源健康快照（供长周期 DV 运行监控与日志诊断）。</summary>
public sealed record ResourceHealthSnapshot(
    DateTime Timestamp,
    double ManagedHeapMb,
    double WorkingSetMb,
    double PrivateMemoryMb,
    int HandleCount,
    int ThreadCount,
    double? FreeDiskGb)
{
    public string? LowestFreeDiskRoot { get; init; }
}

public enum ResourceHealthLevel { Normal, Warning, Critical }

/// <summary>
/// 长周期 DV 运行内存与资源看门狗：
/// 周期采样托管堆、私有内存、句柄数、线程数与数据盘剩余空间；
/// 超阈值或长周期轮间主动触发 LOH 压缩与缓存降载回调，防止连续运行数月发生 OOM 或磁盘耗尽。
/// </summary>
public sealed class MemoryWatchdog : IDisposable
{
    public double CompactHeapThresholdMb { get; init; } = 256;
    public double CompactPrivateThresholdMb { get; init; } = 512;
    public double WarningPrivateMb { get; init; } = 1200;
    public double CriticalPrivateMb { get; init; } = 2048;
    public int WarningHandleCount { get; init; } = 3000;
    public double WarningFreeDiskGb { get; init; } = 5.0;
    public double CriticalFreeDiskGb { get; init; } = 1.0;
    public TimeSpan MinCompactInterval { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromMinutes(30);

    private readonly string _monitoredDirectory;
    private readonly Func<string?>? _reportDirectory;
    private readonly Action<string, string>? _log;
    private readonly Action? _onMemoryPressure;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _sync = new();
    private Task? _loopTask;
    private long _lastCompactTick;
    private long _lastAlertTick;
    private long _lastHeartbeatTick;
    private int _disposed;

    public ResourceHealthSnapshot? LastSnapshot { get; private set; }
    public int CompactionCount { get; private set; }

    public MemoryWatchdog(string monitoredDirectory, Action<string, string>? log = null, Action? onMemoryPressure = null,
        Func<string?>? reportDirectory = null)
    {
        _monitoredDirectory = monitoredDirectory;
        _reportDirectory = reportDirectory;
        _log = log;
        _onMemoryPressure = onMemoryPressure;
    }

    public void Start(TimeSpan? interval = null)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var period = interval ?? TimeSpan.FromSeconds(60);
        if (period < TimeSpan.FromSeconds(5)) period = TimeSpan.FromSeconds(5);
        lock (_sync)
        {
            if (_loopTask is not null) return;
            _loopTask = Task.Run(() => RunLoopAsync(period, _cts.Token));
        }
    }

    private async Task RunLoopAsync(TimeSpan period, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(period);
        try
        {
            try { EvaluateOnce(allowCompaction: false); }
            catch (Exception ex) { Trace.TraceWarning($"MemoryWatchdog initial evaluation failed: {ex.Message}"); }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { EvaluateOnce(allowCompaction: true); }
                catch (Exception ex) { Trace.TraceWarning($"MemoryWatchdog evaluation failed: {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>采样当前进程与磁盘健康状态；必要时执行 LOH 压缩与告警回调。</summary>
    public (ResourceHealthSnapshot Snapshot, ResourceHealthLevel Level) EvaluateOnce(bool allowCompaction = true)
    {
        var snap = CaptureSnapshot(_monitoredDirectory, _reportDirectory?.Invoke());
        LastSnapshot = snap;

        var level = Classify(snap);
        var nowTick = Environment.TickCount64;

        var shouldCompact = allowCompaction &&
            (snap.ManagedHeapMb >= CompactHeapThresholdMb ||
             snap.PrivateMemoryMb >= CompactPrivateThresholdMb ||
             level != ResourceHealthLevel.Normal);

        if (shouldCompact && ShouldRunCompact(nowTick))
        {
            if (level != ResourceHealthLevel.Normal)
                try { _onMemoryPressure?.Invoke(); } catch { }

            CompactLargeObjectHeap(blocking: level == ResourceHealthLevel.Critical);
            CompactionCount++;
            snap = CaptureSnapshot(_monitoredDirectory, _reportDirectory?.Invoke());
            LastSnapshot = snap;
            level = Classify(snap);
            _log?.Invoke(level == ResourceHealthLevel.Normal ? "INFO" : "WARN",
                $"[MemoryWatchdog] Compacted LOH (#{CompactionCount}): {FormatSnapshot(snap)}");
        }

        if (level != ResourceHealthLevel.Normal && (nowTick - Interlocked.Read(ref _lastAlertTick) >= 60_000 || _lastAlertTick == 0))
        {
            Interlocked.Exchange(ref _lastAlertTick, nowTick);
            var tag = level == ResourceHealthLevel.Critical ? "ERROR" : "WARN";
            _log?.Invoke(tag, $"[MemoryWatchdog] {level} resource pressure: {FormatSnapshot(snap)}");
        }
        else if (level == ResourceHealthLevel.Normal && HeartbeatInterval > TimeSpan.Zero)
        {
            var lastHb = Interlocked.Read(ref _lastHeartbeatTick);
            if (lastHb == 0 || nowTick - lastHb >= (long)HeartbeatInterval.TotalMilliseconds)
            {
                if (Interlocked.CompareExchange(ref _lastHeartbeatTick, nowTick, lastHb) == lastHb)
                    _log?.Invoke("INFO", $"[MemoryWatchdog] Health heartbeat: {FormatSnapshot(snap)}");
            }
        }

        return (snap, level);
    }

    /// <summary>在长周期测试轮间按冷却间隔执行温和 LOH 压缩，避免数月运行碎片累积。</summary>
    public bool MaybeCompactBetweenRounds(bool force = false)
    {
        var nowTick = Environment.TickCount64;
        var snap = CaptureSnapshot(_monitoredDirectory, _reportDirectory?.Invoke());
        LastSnapshot = snap;
        if (!force && snap.ManagedHeapMb < CompactHeapThresholdMb * 0.5 && snap.PrivateMemoryMb < CompactPrivateThresholdMb * 0.75)
            return false;
        if (!force && !ShouldRunCompact(nowTick))
            return false;

        CompactLargeObjectHeap(blocking: false);
        CompactionCount++;
        LastSnapshot = CaptureSnapshot(_monitoredDirectory, _reportDirectory?.Invoke());
        return true;
    }

    private bool ShouldRunCompact(long nowTick)
    {
        var minMs = (long)MinCompactInterval.TotalMilliseconds;
        var prev = Interlocked.Read(ref _lastCompactTick);
        if (prev != 0 && nowTick - prev < minMs) return false;
        return Interlocked.CompareExchange(ref _lastCompactTick, nowTick, prev) == prev;
    }

    public ResourceHealthLevel Classify(ResourceHealthSnapshot snap)
    {
        if (snap.PrivateMemoryMb >= CriticalPrivateMb ||
            (snap.FreeDiskGb is double dCrit && dCrit <= CriticalFreeDiskGb))
            return ResourceHealthLevel.Critical;

        if (snap.PrivateMemoryMb >= WarningPrivateMb ||
            snap.HandleCount >= WarningHandleCount ||
            (snap.FreeDiskGb is double dWarn && dWarn <= WarningFreeDiskGb))
            return ResourceHealthLevel.Warning;

        return ResourceHealthLevel.Normal;
    }

    public static ResourceHealthSnapshot CaptureSnapshot(string? monitoredDirectory = null, string? reportDirectory = null)
    {
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        double? freeGb = null;
        string? lowestRoot = null;
        foreach (var directory in new[] { monitoredDirectory, reportDirectory })
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(directory));
                if (!string.IsNullOrEmpty(root) && !string.Equals(root, lowestRoot, StringComparison.OrdinalIgnoreCase))
                {
                    var drive = new DriveInfo(root);
                    if (!drive.IsReady) continue;
                    var available = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    if (freeGb is null || available < freeGb)
                    {
                        freeGb = available;
                        lowestRoot = root;
                    }
                }
            }
            catch { }
        }
        return new ResourceHealthSnapshot(
            DateTime.Now,
            Math.Round(GC.GetTotalMemory(false) / 1048576.0, 1),
            Math.Round(proc.WorkingSet64 / 1048576.0, 1),
            Math.Round(proc.PrivateMemorySize64 / 1048576.0, 1),
            proc.HandleCount,
            proc.Threads.Count,
            freeGb) { LowestFreeDiskRoot = lowestRoot };
    }

    public static void CompactLargeObjectHeap(bool blocking = false)
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, blocking ? GCCollectionMode.Forced : GCCollectionMode.Optimized, blocking, compacting: true);
    }

    public static string FormatSnapshot(ResourceHealthSnapshot snap) =>
        $"GC={snap.ManagedHeapMb:0.0}MB, WS={snap.WorkingSetMb:0.0}MB, Private={snap.PrivateMemoryMb:0.0}MB, Handles={snap.HandleCount}, Threads={snap.ThreadCount}" +
        (snap.FreeDiskGb is double gb ? $", FreeDisk={gb:0.00}GB ({snap.LowestFreeDiskRoot ?? "unknown volume"})" : "");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _loopTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }
}
