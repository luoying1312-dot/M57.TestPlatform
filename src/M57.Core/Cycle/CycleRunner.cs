using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using M57.Core.Bench;
using M57.Core.Comm.Instruments;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Cycle;

/// <summary>一步在循环里的用途。</summary>
public enum CycleStage { Prepare, Work, SleepEnter, SleepRepeat }

/// <summary>循环计划里的一步：用途、定义、能否执行。</summary>
public sealed record CyclePlanStep(CycleStage Stage, TestItemDefinition Item, bool Selected = true)
{
    /// <summary>资料齐全，可以执行。</summary>
    public bool Available => !ExcelScriptLoader.IsUnavailable(Item);
    /// <summary>这次运行会执行：资料齐全并且被选中。缺资料的步骤即使被勾选也不执行。</summary>
    public bool Executable => Available && Selected;
}

/// <summary>
/// 循环测试各阶段实际执行的步骤。工作步骤来自 TestGroup 启用的分组；
/// 准备和休眠步骤来自没有启用的表（如 Initial、Sleep），由循环配置显式指定，不会自动执行。
/// </summary>
public sealed partial class CycleSequences
{
    [GeneratedRegex(@"^Current_Q\d?$", RegexOptions.IgnoreCase)]
    private static partial Regex QuiescentRegex();

    public string PrepareSheet { get; init; } = "";
    public string SleepSheet { get; init; } = "";
    /// <summary>休眠表里从哪一行开始是重复执行的部分（静态电流测量）；0 表示没有重复部分。</summary>
    public int SleepRepeatRow { get; init; }
    /// <summary>全部步骤，含缺资料不执行的（界面和计划文件按它显示）。</summary>
    public List<CyclePlanStep> Steps { get; init; } = new();

    public List<TestItemDefinition> Executable(CycleStage stage) => Steps.Where(s => s.Stage == stage && s.Executable).Select(s => s.Item).ToList();
    /// <summary>因为缺资料而不执行的步骤。</summary>
    public List<CyclePlanStep> NotExecuted => Steps.Where(s => !s.Available).ToList();

    public static string FunctionName(CycleStage stage) => stage switch
    {
        CycleStage.Prepare => "Initial",
        CycleStage.Work => "Main",
        _ => "Sleep",
    };

    /// <param name="script">原有台架工作簿。</param>
    /// <param name="work">工作阶段的全部步骤（TestGroup 启用的分组），含缺资料的。</param>
    /// <param name="prepareSheet">准备步骤所在的表；留空表示不执行准备步骤。</param>
    /// <param name="sleepSheet">休眠步骤所在的表；留空表示休眠阶段只保持供电。</param>
    /// <param name="sleepRepeatRow">休眠表里重复部分的起始行；0 表示自动（第一条静态电流测量 Current_Q 所在的行）。</param>
    /// <param name="selected">工作步骤是否被选中（界面上的勾选）；为 null 时按步骤的默认勾选。</param>
    public static CycleSequences Build(TestScript script, IEnumerable<TestItemDefinition> work, string prepareSheet, string sleepSheet, int sleepRepeatRow = 0,
        Func<TestItemDefinition, bool>? selected = null)
    {
        var steps = new List<CyclePlanStep>();
        if (script.IsFigKeySequence)
        {
            steps.AddRange(script.AuxSheets.GetValueOrDefault("Initial", []).Select(i => new CyclePlanStep(CycleStage.Prepare, i)));
            steps.AddRange(work.Select(i => new CyclePlanStep(CycleStage.Work, i, selected?.Invoke(i) ?? i.DefaultSelected)));
            steps.AddRange(script.AuxSheets.GetValueOrDefault("SleepSetup", []).Select(i => new CyclePlanStep(CycleStage.SleepEnter, i)));
            steps.AddRange(script.AuxSheets.GetValueOrDefault("Sleep", []).Select(i => new CyclePlanStep(CycleStage.SleepRepeat, i)));
            return new CycleSequences { Steps = steps, PrepareSheet = script.AuxSheets.ContainsKey("Initial") ? "Initial" : "",
                SleepSheet = script.AuxSheets.ContainsKey("Sleep") ? "Sleep" : "" };
        }
        if (prepareSheet.Length > 0)
        {
            if (!script.AuxSheets.TryGetValue(prepareSheet, out var prepare))
                throw new ScriptFormatException($"The prepare sheet '{prepareSheet}' is not a step sheet in {script.Name}, or it is already enabled in TestGroup");
            steps.AddRange(prepare.Select(i => new CyclePlanStep(CycleStage.Prepare, i)));
        }
        steps.AddRange(work.Select(i => new CyclePlanStep(CycleStage.Work, i, selected?.Invoke(i) ?? i.DefaultSelected)));
        var repeatRow = 0;
        if (sleepSheet.Length > 0)
        {
            if (!script.AuxSheets.TryGetValue(sleepSheet, out var sleep))
                throw new ScriptFormatException($"The sleep sheet '{sleepSheet}' is not a step sheet in {script.Name}, or it is already enabled in TestGroup");
            repeatRow = sleepRepeatRow > 0 ? sleepRepeatRow
                : sleep.FirstOrDefault(i => QuiescentRegex().IsMatch(i.Params.GetString("src_type")))?.Params.GetInt("src_row", 0) ?? 0;
            foreach (var item in sleep)
            {
                var repeat = repeatRow > 0 && item.Params.GetInt("src_row", 0) >= repeatRow;
                steps.Add(new CyclePlanStep(repeat ? CycleStage.SleepRepeat : CycleStage.SleepEnter, item));
            }
        }
        return new CycleSequences { PrepareSheet = prepareSheet, SleepSheet = sleepSheet, SleepRepeatRow = repeatRow, Steps = steps };
    }
}

