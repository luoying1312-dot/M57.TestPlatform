using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using M57.Core.Models;
using Microsoft.Data.Sqlite;

namespace M57.Core.Data;

/// <summary>历史记录摘要。</summary>
public sealed record RunSummary(string RunId, string Product, string Mode, string Mis, string SoftwareVersion,
    DateTime StartTime, DateTime EndTime, string Overall, int Pass, int Fail, int Total, bool Simulated)
{
    public string CycleText { get; init; } = "";
    public string Station { get; init; } = "";
}

/// <summary>测试结果数据库（SQLite）：每次执行一条 runs 记录，逐项结果存入 results；长周期自动按条数上限裁剪并截断 WAL。</summary>
public class ResultStore
{
    public const int DefaultMaxRetainedRuns = 2000;
    private const int PruneEverySaves = 50;

    private readonly string _connectionString;
    private readonly int _maxRetainedRuns;
    private readonly object _writeGate = new();
    private int _simulatedSaveCounter;
    private int _hardwareSaveCounter;

    public string DatabasePath { get; }

    public ResultStore(string databasePath, int maxRetainedRuns = DefaultMaxRetainedRuns)
    {
        DatabasePath = databasePath;
        _maxRetainedRuns = Math.Max(0, maxRetainedRuns);
        var dir = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS runs (
                run_id TEXT PRIMARY KEY, product TEXT, mode TEXT, mis TEXT, sw_version TEXT,
                start_time TEXT, end_time TEXT, overall TEXT, pass_count INTEGER, fail_count INTEGER,
                total INTEGER, simulated INTEGER, operator TEXT, json TEXT);
            CREATE TABLE IF NOT EXISTS results (
                id INTEGER PRIMARY KEY AUTOINCREMENT, run_id TEXT, item_id TEXT, name TEXT, category TEXT,
                status TEXT, message TEXT, duration_ms REAL, start_time TEXT, json TEXT);
            CREATE INDEX IF NOT EXISTS idx_results_run ON results(run_id);
            CREATE INDEX IF NOT EXISTS idx_runs_start ON runs(start_time DESC);
            """;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    public virtual void SaveRun(RunRecord run)
    {
        // runs.json 只保存元数据和摘要字段，逐项 Results 仅存一份在 results 表，避免双倍膨胀
        var metadata = new RunRecord
        {
            RunId = run.RunId,
            ProductId = run.ProductId,
            ProductName = run.ProductName,
            Mode = run.Mode,
            Cycle = run.Cycle,
            TestKind = run.TestKind,
            Station = run.Station,
            Operator = run.Operator,
            Mis = run.Mis,
            SoftwareVersion = run.SoftwareVersion,
            AgentVersion = run.AgentVersion,
            SdkVersion = run.SdkVersion,
            Mcm6cVersion = run.Mcm6cVersion,
            Simulated = run.Simulated,
            StartTime = run.StartTime,
            EndTime = run.EndTime,
            Aborted = run.Aborted,
        };

        lock (_writeGate)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR REPLACE INTO runs (run_id, product, mode, mis, sw_version, start_time, end_time, overall,
                        pass_count, fail_count, total, simulated, operator, json)
                    VALUES ($id, $product, $mode, $mis, $sw, $start, $end, $overall, $pass, $fail, $total, $sim, $op, $json)
                    """;
                cmd.Parameters.AddWithValue("$id", run.RunId);
                cmd.Parameters.AddWithValue("$product", run.ProductName);
                cmd.Parameters.AddWithValue("$mode", run.Mode.ToString());
                cmd.Parameters.AddWithValue("$mis", run.Mis);
                cmd.Parameters.AddWithValue("$sw", run.SoftwareVersion);
                cmd.Parameters.AddWithValue("$start", run.StartTime.ToString("o"));
                cmd.Parameters.AddWithValue("$end", run.EndTime.ToString("o"));
                cmd.Parameters.AddWithValue("$overall", run.Overall);
                cmd.Parameters.AddWithValue("$pass", run.PassCount);
                cmd.Parameters.AddWithValue("$fail", run.FailCount);
                cmd.Parameters.AddWithValue("$total", run.Results.Count);
                cmd.Parameters.AddWithValue("$sim", run.Simulated ? 1 : 0);
                cmd.Parameters.AddWithValue("$op", run.Operator);
                cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(metadata, ConfigStore.JsonOptions));
                cmd.ExecuteNonQuery();
            }
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM results WHERE run_id = $id";
                del.Parameters.AddWithValue("$id", run.RunId);
                del.ExecuteNonQuery();
            }
            if (run.Results.Count > 0)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO results (run_id, item_id, name, category, status, message, duration_ms, start_time, json)
                    VALUES ($run, $item, $name, $cat, $status, $msg, $dur, $start, $json)
                    """;
                var pRun = cmd.Parameters.Add("$run", SqliteType.Text);
                var pItem = cmd.Parameters.Add("$item", SqliteType.Text);
                var pName = cmd.Parameters.Add("$name", SqliteType.Text);
                var pCat = cmd.Parameters.Add("$cat", SqliteType.Text);
                var pStatus = cmd.Parameters.Add("$status", SqliteType.Text);
                var pMsg = cmd.Parameters.Add("$msg", SqliteType.Text);
                var pDur = cmd.Parameters.Add("$dur", SqliteType.Real);
                var pStart = cmd.Parameters.Add("$start", SqliteType.Text);
                var pJson = cmd.Parameters.Add("$json", SqliteType.Text);
                pRun.Value = run.RunId;
                foreach (var r in run.Results)
                {
                    pItem.Value = r.ItemId;
                    pName.Value = r.Name;
                    pCat.Value = r.Category.ToString();
                    pStatus.Value = r.Status.ToString();
                    pMsg.Value = r.Message;
                    pDur.Value = r.DurationMs;
                    pStart.Value = r.StartTime.ToString("o");
                    pJson.Value = JsonSerializer.Serialize(r, ConfigStore.JsonOptions);
                    cmd.ExecuteNonQuery();
                }
            }
            tx.Commit();

            // 长周期防 WAL/DB 无限膨胀：每 50 次保存自动裁剪超限旧记录并执行非阻塞 WAL PASSIVE 检查点
            ref var saveCounter = ref (run.Simulated ? ref _simulatedSaveCounter : ref _hardwareSaveCounter);
            if (_maxRetainedRuns > 0 && Interlocked.Increment(ref saveCounter) % PruneEverySaves == 0)
            {
                try { PruneOldRuns(conn, _maxRetainedRuns, run.Simulated, truncateCheckpoint: false); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"ResultStore auto-prune failed: {ex.Message}"); }
            }
        }
    }

    /// <summary>裁剪超过上限的最旧运行记录及明细，并执行 WAL TRUNCATE 检查点释放磁盘空间。</summary>
    public int PruneOldRuns(int? keepLatest = null)
    {
        var keep = keepLatest ?? _maxRetainedRuns;
        if (keep <= 0) return 0;
        lock (_writeGate)
        {
            using var conn = Open();
            return PruneOldRuns(conn, keep, truncateCheckpoint: true);
        }
    }

    private static int PruneOldRuns(SqliteConnection conn, int keep, bool? simulated = null, bool truncateCheckpoint = true)
    {
        const string candidates = """
            SELECT run_id FROM runs
            WHERE $simulated IS NULL OR COALESCE(simulated, 0) = $simulated
            ORDER BY start_time DESC, rowid DESC LIMIT -1 OFFSET $keep
            """;
        int deleted;
        using (var tx = conn.BeginTransaction())
        {
            using (var delResults = conn.CreateCommand())
            {
                delResults.Transaction = tx;
                delResults.CommandText = $"DELETE FROM results WHERE run_id IN ({candidates});";
                delResults.Parameters.AddWithValue("$keep", keep);
                delResults.Parameters.AddWithValue("$simulated", (object?)simulated ?? DBNull.Value);
                delResults.ExecuteNonQuery();
            }
            using (var delRuns = conn.CreateCommand())
            {
                delRuns.Transaction = tx;
                delRuns.CommandText = $"DELETE FROM runs WHERE run_id IN ({candidates});";
                delRuns.Parameters.AddWithValue("$keep", keep);
                delRuns.Parameters.AddWithValue("$simulated", (object?)simulated ?? DBNull.Value);
                deleted = delRuns.ExecuteNonQuery();
            }
            tx.Commit();
        }
        using (var ckpt = conn.CreateCommand())
        {
            ckpt.CommandText = truncateCheckpoint ? "PRAGMA wal_checkpoint(TRUNCATE);" : "PRAGMA wal_checkpoint(PASSIVE);";
            ckpt.ExecuteNonQuery();
        }
        return deleted;
    }

    public List<RunSummary> ListRuns(int limit = 200)
    {
        var list = new List<RunSummary>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT run_id, product, mode, mis, sw_version, start_time, end_time, overall, pass_count, fail_count, total, simulated,
                CASE WHEN json_valid(json) THEN
                    CASE WHEN json_extract(json, '$.cycle.totalRounds') = 0 THEN
                        CAST(json_extract(json, '$.cycle.round') AS TEXT)
                    ELSE json_extract(json, '$.cycle.round') || ' / ' || json_extract(json, '$.cycle.totalRounds') END
                END, CASE WHEN json_valid(json) THEN json_extract(json, '$.station') END
            FROM runs ORDER BY start_time DESC LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new RunSummary(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4),
                ParseTimestamp(reader.IsDBNull(5) ? null : reader.GetString(5)),
                ParseTimestamp(reader.IsDBNull(6) ? null : reader.GetString(6)),
                reader.GetString(7), reader.GetInt32(8), reader.GetInt32(9), reader.GetInt32(10), reader.GetInt32(11) != 0)
            {
                CycleText = reader.IsDBNull(12) ? "" : reader.GetString(12),
                Station = reader.IsDBNull(13) ? "" : reader.GetString(13),
            });
        }
        return list;
    }

    private static DateTime ParseTimestamp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return DateTime.MinValue;
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
            return dt;
        return DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.None, out dt) ? dt : DateTime.MinValue;
    }

    public RunRecord? LoadRun(string runId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json FROM runs WHERE run_id = $id";
        cmd.Parameters.AddWithValue("$id", runId);
        if (cmd.ExecuteScalar() is not string json) return null;
        var run = JsonSerializer.Deserialize<RunRecord>(json, ConfigStore.JsonOptions);
        if (run is null || run.Results.Count > 0) return run;

        // 兼容新格式：runs.json 不含 Results 时按顺序从 results 表回填
        using var rowsCmd = conn.CreateCommand();
        rowsCmd.CommandText = "SELECT json FROM results WHERE run_id = $id ORDER BY id ASC";
        rowsCmd.Parameters.AddWithValue("$id", runId);
        using var reader = rowsCmd.ExecuteReader();
        while (reader.Read())
        {
            var item = JsonSerializer.Deserialize<TestResult>(reader.GetString(0), ConfigStore.JsonOptions);
            if (item is not null) run.Results.Add(item);
        }
        return run;
    }
}

/// <summary>
/// 日志文件管理：按天滚动、单文件 100MB 分卷、自动清理超期旧日志、有界内存队列背压（防磁盘卡顿 OOM）。
/// </summary>
public sealed class FileLogger : IDisposable
{
    public const int DefaultMaxQueuedEntries = 16_384;
    public const long DefaultMaxFileBytes = 100L * 1024 * 1024;
    public const int DefaultRetentionDays = 90;

    private readonly record struct LogWork(LogEntry? Entry, TaskCompletionSource? Barrier = null);

    private readonly string _directory;
    private readonly int _maxQueuedEntries;
    private readonly long _maxFileBytes;
    private readonly int _retentionDays;
    private readonly Channel<LogWork> _queue = Channel.CreateUnbounded<LogWork>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _writerTask;
    private int _queuedEntries;
    private long _droppedEntries;
    private int _disposed;
    private int _writeFailed;

    public long DroppedEntries => Interlocked.Read(ref _droppedEntries);

    public FileLogger(
        string directory,
        int maxQueuedEntries = DefaultMaxQueuedEntries,
        long maxFileBytes = DefaultMaxFileBytes,
        int retentionDays = DefaultRetentionDays)
    {
        _directory = directory;
        _maxQueuedEntries = Math.Max(256, maxQueuedEntries);
        _maxFileBytes = Math.Max(64 * 1024, maxFileBytes);
        _retentionDays = Math.Max(0, retentionDays);
        Directory.CreateDirectory(directory);
        _writerTask = Task.Run(RunWriterAsync);
    }

    public void Write(LogEntry entry)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        // 严格有界队列：磁盘临时阻塞时不无限堆积导致 OOM，保留 Flush barrier 通道畅通
        if (Interlocked.Increment(ref _queuedEntries) > _maxQueuedEntries)
        {
            Interlocked.Decrement(ref _queuedEntries);
            Interlocked.Increment(ref _droppedEntries);
            return;
        }
        if (!_queue.Writer.TryWrite(new LogWork(entry)))
            Interlocked.Decrement(ref _queuedEntries);
    }

    /// <summary>等待当前已入队的日志全部落盘（供测试与退出前清理使用）。</summary>
    public void Flush() => Flush(TimeSpan.FromSeconds(5));

    /// <summary>等待当前已入队的日志全部落盘或写入任务退出，带超时保护。</summary>
    public bool Flush(TimeSpan timeout)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return WaitWriterExit(timeout) && Volatile.Read(ref _writeFailed) == 0;
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite(new LogWork(null, barrier)))
            return WaitWriterExit(timeout) && Volatile.Read(ref _writeFailed) == 0;

        var completed = Task.WhenAny(barrier.Task, _writerTask).Wait(timeout);
        if (_writerTask.IsFaulted)
            return false;
        return completed && barrier.Task.IsCompletedSuccessfully && Volatile.Read(ref _writeFailed) == 0;
    }

    private async Task RunWriterAsync()
    {
        string currentDate = "";
        string lastCleanupDate = "";
        int currentPart = 0;
        long currentBytes = 0;
        StreamWriter? writer = null;
        long reportedDrops = 0;

        void CloseWriter()
        {
            try { writer?.Dispose(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Volatile.Write(ref _writeFailed, 1);
            }
            writer = null;
            currentDate = "";
            currentPart = 0;
            currentBytes = 0;
        }

        string ResolveLogPath(string date, int part) =>
            part <= 0 ? Path.Combine(_directory, $"{date}.log") : Path.Combine(_directory, $"{date}_{part:D2}.log");

        void CleanupExpiredLogs()
        {
            if (_retentionDays <= 0) return;
            try
            {
                var cutoff = DateTime.Now.AddDays(-_retentionDays);
                foreach (var file in Directory.EnumerateFiles(_directory, "*.log"))
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch { }
        }

        void OpenWriter(string date, int part)
        {
            CloseWriter();
            Directory.CreateDirectory(_directory);
            var path = ResolveLogPath(date, part);
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 16 * 1024);
            writer = new StreamWriter(stream, Encoding.UTF8);
            currentDate = date;
            currentPart = part;
            currentBytes = stream.Length;
        }

        void WriteLine(LogEntry entry)
        {
            var date = entry.Time.ToString("yyyyMMdd");
            try
            {
                if (writer is null || date != currentDate)
                {
                    var part = 0;
                    while (File.Exists(ResolveLogPath(date, part)) && new FileInfo(ResolveLogPath(date, part)).Length >= _maxFileBytes)
                        part++;
                    OpenWriter(date, part);
                    if (lastCleanupDate != date)
                    {
                        lastCleanupDate = date;
                        CleanupExpiredLogs();
                    }
                }
                else if (currentBytes >= _maxFileBytes)
                {
                    OpenWriter(date, currentPart + 1);
                }

                var drops = Interlocked.Read(ref _droppedEntries);
                if (drops > reportedDrops)
                {
                    var delta = drops - reportedDrops;
                    var dropLine = $"{entry.Time:yyyy-MM-dd HH:mm:ss.fff}\tWARN\t\t[FileLogger] Backpressure dropped {delta} log entries to protect process memory.";
                    writer!.WriteLine(dropLine);
                    reportedDrops = drops;
                    currentBytes += Encoding.UTF8.GetByteCount(dropLine) + 2;
                }

                var line = $"{entry.Time:yyyy-MM-dd HH:mm:ss.fff}\t{entry.Level}\t{entry.ItemId}\t{entry.Message}";
                writer!.WriteLine(line);
                currentBytes += Encoding.UTF8.GetByteCount(line) + 2;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Volatile.Write(ref _writeFailed, 1);
                CloseWriter();
            }
        }

        try
        {
            while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_queue.Reader.TryRead(out var work))
                {
                    if (work.Entry is { } entry)
                    {
                        Interlocked.Decrement(ref _queuedEntries);
                        WriteLine(entry);
                    }
                    else if (work.Barrier is { } barrier)
                    {
                        try { writer?.Flush(); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            Volatile.Write(ref _writeFailed, 1);
                            CloseWriter();
                        }
                        barrier.TrySetResult();
                    }
                }
                try { writer?.Flush(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Volatile.Write(ref _writeFailed, 1);
                    CloseWriter();
                }
            }
        }
        finally
        {
            CloseWriter();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.Writer.TryComplete();
        WaitWriterExit(TimeSpan.FromSeconds(5));
    }

    private bool WaitWriterExit(TimeSpan timeout)
    {
        try { return _writerTask.Wait(timeout); }
        catch { return false; /* 关闭日志失败不影响退出 */ }
    }
}
