using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using M57.Core.Comm.Can;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Cycle;

/// <summary>环境量：温度、湿度、冷却液温度、冷却液流量。没有测到的量为 NaN，日志里写 NaN。</summary>
public readonly record struct EnvironmentReading(double Temp, double Humidity, double CoolingTemp, double CoolingFlow)
{
    public static EnvironmentReading Missing => new(double.NaN, double.NaN, double.NaN, double.NaN);
}

/// <summary>循环测试里的一个工位：日志里的 Module 和 DUT 编号由它决定。</summary>
public sealed record CycleStation(int Index, string Dut, DeviceHub Hub)
{
    public string Module => $"Module{Index + 1}";
    /// <summary>旧版 FigKey 数据文件名里的工位标识（Module1_1）。</summary>
    public string FileTag => $"Module{Index + 1}_{Index + 1}";
}

/// <summary>工位数据文件（和 Fail.csv）里的一行。</summary>
public sealed record FigKeyRow(string Step, string Data, string Min, string Max, string Unit, string Result);

/// <summary>TestLog 输出格式：Template 对齐客户 UTS 模板，FigKey 保留旧版回归样例兼容。</summary>
public enum TestDataFormat
{
    Template,
    FigKey,
}

/// <summary>
/// 按客户 UTS 模板（<c>samples/Testdata</c>）存放一次运行的全部测试数据：
/// 一个时间戳目录（<c>yyyy-MM-dd_HHmmss</c>），内含：
/// <list type="bullet">
/// <item><c>&lt;stamp&gt;_Info.txt</c>、<c>&lt;stamp&gt;_Fail.csv</c>、<c>Module{N}_&lt;stamp&gt;_Data.csv</c>（GBK + CRLF）</item>
/// <item><c>CANLOG\Module{N}-CAN{ch}-{yyMMdd}.txt</c>（脚本 CAN 收发帧日志）</item>
/// <item><c>CANUDSIDC_LOG\device{dev}_channel{idx}_IDC_LOGModule{N}_{yyyyMMdd_HHmmss}_1.log</c>（UDS 诊断帧日志，LF）</item>
/// <item><c>TDMS_Data\D1_TDMS_&lt;stamp&gt;_Data.tdms</c> 及 <c>.tdms_index</c>（NI TDMS v2.0 环境温湿度采样）</item>
/// </list>
/// </summary>
public sealed class FigKeyLog : IDisposable
{
    /// <summary>样例的表头原文：单位括号是半角左括号配全角右括号。</summary>
    public const string Header = "Time,Temp(℃）,Humidity(%RH),CoolingTemp.(℃）,CoolingFlow(L/min）,Module No.,DUT No.,Seq. No.,Function,Step No.,Data,Limit.Min,Limit.Max,Unit,Result";
    public const string StampFormat = "yyyy-MM-dd_HHmmss";

    private const long MaxBusLogBytes = 256L * 1024 * 1024;
    private readonly object _sync = new();
    private readonly object _canSync = new();
    private readonly StreamWriter _info;
    private readonly StreamWriter _fail;
    private readonly Dictionary<int, StreamWriter> _data = new();
    private readonly Dictionary<(int StationIndex, int Channel), (StreamWriter Writer, string DateTag, int Part, long Bytes)> _canLogs = new();
    private readonly Dictionary<int, (StreamWriter Writer, int Part, long Bytes)> _udsLogs = new();
    private readonly TdmsLogWriter? _tdms;
    private readonly DateTime _started;
    private readonly TestDataFormat _format;
    private readonly IReadOnlyList<string>? _slotDuts;
    private readonly bool _enableCanLog;
    private readonly int _canDeviceIndex;
    private readonly Func<string, FileMode, Stream>? _streamFactory;
    private CancellationTokenSource? _tdmsCts;
    private Task? _tdmsTask;
    private bool _stopped;
    private bool _disposed;
    private bool _syncDisposed;
    private int _tdmsDisposed;

    public string Directory { get; }
    public string Stamp { get; }
    public TestDataFormat Format => _format;
    public string InfoPath { get; }
    public string FailPath { get; }
    public string CanLogDirectory => Path.Combine(Directory, "CANLOG");
    public string UdsLogDirectory => Path.Combine(Directory, "CANUDSIDC_LOG");
    public string TdmsDirectory => Path.Combine(Directory, "TDMS_Data");
    public string? TdmsPath => _tdms?.DataPath;
    public string? TdmsIndexPath => _tdms?.IndexPath;
    private int _tdmsWriteFailures;

    public int FailRows { get; private set; }
    public int DataRows { get; private set; }
    public int BusLogWriteFailures { get; private set; }
    public int TdmsWriteFailures => Volatile.Read(ref _tdmsWriteFailures);