/// <summary>循环测试的运行参数。</summary>
public sealed class CycleOptions
{
    public int Rounds { get; set; } = 1;
    /// <summary>起始轮次（对应 LabVIEW Config.vi 的 Start Cycle，1 表示从第 1 轮开始）。</summary>
    public int StartRound { get; set; } = 1;
    /// <summary>轮数的来源（表内 Cycle No. 还是界面覆盖），写进计划文件。</summary>
    public string RoundsSource { get; set; } = "cycle table";
    /// <summary>循环表的 Interval Time(s) 为空时使用的间隔（秒）。</summary>
    public double DefaultIntervalSec { get; set; } = 60;
    /// <summary>时间倍率：驻留、等待、间隔和序列里的延时都除以它。只允许在仿真模式下大于 1。</summary>
    public double TimeScale { get; set; } = 1;
    /// <summary>达到限时后跑完当前轮再收尾，仅用于仿真耐久验证。</summary>
    public TimeSpan? DurationLimit { get; set; }
    /// <summary>TestLog 目录。</summary>
    public string LogRoot { get; set; } = "";
    public string SequencePath { get; set; } = "";
    public string CyclePath { get; set; } = "";
    public string SystemVersion { get; set; } = "";
    public string TestName { get; set; } = "";
    public OutputEndState NormalEnd { get; set; } = new();
    public OutputEndState AbortEnd { get; set; } = new();
    public int SettleMs { get; set; }
    /// <summary>环境量的来源；为 null 或缺测时日志里写 NaN。</summary>
    public Func<EnvironmentReading>? Environment { get; set; }
    /// <summary>每个工作阶段开始时都执行准备步骤（休眠之后需要重新唤醒）；false 时只在第一个工作阶段执行。</summary>
    public bool PrepareEachWorkPhase { get; set; } = true;
    /// <summary>写进计划文件的附加说明（台架配置摘要等）。</summary>
    public List<string> Notes { get; } = new();
    /// <summary>TestLog 输出格式，默认为客户 UTS 模板格式。</summary>
    public TestDataFormat LogFormat { get; set; } = TestDataFormat.Template;
    /// <summary>6 个工位槽位的 DUT 编号（对应 Info.txt 中的 Module1_~Module6_）。</summary>
    public IReadOnlyList<string>? SlotDuts { get; set; }
    /// <summary>是否写入 CANLOG 与 CANUDSIDC_LOG 通信报文日志。</summary>
    public bool SaveCanLog { get; set; } = true;
    /// <summary>是否写入 TDMS_Data 环境采样文件。</summary>
    public bool SaveTdms { get; set; } = true;
    /// <summary>UDS 通道日志文件名里的设备号（默认 device9）。</summary>
    public int CanDeviceIndex { get; set; } = 9;
    /// <summary>TDMS 环境采样周期（毫秒），默认 2000ms。</summary>
    public int TdmsSampleIntervalMs { get; set; } = 2000;
}

/// <summary>界面显示用的当前阶段。</summary>
public sealed record CyclePhaseState(int Round, int TotalRounds, int PhaseIndex, int PhaseCount, PowerCyclePhase Phase, DateTime Started, DateTime Deadline, TimeSpan Dwell)
{
    /// <summary>单调时钟时间戳（用于不受系统校时影响的剩余时间计算）。</summary>
    public long StartedTimestamp { get; init; }
    /// <summary>按时间倍率缩放后的实际驻留时长。</summary>
    public TimeSpan EffectiveDwell { get; init; }
}

/// <summary>执行过的一个阶段（验证阶段顺序和切换时刻用）。</summary>
public sealed class CyclePhaseRecord
{
    public int Round { get; init; }
    public string Step { get; init; } = "";
    public bool Work { get; init; }
    public double Voltage { get; init; }
    public DateTime Started { get; init; }
    public DateTime Ended { get; set; }
    public TimeSpan PlannedDwell { get; init; }
    /// <summary>各工位在这个阶段里完整执行的遍数。</summary>
    public Dictionary<int, int> Passes { get; } = new();
}

public sealed class CycleSummary
{
    public string LogDirectory { get; set; } = "";
    public int RoundsPlanned { get; set; }
    public int RoundsCompleted { get; set; }
    public bool DurationLimitReached { get; set; }
    public bool Aborted { get; set; }
    /// <summary>所有工位都执行到脚本 TestStop，测试按脚本提前正常结束。</summary>
    public bool TestStopped { get; set; }
    public bool EndStateCleanupFailed { get; set; }
    public string Error { get; set; } = "";
    public int PassSteps { get; set; }
    public int FailSteps { get; set; }
    public int WarnSteps { get; set; }
    public int SkipSteps { get; set; }
    public int DataRows { get; set; }
    public int FailRows { get; set; }
    public int BusLogWriteFailures { get; set; }
    public IReadOnlyList<CycleStationTotals> Stations { get; set; } = [];
    /// <summary>缺资料、没有执行的步骤数（按步骤定义计，不按遍数）。</summary>
    public int NotExecutedSteps { get; set; }
    public IReadOnlyList<CycleUnavailableStep> UnavailableSteps { get; set; } = [];
    /// <summary>在驻留时间内未完整跑完首遍必需步骤的（工位 × 阶段）次数。</summary>
    public int IncompletePhases { get; set; }
    /// <summary>长周期内存中最多保留的最近阶段记录数（全量阶段明细均实时落盘于 Info.txt）。</summary>
    public const int MaxRetainedPhaseRecords = 2000;
    public int TotalPhasesExecuted { get; set; }
    public List<CyclePhaseRecord> Phases { get; } = new();
    public DateTime Started { get; set; }
    public DateTime Stopped { get; set; }

    /// <summary>
    /// 总体结论。有步骤因缺资料没有执行或阶段首遍必需步骤未跑完时，全部通过也只算 PARTIAL，不报 PASS。
    /// </summary>
    public string Overall => Error.Length > 0 ? "ERROR" : Aborted ? "ABORT" : FailSteps > 0 ? "FAIL"
        : PassSteps == 0 ? (WarnSteps > 0 ? "WARN" : "N/A")
        : (NotExecutedSteps > 0 || IncompletePhases > 0) ? "PARTIAL" : "PASS";
}

public sealed record CycleStationTotals(int Index, int Pass, int Fail, int Warn, int Skip);
public sealed record CycleUnavailableStep(string Id, string Stage, string Sheet, int Row, string Need, string Reason, bool Selected);

/// <summary>
/// 循环调度：按循环表逐阶段设置电压和供电线路，Work=ON 的阶段在驻留期间重复执行工作序列，
/// Work=OFF 的阶段执行一次休眠步骤后重复测量静态电流。阶段到点后等当前步骤完成再切换。
/// 各工位并行执行，共用一台电源和一组继电器；日志按 FigKey TestLog 的格式写在同一个目录里。
/// </summary>
public sealed class CycleRunner
{
    private readonly ProductProfile _profile;
    private readonly TestProject _project;
    private readonly ExecutorRegistry _registry;
    private readonly IPowerSupply? _psu;
    private readonly IRelayBoard? _relays;
    /// <summary>本次运行中已执行到脚本 TestStop 的工位：这些工位不再跑后续的遍、阶段和轮次。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _testStopped = new();

