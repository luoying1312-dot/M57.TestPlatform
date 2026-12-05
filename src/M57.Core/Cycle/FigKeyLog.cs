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
    /// <summary>
    /// 对齐原 LabVIEW CCU_V1.7 台架的测试数据目录（如 CEA2.0_CDCU_8676_DV_FCT_14V_261116_2026-12-02_200753）：
    /// 目录和文件带脚本名前缀，Data 文件名带 DUT 序号，CANUDSudslog、Error_Log.txt，
    /// 以及每工位 Module{N}\Module{N}_ETH_*（iperf 打流原始输出）与 Module{N}_LVDS（LVDS 采集画面）。
    /// </summary>
    CcuV17,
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
    /// <summary>CCU_V1.7 台架数据表头原文。</summary>
    public const string CcuHeader = "Time,ChamberTemp.(℃）,AmbientTemp(℃）,CoolingTemp.(℃）,CoolingFlow(L/min）,Module No.,DUT No.,Seq. No.,Function,Step No.,Data,Limit.Min,Limit.Max,Unit,Result";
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
    /// <summary>CCU 格式：目录 / 文件名前缀（脚本名，不含扩展名）。</summary>
    private readonly string _namePrefix = "";
    /// <summary>CCU 格式：6 个槽位的 DUT 序号（Info、Data 文件名与 DUT No. 列共用）。</summary>
    private readonly string[] _slots = new string[6];
    private StreamWriter? _errorLog;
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
    public string UdsLogDirectory => Path.Combine(Directory, _format == TestDataFormat.CcuV17 ? "CANUDSudslog" : "CANUDSIDC_LOG");
    public string ErrorLogPath => Path.Combine(Directory, "Error_Log.txt");
    private bool IsCcu => _format == TestDataFormat.CcuV17;
    /// <summary>CCU 格式下文件名前缀（带下划线），其他格式为空。</summary>
    private string FilePrefix => IsCcu && _namePrefix.Length > 0 ? _namePrefix + "_" : "";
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
        int canDeviceIndex = 9,
        string? namePrefix = null)
        : this(root, started, stations, format, slotDuts, enableCanLog, enableTdms, canDeviceIndex, streamFactory: null, namePrefix)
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
        Func<string, FileMode, Stream>? streamFactory,
        string? namePrefix = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _format = format;
        _namePrefix = format == TestDataFormat.CcuV17 ? SafeFileName(namePrefix ?? "") : "";
        string DirName(DateTime t) => $"{FilePrefix}{t.ToString(StampFormat, CultureInfo.InvariantCulture)}";
        // 同一秒内启动两次时顺延，保证一次启动一个目录
        while (System.IO.Directory.Exists(Path.Combine(root, DirName(started))))
            started = started.AddSeconds(1);

        _started = started;
        _slotDuts = slotDuts;
        _enableCanLog = format is TestDataFormat.Template or TestDataFormat.CcuV17 && enableCanLog;
        _canDeviceIndex = canDeviceIndex;
        _streamFactory = streamFactory;
        var resolved = ResolveSlotDuts(stations, slotDuts);
        Array.Copy(resolved, _slots, _slots.Length);

        Stamp = started.ToString(StampFormat, CultureInfo.InvariantCulture);
        Directory = Path.Combine(root, DirName(started));
        System.IO.Directory.CreateDirectory(Directory);
        InfoPath = Path.Combine(Directory, $"{FilePrefix}{Stamp}_Info.txt");
        FailPath = Path.Combine(Directory, $"{FilePrefix}{Stamp}_Fail.csv");
        var header = IsCcu ? CcuHeader : Header;
        try
        {
            _info = Open(InfoPath);
            _fail = Open(FailPath);
            _fail.WriteLine(header);
            foreach (var station in stations)
            {
                if (_data.ContainsKey(station.Index))
                    throw new ArgumentException($"Duplicate log station index {station.Index}.", nameof(stations));
                var writer = _data[station.Index] = Open(DataPath(station));
                writer.WriteLine(header);
            }

            if (_enableCanLog)
            {
                System.IO.Directory.CreateDirectory(CanLogDirectory);
                System.IO.Directory.CreateDirectory(UdsLogDirectory);
            }
            // CCU_V1.7 模板没有 TDMS 环境文件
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
        if (IsCcu)
            return Path.Combine(Directory, $"{FilePrefix}{station.Module}_{SafeFileName(SlotDut(station))}_{Stamp}_Data.csv");
        var tag = _format == TestDataFormat.Template ? station.Module : station.FileTag;
        return Path.Combine(Directory, $"{tag}_{Stamp}_Data.csv");
    }

    /// <summary>工位的 DUT 序号：优先取槽位 DUT 设置，没有则用工位配置，再没有用工位号。</summary>
    private string SlotDut(CycleStation station)
    {
        var dut = station.Index is >= 0 and < 6 ? _slots[station.Index] : "";
        if (string.IsNullOrWhiteSpace(dut)) dut = station.Dut?.Trim() ?? "";
        return dut.Length > 0 ? dut : (station.Index + 1).ToString(CultureInfo.InvariantCulture);
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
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
            if (IsCcu)
            {
                // CCU_V1.7：Test Name 是脚本名加下划线，DUT No. 后换行逐个列出 Module{N}_{DUT}
                _info.WriteLine($"Test Name: {(_namePrefix.Length > 0 ? _namePrefix : testName)}_");
                _info.WriteLine("DUT No.: ");
                for (var i = 0; i < _slots.Length; i++)
                    _info.WriteLine($"Module{i + 1}_{_slots[i]}");
                _info.WriteLine("_");
                _info.WriteLine();
                _info.WriteLine();
                _info.WriteLine($"Test Start: {started.ToString("yyyy-MM-dd HH':'mm':'ss", CultureInfo.InvariantCulture)}");
                _info.WriteLine();
                _info.WriteLine();
                return;
            }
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

            if (IsCcu)
            {
                // CCU_V1.7：每轮开始记一行 "时间-----测试-----轮次"
                if (phaseIndex == 1)
                    _info.WriteLine($"{time.ToString("yyyy-MM-dd HH':'mm':'ss", CultureInfo.InvariantCulture)}-----测试-----{round}");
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
        var prefix = IsCcu
            // CCU_V1.7：行首制表符，时间带毫秒，DUT No. 为槽位 DUT 序号
            ? "\t" + string.Join(",",
                time.ToString("yy'/'MM'/'dd HH':'mm':'ss'.'fff", CultureInfo.InvariantCulture),
                Value(env.Temp), Value(env.Humidity), Value(env.CoolingTemp), Value(env.CoolingFlow),
                station.Module, Clean(SlotDut(station)), round.ToString(CultureInfo.InvariantCulture), Clean(function))
            : string.Join(",",
                time.ToString("yy'/'MM'/'dd HH':'mm':'ss", CultureInfo.InvariantCulture),
                Value(env.Temp), Value(env.Humidity), Value(env.CoolingTemp), Value(env.CoolingFlow),
                station.Module, Clean(station.Dut), round.ToString(CultureInfo.InvariantCulture), Clean(function));
        lock (_sync)
        {
            if (_syncDisposed || !_data.TryGetValue(station.Index, out var writer)) return;
            foreach (var row in rows)
            {
                if (IsCcu && row.Result != "Fail" &&
                    (row.Result != "Pass" || (string.IsNullOrWhiteSpace(row.Min) && string.IsNullOrWhiteSpace(row.Max))))
                    continue;
                var line = $"{prefix},{Clean(row.Step)},{Clean(row.Data)},{Clean(row.Min)},{Clean(row.Max)},{Clean(row.Unit)},{row.Result}";
                writer.WriteLine(line);
                DataRows++;
                if (row.Result != "Fail") continue;
                _fail.WriteLine(line);
                FailRows++;
            }
        }
    }

    public void WriteStepResult(DateTime time, EnvironmentReading env, CycleStation station, int round,
        string function, TestItemDefinition item, TestResult result)
    {
        WriteStepArtifacts(time, station, item, result);
        var type = item.Params.GetString("lv_type").Trim();
        if (IsCcu && type.StartsWith("TSNS", StringComparison.OrdinalIgnoreCase)) return;

        var rows = Rows(item, result);
        if (IsCcu)
        {
            var command = item.Params.GetString("lv_command").Trim();
            if (type.StartsWith("TSNR", StringComparison.OrdinalIgnoreCase) && command.Length > 0)
            {
                for (var i = 0; i < rows.Count; i++)
                    rows[i] = rows[i] with { Step = command };
            }
            else if (rows.All(row => row.Min.Length == 0 && row.Max.Length == 0) &&
                     result.Status is TestStatus.Pass or TestStatus.Fail &&
                     (IsLinCheck(type) || (item.Executor == ScriptFormat.CanExecutor &&
                         !string.IsNullOrWhiteSpace(item.Params.GetString("respond")))))
            {
                // CCU 台架以布尔判定记录 LIN 注册结果与 CAN 响应匹配。
                rows = [new FigKeyRow(IsLinCheck(type) ? type : item.Name, result.Status == TestStatus.Pass ? "1" : "0",
                    "1", "1", "bool", ResultText(result.Status))];
            }
        }
        WriteRows(time, env, station, round, function, rows);

        static bool IsLinCheck(string type) =>
            type.Length == 4 && type.StartsWith("LIN", StringComparison.OrdinalIgnoreCase) && type[3] is >= '1' and <= '4';
    }

    /// <summary>RawExchange.Channel：执行器附带的 iperf3 打流原始输出（Request = 交换机上的日志文件名，Response = 全文）。</summary>
    public const string IperfLogChannel = "IperfLog";

    /// <summary>
    /// CCU_V1.7：一步执行完后写入附带的记录——
    /// 步骤报错写 Error_Log.txt（"时间_Module{N} 类型 命令_ 错误码"）；
    /// 以太网打流写 Module{N}\Module{N}_{命令}\{交换机日志文件名}。其他格式为空操作。
    /// </summary>
    public void WriteStepArtifacts(DateTime time, CycleStation station, TestItemDefinition item, TestResult result)
    {
        if (!IsCcu) return;
        var lvType = item.Params.GetString("lv_type").Trim();
        var command = item.Params.GetString("lv_command").Trim();
        try
        {
            foreach (var raw in result.Raw.Where(r => r.Channel == IperfLogChannel))
            {
                var tag = SafeFileName(command.Length > 0 ? command : lvType);
                var dir = Path.Combine(Directory, station.Module, $"{station.Module}_{tag}");
                System.IO.Directory.CreateDirectory(dir);
                var name = SafeFileName(Path.GetFileName(raw.Request ?? ""));
                if (name.Length == 0) name = $"{station.Module}_{time:yyyy-MM-dd_HHmmss}_{tag}.txt";
                File.WriteAllText(Path.Combine(dir, name), (raw.Response ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n"), Gbk);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { BusLogWriteFailures++; }

        if (result.Status != TestStatus.Error) return;
        lock (_sync)
        {
            if (_syncDisposed) return;
            try
            {
                _errorLog ??= OpenAppend(ErrorLogPath, "\r\n").Writer;
                _errorLog.WriteLine($"{time.ToString("yyyy-MM-dd HH':'mm':'ss", CultureInfo.InvariantCulture)}_{station.Module} {Clean(lvType)} {Clean(command)}_ {ErrorCode(result.Message)}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { BusLogWriteFailures++; }
        }
    }

    /// <summary>保留设备错误码；缺少数字错误码时用 -1 表示未分类错误，详细诊断仍保存在执行日志。</summary>
    internal static string ErrorCode(string? message)
    {
        var text = message ?? "";
        var m = System.Text.RegularExpressions.Regex.Match(text, @"(?:\brc\s*=\s*|\bfailed\s*\(\s*|\berror\s+|\bcode\s+)(-?[0-9]+)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (m.Success) return m.Groups[1].Value;
        return "-1";
    }

    /// <summary>
    /// CCU_V1.7：把本次运行期间各工位 LVDS 比对采集到的画面复制到
    /// Module{N}\Module{N}_LVDS\Module{N}_{名称}_J{卡}_CH{通道}\（名称取自脚本 LvdsStartComp，如 ABT-LvdsComp）。
    /// 脚本里有的通道即使没有图片也建目录，与原台架一致。返回复制的图片数。
    /// </summary>
    public int CollectLvdsImages(IReadOnlyList<CycleStation> stations, IEnumerable<TestItemDefinition> scriptItems)
    {
        if (!IsCcu) return 0;
        var labels = LvdsImageStore.FullLabelsFromScript(scriptItems);
        if (labels.Count == 0) return 0;
        var copied = 0;
        foreach (var station in stations)
        foreach (var ((card, channel), label) in labels)
        {
            try
            {
                var target = Path.Combine(Directory, station.Module, $"{station.Module}_LVDS",
                    $"{station.Module}_{SafeFileName(label)}_J{card + 1}_CH{channel}");
                System.IO.Directory.CreateDirectory(target);
                foreach (var image in LvdsImageStore.ImagesSince(station.Index, card, channel, _started))
                {
                    var dest = Path.Combine(target, Path.GetFileName(image));
                    if (File.Exists(dest)) continue;
                    File.Copy(image, dest);
                    copied++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { BusLogWriteFailures++; }
        }
        return copied;
    }

    /// <summary>写入一条脚本 CAN 帧到 <c>CANLOG\Module{N}-CAN{ch}-{yyMMdd}.txt</c>；跨天或超 256MB 自动滚动分卷。</summary>
    public void WriteCanFrame(CycleStation station, int channel, bool isTx, CanFrame frame, DateTime? timestamp = null)
        => WriteCanFrame(station, channel, isTx, frame, timestamp, periodMs: null);

    private void WriteCanFrame(CycleStation station, int channel, bool isTx, CanFrame frame, DateTime? timestamp, int? periodMs)
    {
        if (!_enableCanLog) return;
        var time = timestamp ?? DateTime.Now;
        var dateTag = time.ToString("yyMMdd", CultureInfo.InvariantCulture);
        var bytesText = string.Join("\t", frame.Data.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        var dir = isTx ? "TX" : "RX";
        var suffix = periodMs is int ms ? FormattableString.Invariant($"_CYC_{ms}ms") : "";
        var line = $"{time.ToString("yyyy-MM-dd HH':'mm':'ss.fff", CultureInfo.InvariantCulture)}   {dir}: 0x{frame.Id:X}:{bytesText}{suffix}";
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
                    // CCU_V1.7：device{2N}_channel0_udslogModule{N}_...（每工位一张 CAN 卡，诊断在 0 通道）
                    var baseName = IsCcu
                        ? $"device{2 * (station.Index + 1)}_channel0_udslog{station.Module}_{stamp}"
                        : $"device{_canDeviceIndex}_channel{station.Index}_IDC_LOG{station.Module}_{stamp}";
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
                    var l = IsCcu && exchange.RxCanData is { Length: > 0 } frame
                        ? FormatUdsFrame(rxTime, "RX", rxId, frame)
                        : FormatUdsLogLine(rxTime, "RX", rxId, rxBytes, padByte: IsCcu ? (byte)0xCC : (byte)0x55);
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

        if (payload.Length <= 7)
        {
            // 没有线上的完整帧时，按输出格式重建短 ISO-TP 帧。
            frameBytes = new byte[8];
            Array.Fill(frameBytes, padByte);
            frameBytes[0] = (byte)payload.Length;
            Array.Copy(payload, 0, frameBytes, 1, payload.Length);
        }
        else
        {
            frameBytes = payload;
        }
        return FormatUdsFrame(time, dir, canId, frameBytes);
    }

    private static string FormatUdsFrame(DateTime time, string dir, uint canId, byte[] frame)
    {
        var hex = string.Join(" ", frame.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        return $"{time.ToString("yyyy-MM-dd HH':'mm':'ss.fff", CultureInfo.InvariantCulture)} {dir} 0X{canId:X} {frame.Length} {hex} ";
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
            void OnScriptCan(int ch, bool isTx, CanFrame frame, int? periodMs) =>
                WriteCanFrame(st, ch, isTx, frame, timestamp: null, periodMs);
            if (IsCcu)
            {
                st.Hub.ScriptCanMatchedFrame += OnScriptCan;
                unsubscribers.Add(() => st.Hub.ScriptCanMatchedFrame -= OnScriptCan);
            }
            else
            {
                st.Hub.ScriptCanFrame += OnCan;
                unsubscribers.Add(() => st.Hub.ScriptCanFrame -= OnCan);
            }
            st.Hub.UdsExchanged += OnUds;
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
                try { _errorLog?.Dispose(); }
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
            _log.WriteStepResult(DateTime.Now, env, station, round, function, item, result);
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
