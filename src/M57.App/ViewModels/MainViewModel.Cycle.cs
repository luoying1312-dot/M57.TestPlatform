using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using M57.Core.Bench;
using M57.Core.Comm.Instruments;
using M57.Core.Cycle;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Reports;
using M57.Core.Scripts;
using Microsoft.Win32;

namespace M57.App.ViewModels;

/// <summary>循环计划页里的一个供电阶段。</summary>
public sealed record CyclePhaseRow(int Row, string Cycle, string Step, string Voltage, string Work, string Acc, string Ig1, string Vbat1, string Vbat2, string Vbat3,
    string Vbat4, string Dwell, string Interval, string Wait);

/// <summary>Config.vi Test Script -> Power Step 表格预览与勾选行（Step | Voltage | CAN | Hour | Minute | TEST?）。</summary>
public partial class PowerStepRow : ObservableObject
{
    private readonly Action? _onToggled;
    public PowerCyclePhase Phase { get; }
    public string Step => Phase.Step;
    public string Voltage { get; }
    public string Can { get; }
    public string Hour { get; }
    public string Minute { get; }
    [ObservableProperty] private bool _isChecked;

    public PowerStepRow(PowerCyclePhase phase, string voltage, string can, string hour, string minute, Action? onToggled = null)
    {
        Phase = phase;
        Voltage = voltage;
        Can = can;
        Hour = hour;
        Minute = minute;
        _isChecked = phase.Enabled;
        _onToggled = onToggled;
    }

    partial void OnIsCheckedChanged(bool value)
    {
        if (Phase.Enabled == value) return;
        Phase.Enabled = value;
        _onToggled?.Invoke();
    }
}

/// <summary>循环计划页里的一步：用途、来源、能否执行以及缺什么资料。</summary>
public sealed record CycleStepRow(string Stage, string Sheet, int Row, string Function, string Type, string Command, string Min, string Max, string Unit,
    string Status, string Need, string Reason);

/// <summary>
/// 循环测试：加载循环脚本（如 5P-8397.xlsx），按阶段设置电压和供电线路，在驻留期间执行序列；
/// 日志按 FigKey TestLog 的格式存放。原有台架工作簿里没有启用的表（Initial、Sleep）在这里显式指定用途，
/// 启动前在“循环计划”页列出实际要执行的准备、工作和休眠步骤，以及缺资料不执行的步骤。
/// </summary>
public partial class MainViewModel
{
    public const int CycleTabIndex = 11;
    private const string NoSheet = "(None)";
    private const int MaxCycleResultRows = 2000;

    private PowerCyclePlan? _cyclePlan;
    private BenchConfig _bench = BenchConfig.CreateTemplate();
    private string _benchLoadError = "";
    private CyclePhaseState? _cycleState;
    private DispatcherTimer? _cycleTimer;
    private bool _cycleRefreshing;