    /// <summary>脚本里的 TestStop 步骤（原有台架工作簿 Type=TestStop）。</summary>
    internal static bool IsTestStop(TestItemDefinition item) =>
        item.Params.GetString("lv_type").Trim().Equals("TestStop", StringComparison.OrdinalIgnoreCase);

    public CycleRunner(ProductProfile profile, TestProject project, IPowerSupply? powerSupply, IRelayBoard? relays, ExecutorRegistry? registry = null)
    {
        _profile = profile;
        _project = project;
        _psu = powerSupply;
        _relays = relays;
        _registry = registry ?? ExecutorRegistry.CreateDefault();
    }

    /// <summary>(日志, 工位序号)。工位序号为 -1 表示调度器或共享电源的日志。</summary>
    public event Action<LogEntry, int>? Log;
    public event Action<string>? LogDirectoryCreated;
    public event Action<CyclePhaseState>? PhaseChanged;
    public event Action<int, TestItemDefinition, CycleStage>? ItemStarted;
    public event Action<int, TestItemDefinition, TestResult, CycleStage>? ItemFinished;

    private void Write(string level, string message, int station = -1) => Log?.Invoke(new LogEntry(DateTime.Now, "", level, message), station);

    private static string Minutes(TimeSpan t) => t.TotalMinutes.ToString("0.###", CultureInfo.InvariantCulture);

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";