    private static readonly Lazy<Encoding> CachedGbk = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(936);
    });

    public static Encoding Gbk => CachedGbk.Value;

    public FigKeyLog(string root, DateTime started, IReadOnlyList<CycleStation> stations)
        : this(root, started, stations, TestDataFormat.Template)
    {
    }

    public FigKeyLog(
        string root,
        DateTime started,
        IReadOnlyList<CycleStation> stations,
        TestDataFormat format,
        IReadOnlyList<string>? slotDuts = null,
        bool enableCanLog = true,
        bool enableTdms = true,
        int canDeviceIndex = 9)
        : this(root, started, stations, format, slotDuts, enableCanLog, enableTdms, canDeviceIndex, streamFactory: null)
    {
    }

    internal FigKeyLog(
        string root,
        DateTime started,
        IReadOnlyList<CycleStation> stations,
        TestDataFormat format,
        IReadOnlyList<string>? slotDuts,
        bool enableCanLog,
        bool enableTdms,
        int canDeviceIndex,
        Func<string, FileMode, Stream>? streamFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        // 同一秒内启动两次时顺延，保证一次启动一个目录
        while (System.IO.Directory.Exists(Path.Combine(root, started.ToString(StampFormat, CultureInfo.InvariantCulture))))
            started = started.AddSeconds(1);

        _started = started;
        _format = format;
        _slotDuts = slotDuts;
        _enableCanLog = format == TestDataFormat.Template && enableCanLog;
        _canDeviceIndex = canDeviceIndex;
        _streamFactory = streamFactory;

        Stamp = started.ToString(StampFormat, CultureInfo.InvariantCulture);
        Directory = Path.Combine(root, Stamp);
        System.IO.Directory.CreateDirectory(Directory);
        InfoPath = Path.Combine(Directory, $"{Stamp}_Info.txt");
        FailPath = Path.Combine(Directory, $"{Stamp}_Fail.csv");
        try
        {
            _info = Open(InfoPath);
            _fail = Open(FailPath);
            _fail.WriteLine(Header);
            foreach (var station in stations)
            {
                if (_data.ContainsKey(station.Index))
                    throw new ArgumentException($"Duplicate log station index {station.Index}.", nameof(stations));
                var writer = _data[station.Index] = Open(DataPath(station));
                writer.WriteLine(Header);
            }

            if (_enableCanLog)
            {
                System.IO.Directory.CreateDirectory(CanLogDirectory);
                System.IO.Directory.CreateDirectory(UdsLogDirectory);
            }
            if (format == TestDataFormat.Template && enableTdms)
            {
                _tdms = new TdmsLogWriter(TdmsDirectory, $"D1_TDMS_{Stamp}_Data");
            }
        }
        catch (Exception initializationError)
        {
            try { Dispose(); }
            catch (Exception cleanupError)
            {
                throw new AggregateException("Log initialization and resource cleanup both failed.", initializationError, cleanupError);
            }
            throw;
        }
    }

    public string DataPath(CycleStation station)
    {
        var tag = _format == TestDataFormat.Template ? station.Module : station.FileTag;
        return Path.Combine(Directory, $"{tag}_{Stamp}_Data.csv");
    }

    public string PlanPath => Path.Combine(Directory, $"{Stamp}_Plan.txt");

    private Stream CreateStream(string path, FileMode mode) =>
        _streamFactory?.Invoke(path, mode) ?? new FileStream(path, mode, FileAccess.Write, FileShare.Read);

    private StreamWriter Open(string path, string newLine = "\r\n")
    {
        var stream = CreateStream(path, FileMode.Create);
        try
        {
            return new StreamWriter(stream, Gbk) { NewLine = newLine, AutoFlush = true };
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private (StreamWriter Writer, long Length) OpenAppend(string path, string newLine)
    {
        var stream = CreateStream(path, FileMode.Append);
        try
        {
            var length = stream.Length;
            var writer = new StreamWriter(stream, Gbk) { NewLine = newLine, AutoFlush = true };
            return (writer, length);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private (StreamWriter Writer, int Part, long Bytes) OpenBusLogPart(
        string directory,
        string searchPattern,
        Func<string, int?> tryParsePart,
        Func<int, string> formatFileName,
        int firstPart,
        int? currentPart,
        string newLine)
    {
        System.IO.Directory.CreateDirectory(directory);
        int targetPart;
        if (currentPart is int existingPart)
        {
            targetPart = existingPart + 1;
        }
        else
        {
            var foundMax = false;
            var maxPart = firstPart;
            string? maxPath = null;
            foreach (var path in System.IO.Directory.EnumerateFiles(directory, searchPattern))
            {
                var part = tryParsePart(Path.GetFileName(path));
                if (part is not int p) continue;
                if (!foundMax || p > maxPart)
                {
                    foundMax = true;
                    maxPart = p;
                    maxPath = path;
                }
            }

            if (!foundMax)
            {
                targetPart = firstPart;
            }
            else
            {
                var length = new FileInfo(maxPath!).Length;
                targetPart = length >= MaxBusLogBytes ? maxPart + 1 : maxPart;
            }
        }

        var targetPath = Path.Combine(directory, formatFileName(targetPart));
        var (writer, bytes) = OpenAppend(targetPath, newLine);
        return (writer, targetPart, bytes);
    }

    private static int? TryParseCanPart(string fileName, string baseName)
    {
        if (fileName.Equals($"{baseName}.txt", StringComparison.OrdinalIgnoreCase))
            return 0;
        var prefix = $"{baseName}_p";
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            return null;
        var span = fileName.AsSpan(prefix.Length, fileName.Length - prefix.Length - 4);
        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out var partNumber) && partNumber >= 2
            ? partNumber - 1
            : null;
    }

    private static int? TryParseUdsPart(string fileName, string baseName)
    {
        var prefix = $"{baseName}_";
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            return null;
        var span = fileName.AsSpan(prefix.Length, fileName.Length - prefix.Length - 4);
        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out var partNumber) && partNumber >= 1
            ? partNumber
            : null;
    }

    /// <summary>Info 文件开头：序列和循环表路径、版本、6 工位与 DUT、计划轮数、开始时间。</summary>
    public void WriteInfoHeader(string sequencePath, string cyclePath, string systemVersion, string testName,
        IReadOnlyList<CycleStation> stations, int totalRounds, DateTime started)
    {
        lock (_sync)
        {
            if (_syncDisposed) return;
            _info.WriteLine($"Test Config Path:{sequencePath}");
            _info.WriteLine($"Power Config Path:{cyclePath}");
            _info.WriteLine();
            _info.WriteLine($"Sys.Version:{systemVersion}");
            _info.WriteLine($"Test Name: {testName}");
            if (_format == TestDataFormat.FigKey)
            {
                _info.WriteLine("DUT No.: " + string.Join(" ", stations.Select(s => s.Dut)));
                foreach (var s in stations) _info.WriteLine($"{s.FileTag},DUT:{s.Dut}");
            }
            else
            {
                var slots = ResolveSlotDuts(stations, _slotDuts);
                var dutList = string.Join(" ", slots.Where(d => d.Length > 0));
                _info.WriteLine($"DUT No.: {dutList}");
                for (var i = 0; i < slots.Length; i++)
                    _info.WriteLine($"Module{i + 1}_{slots[i]}");
            }
            _info.WriteLine("_");
            _info.WriteLine($"Test Total Cycle NO.: {totalRounds}");
            _info.WriteLine();
            _info.WriteLine($"Test Start: {started.ToString("yyyy-MM-dd HH':'mm':'ss", CultureInfo.InvariantCulture)}");
            _info.WriteLine();
            _info.WriteLine();
        }
    }

    private static string[] ResolveSlotDuts(IReadOnlyList<CycleStation> stations, IReadOnlyList<string>? slotDuts)
    {
        var slots = new string[6];
        for (var i = 0; i < 6; i++)
        {
            var fromList = slotDuts is not null && i < slotDuts.Count ? slotDuts[i]?.Trim() ?? "" : "";
            if (fromList.Length > 0)
            {
                slots[i] = fromList;
                continue;
            }
            slots[i] = stations.FirstOrDefault(s => s.Index == i)?.Dut?.Trim() ?? "";
        }
        return slots;
    }

    /// <summary>阶段切换日志（Template 格式每阶段一行，旧版 FigKey 格式每工位一行）。</summary>
    public void WritePhase(DateTime time, int round, CycleStation station, int phaseIndex, int phaseCount,
        PowerCyclePhase phase, TimeSpan dwell, TimeSpan? cycleElapsed = null)
    {
        lock (_sync)
        {
            if (_stopped || _syncDisposed) return;
            if (_format == TestDataFormat.FigKey)
            {
                var name = Clean($"{phase.Step} Work={phase.WorkText} {phase.Voltage.ToString("0.###", CultureInfo.InvariantCulture)}V");
                _info.WriteLine($"{time.ToString("yyyy-MM-dd HH':'mm':'ss", CultureInfo.InvariantCulture)},Current Cyc:{round},{station.Module},{station.Dut}," +
                                $"Step:Phase {phaseIndex}/{phaseCount},{name},{dwell.TotalMinutes.ToString("0.000", CultureInfo.InvariantCulture)}min");
                return;
            }

            var acc = phase.Lines.TryGetValue("ACC", out var accOn) && accOn ? "ON" : "OFF";
            var can = phase.Work ? "ON" : "OFF";
            var elapsedSec = (cycleElapsed ?? TimeSpan.Zero).TotalSeconds;
            _info.WriteLine(
                $"{time.ToString("yyyy-MM-dd HH':'mm':'ss", CultureInfo.InvariantCulture)},Current Cyc:{round},Step:{Clean(phase.Step)}_{phaseIndex}," +
                $"电压{phase.Voltage.ToString("0.0", CultureInfo.InvariantCulture)},ACC {acc}/,CAN {can}/," +
                $"{dwell.TotalMinutes.ToString("0.000", CultureInfo.InvariantCulture)}min,Current Cyc:{elapsedSec.ToString("0.000", CultureInfo.InvariantCulture)}s");
        }
    }

    /// <summary>非循环模式下的轮次切换记录。</summary>
    public void WriteRound(DateTime time, int round, int totalRounds, string modeLabel, TimeSpan cycleElapsed)
    {
        lock (_sync)
        {
            if (_stopped || _syncDisposed) return;
            var totalText = totalRounds > 0 ? totalRounds.ToString(CultureInfo.InvariantCulture) : "Unlim";
            _info.WriteLine(
                $"{time.ToString("yyyy-MM-dd HH':'mm':'ss", CultureInfo.InvariantCulture)},Current Cyc:{round},Step:Round_{round}/{totalText}," +
                $"{Clean(modeLabel)},Current Cyc:{cycleElapsed.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture)}s");
        }
    }

    /// <summary>Info 文件结尾：结束时间。样例里结束时间的格式是 yyyy/M/d HH:mm:ss。</summary>
    public void WriteStop(DateTime stopped)
    {
        lock (_sync)
        {
            if (_stopped || _syncDisposed) return;
            _stopped = true;
            _info.WriteLine();
            _info.WriteLine();
            _info.WriteLine();
            var stopText = $"Test Stop: {stopped.ToString("yyyy'/'M'/'d HH':'mm':'ss", CultureInfo.InvariantCulture)}";
            if (_format == TestDataFormat.FigKey) _info.WriteLine(stopText);
            else _info.Write(stopText);
        }
    }

    /// <summary>写入一步的结果；失败的行同时汇总到 Fail.csv。</summary>
    public void WriteRows(DateTime time, EnvironmentReading env, CycleStation station, int round, string function, IEnumerable<FigKeyRow> rows)
    {
        var prefix = string.Join(",",
            time.ToString("yy'/'MM'/'dd HH':'mm':'ss", CultureInfo.InvariantCulture),
            Value(env.Temp), Value(env.Humidity), Value(env.CoolingTemp), Value(env.CoolingFlow),
            station.Module, Clean(station.Dut), round.ToString(CultureInfo.InvariantCulture), Clean(function));
        lock (_sync)
        {
            if (_syncDisposed || !_data.TryGetValue(station.Index, out var writer)) return;
            foreach (var row in rows)
            {
                var line = $"{prefix},{Clean(row.Step)},{Clean(row.Data)},{Clean(row.Min)},{Clean(row.Max)},{Clean(row.Unit)},{row.Result}";
                writer.WriteLine(line);
                DataRows++;
                if (row.Result != "Fail") continue;
                _fail.WriteLine(line);
                FailRows++;
            }
        }
    }

    /// <summary>写入一条脚本 CAN 帧到 <c>CANLOG\Module{N}-CAN{ch}-{yyMMdd}.txt</c>；跨天或超 256MB 自动滚动分卷。</summary>
    public void WriteCanFrame(CycleStation station, int channel, bool isTx, CanFrame frame, DateTime? timestamp = null)
    {
        if (!_enableCanLog) return;
        var time = timestamp ?? DateTime.Now;
        var dateTag = time.ToString("yyMMdd", CultureInfo.InvariantCulture);
        var bytesText = string.Join("\t", frame.Data.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        var dir = isTx ? "TX" : "RX";
        var line = $"{time.ToString("yyyy-MM-dd HH':'mm':'ss.fff", CultureInfo.InvariantCulture)}   {dir}: 0x{frame.Id:X}:{bytesText}";
        lock (_canSync)
        {
            if (_disposed) return;
            var key = (station.Index, channel);
            StreamWriter? openedWriter = null;
            try
            {
                var hasEntry = _canLogs.TryGetValue(key, out var entry);
                if (!hasEntry || entry.DateTag != dateTag || entry.Bytes >= MaxBusLogBytes)
                {
                    int? sameDateCurrentPart = hasEntry && entry.DateTag == dateTag ? entry.Part : null;
                    if (hasEntry)
                    {
                        _canLogs.Remove(key);
                        try { entry.Writer.Dispose(); } catch { }
                    }
                    var baseName = $"Module{station.Index + 1}-CAN{channel}-{dateTag}";
                    var (writer, part, bytes) = OpenBusLogPart(
                        CanLogDirectory,
                        $"{baseName}*.txt",
                        fileName => TryParseCanPart(fileName, baseName),
                        p => p > 0 ? $"{baseName}_p{p + 1}.txt" : $"{baseName}.txt",
                        firstPart: 0,
                        currentPart: sameDateCurrentPart,
                        newLine: "\r\n");
                    openedWriter = writer;
                    entry = (writer, dateTag, part, bytes);
                }
                entry.Writer.WriteLine(line);
                entry.Bytes += line.Length + 2; // CAN 日志内容只含 ASCII。
                _canLogs[key] = entry;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                BusLogWriteFailures++;
                if (_canLogs.Remove(key, out var existing))
                {
                    try { existing.Writer.Dispose(); } catch { }
                }
                if (openedWriter is not null)
                {
                    try { openedWriter.Dispose(); } catch { }
                }
            }
        }
    }

    /// <summary>写入一条 UDS 交互到 <c>CANUDSIDC_LOG\device{dev}_channel{idx}_IDC_LOGModule{N}_{yyyyMMdd_HHmmss}_1.log</c>（LF 换行，超 256MB 自动分卷）。</summary>
    public void WriteUdsExchange(CycleStation station, RawExchange exchange, uint fallbackTxId = 0x756, uint fallbackRxId = 0x7D6)
    {
        if (!_enableCanLog) return;
        var txBytes = TryParseHexBytes(exchange.Request);
        var rxBytes = TryParseHexBytes(exchange.Response);
        if (txBytes.Length == 0 && rxBytes.Length == 0) return;

        var txId = exchange.TxCanId ?? fallbackTxId;
        var rxId = exchange.RxCanId ?? fallbackRxId;
        var txTime = exchange.Time == default ? DateTime.Now : exchange.Time;
        var rxTime = exchange.ElapsedMs > 0 ? txTime.AddMilliseconds(exchange.ElapsedMs) : DateTime.Now;
        if (rxTime < txTime) rxTime = txTime;

        lock (_canSync)
        {
            if (_disposed) return;
            StreamWriter? openedWriter = null;
            try
            {
                var hasEntry = _udsLogs.TryGetValue(station.Index, out var entry);
                if (!hasEntry || entry.Bytes >= MaxBusLogBytes)
                {
                    int? currentPart = hasEntry ? entry.Part : null;
                    if (hasEntry)
                    {
                        _udsLogs.Remove(station.Index);
                        try { entry.Writer.Dispose(); } catch { }
                    }
                    var stamp = _started.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                    var baseName = $"device{_canDeviceIndex}_channel{station.Index}_IDC_LOG{station.Module}_{stamp}";
                    var (writer, part, bytes) = OpenBusLogPart(
                        UdsLogDirectory,
                        $"{baseName}_*.log",
                        fileName => TryParseUdsPart(fileName, baseName),
                        p => $"{baseName}_{p}.log",
                        firstPart: 1,
                        currentPart: currentPart,
                        newLine: "\n");
                    openedWriter = writer;
                    entry = (writer, part, bytes);
                }
                if (txBytes.Length > 0)
                {
                    var l = FormatUdsLogLine(txTime, "TX", txId, txBytes, padByte: 0x00);
                    entry.Writer.WriteLine(l);
                    entry.Bytes += l.Length + 1; // UDS 日志内容只含 ASCII。
                }
                if (rxBytes.Length > 0)
                {
                    var l = FormatUdsLogLine(rxTime, "RX", rxId, rxBytes, padByte: 0x55);
                    entry.Writer.WriteLine(l);
                    entry.Bytes += l.Length + 1;
                }
                _udsLogs[station.Index] = entry;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                BusLogWriteFailures++;
                if (_udsLogs.Remove(station.Index, out var existing))
                {
                    try { existing.Writer.Dispose(); } catch { }
                }
                if (openedWriter is not null)
                {
                    try { openedWriter.Dispose(); } catch { }
                }
            }
        }
    }

    private static string FormatUdsLogLine(DateTime time, string dir, uint canId, byte[] payload, byte padByte)
    {
        byte[] frameBytes;
        int len;
        if (payload.Length <= 7)
        {
            // ISO-TP 单帧：第 0 字节为数据长度 PCI，后续补足 8 字节（TX 填 0x00，RX 填 0x55）
            frameBytes = new byte[8];
            Array.Fill(frameBytes, padByte);
            frameBytes[0] = (byte)payload.Length;
            Array.Copy(payload, 0, frameBytes, 1, payload.Length);
            len = 8;
        }
        else
        {
            frameBytes = payload;
            len = payload.Length;
        }
        var hex = string.Join(" ", frameBytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        return $"{time.ToString("yyyy-MM-dd HH':'mm':'ss.fff", CultureInfo.InvariantCulture)} {dir} 0X{canId:X} {len} {hex} ";
    }

    private static byte[] TryParseHexBytes(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var note = text.IndexOf(" (", StringComparison.Ordinal);
        var clean = note >= 0 ? text[..note] : text;
        clean = clean.Trim();
        if (clean.Length == 0) return [];
        try
        {
            return ScriptFormat.ParseHex(clean);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    /// <summary>向 TDMS 环境文件追加一条采样点（未启用 TDMS 时为空操作）。</summary>
    public void WriteTdmsSample(DateTime time, EnvironmentReading env, IReadOnlyDictionary<int, EnvironmentReading>? stationEnvs = null) =>
        _tdms?.AppendSample(time, env, stationEnvs);

    /// <summary>
    /// 订阅各工位 Hub 的 CAN 帧与 UDS 交互事件并自动写入 <c>CANLOG</c> / <c>CANUDSIDC_LOG</c>。
    /// 返回的句柄在释放时解除全部事件订阅。
    /// </summary>
    public IDisposable AttachStations(IReadOnlyList<CycleStation> stations, uint fallbackTxId = 0x756, uint fallbackRxId = 0x7D6)
    {
        if (!_enableCanLog) return EmptyDisposable.Instance;
        var unsubscribers = new List<Action>(stations.Count * 2);
        foreach (var station in stations)
        {
            var st = station;
            void OnCan(int ch, bool isTx, CanFrame frame) => WriteCanFrame(st, ch, isTx, frame);
            void OnUds(RawExchange ex) => WriteUdsExchange(st, ex, fallbackTxId, fallbackRxId);
            st.Hub.ScriptCanFrame += OnCan;
            st.Hub.UdsExchanged += OnUds;
            unsubscribers.Add(() => st.Hub.ScriptCanFrame -= OnCan);
            unsubscribers.Add(() => st.Hub.UdsExchanged -= OnUds);
        }
        return new ActionDisposable(() =>
        {
            foreach (var u in unsubscribers) u();
        });
    }

    /// <summary>立即采集一条初始 TDMS 样本并按指定周期持续采样；返回释放时触发结束采样的句柄。</summary>
    public void StartTdmsSampling(Func<EnvironmentReading> envProvider, int intervalMs = 2000)
    {
        if (_tdms is null || _disposed || Volatile.Read(ref _tdmsDisposed) != 0) return;
        StopTdmsSampling();
        var periodMs = Math.Max(200, intervalMs);
        try { WriteTdmsSample(DateTime.Now, SafeRead(envProvider)); }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _tdmsWriteFailures);
            System.Diagnostics.Trace.TraceWarning($"Initial TDMS sample write failed: {ex.Message}");
        }
        var cts = new CancellationTokenSource();
        _tdmsCts = cts;
        _tdmsTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(periodMs));
            try
            {
                while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                {
                    try { WriteTdmsSample(DateTime.Now, SafeRead(envProvider)); }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _tdmsWriteFailures);
                        System.Diagnostics.Trace.TraceWarning($"Periodic TDMS sample write failed: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) { }
        });

        static EnvironmentReading SafeRead(Func<EnvironmentReading> fn)
        {
            try { return fn(); }
            catch { return EnvironmentReading.Missing; }
        }
    }

    /// <summary>停止周期采样；Dispose 时也会自动调用。</summary>
    public void StopTdmsSampling()
    {
        var cts = Interlocked.Exchange(ref _tdmsCts, null);
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        try { _tdmsTask?.Wait(500); }
        finally
        {
            cts.Dispose();
            _tdmsTask = null;
        }
    }

    /// <summary>环境量：实测值原样写，缺测写 NaN。</summary>
    public static string Value(double value) => double.IsNaN(value) ? "NaN" : value.ToString("0.###", CultureInfo.InvariantCulture);

    public static string Number(double? value) => value is null ? "" : value.Value.ToString("0.##########", CultureInfo.InvariantCulture);

    /// <summary>样例的 CSV 不加引号，字段里的逗号和换行会破坏列对齐，替换掉。</summary>
    public static string Clean(string? text) =>
        string.IsNullOrEmpty(text) ? "" : text.Replace(',', ';').Replace("\r", " ").Replace("\n", " ").Trim();

    public static string ResultText(TestStatus status) => status switch
    {
        TestStatus.Pass => "Pass",
        TestStatus.Fail or TestStatus.Error => "Fail",
        TestStatus.Aborted => "Abort",
        TestStatus.Skipped => "Skip",
        TestStatus.Warn => "Warn",
        _ => "NotRun",
    };

    /// <summary>
    /// 把一步的结果拆成日志行。有判定项时每个判定项一行（Step No. 是判定项的名称，带实测值和上下限）；
    /// 没有判定项时一行，Data 是收到的响应。字符串判定把期望值同时写进 Limit.Min 和 Limit.Max，与样例里的写法一致。
    /// </summary>
    public static List<FigKeyRow> Rows(TestItemDefinition item, TestResult result)
    {
        var judged = item.Executor switch
        {
            ScriptFormat.UdsExecutor => result.Measurements.Skip(1).ToList(),
            ScriptFormat.CanExecutor => result.Measurements.Skip(2).ToList(),
            ScriptFormat.DbcExecutor => result.Measurements.Where(m => m.Numeric is not null).ToList(),
            ScriptFormat.LabViewExecutor => result.Measurements.Where(m => m.Pass is not null || m.Numeric is not null || !string.IsNullOrEmpty(m.Value)).ToList(),
            // EE/EMC 原生测试项有真实测量指标时逐项写入数据行；脚本 Wait/CanOff 等保持单行摘要
            _ when !item.Executor.StartsWith("script.", StringComparison.OrdinalIgnoreCase) =>
                result.Measurements.Where(m => m.Pass is not null || m.Numeric is not null || !string.IsNullOrEmpty(m.Value)).ToList(),
            _ => new List<Measurement>(),
        };
        var rows = new List<FigKeyRow>(Math.Max(1, judged.Count));
        foreach (var m in judged)
        {
            var expected = m.Expected ?? "";
            rows.Add(new FigKeyRow(m.Name, m.Value,
                m.Min is not null ? Number(m.Min) : expected, m.Max is not null ? Number(m.Max) : expected, m.Unit ?? "",
                m.Pass switch { true => "Pass", false => "Fail", null => "Record" }));
        }
        var failed = result.Status is TestStatus.Fail or TestStatus.Error;
        if (rows.Count > 0 && (!failed || rows.Any(r => r.Result == "Fail"))) return rows;

        // 没有判定项，或者失败原因不在判定项里（超时、响应不符、否定响应）：整步一行
        var data = item.Executor switch
        {
            ScriptFormat.CanExecutor => Frame(result.Raw.LastOrDefault()?.Response),
            ScriptFormat.UdsExecutor => result.Measurements.FirstOrDefault()?.Value ?? "",
            _ => "",
        };
        if (result.Status != TestStatus.Pass && (failed || data.Length == 0)) data = result.Message;
        rows.Add(new FigKeyRow(item.Name, data, "", "", "", ResultText(result.Status)));
        return rows;
    }

    /// <summary>响应帧写成样例的样子：“0x240: 01 00 …”。只发不等的步骤没有数据。</summary>
    private static string Frame(string? response)
    {
        if (string.IsNullOrWhiteSpace(response) || response.TrimStart().StartsWith('(')) return "";
        var text = response;
        var note = text.IndexOf(" (", StringComparison.Ordinal);
        if (note > 0) text = text[..note];
        var colon = text.IndexOf(':');
        return colon > 0 ? $"{text[..colon]}: {text[(colon + 1)..].Trim()}" : text.Trim();
    }

    /// <summary>运行计划（可选调试文件）：实际执行的阶段和步骤、没有执行的步骤及原因。</summary>
    public void WritePlan(IEnumerable<string> lines) => File.WriteAllLines(PlanPath, lines, Gbk);

    public void Dispose()
    {
        var errors = new List<Exception>();
        try
        {
            StopTdmsSampling();
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }

        lock (_canSync)
        {
            if (!_disposed)
            {
                _disposed = true;
                foreach (var entry in _canLogs.Values)
                {
                    try { entry.Writer.Dispose(); }
                    catch (Exception ex) { errors.Add(ex); }
                }
                _canLogs.Clear();
                foreach (var entry in _udsLogs.Values)
                {
                    try { entry.Writer.Dispose(); }
                    catch (Exception ex) { errors.Add(ex); }
                }
                _udsLogs.Clear();
            }
        }

        if (_tdms is not null && Interlocked.Exchange(ref _tdmsDisposed, 1) == 0)
        {
            try { _tdms.Dispose(); }
            catch (Exception ex) { errors.Add(ex); }
        }

        lock (_sync)
        {
            if (!_syncDisposed)
            {
                _syncDisposed = true;
                try { _info?.Dispose(); }
                catch (Exception ex) { errors.Add(ex); }
                try { _fail?.Dispose(); }
                catch (Exception ex) { errors.Add(ex); }
                foreach (var w in _data.Values)
                {
                    try { w.Dispose(); }
                    catch (Exception ex) { errors.Add(ex); }
                }
                _data.Clear();
            }
        }

        if (errors.Count == 1)
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors.Count > 1)
            throw new AggregateException("One or more errors occurred while disposing FigKeyLog.", errors);
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class ActionDisposable(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}

/// <summary>非循环测试（6工位 DV/PV 或单工位 EE/EMC）的模板化数据落盘会话。</summary>
public sealed class NonCycleLogSession : IDisposable
{
    private readonly FigKeyLog _log;
    private readonly Dictionary<int, CycleStation> _stationsByIndex;
    private readonly IDisposable _subscription;
    private readonly object _sync = new();
    private bool _closing;
    private bool _samplerStopped;
    private bool _finalSampleAttempted;
    private bool _subscriptionDisposed;
    private bool _stopWritten;
    private bool _logDisposed;

    public NonCycleLogSession(
        string logRoot,
        DateTime started,
        IReadOnlyList<CycleStation> stations,
        IReadOnlyList<string> slotDuts,
        string sequencePath,
        string systemVersion,
        string testName,
        int totalRounds,
        uint fallbackTxId,
        uint fallbackRxId,
        Func<EnvironmentReading> envProvider)
    {
        _stationsByIndex = stations.ToDictionary(s => s.Index);
        _log = new FigKeyLog(logRoot, started, stations, TestDataFormat.Template, slotDuts, enableCanLog: true, enableTdms: true);
        IDisposable? subscription = null;
        try
        {
            _log.WriteInfoHeader(sequencePath, "", systemVersion, testName, stations, totalRounds, started);
            subscription = _log.AttachStations(stations, fallbackTxId, fallbackRxId);
            _log.StartTdmsSampling(envProvider, intervalMs: 2000);
            _subscription = subscription;
        }
        catch
        {
            try { subscription?.Dispose(); } catch { }
            try { _log.Dispose(); } catch { }
            throw;
        }
    }

    internal NonCycleLogSession(FigKeyLog log, IReadOnlyList<CycleStation> stations, IDisposable subscription)
    {
        _log = log;
        _stationsByIndex = stations.ToDictionary(s => s.Index);
        _subscription = subscription;
    }

    public string Directory => _log.Directory;

    public void BeginRound(int round, int totalRounds, string modeLabel, TimeSpan cycleElapsed)
    {
        lock (_sync)
        {
            if (_closing || _logDisposed) return;
            _log.WriteRound(DateTime.Now, round, totalRounds, modeLabel, cycleElapsed);
        }
    }

    public void RecordItem(int stationIndex, TestItemDefinition item, TestResult result, int round, EnvironmentReading env)
    {
        lock (_sync)
        {
            if (_closing || _logDisposed) return;
            if (!_stationsByIndex.TryGetValue(stationIndex, out var station)) return;
            var function = !string.IsNullOrWhiteSpace(item.Group) ? item.Group : item.Category.ToString();
            _log.WriteRows(DateTime.Now, env, station, round, function, FigKeyLog.Rows(item, result));
        }
    }

    public void Close(Func<EnvironmentReading> envProvider)
    {
        ArgumentNullException.ThrowIfNull(envProvider);
        var errors = new List<Exception>();
        lock (_sync)
        {
            _closing = true;
            if (_samplerStopped && _subscriptionDisposed && (_stopWritten || _logDisposed) && _logDisposed)
                return;

            if (!_samplerStopped)
            {
                try { _log.StopTdmsSampling(); }
                catch (Exception ex) { AddFlattenedError(errors, ex); }
                finally { _samplerStopped = true; }
            }

            if (!_finalSampleAttempted && !_logDisposed)
            {
                _finalSampleAttempted = true;
                try { _log.WriteTdmsSample(DateTime.Now, SafeEnv(envProvider)); }
                catch (Exception ex) { AddFlattenedError(errors, ex); }
            }

            if (!_subscriptionDisposed)
            {
                try { _subscription.Dispose(); }
                catch (Exception ex) { AddFlattenedError(errors, ex); }
                finally { _subscriptionDisposed = true; }
            }

            if (!_stopWritten && !_logDisposed)
            {
                try
                {
                    _log.WriteStop(DateTime.Now);
                    _stopWritten = true;
                }
                catch (Exception ex)
                {
                    AddFlattenedError(errors, ex);
                }
            }

            if (!_logDisposed)
            {
                try { _log.Dispose(); }
                catch (Exception ex) { AddFlattenedError(errors, ex); }
                finally { _logDisposed = true; }
            }
        }

        if (errors.Count == 1)
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors.Count > 1)
            throw new AggregateException("One or more errors occurred while closing NonCycleLogSession.", errors);
    }

    public void Dispose() => Close(() => EnvironmentReading.Missing);

    private static void AddFlattenedError(List<Exception> errors, Exception ex)
    {
        if (ex is AggregateException agg)
            errors.AddRange(agg.Flatten().InnerExceptions);
        else
            errors.Add(ex);
    }

    private static EnvironmentReading SafeEnv(Func<EnvironmentReading> envProvider)
    {
        try { return envProvider(); }
        catch { return EnvironmentReading.Missing; }
    }
}