    private sealed class StationCycleUiState
    {
        public CycleStage? Stage;
        public int SleepPass;
        public int WorkPass;
        public int SequenceNo;
        public int StepIndex;
        public int StepTotal;
        public string ActiveItemId = "";
        public string ActiveGroupTitle = "";
        public bool ActiveItemRunning;
        public bool IsSleepingPhase;
        public string Badge = "";
        public string StepCounterText = "0 / 0";
        public Dictionary<string, TestStatus> AuxItemStatus { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<string, TestNodeViewModel> _auxNodeById = new(StringComparer.OrdinalIgnoreCase);
    private TestNodeViewModel? _cyclePrepareGroupNode;
    private TestNodeViewModel? _cycleSleepGroupNode;
    private readonly Dictionary<CycleStage, int> _cycleStageTotals = new();
    private readonly Dictionary<CycleStage, string> _cycleFirstItemIds = new();
    private readonly Dictionary<int, StationCycleUiState> _stationCycleUi = new();
    private string _lastActivatedSidebarTitle = "";
    private int _lastDisplayedRound;

    public ObservableCollection<CyclePhaseRow> CyclePhases { get; } = new();
    public ObservableCollection<PowerStepRow> PowerSteps { get; } = new();
    public ObservableCollection<CycleStepRow> CycleSteps { get; } = new();
    public ObservableCollection<string> CycleSheetOptions { get; } = new();

    [ObservableProperty] private string _cycleName = "No Cycle Script Loaded";
    [ObservableProperty] private string _cycleToolTip = "Click 'Load Cycle Script' to select a cycle table (.xlsx)";
    [ObservableProperty] private string _cyclePrepareSheet = NoSheet;
    [ObservableProperty] private string _cycleSleepSheet = NoSheet;
    [ObservableProperty] private string _cycleIntervalText = "60";
    [ObservableProperty] private string _cycleTimeScaleText = "1";
    [ObservableProperty] private string _cycleStartText = "1";
    [ObservableProperty] private string _cycleRoundText = "—";
    [ObservableProperty] private string _cyclePhaseText = "—";
    [ObservableProperty] private string _cycleVoltageText = "—";
    [ObservableProperty] private string _cycleWorkText = "—";
    [ObservableProperty] private string _cycleLinesText = "—";
    [ObservableProperty] private string _cycleRemainingText = "—";
    [ObservableProperty] private string _cycleItemText = "—";
    [ObservableProperty] private string _cycleSummaryText = "";
    [ObservableProperty] private string _cycleBenchText = "";
    [ObservableProperty] private string _cycleLogDirText = "";

    private volatile bool _isCycleRunning;

    public string LastCycleError { get; private set; } = "";
    internal TimeSpan? CliCycleDurationLimit { get; set; }
    internal CycleSummary? LastCycleSummary { get; private set; }
    public bool HasCycle => _cyclePlan is not null;
    public bool IsCycleRunning => _isCycleRunning;
    public bool IsOriginalScript => _script?.IsOriginalWorkbook == true;
    public bool ShowCycleTab => HasCycle || IsOriginalScript || _script?.IsFigKeySequence == true;
    internal BenchConfig CurrentBench => _bench;
    public string BenchPath => Path.Combine(_profilesDir, BenchConfig.FileName);
    public string TestLogDir => ReportService.GetDirectoryPath(Project.ReportDirectory);

    public static string SystemVersion => "FigKeyTestSuite_" + SoftwareVersionBadge;

    // ============================ 台架配置 ============================

    /// <summary>读取台架配置（不存在时先写出模板，不覆盖任何现存文件）。读不了时退回全部未确认的模板并记录错误原因。</summary>
    private BenchConfig LoadBench()
    {
        try
        {
            _bench = BenchConfig.LoadOrCreate(BenchPath, labViewDefault: true);
            _benchLoadError = "";
        }
        catch (Exception e)
        {
            _benchLoadError = e.Message;
            Info("ERROR", $"Could not read the bench configuration {BenchPath}: {e.Message}. All bench data is treated as missing.");
            _bench = BenchConfig.CreateTemplate();
        }
        Project.Uts.EnsureStationBts();
        _bench.ApplyUtsStationBindings(Project.Uts, Project.Stations);
        Hub.Bench = _bench;
        if (_stationManager is not null)
            foreach (var runtime in _stationManager.Stations) runtime.Hub.Bench = _bench;
        var nodes = _bench.UdsNodes.OrderBy(n => n.Key).Select(n => $"UDS{n.Key} {(n.Value.IsUsable ? "Confirmed" : "Unconfirmed")}");
        var prefix = _benchLoadError.Length > 0 ? $"Bench config read failed ({_benchLoadError}; using unconfirmed template): " : "Bench Config: ";
        CycleBenchText = $"{prefix}{string.Join(", ", nodes)}; DBC {(string.IsNullOrWhiteSpace(_bench.Dbc.Path) ? "Not Provided" : Path.GetFileName(_bench.Dbc.Path))}; " +
                         $"Power & Relay Wiring {(_bench.Power.Confirmed ? "Confirmed" : "Unconfirmed")}; on normal completion: {EndStateLabel(_bench.Power.NormalEnd)}; on abort: {EndStateLabel(_bench.Power.AbortEnd)}";
        return _bench;
    }

    private static string EndStateLabel(OutputEndState state) =>
        $"{(state.PowerOff ? "Power output OFF" : "Keep power output")}, {(state.RelaysOff ? "open all supply lines" : "keep supply lines")}";

    [RelayCommand]
    private void OpenBenchConfig()
    {
        try
        {
            LoadBench();
            Process.Start(new ProcessStartInfo(BenchPath) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            Info("ERROR", $"Could not open the bench configuration {BenchPath}: {e.Message}");
        }
    }

    [RelayCommand]
    private void OpenTestLogDir() => OpenDirectoryInExplorer(TestLogDir, "TestLog folder");

    // ============================ 循环脚本 ============================

    public bool LoadCycleScript(string path) => LoadCycleScript(path, switchToCycleTab: true);

    public bool LoadCycleScript(string path, bool switchToCycleTab)
    {
        if (IsRunning)
        {
            LastCycleError = "Test is running; stop the test before changing the power script.";
            return false;
        }
        LastCycleError = "";
        var nextPath = path?.Trim() ?? "";
        var changed = !string.Equals(Project.CycleScriptPath, nextPath, StringComparison.OrdinalIgnoreCase);
        var refreshingLoadedSame = !changed && _cyclePlan is not null &&
                                   string.Equals(_cyclePlan.Path, nextPath, StringComparison.OrdinalIgnoreCase);
        if (refreshingLoadedSame)
            CaptureCycleSettings();
        if (!string.IsNullOrWhiteSpace(nextPath) && changed)
        {
            Project.CycleScriptPath = nextPath;
            Project.CycleRoundsOverride = null;
            Project.Uts.StartCycle = 1;
            CycleStartText = "1";
            MarkProjectDirty();
        }
        try
        {
            var plan = PowerCycleLoader.Load(nextPath);
            foreach (var w in plan.Warnings) Info("WARN", $"Cycle script {plan.Name}: {w}");
            _cyclePlan = plan;
            Project.CycleScriptPath = nextPath;
            var phases = plan.PhasesPerRound();
            CycleName = plan.Name;
            CycleToolTip = $"{plan.Path}\n{phases.Count} phases per round, total dwell {FormatElapsed(plan.RoundDwell)}, table rounds {plan.TableRounds}";
            // 表内的轮数填进界面，操作员可以修改；同一表刷新或工程恢复时保留有效覆盖，非法起始值不静默钳位
            var effectiveRounds = Project.CycleRoundsOverride is int savedRounds && savedRounds >= 1
                ? savedRounds
                : plan.TableRounds;
            LoopCountText = effectiveRounds.ToString(CultureInfo.InvariantCulture);
            CycleStartText = Project.Uts.StartCycle.ToString(CultureInfo.InvariantCulture);
            Info("INFO", $"Loaded cycle script {plan.Name}: {phases.Count} phases per round, dwell {plan.RoundDwell.TotalMinutes:0.###} min per round, table rounds {plan.TableRounds} ({nextPath})");
            RefreshCyclePlan();
            NotifyCycleChanged();
            if (switchToCycleTab) SelectedTab = CycleTabIndex;
            return true;
        }
        catch (ScriptFormatException e)
        {
            _cyclePlan = null;
            CycleName = "No Cycle Script Loaded";
            CycleToolTip = string.IsNullOrWhiteSpace(nextPath) ? "Click 'Load Cycle Script' to select a cycle table (.xlsx)" : $"Failed to load power script: {nextPath}";
            LastCycleError = e.Message;
            foreach (var line in e.Message.Split('\n')) Info("ERROR", line);
            RefreshCyclePlan();
            NotifyCycleChanged();
        }
        catch (Exception e)
        {
            _cyclePlan = null;
            CycleName = "No Cycle Script Loaded";
            CycleToolTip = string.IsNullOrWhiteSpace(nextPath) ? "Click 'Load Cycle Script' to select a cycle table (.xlsx)" : $"Failed to load power script: {nextPath}";
            LastCycleError = $"Failed to read power script: {e.Message}";
            Info("ERROR", $"Could not load cycle script {nextPath}: {e.Message}");
            RefreshCyclePlan();
            NotifyCycleChanged();
        }
        if (switchToCycleTab) SelectedTab = 0;
        return false;
    }

    /// <summary>在保存工程或刷新同一个已加载电源表前，同步界面上的有效循环轮数与起始轮次。</summary>
    private void CaptureCycleSettings()
    {
        if (!HasCycle && string.IsNullOrWhiteSpace(Project.CycleScriptPath)) return;
        if (int.TryParse(LoopCountText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rounds) && rounds >= 1)
            Project.CycleRoundsOverride = rounds;
        if (int.TryParse(CycleStartText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var start))
            Project.Uts.StartCycle = start;
    }

    [RelayCommand]
    private void LoadCycleScript()
    {
        if (IsRunning) return;
        var current = _cyclePlan?.Path;
        var dialog = new OpenFileDialog
        {
            Title = "Load Cycle Script Workbook",
            Filter = "Cycle Script Workbook (*.xlsx)|*.xlsx|All Files (*.*)|*.*",
            InitialDirectory = current is not null && Directory.Exists(Path.GetDirectoryName(current)) ? Path.GetDirectoryName(current) : TestPowerDir,
        };
        if (dialog.ShowDialog() == true) LoadCycleScript(dialog.FileName);
    }

    [RelayCommand]
    private void UnloadCycleScript()
    {
        if (IsRunning || (_cyclePlan is null && string.IsNullOrEmpty(Project.CycleScriptPath))) return;
        _cyclePlan = null;
        Project.CycleScriptPath = "";
        Project.CycleRoundsOverride = null;
        Project.Uts.StartCycle = 1;
        CycleStartText = "1";
        MarkProjectDirty();
        CycleName = "No Cycle Script Loaded";
        CycleToolTip = "Click 'Load Cycle Script' to select a cycle table (.xlsx)";
        Info("INFO", "Cycle script unloaded. Start runs the sequence without power cycling.");
        RefreshCyclePlan();
        NotifyCycleChanged();
    }

    /// <summary>仅暂存电源自动脚本路径，不立即解析表格；待点击 🔄 刷新后再加载显示 Power Step。</summary>
    public void SetPendingCycleScriptPath(string path)
    {
        if (IsRunning) return;
        var next = path ?? "";
        if (!string.Equals(Project.CycleScriptPath, next, StringComparison.OrdinalIgnoreCase))
        {
            Project.CycleRoundsOverride = null;
            Project.Uts.StartCycle = 1;
            CycleStartText = "1";
        }
        _cyclePlan = null;
        Project.CycleScriptPath = next;
        MarkProjectDirty();
        CycleName = "No Cycle Script Loaded";
        CycleToolTip = string.IsNullOrWhiteSpace(next)
            ? "Click 'Load Cycle Script' to select a cycle table (.xlsx)"
            : $"Selected pending power script: {next}; click 🔄 Refresh to load";
        RefreshCyclePlan();
        NotifyCycleChanged();
    }

    private void NotifyCycleChanged()
    {
        OnPropertyChanged(nameof(HasCycle));
        OnPropertyChanged(nameof(IsOriginalScript));
        OnPropertyChanged(nameof(ShowCycleTab));
        if (IsDv && !IsRunning) RefreshStationSteps();
    }

    /// <summary>脚本或工程变化后：重新读台架配置，更新可选的准备 / 休眠表；默认不自动解析电源脚本，仅在刷新时加载。</summary>
    private void OnScriptChangedForCycle(bool restoreProject)
    {
        _cycleRefreshing = true;
        try
        {
            CycleSheetOptions.Clear();
            CycleSheetOptions.Add(NoSheet);
            if (_script is { IsOriginalWorkbook: true } or { IsFigKeySequence: true })
                foreach (var name in _script.AuxSheets.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)) CycleSheetOptions.Add(name);

            // 准备表和休眠表必须明确指定。原有工作簿里名为 Initial / Sleep 的表作为初始选择，界面上可以改。
            string Pick(string saved, string fallback) =>
                restoreProject && saved.Length > 0 && CycleSheetOptions.Contains(saved) ? saved
                : restoreProject && (saved == NoSheet || saved == "（不执行）") ? NoSheet
                : CycleSheetOptions.FirstOrDefault(o => o.Equals(fallback, StringComparison.OrdinalIgnoreCase)) ?? NoSheet;
            CyclePrepareSheet = Pick(Project.CyclePrepareSheet, "Initial");
            CycleSleepSheet = Pick(Project.CycleSleepSheet, "Sleep");
            if (restoreProject) CycleIntervalText = Project.CycleIntervalSec.ToString("0.###", CultureInfo.InvariantCulture);
        }
        finally { _cycleRefreshing = false; }

        if (restoreProject)
        {
            _cyclePlan = null;
            CycleName = "No Cycle Script Loaded";
            CycleToolTip = string.IsNullOrWhiteSpace(Project.CycleScriptPath)
                ? "Click 'Load Cycle Script' to select a cycle table (.xlsx)"
                : $"Kept default power script path: {Project.CycleScriptPath}; click 🔄 Refresh in Config to load";
            if (Project.CycleRoundsOverride is int savedRounds && savedRounds >= 1)
                LoopCountText = savedRounds.ToString(CultureInfo.InvariantCulture);
            else if (!string.IsNullOrWhiteSpace(Project.CycleScriptPath))
                LoopCountText = "1";
            CycleStartText = Project.Uts.StartCycle.ToString(CultureInfo.InvariantCulture);
        }
        RefreshCyclePlan();
        NotifyCycleChanged();
        RebuildSidebarCycleNodes();
    }

    partial void OnCyclePrepareSheetChanged(string value)
    {
        if (_cycleRefreshing) return;
        if (Project.CyclePrepareSheet == value) return;
        Project.CyclePrepareSheet = value;
        MarkProjectDirty();
        RefreshCyclePlan();
        RebuildSidebarCycleNodes();
        if (HasCycle && IsDv && !IsRunning) RefreshStationSteps();
    }

    partial void OnCycleSleepSheetChanged(string value)
    {
        if (_cycleRefreshing) return;
        if (Project.CycleSleepSheet == value) return;
        Project.CycleSleepSheet = value;
        MarkProjectDirty();
        RefreshCyclePlan();
        RebuildSidebarCycleNodes();
        if (HasCycle && IsDv && !IsRunning) RefreshStationSteps();
    }

    private static string SheetName(string option) => option == NoSheet ? "" : option;

    private IEnumerable<TestNodeViewModel> AuxLeaves()
    {
        if (_cyclePrepareGroupNode is not null)
            foreach (var l in _cyclePrepareGroupNode.Leaves()) yield return l;
        if (_cycleSleepGroupNode is not null)
            foreach (var l in _cycleSleepGroupNode.Leaves()) yield return l;
    }

    /// <summary>同步主界面右侧 Function/Tree 侧栏（保留 TestGroup 工作分组，并在循环脚本启用时加入准备与休眠阶段分组）。</summary>
    private void RebuildSidebarCycleNodes()
    {
        SidebarFunctionGroups.Clear();
        SidebarNodes.Clear();
        _auxNodeById.Clear();
        _cyclePrepareGroupNode = null;
        _cycleSleepGroupNode = null;

        var showAux = HasCycle && _script is { IsOriginalWorkbook: true } or { IsFigKeySequence: true };
        if (showAux && SheetName(CyclePrepareSheet) is { Length: > 0 } prepSheet &&
            _script!.AuxSheets.TryGetValue(prepSheet, out var prepItems) &&
            FunctionGroups.All(g => !g.Title.Equals(prepSheet, StringComparison.OrdinalIgnoreCase)))
        {
            _cyclePrepareGroupNode = BuildAuxGroupNode(prepSheet, prepItems);
            SidebarFunctionGroups.Add(_cyclePrepareGroupNode);
            SidebarNodes.Add(_cyclePrepareGroupNode);
        }

        foreach (var root in Nodes) SidebarNodes.Add(root);
        foreach (var grp in FunctionGroups) SidebarFunctionGroups.Add(grp);

        if (showAux && _script is { IsFigKeySequence: true } figKey)
        {
            var sleepSteps = figKey.AuxSheets.GetValueOrDefault("SleepSetup", [])
                .Concat(figKey.AuxSheets.GetValueOrDefault("Sleep", [])).ToArray();
            if (sleepSteps.Length > 0)
            {
                _cycleSleepGroupNode = BuildAuxGroupNode("Sleep", sleepSteps);
                SidebarFunctionGroups.Add(_cycleSleepGroupNode);
                SidebarNodes.Add(_cycleSleepGroupNode);
            }
        }
        else if (showAux && SheetName(CycleSleepSheet) is { Length: > 0 } sleepSheet &&
            _script!.AuxSheets.TryGetValue(sleepSheet, out var sleepItems) &&
            FunctionGroups.All(g => !g.Title.Equals(sleepSheet, StringComparison.OrdinalIgnoreCase)))
        {
            _cycleSleepGroupNode = BuildAuxGroupNode(sleepSheet, sleepItems);
            SidebarFunctionGroups.Add(_cycleSleepGroupNode);
            SidebarNodes.Add(_cycleSleepGroupNode);
        }
    }

    private TestNodeViewModel BuildAuxGroupNode(string sheetName, IReadOnlyList<TestItemDefinition> items)
    {
        var grp = new TestNodeViewModel(NodeKind.Group, sheetName) { IsCycleAux = true };
        foreach (var item in items)
        {
            var leaf = new TestNodeViewModel(NodeKind.Item, item.Name, grp, item) { IsCycleAux = true };
            leaf.SetCheckedSilently(!ExcelScriptLoader.IsUnavailable(item));
            grp.Children.Add(leaf);
            _auxNodeById[item.Id] = leaf;
        }
        grp.RefreshUpwards();
        grp.RefreshGroupStatus();
        return grp;
    }

    /// <summary>当前设置下各阶段要执行的步骤。工作步骤取测试树的全部步骤，勾选状态决定是否执行。</summary>
    private CycleSequences BuildCycleSequences(TestScript script)
    {
        var leaves = AllLeaves().ToList();
        var chosen = leaves.Where(l => l.IsChecked == true).Select(l => l.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var prepare = script.IsOriginalWorkbook ? SheetName(CyclePrepareSheet) : "";
        var sleep = script.IsOriginalWorkbook ? SheetName(CycleSleepSheet) : "";
        return CycleSequences.Build(script, leaves.Select(l => l.Definition!), prepare, sleep, Project.CycleSleepRepeatRow, item => chosen.Contains(item.Id));
    }

    private static List<TestItemDefinition> CycleOverviewSteps(CycleSequences sequences) =>
        sequences.Steps.Where(step => step.Executable).Select(step => step.Item).ToList();

    private void RefreshEnabledCyclePhases()
    {
        if (_cyclePlan is null) return;
        SyncCyclePhasesFromPlan(_cyclePlan);
        var active = _cyclePlan.PhasesPerRound().Count;
        CycleToolTip = $"{_cyclePlan.Path}\nSelected {active} / {_cyclePlan.AllPhases.Count()} phases, round dwell {FormatElapsed(_cyclePlan.RoundDwell)}, table rounds {_cyclePlan.TableRounds}";
    }

    private void SyncCyclePhasesFromPlan(PowerCyclePlan plan)
    {
        CyclePhases.Clear();
        foreach (var p in plan.PhasesPerRound())
        {
            string Line(string name) => p.Lines.TryGetValue(name, out var on) && on ? "ON" : "OFF";
            CyclePhases.Add(new CyclePhaseRow(p.Row, p.Cycle, p.Step, p.Voltage.ToString("0.###", CultureInfo.InvariantCulture), p.WorkText,
                Line("ACC"), Line("IG1"), Line("VBAT1"), Line("VBAT2"), Line("VBAT3"), Line("VBAT4"),
                FormatDwell(p.Dwell), p.IntervalSec?.ToString("0.###", CultureInfo.InvariantCulture) ?? "(Default)",
                p.WaitSec > 0 ? p.WaitSec.ToString("0.###", CultureInfo.InvariantCulture) : ""));
        }
    }

    private static string StageLabel(CycleStage stage) => stage switch
    {
        CycleStage.Prepare => "Prepare",
        CycleStage.Work => "Work",
        CycleStage.SleepEnter => "Sleep Entry (Once)",
        _ => "Sleep Loop (Repeat)",
    };

    private static string NeedLabel(string need) => need switch
    {
        StepNeed.UdsNode => "DoCAN Node Parameters",
        StepNeed.Dbc => "DBC File / Signals",
        StepNeed.Device => "Device Channel / Wiring Mapping",
        StepNeed.Workbook => "Missing Workbook Row or Incomplete Syntax",
        StepNeed.TypeSemantics => "Type Semantics Pending Confirmation",
        StepNeed.Unknown => "Type Not Listed in Notes Sheet",
        _ => "",
    };

    /// <summary>刷新“循环计划”页：阶段表、实际要执行的准备 / 工作 / 休眠步骤、缺资料的步骤及原因。</summary>
    [RelayCommand]
    private void RefreshCyclePlan()
    {
        LoadBench();
        CyclePhases.Clear();
        PowerSteps.Clear();
        if (_cyclePlan is { } plan)
        {
            foreach (var p in plan.AllPhases)
            {
                var totalHours = (int)p.Dwell.TotalHours;
                var remMinutes = p.Dwell.TotalMinutes - totalHours * 60.0;
                PowerSteps.Add(new PowerStepRow(
                    p,
                    p.Voltage.ToString("0.###", CultureInfo.InvariantCulture),
                    p.Work ? "ON" : "OFF",
                    totalHours.ToString(CultureInfo.InvariantCulture),
                    remMinutes.ToString("0.##", CultureInfo.InvariantCulture),
                    RefreshEnabledCyclePhases));
            }
            SyncCyclePhasesFromPlan(plan);
        }
        RebuildSidebarCycleNodes();

        CycleSteps.Clear();
        if (_script is not { } script || !IsDv)
        {
            CycleSummaryText = HasCycle ? "Cycle test requires a 6-station (DV) sequence. Use 'Load Script' to load the original L243 workbook." : "";
            return;
        }
        CycleSequences sequences;
        try { sequences = BuildCycleSequences(script); }
        catch (ScriptFormatException e)
        {
            CycleSummaryText = "Cycle configuration error: " + e.Message;
            Info("ERROR", e.Message);
            return;
        }
        foreach (var s in sequences.Steps)
        {
            var p = s.Item.Params;
            var fromWorkbook = p.GetString("src_sheet").Length > 0;
            CycleSteps.Add(new CycleStepRow(StageLabel(s.Stage),
                fromWorkbook ? p.GetString("src_sheet") : s.Item.Group, p.GetInt("src_row", 0),
                p.GetString("src_function"), fromWorkbook ? p.GetString("src_type") : s.Item.Executor, fromWorkbook ? p.GetString("src_command") : s.Item.Name,
                p.GetString("src_min"), p.GetString("src_max"), p.GetString("src_unit"),
                s.Executable ? "Run" : s.Available ? "Unchecked" : "Missing Info", s.Available ? "" : NeedLabel(p.GetString("need")), s.Available ? "" : p.GetString("reason")));
        }
        int Run(CycleStage stage) => sequences.Steps.Count(s => s.Stage == stage && s.Executable);
        var missing = sequences.NotExecuted.Count;
        var work = sequences.Steps.Count(s => s.Stage == CycleStage.Work);
        CycleSummaryText = $"Per pass: Prepare {Run(CycleStage.Prepare)} steps · Work {Run(CycleStage.Work)} / {work} steps · Sleep Entry {Run(CycleStage.SleepEnter)} steps · Sleep Loop {Run(CycleStage.SleepRepeat)} steps" +
                           (missing > 0 ? $"    {missing} steps skipped due to missing info (rows marked 'Missing Info' below show what is missing and source row)" : "") +
                           (sequences.SleepRepeatRow > 0 ? $"    Sleep sheet repeats starting from row {sequences.SleepRepeatRow}" : "");
    }

    private static string FormatDwell(TimeSpan dwell) =>
        dwell.TotalHours >= 1 ? $"{(int)dwell.TotalHours} hr {dwell.Minutes} min" : $"{dwell.TotalMinutes:0.###} min";

    // ============================ 执行 ============================

    private bool CycleInputError(string label, string log)
    {
        RunInfoText = label;
        Info("WARN", log);
        return false;
    }

    private bool TryReadCycleInputs(out int rounds, out int startRound, out double interval, out double scale)
    {
        startRound = 1;
        interval = scale = 0;
        if (!int.TryParse(LoopCountText, out rounds) || rounds < 1)
            return CycleInputError("Cycle test rounds must be an integer >= 1", "Enter a whole number of rounds of at least 1 for the cycle test.");
        if (!int.TryParse(CycleStartText, out startRound) || startRound < 1 || startRound > rounds)
            return CycleInputError($"Start Cycle must be an integer between 1 and {rounds}", $"Enter a start cycle between 1 and {rounds}.");
        const NumberStyles styles = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;
        if (!double.TryParse(CycleIntervalText, styles, CultureInfo.InvariantCulture, out interval) || !double.IsFinite(interval) || interval < 0)
            return CycleInputError("Default interval must be a non-negative number of seconds", "Enter a nonnegative default interval in seconds.");
        if (!double.TryParse(CycleTimeScaleText, styles, CultureInfo.InvariantCulture, out scale) || !double.IsFinite(scale) || scale < 1)
            return CycleInputError("Time scale must be >= 1", "Enter a time scale of 1 or greater.");
        if (scale > 1 && !Project.UseSimulation)
            return CycleInputError("Time scale must be set to 1 for hardware runs", "Time scale must be set to 1 for hardware runs.");
        return true;
    }

    /// <summary>实机启动前：列出电源与继电器接线映射和结束后的输出状态，由操作员确认。</summary>
    private bool ConfirmHardwareStart(PowerCyclePlan plan, int rounds, IReadOnlyList<StationViewModel> enabled, bool useDmcPower)
    {
        var power = _bench.Power;
        string relaySummary;
        if (useDmcPower)
        {
            var stationLines = string.Join("\n", enabled.Select(s =>
            {
                var dmc = _bench.Station(s.Index)!.DmcManual!;
                return $"    {s.Name}: {dmc.Port}/ID{dmc.ModuleId} · KL30=CH{dmc.Kl30Channel}, IGON_CDCU=CH{dmc.IgnitionChannel}";
            }));
            relaySummary = $"Relay Board: DMC-DIO48 (verified per-station mapping)\n{stationLines}";
        }
        else
        {
            var declared = plan.DeclaredLines.Count > 0 ? plan.DeclaredLines : BenchConfig.SupplyLines;
            var lines = string.Join("\n", declared.Select(l =>
                power.Lines.TryGetValue(l, out var cfg)
                    ? $"    {l}: ON \"{cfg.OnCommand}\", OFF \"{cfg.OffCommand}\""
                    : $"    {l}: No command configured"));
            relaySummary = $"Relay Board: {power.RelayAddress}\n{lines}";
        }
        var voltages = string.Join(" → ", plan.PhasesPerRound().Select(p => $"{p.Step} {p.Voltage:0.###}V"));
        var text = M57.App.Localization.Loc.F(
            "Main.Cycle.HardwareConfirmBody",
            rounds,
            FormatDwell(plan.RoundDwell),
            Project.Instruments.PowerSupplyAddress,
            voltages,
            relaySummary,
            EndStateLabel(power.NormalEnd),
            EndStateLabel(power.AbortEnd));
        return MessageBox.Show(
            text,
            M57.App.Localization.Loc.T("Main.Cycle.HardwareConfirmTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private async Task RunCycleAsync()
    {
        LastCycleSummary = null;
        var profile = SelectedProfile;
        var plan = _cyclePlan;
        var script = _script;
        if (profile is null || plan is null || IsRunning || _loading || IsShuttingDown) return;
        if (!IsDv || script is null)
        {
            CycleInputError("Cycle test requires a 6-station (DV) sequence; load the original L243 workbook first", "The cycle test needs a DV sequence. Load the original L243 workbook first.");
            return;
        }
        if (!TryReadCycleInputs(out var rounds, out var startRound, out var interval, out var scale)) return;
        if (Project.CycleRoundsOverride != rounds)
        {
            Project.CycleRoundsOverride = rounds;
            MarkProjectDirty();
        }
        if (Project.Uts.StartCycle != startRound)
        {
            Project.Uts.StartCycle = startRound;
            MarkProjectDirty();
        }
        if (!Stations.Any(s => s.Enabled))
        {
            Info("WARN", "Enable at least one station in Station Overview.");
            SelectedTab = StationTabIndex;
            return;
        }
        RefreshCyclePlan();
        CycleSequences sequences;
        try { sequences = BuildCycleSequences(script); }
        catch (ScriptFormatException e)
        {
            Info("ERROR", e.Message);
            LastCycleError = e.Message;
            return;
        }
        var execCount = sequences.Executable(CycleStage.Prepare).Count
            + sequences.Executable(CycleStage.Work).Count
            + sequences.Executable(CycleStage.SleepEnter).Count
            + sequences.Executable(CycleStage.SleepRepeat).Count;
        if (plan.PhasesPerRound().Count == 0)
        {
            const string msg = "No Power Step is checked in the current Power Config; check at least 1 step in Config -> Power Step.";
            Info("WARN", msg);
            RunInfoText = msg;
            LastCycleError = msg;
            return;
        }
        if (execCount == 0)
        {
            var notExecCount = sequences.NotExecuted.Count;
            var msg = notExecCount > 0
                ? $"All {notExecCount} steps in the selected sequence groups are missing bench info and cannot execute; switch to a matching test script or configure UDS/Power/DBC in Config."
                : "No executable test steps checked in current sequence (e.g., TEST? column in TestGroup is empty); check groups in Function or Config, or load L243-DebugTemplate-AutoTest.xlsx.";
            Info("WARN", msg);
            RunInfoText = msg;
            LastCycleError = msg;
            return;
        }
        if (Math.Abs(Project.CycleIntervalSec - interval) > 1e-9)
        {
            Project.CycleIntervalSec = interval;
            MarkProjectDirty();
        }

        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runCancellation = cancellation;
        _runCompletion = completion;
        var ct = cancellation.Token;
        var clock = new Stopwatch();
        CycleSummary? summary = null;
        IRelayBoard? relays = null;
        var cycleOwnsSupply = false;
        var useDmcPower = false;
        IReadOnlyList<string>? cycleCommandRelayLines = null;
        IsRunning = true;
        _isCycleRunning = true;
        IsPaused = false;
        CanPause = false;
        OverallText = "Running";
        RunInfoText = $"Cycle Test · {plan.Name} · Preparing";
        ExportReportCommand.NotifyCanExecuteChanged();
        if (SelectedTab != CycleTabIndex && SelectedTab != StationTabIndex && (SelectedTab < 0 || SelectedTab > 5))
            SelectedTab = DefaultTab;
        try
        {
            LoadBench();
            if (!Project.UseSimulation && _benchLoadError.Length > 0)
            {
                Info("ERROR", $"Hardware cycle test blocked: bench configuration {BenchPath} could not be read: {_benchLoadError}");
                RunInfoText = $"Bench config corrupted or unreadable ({_benchLoadError}); hardware start blocked";
                OverallText = "ERROR";
                SelectedTab = 0;
                return;
            }
            await ApplyRuntimeAsync(startingRun: true);
            ct.ThrowIfCancellationRequested();
            var manager = _stationManager ?? throw new InvalidOperationException("Station runtime is not ready");
            var enabled = Stations.Where(s => s.Enabled).ToList();
            useDmcPower = !_bench.Power.Confirmed && _bench.HasVerifiedDmcPower(enabled.Select(s => s.Index));
            cycleCommandRelayLines = !Project.UseSimulation && !useDmcPower ? plan.DeclaredLines : null;
            if (!Project.UseSimulation)
            {
                var problems = useDmcPower
                    ? (manager.Bench.HasPowerSupply
                        ? new List<string>()
                        : new List<string> { "The programmable power supply is not configured (Project Settings → Instruments)" })
                    : _bench.PowerProblems(manager.Bench.HasPowerSupply, plan.DeclaredLines);
                if (problems.Count > 0)
                {
                    foreach (var problem in problems) Info("ERROR", "Hardware cycle test blocked: " + problem);
                    Info("ERROR", $"Complete and confirm the power and relay wiring map in {BenchPath} before a hardware run.");
                    RunInfoText = "Power & relay wiring mapping is missing or unconfirmed; cannot start hardware run (see execution log)";
                    OverallText = "ERROR";
                    SelectedTab = 0;
                    return;
                }
                if (!ConfirmHardwareStart(plan, rounds, enabled, useDmcPower))
                {
                    Info("WARN", "Hardware cycle test was not started: the operator did not confirm the wiring map.");
                    RunInfoText = "Wiring mapping unconfirmed; cycle test not started";
                    OverallText = "—";
                    return;
                }
            }

            ApplyStationSteps(CycleOverviewSteps(sequences));
            _runStations = enabled;
            if (SelectedStation is not { Enabled: true }) SelectedStation = enabled[0];
            foreach (var station in enabled) station.OnStarted();
            Results.Clear();
            PassCount = FailCount = WarnCount = 0;
            foreach (var leaf in AllLeaves()) leaf.Status = TestStatus.NotRun;
            foreach (var leaf in AuxLeaves()) leaf.Status = TestStatus.NotRun;
            foreach (var n in SidebarNodes) n.RefreshGroupStatus();
            ClearCurrentSelections();

            _cycleStageTotals.Clear();
            _cycleFirstItemIds.Clear();
            _stationCycleUi.Clear();
            _lastActivatedSidebarTitle = "";
            _lastDisplayedRound = 0;
            foreach (var stage in Enum.GetValues<CycleStage>())
            {
                var execList = sequences.Executable(stage);
                _cycleStageTotals[stage] = execList.Count;
                _cycleFirstItemIds[stage] = execList.FirstOrDefault()?.Id ?? "";
            }
            foreach (var s in enabled)
                _stationCycleUi[s.Index] = new StationCycleUiState();

            CaptureSelection();
            var projectSnapshot = Project.Clone();
            projectSnapshot.UseSimulation = AllowCliSimulation;
            var cycleStations = enabled.Select(s => new CycleStation(s.Index, ResolveStationDut(s.Index), manager.Stations.First(r => r.Index == s.Index).Hub)).ToList();
            relays = Project.UseSimulation
                ? new SimulatedRelayBoard()
                : useDmcPower
                    ? new DmcCycleRelayBoard(enabled.Select(s => _bench.Station(s.Index)!.DmcManual!).ToList())
                    : new CommandRelayBoard(_bench.Power);
            IPowerSupply? powerSupply = manager.Bench.PowerSupply;
            var runner = new CycleRunner(profile, projectSnapshot, powerSupply, relays, _debugRegistry);
            var configs = projectSnapshot.Stations;
            runner.Log += (e, index) =>
            {
                var name = index < 0 ? "Cycle" : configs[index].Name;
                _fileLogger.Write(e with { Message = $"[{name}] {e.Message}" });
                _uiLogBuffer.Enqueue(e, name);
            };
            runner.LogDirectoryCreated += directory => PostRunUiUpdate(() => CycleLogDirText = directory);
            runner.PhaseChanged += state => PostRunUiUpdate(() => ShowCyclePhase(state));
            runner.ItemStarted += (index, item, stage) => PostRunUiUpdate(() => OnCycleItemStarted(Stations[index], item, stage));
            runner.ItemFinished += (index, item, result, stage) => PostRunUiUpdate(() => OnCycleItemFinished(Stations[index], item, result, stage));

            var tableRounds = plan.TableRounds;
            var options = new CycleOptions
            {
                Rounds = rounds,
                StartRound = startRound,
                RoundsSource = rounds == tableRounds ? "cycle table Cycle No." : "operator setting, overrides the cycle table",
                DefaultIntervalSec = interval, TimeScale = scale, LogRoot = TestLogDir,
                DurationLimit = CliCycleDurationLimit,
                SequencePath = script.Path, CyclePath = plan.Path, SystemVersion = VersionBadgeText,
                TestName = ResolveTestName(script.Path, $"{Path.GetFileNameWithoutExtension(script.Name)} + {Path.GetFileNameWithoutExtension(plan.Name)}"),
                Environment = CurrentEnvironmentReading,
                SlotDuts = ResolveSlotDuts(),
                SaveCanLog = true,
                SaveTdms = true,
                LogFormat = string.Equals(Project.Uts?.TestDataLayout, "CcuV17", StringComparison.OrdinalIgnoreCase)
                    ? TestDataFormat.CcuV17 : TestDataFormat.Template,
                NormalEnd = _bench.Power.NormalEnd, AbortEnd = _bench.Power.AbortEnd,
                SettleMs = _bench.Power.SettleMs,
            };
            options.Notes.Add($"Bench configuration: {BenchPath}");
            options.Notes.Add(Project.UseSimulation ? "Mode: simulation" : "Mode: hardware");
            options.Notes.Add("UDS nodes: " + string.Join("; ", _bench.UdsNodes.OrderBy(n => n.Key).Select(n =>
                n.Value.IsUsable ? $"UDS{n.Key} CAN{n.Value.CanChannel} 0x{n.Value.RequestId:X}/0x{n.Value.ResponseId:X} DL{n.Value.TxDataLength}" : $"UDS{n.Key} not confirmed")));
            options.Notes.Add($"DBC: {(string.IsNullOrWhiteSpace(_bench.Dbc.Path) ? "not provided" : _bench.ResolveDbcPath() + $" on CAN{_bench.Dbc.CanChannel}")}");

            var effectiveRounds = rounds - startRound + 1;
            var total = TimeSpan.FromTicks((long)(plan.RoundDwell.Ticks * effectiveRounds / scale));
            ResetLiveTelemetry();
            var cycleStartAt = DateTime.Now;
            TestStartText = cycleStartAt.ToString("yyyy/MM/dd HH:mm:ss");
            EstimatedEndText = total > TimeSpan.Zero ? (cycleStartAt + total).ToString("yyyy/MM/dd HH:mm:ss") : "—";
            StepTotalTimeText = FormatHourMin(total);
            StepRemainingTimeText = FormatHourMin(total);
            clock.Start();
            _cycleTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => UpdateCycleClock(clock, total), _ui);
            RunInfoText = $"Cycle Test · {plan.Name} · {rounds} rounds{(scale > 1 ? $" · Time Scale {scale:0.###}x" : "")}";
            ct.ThrowIfCancellationRequested();
            cycleOwnsSupply = true;
            summary = await Task.Run(() => runner.RunAsync(plan, sequences, cycleStations, options, ct), CancellationToken.None);
            OverallText = summary.Overall;
            CycleLogDirText = summary.LogDirectory;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            OverallText = "ABORT";
        }
        catch (Exception e)
        {
            Info("ERROR", "Cycle test failed to complete: " + e.Message);
            OverallText = "ERROR";
        }
        finally
        {
            try
            {
                try { (relays as IDisposable)?.Dispose(); }
                catch (Exception ex) { Info("WARN", "Relay board dispose failed: " + ex.Message); }
                _cycleTimer?.Stop();
                _cycleTimer = null;
                clock.Stop();
                try { await DrainRunUiUpdatesAsync(); }
                catch { }
                var endState = summary is null || summary.Aborted || summary.Error.Length > 0
                    ? _bench.Power.AbortEnd
                    : _bench.Power.NormalEnd;
                var needShutdown = cycleOwnsSupply && (endState.PowerOff || endState.RelaysOff);
                var cycleEndStateFailed = summary?.EndStateCleanupFailed == true;
                bool shutdownSucceeded;
                if (needShutdown)
                {
                    var retryCommandLines = cycleEndStateFailed ? cycleCommandRelayLines : null;
                    try
                    {
                        shutdownSucceeded = await ShutdownAutoPowerAsync(endState.PowerOff, endState.RelaysOff, retryCommandLines);
                    }
                    catch (Exception ex)
                    {
                        shutdownSucceeded = false;
                        Info("ERROR", "Hardware shutdown failed: " + ex.Message);
                    }
                    _shutdownTracker.RecordAttempt(
                        shutdownSucceeded,
                        endState.PowerOff,
                        endState.RelaysOff,
                        "Cycle test hardware power-off or relay reset could not be confirmed.",
                        cycleCommandRelayLines);
                }
                else
                {
                    shutdownSucceeded = true;
                }
                _latestBusVolt = null;
                _cycleState = null;
                CycleRemainingText = "—";
                CycleItemText = "—";
                EstimatedEndText = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss");
                StepTotalTimeText = FormatHourMin(clock.Elapsed);
                StepRemainingTimeText = "00:00:00";
                CurrentStepRemainingTimeText = "0Hour:0Minute";
                foreach (var station in _runStations)
                {
                    station.IsBusy = false;
                    station.AbortRunningStep();
                    if (station.Overall != "Running") continue;
                    station.Overall = summary is null ? OverallText : station.FailCount > 0 ? "FAIL" : summary.Overall;
                    station.CurrentStep = summary is { Aborted: true } ? "Cycle Aborted" : "Cycle Finished";
                    station.BatchPercent = summary is { Aborted: false, Error.Length: 0 } ? 100 : station.BatchPercent;
                    station.BatchPercentText = $"{station.BatchPercent:0}%";
                    SyncStationState(station);
                }
                UpdateStationAggregate();
                if (summary is not null)
                {
                    var result = summary.Overall switch
                    {
                        "PARTIAL" => (summary.NotExecutedSteps > 0, summary.IncompletePhases > 0) switch
                        {
                            (true, true) => $"{summary.NotExecutedSteps} steps skipped (missing info) and {summary.IncompletePhases} station phases did not finish first pass (PARTIAL)",
                            (true, false) => "Executed steps passed, but some steps were skipped due to missing bench info (PARTIAL)",
                            (false, true) => $"Executed steps passed, but {summary.IncompletePhases} station phases did not finish first pass within dwell time (PARTIAL)",
                            _ => "Partial Completion (PARTIAL)",
                        },
                        "ABORT" => "Operator Aborted",
                        "N/A" => "No Steps Executed",
                        var other => other,
                    };
                    RunInfoText = $"Cycle test finished · {summary.RoundsCompleted} / {summary.RoundsPlanned} rounds · {result} · PASS {summary.PassSteps} · FAIL {summary.FailSteps}" +
                                  (summary.NotExecutedSteps > 0 ? $" · Missing Info Skipped {summary.NotExecutedSteps}" : "") +
                                  (summary.IncompletePhases > 0 ? $" · Incomplete 1st Pass {summary.IncompletePhases}" : "") +
                                  $" · Elapsed {FormatElapsed(clock.Elapsed)} · Log {summary.LogDirectory}";
                    BatchPercent = summary is { Aborted: false, Error.Length: 0 } ? 100 : BatchPercent;
                    BatchPercentText = $"{BatchPercent:0}%";
                }
                if (!shutdownSucceeded)
                {
                    RunInfoText += " · Hardware shutdown incomplete";
                    OverallText = "ERROR";
                    if (summary is not null)
                        summary.Error = (summary.Error.Length > 0 ? summary.Error + " | " : "") + "Hardware shutdown incomplete.";
                }
                LastCycleSummary = summary;
            }
            finally
            {
                _isCycleRunning = false;
                IsRunning = false;
                IsPaused = false;
                CanPause = false;
                CurrentItemText = "";
                CurrentStepCounterText = "0 / 0";
                _stationCycleUi.Clear();
                _cycleStageTotals.Clear();
                _cycleFirstItemIds.Clear();
                _lastActivatedSidebarTitle = "";
                ClearCurrentSelections();
                ExportReportCommand.NotifyCanExecuteChanged();
                _runCancellation = null;
                _runCompletion = null;
                completion.TrySetResult();
            }
        }
    }

    private async Task<bool> ShutdownAutoPowerAsync(bool powerOff = true, bool relaysOff = true, IReadOnlyList<string>? commandRelayLines = null)
    {
        var offSucceeded = true;
        if (powerOff)
        {
            var psus = new HashSet<IPowerSupply>();
            if (_stationManager?.Bench.PowerSupply is { } sharedPsu) psus.Add(sharedPsu);
            if (Hub?.PowerSupply is { } singlePsu) psus.Add(singlePsu);
            if (_stationManager is not null)
            {
                foreach (var r in _stationManager.Stations)
                    if (r.Hub.PowerSupply is { } stPsu) psus.Add(stPsu);
            }
            offSucceeded = await InstrumentCommands.SwitchOffAsync(psus, Info);
        }

        var relaysReset = true;
        if (relaysOff && !Project.UseSimulation)
        {
            var relayBoards = new List<(string Station, Action Reset)>();
            foreach (var station in _runStations)
            {
                var dmc = _bench.Station(station.Index)?.DmcManual;
                if (dmc is null || string.IsNullOrWhiteSpace(dmc.Port) || dmc.ModuleId < 0) continue;
                relayBoards.Add((station.DisplayName, () => dmc.OperateRelays("RESET", false, CancellationToken.None)));
            }
            relaysReset = await InstrumentCommands.ResetRelaysAsync(relayBoards, Info);

            if (commandRelayLines is { Count: > 0 } && !string.IsNullOrWhiteSpace(_bench.Power.RelayAddress))
            {
                try
                {
                    using var commandBoard = new CommandRelayBoard(_bench.Power);
                    foreach (var line in commandRelayLines)
                    {
                        try
                        {
                            await commandBoard.SetAsync(line, false, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            relaysReset = false;
                            Info("ERROR", $"Could not turn OFF supply line {line}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    relaysReset = false;
                    Info("ERROR", $"Could not connect relay board {_bench.Power.RelayAddress} for shutdown reset: {ex.Message}");
                }
            }
        }

        if (powerOff)
        {
            if (_stationManager is not null)
            {
                foreach (var r in _stationManager.Stations)
                    r.Hub.SimEcu?.SetPower(false);
            }
            Hub?.SimEcu?.SetPower(false);

            // 真实电源关断指令结束后没有新的遥测，不能用 0.00 代替实际读数。
            var postShutdownReading = Project.UseSimulation && offSucceeded ? "0.00" : "—";
            LiveVoltText = postShutdownReading;
            LiveCurrText = postShutdownReading;
        }
        return offSucceeded && relaysReset;
    }

    private void RefreshUiForNewCyclePass(StationViewModel station, bool clearAux)
    {
        station.RefreshForNewCyclePass();
        if (clearAux && _stationCycleUi.TryGetValue(station.Index, out var st))
            st.AuxItemStatus.Clear();
        if (!ReferenceEquals(station, SelectedStation)) return;

        Results.Clear();
        SelectedResult = null;
        foreach (var leaf in AllLeaves())
        {
            leaf.Status = TestStatus.NotRun;
            leaf.IsCurrent = false;
        }
        if (clearAux)
        {
            foreach (var leaf in AuxLeaves())
            {
                leaf.Status = TestStatus.NotRun;
                leaf.IsCurrent = false;
            }
        }
        foreach (var node in SidebarNodes)
        {
            node.RefreshGroupStatus();
            node.RuntimeBadge = "";
        }
    }

    private void ShowCyclePhase(CyclePhaseState state)
    {
        var isNewRound = _lastDisplayedRound > 0 && state.Round != _lastDisplayedRound;
        _lastDisplayedRound = state.Round;
        _cycleState = state;
        if (isNewRound)
        {
            foreach (var station in _runStations)
                RefreshUiForNewCyclePass(station, clearAux: true);
            _memoryWatchdog.MaybeCompactBetweenRounds();
        }
        var phase = state.Phase;
        CycleRoundText = $"Round {state.Round} / {state.TotalRounds}";
        CyclePhaseText = $"{phase.Step}（{state.PhaseIndex} / {state.PhaseCount}）";
        CycleVoltageText = $"{phase.Voltage:0.###} V";
        _latestBusVolt = phase.Voltage;
        LiveVoltText = $"{phase.Voltage:0.00}";
        _ = PollLiveTelemetryAsync(force: true);
        CycleWorkText = phase.Work ? "Work = ON (Work Sequence)" : "Work = OFF (Sleep Sequence)";
        CycleLinesText = phase.LinesText;
        foreach (var station in _runStations) station.CurrentStep = $"Stage {phase.Step} · {(phase.Work ? "Work" : "Sleep")}";

        var sleepFirstTotal = _cycleStageTotals.GetValueOrDefault(CycleStage.SleepEnter) > 0
            ? _cycleStageTotals.GetValueOrDefault(CycleStage.SleepEnter)
            : _cycleStageTotals.GetValueOrDefault(CycleStage.SleepRepeat);
        foreach (var station in _runStations)
        {
            if (!_stationCycleUi.TryGetValue(station.Index, out var st))
            {
                st = new StationCycleUiState();
                _stationCycleUi[station.Index] = st;
            }
            st.Stage = null;
            st.SleepPass = 0;
            st.WorkPass = 0;
            if (isNewRound) st.SequenceNo = Math.Max(st.SequenceNo + 1, state.Round);
            else if (st.SequenceNo <= 0) st.SequenceNo = state.Round;
            st.StepIndex = 0;
            st.StepTotal = phase.Work ? _cycleStageTotals.GetValueOrDefault(CycleStage.Work) : sleepFirstTotal;
            st.ActiveItemId = "";
            st.ActiveItemRunning = false;
            st.IsSleepingPhase = !phase.Work;
            st.ActiveGroupTitle = !phase.Work && _cycleSleepGroupNode is not null ? _cycleSleepGroupNode.Title : "";
            st.Badge = !phase.Work ? "Sleep Prep" : "";
            st.StepCounterText = !phase.Work
                ? $"0 / {Math.Max(0, st.StepTotal)} (Sleep)"
                : $"0 / {Math.Max(0, st.StepTotal)}";
        }
        if (SelectedStation is { } sel && _stationCycleUi.ContainsKey(sel.Index))
            SyncCycleUiToSidebar(sel, forceScroll: !phase.Work);

        var (phaseTotal, phaseRemaining) = GetPhaseTiming(state);
        CurrentStepTotalTimeText = FormatStepHourMinute(phaseTotal);
        CurrentStepRemainingTimeText = FormatStepHourMinute(phaseRemaining);
    }

    private void UpdateCycleClock(Stopwatch clock, TimeSpan total)
    {
        var elapsed = clock.Elapsed;
        var overallRemaining = total - elapsed;
        if (overallRemaining < TimeSpan.Zero) overallRemaining = TimeSpan.Zero;

        if (_cycleState is { } state)
        {
            var (phaseTotal, remaining) = GetPhaseTiming(state);
            CycleRemainingText = remaining > TimeSpan.Zero ? FormatRemaining(remaining) : "Time reached, waiting for current step";
            CurrentStepTotalTimeText = FormatStepHourMinute(phaseTotal);
            CurrentStepRemainingTimeText = FormatStepHourMinute(remaining);
        }

        StepTotalTimeText = FormatHourMin(total > elapsed ? total : elapsed);
        StepRemainingTimeText = FormatHourMin(overallRemaining);
        EstimatedEndText = (DateTime.Now + overallRemaining).ToString("yyyy/MM/dd HH:mm:ss");
        if (IsRunning)
            _ = PollLiveTelemetryAsync();

        BatchPercent = total > TimeSpan.Zero ? Math.Clamp(elapsed / total * 100, 0, 99) : 0;
        BatchPercentText = $"{BatchPercent:0}%";
        BatchProgressText = $"Cycle · {CycleRoundText} · Stage {CyclePhaseText} · {CycleVoltageText} · Dwell Left {CycleRemainingText} · Elapsed {FormatElapsed(elapsed)} / {FormatElapsed(total)}";
        foreach (var station in _runStations)
        {
            station.BatchPercent = BatchPercent;
            station.BatchPercentText = BatchPercentText;
            station.BatchProgressText = $"{CycleRoundText} · Stage {CyclePhaseText} · Left {CycleRemainingText}";
        }
    }

    /// <summary>基于单调 Stopwatch 计算当前 Power Step 的有效驻留总时长与截断到零的剩余时长。</summary>
    private static (TimeSpan Total, TimeSpan Remaining) GetPhaseTiming(CyclePhaseState state)
    {
        var total = state.EffectiveDwell > TimeSpan.Zero
            ? state.EffectiveDwell
            : state.Deadline - state.Started;
        if (total < TimeSpan.Zero) total = TimeSpan.Zero;
        var phaseElapsed = state.StartedTimestamp > 0
            ? Stopwatch.GetElapsedTime(state.StartedTimestamp)
            : DateTime.Now - state.Started;
        var remaining = total - phaseElapsed;
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        return (total, remaining);
    }

    private static string FormatRemaining(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";

    private void OnCycleItemStarted(StationViewModel station, TestItemDefinition item, CycleStage stage)
    {
        if (!_stationCycleUi.TryGetValue(station.Index, out var st))
        {
            st = new StationCycleUiState();
            _stationCycleUi[station.Index] = st;
        }

        var stageTotal = Math.Max(1, _cycleStageTotals.GetValueOrDefault(stage, 1));
        var firstId = _cycleFirstItemIds.GetValueOrDefault(stage, "");
        if (stage == CycleStage.SleepRepeat)
        {
            if (st.Stage != CycleStage.SleepRepeat || string.Equals(item.Id, firstId, StringComparison.OrdinalIgnoreCase))
            {
                var restarted = st.Stage == CycleStage.SleepRepeat && st.SleepPass > 0;
                st.SleepPass++;
                if (st.SequenceNo <= 0) st.SequenceNo = _cycleState?.Round ?? 1;
                else if (restarted) st.SequenceNo++;
                st.StepIndex = 1;
                if (restarted) RefreshUiForNewCyclePass(station, clearAux: false);
            }
            else st.StepIndex++;
        }
        else if (stage == CycleStage.Work)
        {
            if (st.Stage != CycleStage.Work || string.Equals(item.Id, firstId, StringComparison.OrdinalIgnoreCase))
            {
                var restarted = st.WorkPass > 0;
                st.WorkPass++;
                if (st.SequenceNo <= 0) st.SequenceNo = _cycleState?.Round ?? 1;
                else if (restarted) st.SequenceNo++;
                st.StepIndex = 1;
                if (restarted) RefreshUiForNewCyclePass(station, clearAux: false);
            }
            else st.StepIndex++;
        }
        else if (st.Stage != stage)
        {
            if (st.SequenceNo <= 0) st.SequenceNo = _cycleState?.Round ?? 1;
            st.StepIndex = 1;
        }
        else
        {
            st.StepIndex++;
        }

        st.Stage = stage;
        st.StepTotal = stageTotal;
        st.ActiveItemId = item.Id;
        st.ActiveItemRunning = true;
        st.IsSleepingPhase = stage is CycleStage.SleepEnter or CycleStage.SleepRepeat;

        var phaseStep = _cycleState?.Phase.Step ?? "";
        var stepPos = Math.Min(st.StepIndex, stageTotal);
        switch (stage)
        {
            case CycleStage.SleepRepeat:
                var sleepPass = Math.Max(1, st.SleepPass);
                station.CurrentStep = $"{phaseStep} · Sleep Loop (#{sleepPass}) · {item.Name}";
                st.Badge = $"Loop · Pass #{sleepPass}";
                st.StepCounterText = $"{stepPos} / {stageTotal} · #{sleepPass}";
                break;
            case CycleStage.SleepEnter:
                station.CurrentStep = $"{phaseStep} · {StageLabel(stage)} · {item.Name}";
                st.Badge = "Sleep Entry";
                st.StepCounterText = $"{stepPos} / {stageTotal} (Sleep)";
                break;
            case CycleStage.Prepare:
                station.CurrentStep = $"{phaseStep} · {StageLabel(stage)} · {item.Name}";
                st.Badge = "Preparing";
                st.StepCounterText = $"{stepPos} / {stageTotal} (Prep)";
                break;
            default:
                var workPass = Math.Max(1, st.WorkPass);
                station.CurrentStep = $"{phaseStep} · Work (#{workPass}) · {item.Name}";
                st.Badge = workPass > 1 ? $"Pass #{workPass}" : "";
                st.StepCounterText = $"{stepPos} / {stageTotal}";
                break;
        }

        var targetNode = FindSidebarLeafNode(item.Id);
        st.ActiveGroupTitle = targetNode?.Parent?.Title
            ?? (stage == CycleStage.Prepare ? _cyclePrepareGroupNode?.Title
                : stage is CycleStage.SleepEnter or CycleStage.SleepRepeat ? _cycleSleepGroupNode?.Title
                : item.Group)
            ?? "";
        station.MarkStepRunning(item);
        if (stage != CycleStage.Work)
            st.AuxItemStatus[item.Id] = TestStatus.Running;

        if (!ReferenceEquals(station, SelectedStation)) return;
        CycleItemText = $"{station.DisplayName}：{station.CurrentStep}";
        SyncCycleUiToSidebar(station, forceScroll: stage is CycleStage.SleepEnter or CycleStage.SleepRepeat);
    }

    private void OnCycleItemFinished(StationViewModel station, TestItemDefinition item, TestResult result, CycleStage stage)
    {
        // 长时间循环会产生大量结果：界面只保留当前轮次结果，完整记录在 TestLog 的数据文件里
        if (station.Results.Count >= MaxCycleResultRows) station.Results.RemoveAt(0);
        var seqNo = _stationCycleUi.TryGetValue(station.Index, out var uiState) && uiState.SequenceNo > 0
            ? uiState.SequenceNo
            : (_cycleState?.Round ?? 1);
        var row = station.OnItemFinished(item, result, seqNo,
            fallbackVolt: EffectiveTraceVolt(),
            fallbackTemp: EffectiveTraceTempC(),
            fallbackHumidity: EffectiveTraceHumidity());
        Monitor.RecordTestResult(station.Index, item, result, EffectiveTraceVolt(), EffectiveTraceTempC());
        if (_stationCycleUi.TryGetValue(station.Index, out var st))
        {
            st.ActiveItemRunning = false;
            if (stage != CycleStage.Work)
                st.AuxItemStatus[item.Id] = result.Status;
            if (stage == CycleStage.SleepRepeat)
            {
                var pass = Math.Max(1, st.SleepPass);
                station.CurrentStep = $"{_cycleState?.Phase.Step} · Sleep Loop (#{pass}) · {item.Name}";
            }
        }
        if (result.Status == TestStatus.Pass) PassCount++;
        else if (result.Status is TestStatus.Fail or TestStatus.Error) FailCount++;
        else WarnCount++;
        if (ReferenceEquals(station, SelectedStation))
        {
            UpdateLiveTelemetryFromResult(result);
            _ = PollLiveTelemetryAsync();
        }
        if (!ReferenceEquals(station, SelectedStation)) return;

        var node = FindSidebarLeafNode(item.Id);
        if (node is not null)
        {
            node.Status = result.Status;
            // SleepRepeat 的等待间隔期间仍处于休眠循环中，保持节点与 Sleep 分组黄色高亮
            var keepCurrent = st is { Stage: CycleStage.SleepRepeat };
            node.IsCurrent = keepCurrent;
            node.Parent?.RefreshGroupStatus();
            if (keepCurrent && node.Parent is not null)
            {
                node.Parent.IsCurrent = true;
                node.Parent.Status = TestStatus.Running;
                node.Parent.RuntimeBadge = st!.Badge;
            }
        }
        if (st is not null)
            CurrentItemText = $"{station.DisplayName}：{station.CurrentStep}";

        if (Results.Count >= MaxCycleResultRows) Results.RemoveAt(0);
        Results.Add(row);
        if (SelectedResult is null) SelectedResult = row;
    }

    private TestNodeViewModel? FindSidebarLeafNode(string itemId) =>
        _nodeById.TryGetValue(itemId, out var workNode) ? workNode
        : _auxNodeById.TryGetValue(itemId, out var auxNode) ? auxNode
        : null;

    /// <summary>把指定工位的循环状态与 Sleep/Work 高亮同步到主界面右侧边栏与计数器。</summary>
    internal void SyncCycleUiToSidebar(StationViewModel? station, bool forceScroll = false)
    {
        if (station is null || !_stationCycleUi.TryGetValue(station.Index, out var st))
            return;

        foreach (var leaf in AuxLeaves())
        {
            leaf.Status = st.AuxItemStatus.TryGetValue(leaf.Id, out var s) ? s : TestStatus.NotRun;
            leaf.IsCurrent = false;
        }
        _cyclePrepareGroupNode?.RefreshGroupStatus();
        _cycleSleepGroupNode?.RefreshGroupStatus();

        foreach (var leaf in AllLeaves()) leaf.IsCurrent = false;
        foreach (var grp in FunctionGroups) { grp.IsCurrent = false; grp.RuntimeBadge = ""; }
        foreach (var grp in SidebarFunctionGroups) { grp.IsCurrent = false; grp.RuntimeBadge = ""; }

        CurrentStepCounterText = st.StepCounterText;
        if (!string.IsNullOrEmpty(station.CurrentStep))
            CurrentItemText = $"{station.DisplayName}：{station.CurrentStep}";

        var activeLeaf = !string.IsNullOrEmpty(st.ActiveItemId) ? FindSidebarLeafNode(st.ActiveItemId) : null;
        if (activeLeaf is not null)
        {
            if (st.ActiveItemRunning)
                activeLeaf.Status = TestStatus.Running;
            activeLeaf.IsCurrent = st.ActiveItemRunning || st.Stage == CycleStage.SleepRepeat;
            if (activeLeaf.Parent is not null)
                activeLeaf.Parent.IsExpanded = true;
        }

        var activeGroup = activeLeaf?.Parent
            ?? SidebarFunctionGroups.FirstOrDefault(g => string.Equals(g.Title, st.ActiveGroupTitle, StringComparison.OrdinalIgnoreCase))
            ?? (st.IsSleepingPhase ? _cycleSleepGroupNode : null);
        if (activeGroup is not null)
        {
            activeGroup.IsExpanded = true;
            activeGroup.IsCurrent = true;
            if (st.ActiveItemRunning || st.IsSleepingPhase)
                activeGroup.Status = TestStatus.Running;
            activeGroup.RuntimeBadge = st.Badge;
            if (forceScroll || !string.Equals(_lastActivatedSidebarTitle, activeGroup.Title, StringComparison.OrdinalIgnoreCase))
            {
                _lastActivatedSidebarTitle = activeGroup.Title;
                SidebarGroupActivated?.Invoke(activeGroup);
            }
        }
    }
}