    public async Task<CycleSummary> RunAsync(PowerCyclePlan plan, CycleSequences sequences, IReadOnlyList<CycleStation> stations,
        CycleOptions options, CancellationToken ct = default)
    {
        if (stations.Count == 0) throw new TestSetupException("Enable at least one station");
        if (options.Rounds < 1) throw new TestSetupException("The number of rounds must be at least 1");
        if (options.StartRound < 1 || options.StartRound > options.Rounds)
            throw new TestSetupException($"Start cycle ({options.StartRound}) must be between 1 and total cycles ({options.Rounds})");
        if (!(options.TimeScale >= 1) || !double.IsFinite(options.TimeScale)) throw new TestSetupException("The time scale must be 1 or greater");
        if (options.TimeScale > 1 && stations.Any(s => !s.Hub.Simulated))
            throw new TestSetupException("A shortened time scale is only allowed in simulation");
        if (options.DurationLimit is { } duration &&
            (duration <= TimeSpan.Zero || stations.Any(s => !s.Hub.Simulated)))
            throw new TestSetupException("A positive duration limit is only allowed in simulation");

        var scale = options.TimeScale;
        TimeSpan Scaled(TimeSpan t) => TimeSpan.FromTicks((long)(t.Ticks / scale));
        var phases = plan.PhasesPerRound();
        _testStopped.Clear();
        var started = DateTime.Now;
        var unavailable = sequences.NotExecuted.Select(step =>
        {
            var p = step.Item.Params;
            return new CycleUnavailableStep(step.Item.Id, step.Stage.ToString(), p.GetString("src_sheet"),
                p.GetInt("src_row", 0), p.GetString("need"), p.GetString("reason"), step.Selected);
        }).ToArray();
        var summary = new CycleSummary
        {
            RoundsPlanned = options.Rounds - options.StartRound + 1,
            Started = started,
            NotExecutedSteps = unavailable.Length,
            UnavailableSteps = unavailable,
        };

        // 每个阶段用到的步骤；缩短时长的仿真里，序列自带的延时同比例缩短
        var lists = Enum.GetValues<CycleStage>().ToDictionary(s => s, s => sequences.Executable(s).Select(i => ScaleWait(i.Clone(), scale)).ToList());
        if (stations.Any(station => !station.Hub.Simulated))
            Cmw100Step.ValidateHardwareRun(stations.Count, lists.Values.SelectMany(items => items), _project.Uts);
        var testName = options.TestName.Length > 0 ? options.TestName : $"{Path.GetFileNameWithoutExtension(options.SequencePath)} + {plan.Name}";

        using var log = new FigKeyLog(options.LogRoot, started, stations, options.LogFormat, options.SlotDuts,
            enableCanLog: options.SaveCanLog, enableTdms: options.SaveTdms, canDeviceIndex: options.CanDeviceIndex,
            namePrefix: Path.GetFileNameWithoutExtension(options.SequencePath));
        summary.LogDirectory = log.Directory;
        LogDirectoryCreated?.Invoke(log.Directory);
        log.WriteInfoHeader(options.SequencePath, options.CyclePath, options.SystemVersion, testName, stations, options.Rounds, started);
        if (options.LogFormat == TestDataFormat.FigKey)
            log.WritePlan(PlanLines(plan, sequences, stations, options, phases, started));
        using var busSub = log.AttachStations(stations, (uint)_profile.Diag.CanRequestId, (uint)_profile.Diag.CanResponseId);
        if (options.SaveTdms)
            log.StartTdmsSampling(options.Environment ?? (() => EnvironmentReading.Missing), options.TdmsSampleIntervalMs);
        Write("INFO", $"===== Cycle test started: {options.Rounds} round(s) ({options.RoundsSource}), {phases.Count} phases per round, " +
                      $"{Minutes(plan.RoundDwell)} min per round{(scale > 1 ? $", time scale {scale:0.###}x (simulation)" : "")}, {stations.Count} station(s) =====");
        Write("INFO", $"Log directory: {log.Directory}");
        Write("INFO", $"Steps per pass: prepare {lists[CycleStage.Prepare].Count}, work {lists[CycleStage.Work].Count}, sleep entry {lists[CycleStage.SleepEnter].Count}, " +
                      $"sleep repeat {lists[CycleStage.SleepRepeat].Count}. Not executed for lack of bench data: {sequences.NotExecuted.Count}");

        var clock = Stopwatch.StartNew();
        var prepared = new HashSet<int>();
        var stationCounts = stations.ToDictionary(station => station.Index, _ => new int[4]); // pass, fail, warn, skip
        var incompletePhases = 0;
        var declaredLines = plan.DeclaredLines.Count > 0 ? plan.DeclaredLines : BenchConfig.SupplyLines;
        PowerCyclePhase? lastPhase = null;
        var supplyStarted = false;
        var canErrorHandlers = new List<(CycleStation Station, Action<string> Handler)>(stations.Count);
        var figKeyContexts = new Dictionary<int, TestContext>();
        foreach (var station in stations)
        {
            void Handler(string message) => Write("ERROR", message, station.Index);
            station.Hub.ScriptCanError += Handler;
            canErrorHandlers.Add((station, Handler));
        }
        try
        {
            var figKeyItems = lists.Values.SelectMany(steps => steps).ToArray();
            if (figKeyItems.Any(item => item.IsFigKeyStep))
            {
                var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var station in stations)
                {
                    var ctx = ScriptDebugRunner.CreateContext(station.Hub, _profile, _project, e => Log?.Invoke(e, station.Index));
                    var compatibility = FigKeyRun.Attach(figKeyItems, ctx)!;
                    figKeyContexts.Add(station.Index, ctx);
                    await compatibility.PrepareAsync(ct, activeKeys).ConfigureAwait(false);
                }
            }
            var allTestStopped = false;
            for (var round = options.StartRound; round <= options.Rounds; round++)
            {
                var roundStartElapsed = clock.Elapsed;
                for (var index = 0; index < phases.Count; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    var phase = phases[index];
                    supplyStarted = true;
                    await ApplySupplyAsync(phase, lastPhase, declaredLines, options.SettleMs, ct).ConfigureAwait(false);
                    lastPhase = phase;

                    var dwell = Scaled(phase.Dwell);
                    var phaseStart = DateTime.Now;
                    var phaseStartElapsed = clock.Elapsed;
                    var deadline = phaseStartElapsed + dwell;
                    var record = new CyclePhaseRecord
                    {
                        Round = round, Step = phase.Step, Work = phase.Work, Voltage = phase.Voltage, Started = phaseStart, Ended = phaseStart, PlannedDwell = phase.Dwell,
                    };
                    lock (summary.Phases)
                    {
                        summary.TotalPhasesExecuted++;
                        if (summary.Phases.Count >= CycleSummary.MaxRetainedPhaseRecords)
                            summary.Phases.RemoveRange(0, summary.Phases.Count - CycleSummary.MaxRetainedPhaseRecords + 1);
                        summary.Phases.Add(record);
                    }
                    var cycleElapsed = phaseStartElapsed - roundStartElapsed;
                    if (options.LogFormat == TestDataFormat.FigKey)
                    {
                        foreach (var station in stations) log.WritePhase(phaseStart, round, station, index + 1, phases.Count, phase, phase.Dwell, cycleElapsed);
                    }
                    else if (stations.Count > 0)
                    {
                        log.WritePhase(phaseStart, round, stations[0], index + 1, phases.Count, phase, phase.Dwell, cycleElapsed);
                    }
                    Write("INFO", $"Round {round}/{options.Rounds}, phase {phase.Step} ({index + 1}/{phases.Count}): {phase.Voltage:0.###} V, Work={phase.WorkText}, " +
                                  $"{phase.LinesText}, dwell {Minutes(phase.Dwell)} min{(scale > 1 ? $" (runs {dwell.TotalSeconds:0.#} s)" : "")}" +
                                  (phase.WaitSec > 0 ? $", wait {phase.WaitSec:0.###} s before testing (inside the dwell time)" : "") +
                                  (phase.RunOnce ? ", exit after the first pass" : ""));
                    PhaseChanged?.Invoke(new CyclePhaseState(round, options.Rounds, index + 1, phases.Count, phase, phaseStart, phaseStart + dwell, phase.Dwell)
                    {
                        StartedTimestamp = Stopwatch.GetTimestamp(),
                        EffectiveDwell = dwell,
                    });

                    var prepareNow = phase.Work && lists[CycleStage.Prepare].Count > 0;
                    var roundNumber = round;
                    using var phaseCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var phaseToken = phaseCancellation.Token;
                    ExceptionDispatchInfo? firstFailure = null;
                    // 共享程控电源：登记本阶段并行的工位，脚本里的调压步骤（如 BUB_Sleep_8V / BUB_Sleep_N）等所有工位到齐后统一执行；
                    // 工位结束本阶段即退出同步，不再让其他工位等它
                    var phaseBench = stations.Count > 1 ? stations.Select(s => s.Hub.SharedBench).FirstOrDefault(b => b is not null) : null;
                    phaseBench?.BeginRun(stations.Select(s => s.Index), phaseToken);
                    var tasks = stations.Select(station => Task.Run(async () =>
                    {
                        try
                        {
                            phaseToken.ThrowIfCancellationRequested();
                            var runPrepare = prepareNow && (options.PrepareEachWorkPhase || !Contains(prepared, station.Index));
                            var (passes, firstPassComplete) = await RunPhaseAsync(station, roundNumber, options.Rounds, phase, lists, runPrepare, clock, deadline, scale, options, log, stationCounts[station.Index],
                                figKeyContexts.GetValueOrDefault(station.Index), phaseToken).ConfigureAwait(false);
                            lock (record.Passes) record.Passes[station.Index] = passes;
                            if (!firstPassComplete) Interlocked.Increment(ref incompletePhases);
                            if (runPrepare) lock (prepared) prepared.Add(station.Index);
                        }
                        catch (OperationCanceledException) when (phaseToken.IsCancellationRequested)
                        {
                            // The caller handles operator cancellation after all stations settle.
                        }
                        catch (Exception error)
                        {
                            if (Interlocked.CompareExchange(ref firstFailure, ExceptionDispatchInfo.Capture(error), null) is null)
                            {
                                // A failed cancellation callback must not mask the station error.
                                await phaseCancellation.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                            }
                        }
                        finally
                        {
                            phaseBench?.Leave(station.Index);
                        }
                    }, CancellationToken.None)).ToList();
                    try { await Task.WhenAll(tasks).ConfigureAwait(false); }
                    finally
                    {
                        record.Ended = DateTime.Now;
                        if (phaseBench is not null)
                            await phaseBench.WaitForOperationsAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }
                    firstFailure?.Throw();
                    ct.ThrowIfCancellationRequested();
                    if (stations.Count > 0 && stations.All(s => _testStopped.ContainsKey(s.Index)))
                    {
                        allTestStopped = true;
                        break;
                    }
                }
                summary.RoundsCompleted = round - options.StartRound + 1;
                Write("INFO", $"Round {round}/{options.Rounds} finished");
                if (allTestStopped)
                {
                    summary.TestStopped = true;
                    Write("INFO", "All stations reached TestStop; the cycle test ends as the script requests.");
                    break;
                }
                if (options.DurationLimit is { } limit && clock.Elapsed >= limit)
                {
                    summary.DurationLimitReached = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            summary.Aborted = true;
            Write("WARN", "Cycle test aborted by the operator");
        }
        catch (Exception e)
        {
            summary.Error = e.Message;
            Write("ERROR", "Cycle test stopped: " + e.Message);
        }
        finally
        {
            foreach (var (station, handler) in canErrorHandlers) station.Hub.ScriptCanError -= handler;
            foreach (var station in stations)
            {
                if (figKeyContexts.TryGetValue(station.Index, out var ctx))
                {
                    try
                    {
                        await ctx.FigKeyRun!.FinishAsync(summary.Error.Length > 0 || ctx.Run.Results.Any(r => r.Status is TestStatus.Fail or TestStatus.Error),
                            item => ScriptDebugRunner.RunAsync(ctx, _registry, item, CancellationToken.None),
                            (item, result) =>
                            {
                                ctx.Run.Results.Add(result);
                                CountStep(stationCounts[station.Index], result.Status);
                                try
                                {
                                    var env = options.Environment?.Invoke() ?? EnvironmentReading.Missing;
                                    log.WriteRows(DateTime.Now, env, station, summary.RoundsCompleted,
                                        item.Group, FigKeyLog.Rows(item, result));
                                }
                                catch (Exception logEx)
                                {
                                    Write("WARN", $"Could not write cleanup log row: {logEx.Message}", station.Index);
                                }
                                try { ItemFinished?.Invoke(station.Index, item, result, CycleStage.Work); }
                                catch (Exception cbEx) { Write("WARN", $"Cleanup UI callback failed: {cbEx.Message}", station.Index); }
                            }).ConfigureAwait(false);
                        if (ctx.Run.Results.Any(result => result.Group == "Cleanup" && result.Status is TestStatus.Fail or TestStatus.Error))
                            summary.Error = (summary.Error.Length > 0 ? summary.Error + " | " : "") + $"{station.Module} FigKey cleanup failed.";
                    }
                    catch (Exception error)
                    {
                        summary.Error = (summary.Error.Length > 0 ? summary.Error + " | " : "") + $"{station.Module} FigKey cleanup failed: {error.Message}";
                        Write("ERROR", $"FigKey cleanup failed: {error.Message}", station.Index);
                    }
                }
                try { await station.Hub.CloseCmw100Async().ConfigureAwait(false); }
                catch (Exception error)
                {
                    summary.Error = (summary.Error.Length > 0 ? summary.Error + " | " : "") + $"{station.Module}: {error.Message}";
                    Write("ERROR", error.Message, station.Index);
                }
                // 周期报文和 CAN 通道不能在测试结束后继续占着总线
                try
                {
                    var cyclic = await station.Hub.CloseScriptCanAsync().ConfigureAwait(false);
                    if (cyclic > 0) Write("INFO", $"Stopped {cyclic} cyclic messages", station.Index);
                }
                catch (Exception e) { Write("WARN", "Could not close the CAN channels: " + e.Message, station.Index); }
                if (!station.Hub.Simulated && station.Hub.Bench?.Station(station.Index)?.DmcManual is { } dmcEnd)
                {
                    try { dmcEnd.StopPwmOutputs(CancellationToken.None); }
                    catch (Exception e)
                    {
                        var msg = $"{station.Module}: Could not stop PWM outputs: {e.Message}";
                        summary.Error = (summary.Error.Length > 0 ? summary.Error + " | " : "") + msg;
                        Write("ERROR", msg, station.Index);
                    }
                }
            }
            summary.IncompletePhases = incompletePhases;
            try { busSub.Dispose(); } catch { }
            summary.BusLogWriteFailures = log.BusLogWriteFailures;
            var normal = !summary.Aborted && summary.Error.Length == 0 && summary.BusLogWriteFailures == 0;
            if (figKeyContexts.Count == 0 || supplyStarted)
                await ApplyEndStateAsync(normal ? options.NormalEnd : options.AbortEnd, normal, declaredLines, summary).ConfigureAwait(false);
            if (summary.BusLogWriteFailures > 0)
            {
                var error = $"CAN/UDS log writes failed {summary.BusLogWriteFailures} time(s).";
                summary.Error = string.IsNullOrEmpty(summary.Error) ? error : $"{summary.Error} | {error}";
                Write("ERROR", error);
            }
            summary.Stations = stations.Select(station =>
            {
                var counts = stationCounts[station.Index];
                return new CycleStationTotals(station.Index, counts[0], counts[1], counts[2], counts[3]);
            }).ToArray();
            summary.PassSteps = summary.Stations.Sum(station => station.Pass);
            summary.FailSteps = summary.Stations.Sum(station => station.Fail);
            summary.WarnSteps = summary.Stations.Sum(station => station.Warn);
            summary.SkipSteps = summary.Stations.Sum(station => station.Skip);
            summary.DataRows = log.DataRows;
            summary.FailRows = log.FailRows;
            try { log.StopTdmsSampling(); }
            catch (Exception e)
            {
                var err = "Could not stop TDMS sampling cleanly: " + e.Message;
                summary.Error = string.IsNullOrEmpty(summary.Error) ? err : $"{summary.Error} | {err}";
                Write("ERROR", err);
            }
            if (options.SaveTdms && log.TdmsWriteFailures > 0)
            {
                var err = $"Periodic TDMS sample writes failed {log.TdmsWriteFailures} time(s).";
                summary.Error = string.IsNullOrEmpty(summary.Error) ? err : $"{summary.Error} | {err}";
                Write("ERROR", err);
            }
            if (options.SaveTdms && options.Environment is not null)
            {
                try { log.WriteTdmsSample(DateTime.Now, options.Environment()); }
                catch (Exception e)
                {
                    var err = "Could not write final TDMS sample: " + e.Message;
                    summary.Error = string.IsNullOrEmpty(summary.Error) ? err : $"{summary.Error} | {err}";
                    Write("ERROR", err);
                }
            }
            if (log.Format == TestDataFormat.CcuV17)
            {
                // CCU_V1.7：本次运行的 LVDS 采集画面归档到 Module{N}\Module{N}_LVDS\
                try
                {
                    var copied = log.CollectLvdsImages(stations, lists.Values.SelectMany(items => items));
                    if (copied > 0) Write("INFO", $"Archived {copied} LVDS capture image(s) into the test data folder");
                }
                catch (Exception e) { Write("WARN", "Could not archive LVDS capture images: " + e.Message); }
            }
            summary.Stopped = DateTime.Now;
            try { log.WriteStop(summary.Stopped); }
            catch (Exception e)
            {
                var err = "Could not write cycle stop record: " + e.Message;
                summary.Error = string.IsNullOrEmpty(summary.Error) ? err : $"{summary.Error} | {err}";
                Write("ERROR", err);
            }
            Write(summary.Overall is "PASS" ? "PASS" : summary.Overall is "PARTIAL" or "N/A" or "WARN" ? "WARN" : "FAIL",
                $"===== Cycle test finished: {summary.Overall}. Rounds {summary.RoundsCompleted}/{summary.RoundsPlanned}, " +
                $"step results PASS {summary.PassSteps} / FAIL {summary.FailSteps} / WARN {summary.WarnSteps} / SKIP {summary.SkipSteps}, " +
                $"{summary.NotExecutedSteps} step(s) not executed for lack of bench data, {summary.IncompletePhases} incomplete first-pass station phase(s), {log.DataRows} data rows, {log.FailRows} fail rows =====");
        }
        return summary;
    }

    private static void CountStep(int[] counts, TestStatus status)
    {
        var bucket = status switch
        {
            TestStatus.Pass => 0,
            TestStatus.Warn => 2,
            TestStatus.Skipped or TestStatus.Aborted => 3,
            _ => 1,
        };
        counts[bucket]++;
    }

    private static bool Contains(HashSet<int> set, int value)
    {
        lock (set) return set.Contains(value);
    }

    private static TestItemDefinition ScaleWait(TestItemDefinition item, double scale)
    {
        if (scale > 1 && item.Executor == ScriptFormat.WaitExecutor)
            item.Params["seconds"] = Math.Max(0, item.Params.GetDouble("seconds", 0)) / scale;
        if (scale > 1 && item.IsFigKeyStep && item.Command == "Flow.Delay")
        {
            var name = item.Params["delayMs"] is null ? "ms" : "delayMs";
            if (item.Params[name].TryGetNumber(out var delayMs)) item.Params[name] = Math.Max(0, (int)(delayMs / scale));
        }
        return item;
    }

    /// <summary>设置电压和供电线路。Work 状态不参与：Work=OFF 的阶段同样按这一行的配置执行。</summary>
    private async Task ApplySupplyAsync(PowerCyclePhase phase, PowerCyclePhase? previous, IReadOnlyList<string> declaredLines, int settleMs, CancellationToken ct)
    {
        if (_psu is not null)
        {
            await _psu.SetVoltageAsync(phase.Voltage, ct).ConfigureAwait(false);
            if (previous is null) await _psu.SetOutputAsync(true, ct).ConfigureAwait(false);
            Write("INFO", $"Power supply: {phase.Voltage:0.###} V{(previous is null ? ", output ON" : "")}");
        }
        else Write("WARN", $"Power supply is not configured. Target voltage {phase.Voltage:0.###} V was not applied.");
        if (_relays is not null)
        {
            var declaredSet = new HashSet<string>(declaredLines, StringComparer.OrdinalIgnoreCase);
            foreach (var (line, on) in phase.Lines)
            {
                if (!declaredSet.Contains(line)) continue;
                if (previous is not null && previous.Lines.TryGetValue(line, out var before) && before == on) continue;
                await _relays.SetAsync(line, on, ct).ConfigureAwait(false);
                Write("INFO", $"Supply line {line}: {(on ? "ON" : "OFF")}");
            }
        }
        else Write("WARN", $"Relay board is not configured. Supply lines were not switched ({phase.LinesText}).");
        if (settleMs > 0) await Task.Delay(settleMs, ct).ConfigureAwait(false);
    }

    private async Task ApplyEndStateAsync(OutputEndState state, bool normal, IReadOnlyList<string> declaredLines, CycleSummary summary)
    {
        var cleanupErrors = new List<string>();
        var relayErrors = new List<(string Line, string Message)>();
        string? psuError = null;

        if (state.RelaysOff && _relays is not null)
        {
            foreach (var line in declaredLines)
            {
                try
                {
                    await _relays.SetAsync(line, false).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    cleanupErrors.Add($"Relay {line} OFF failed: {e.Message}");
                    relayErrors.Add((line, e.Message));
                }
            }
        }
        if (state.PowerOff && _psu is not null)
        {
            try
            {
                await _psu.SetOutputAsync(false).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                cleanupErrors.Add($"Power supply OFF failed: {e.Message}");
                psuError = e.Message;
            }
        }

        if (cleanupErrors.Count > 0)
        {
            summary.EndStateCleanupFailed = true;
            var combined = $"End-state cleanup failed ({state}): {string.Join("; ", cleanupErrors)}";
            summary.Error = summary.Error.Length > 0 ? $"{summary.Error}; {combined}" : combined;
            try
            {
                foreach (var (line, err) in relayErrors)
                    Write("ERROR", $"Could not turn OFF supply line {line} after {(normal ? "normal end" : "abort")}: {err}");
                if (psuError is not null)
                    Write("ERROR", $"Could not turn OFF power supply after {(normal ? "normal end" : "abort")}: {psuError}");
                Write("ERROR", $"{combined}. Check the power supply and relays manually.");
            }
            catch { /* 日志回调异常不能覆盖或阻断关断结果 */ }
        }
        else
        {
            try { Write("INFO", $"Output state after {(normal ? "normal end" : "abort")}: {state}"); }
            catch { /* 日志回调异常不能阻断收尾 */ }
        }
    }

    /// <summary>一个工位在一个阶段里的执行；返回完整执行的遍数以及首遍必需步骤是否完整跑完。</summary>
    private async Task<(int Passes, bool FirstPassComplete)> RunPhaseAsync(CycleStation station, int round, int totalRounds, PowerCyclePhase phase,
        Dictionary<CycleStage, List<TestItemDefinition>> lists, bool runPrepare, Stopwatch clock, TimeSpan deadline, double scale,
        CycleOptions options, FigKeyLog log, int[] counts, TestContext? figKey, CancellationToken ct)
    {
        async Task WaitUntilAsync(TimeSpan until)
        {
            var remaining = (until < deadline ? until : deadline) - clock.Elapsed;
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct).ConfigureAwait(false);
        }

        // 共享信号源分组（AM/FM/FM87/FM108）组间同步：记住本工位上一个分组，跨遍数也连续计算
        string? syncedGroup = null;

        // 一遍序列；阶段到点时等当前步骤完成后停下，剩余步骤不再执行
        async Task<bool> RunListAsync(CycleStage stage)
        {
            var sharedBench = station.Hub.SharedBench;
            // 继电器状态完全按脚本走：分组结束 / 每遍序列结束都不再自动复位 IO 继电器
            IDisposable? groupLock = null;
            var groupLockKind = SharedInstrumentLockKind.None;
            string? groupLockName = null;
            try
            {
                foreach (var item in lists[stage])
                {
                    if (clock.Elapsed >= deadline) return false;
                    ct.ThrowIfCancellationRequested();

                    var itemGroup = item.Group;
                    var boundarySync = sharedBench is not null && SharedBenchCoordinator.NeedsGroupBoundarySync(syncedGroup, itemGroup);
                    var stepSync = sharedBench is not null && SharedBenchCoordinator.NeedsStepSync(item);
                    if (boundarySync || stepSync)
                    {
                        // 等其他工位前先放掉自己持有的仪器 / 分组锁，避免互相卡死
                        groupLock?.Dispose();
                        groupLock = null;
                        groupLockKind = SharedInstrumentLockKind.None;
                        groupLockName = null;
                        if (boundarySync)
                            await sharedBench!.PassGroupBoundaryAsync(station.Index, syncedGroup, itemGroup, ct).ConfigureAwait(false);
                        // 同步分组里关信号源的步骤（如 FM108 末尾 RF_OFF）：等所有工位都测完再关
                        if (stepSync)
                            await sharedBench!.SyncAllStationsAsync(station.Index, $"{itemGroup} {item.Name}", ct).ConfigureAwait(false);
                    }
                    syncedGroup = itemGroup;

                    var requiredKind = sharedBench is not null && !station.Hub.Simulated
                        ? SharedBenchCoordinator.GetGroupLockKind(item)
                        : SharedInstrumentLockKind.None;
                    if (requiredKind != SharedInstrumentLockKind.None)
                    {
                        if (groupLock is null || groupLockKind != requiredKind ||
                            !string.Equals(groupLockName, itemGroup, StringComparison.OrdinalIgnoreCase))
                        {
                            groupLock?.Dispose();
                            groupLock = null;
                            groupLockKind = SharedInstrumentLockKind.None;
                            groupLockName = null;
                            groupLock = await sharedBench!.AcquireGroupLockAsync(requiredKind, station.Index, ct).ConfigureAwait(false);
                            groupLockKind = requiredKind;
                            groupLockName = itemGroup;
                        }
                    }
                    else if (groupLock is not null)
                    {
                        groupLock.Dispose();
                        groupLock = null;
                        groupLockKind = SharedInstrumentLockKind.None;
                        groupLockName = null;
                    }

                    ItemStarted?.Invoke(station.Index, item, stage);
                    var result = figKey is not null
                        ? await ScriptDebugRunner.RunAsync(figKey, _registry, item.Clone(), ct).ConfigureAwait(false)
                        : await ScriptDebugRunner.RunAsync(station.Hub, _registry, _profile, _project, item.Clone(), e => Log?.Invoke(e, station.Index), ct).ConfigureAwait(false);
                    var stuckStep = station.Hub.TryGetUnstoppedStep(out var stuckDesc);
                    if (stuckStep && groupLock is not null)
                    {
                        station.Hub.HoldResourceUntilUnstoppedStepsComplete(groupLock);
                        groupLock = null;
                        groupLockKind = SharedInstrumentLockKind.None;
                        groupLockName = null;
                    }
                    if (figKey is not null && result.Status is TestStatus.Fail or TestStatus.Error)
                    {
                        // 循环只保留失败信号，逐项明细已写到运行日志。
                        if (figKey.Run.Results.Count == 0) figKey.Run.Results.Add(result);
                    }
                    if (result.Status == TestStatus.Aborted) ct.ThrowIfCancellationRequested();
                    var env = options.Environment?.Invoke() ?? EnvironmentReading.Missing;
                    // CCU_V1.7 的 Function 列是脚本 A 列（LvdsResult / LVDS_Test / RTC ...），其他格式沿用阶段名
                    var function = log.Format == TestDataFormat.CcuV17
                        ? FirstNonEmpty(item.Params.GetString("src_function"), item.Group, CycleSequences.FunctionName(stage))
                        : CycleSequences.FunctionName(stage);
                    var stepTime = DateTime.Now;
                    log.WriteStepResult(stepTime, env, station, round, function, item, result);
                    CountStep(counts, result.Status);
                    Log?.Invoke(new LogEntry(DateTime.Now, item.Id, TestEngine.StatusLevel(result.Status),
                        $"[{phase.Step} {CycleSequences.FunctionName(stage)}] {item.Name}: {TestEngine.StatusText(result.Status)}  {result.Message}"), station.Index);
                    ItemFinished?.Invoke(station.Index, item, result, stage);
                    if (stuckStep)
                        throw new TestSetupException($"{station.Module}: step {stuckDesc} did not stop after cancellation and still owns the station devices; aborting to prevent concurrent device access.");
                    if (figKey is not null && (result.Status is TestStatus.Fail or TestStatus.Error) && FigKeyRun.ShouldStop(item, result))
                        throw new TestSetupException($"{station.Module} \"{item.Name}\" failed: {result.Message}");
                    if (IsTestStop(item))
                    {
                        // 脚本 TestStop：该工位测试到此结束，不再跑本遍剩余步骤、后续遍数、阶段和轮次
                        _testStopped[station.Index] = 1;
                        Write("INFO", $"{station.Module}: TestStop reached; this station stops testing.", station.Index);
                        return true;
                    }
                }
                return true;
            }
            finally
            {
                groupLock?.Dispose();
            }
        }

        bool Stopped() => _testStopped.ContainsKey(station.Index);
        // 已执行到 TestStop 的工位不再参与后续阶段（也不等驻留时间）
        if (Stopped()) return (0, true);

        // Wait(s) 计入驻留时间
        if (phase.WaitSec > 0) await WaitUntilAsync(clock.Elapsed + TimeSpan.FromSeconds(phase.WaitSec / scale)).ConfigureAwait(false);
        var interval = TimeSpan.FromSeconds((phase.IntervalSec ?? options.DefaultIntervalSec) / scale);
        var passes = 0;
        var entryComplete = true;
        var entryStage = phase.Work ? CycleStage.Prepare : CycleStage.SleepEnter;
        var needsEntry = phase.Work ? runPrepare : lists[CycleStage.SleepEnter].Count > 0;
        if (needsEntry)
            entryComplete = await RunListAsync(entryStage).ConfigureAwait(false);
        if (Stopped()) return (passes, true);

        var repeat = phase.Work ? CycleStage.Work : CycleStage.SleepRepeat;
        var needsRepeat = lists[repeat].Count > 0;
        if (entryComplete && needsRepeat)
        {
            while (clock.Elapsed < deadline)
            {
                var passStart = clock.Elapsed;
                if (!await RunListAsync(repeat).ConfigureAwait(false)) break;
                passes++;
                if (Stopped()) return (passes, true);
                if (phase.RunOnce) break;
                var next = clock.Elapsed + interval;
                // 步骤和间隔都接近零时不空转
                if (next - passStart < TimeSpan.FromMilliseconds(20)) next = passStart + TimeSpan.FromMilliseconds(20);
                await WaitUntilAsync(next).ConfigureAwait(false);
            }
        }
        var firstPassComplete = entryComplete && (!needsRepeat || passes >= 1);
        if (!firstPassComplete)
        {
            var missing = !entryComplete ? CycleSequences.FunctionName(entryStage) : CycleSequences.FunctionName(repeat);
            Write("WARN", $"Round {round}/{totalRounds}, phase {phase.Step}: did not complete the first pass of {missing} before dwell deadline (passes={passes}).", station.Index);
        }
        if (!phase.RunOnce) await WaitUntilAsync(deadline).ConfigureAwait(false);
        return (passes, firstPassComplete);
    }

    /// <summary>计划文件的内容：这次运行实际要执行什么、没有执行什么以及原因。</summary>
    private static List<string> PlanLines(PowerCyclePlan plan, CycleSequences sequences, IReadOnlyList<CycleStation> stations,
        CycleOptions options, List<PowerCyclePhase> phases, DateTime started)
    {
        var lines = new List<string>
        {
            $"Run plan generated {started:yyyy-MM-dd HH:mm:ss}",
            $"Sequence workbook: {options.SequencePath}",
            $"Cycle table: {options.CyclePath} (sheet {plan.Sheet})",
            $"System version: {options.SystemVersion}",
            $"Rounds: {options.Rounds} (source: {options.RoundsSource}; cycle table value {plan.TableRounds})",
            $"Default interval when Interval Time(s) is blank: {options.DefaultIntervalSec:0.###} s",
            $"Time scale: {options.TimeScale:0.###}x{(options.TimeScale > 1 ? " (simulation only; dwell, wait, interval, and Wait steps are shortened)" : "")}",
            $"Stations: {string.Join(", ", stations.Select(s => $"{s.Module}={s.Dut}{(s.Hub.Simulated ? " (simulated)" : "")}"))}",
            $"Prepare sheet: {(sequences.PrepareSheet.Length > 0 ? sequences.PrepareSheet : "(none)")}, run {(options.PrepareEachWorkPhase ? "at the start of every Work=ON phase" : "once, in the first Work=ON phase")}",
            $"Sleep sheet: {(sequences.SleepSheet.Length > 0 ? sequences.SleepSheet : "(none)")}" +
            (sequences.SleepRepeatRow > 0 ? $", rows before {sequences.SleepRepeatRow} run once on entering a Work=OFF phase, rows from {sequences.SleepRepeatRow} repeat" : ""),
            "Rules: Work=ON repeats the work steps during the dwell time; Work=OFF runs the sleep entry once and then repeats the sleep measurement. " +
            "Run Once=ON ends the phase after each station finishes its first pass. When the dwell time ends, the current step finishes and the rest of that pass is dropped. Wait(s) counts toward the dwell time. " +
            "Voltage and supply lines follow each row regardless of Work.",
            $"Output state after normal end: {options.NormalEnd}",
            $"Output state after abort: {options.AbortEnd}",
            "Environment columns (Temp, Humidity, CoolingTemp., CoolingFlow) hold measured values; NaN means not measured.",
        };
        lines.AddRange(options.Notes);
        lines.Add("");
        lines.Add("Phases per round:");
        lines.Add("Step\tVoltage(V)\tWork\tACC\tIG1\tVBAT1\tVBAT2\tVBAT3\tVBAT4\tDwell(min)\tInterval(s)\tWait(s)\tRun Once\tRow");
        foreach (var p in phases)
            lines.Add(string.Join("\t", p.Step, p.Voltage.ToString("0.###", CultureInfo.InvariantCulture), p.WorkText,
                string.Join("\t", BenchConfig.SupplyLines.Select(l => p.Lines.TryGetValue(l, out var on) && on ? "ON" : "OFF")),
                Minutes(p.Dwell), p.IntervalSec?.ToString("0.###", CultureInfo.InvariantCulture) ?? "(default)", p.WaitSec.ToString("0.###", CultureInfo.InvariantCulture), p.RunOnce ? "ON" : "OFF", p.Row));
        foreach (var stage in Enum.GetValues<CycleStage>())
        {
            var steps = sequences.Steps.Where(s => s.Stage == stage).ToList();
            lines.Add("");
            lines.Add($"{stage} steps ({CycleSequences.FunctionName(stage)}): {steps.Count(s => s.Executable)} executed, " +
                      $"{steps.Count(s => !s.Available)} not executed for lack of bench data, {steps.Count(s => s.Available && !s.Selected)} not selected");
            lines.Add("Status\tSheet\tRow\tFunction\tType\tCommand\tLimit(Min.)\tLimit(Max.)\tUnit\tReason");
            foreach (var s in steps)
            {
                var p = s.Item.Params;
                lines.Add(string.Join("\t", s.Executable ? "RUN" : s.Available ? "NOT SELECTED" : "NOT RUN", p.GetString("src_sheet"), p.GetInt("src_row", 0), p.GetString("src_function"),
                    p.GetString("src_type"), p.GetString("src_command"), p.GetString("src_min"), p.GetString("src_max"), p.GetString("src_unit"),
                    s.Available ? "" : $"[{p.GetString("need")}] {p.GetString("reason")}"));
            }
        }
        return lines;
    }
}
