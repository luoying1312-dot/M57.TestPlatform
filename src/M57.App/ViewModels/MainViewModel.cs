using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using M57.App.Localization;
using M57.App.Security;
using M57.Core.Cycle;
using M57.Core.Data;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Reports;
using M57.Core.Scripts;
using Microsoft.Win32;

namespace M57.App.ViewModels;

/// <summary>主窗口视图模型：工程管理、连接管理、测试树、执行控制、日志与结果。</summary>
public partial class MainViewModel : ObservableObject
{
    public const int MonitorTabIndex = 7;
    public const int ResultsTabIndex = 8;
    public const int LogTabIndex = 9;
    public const int HistoryTabIndex = 10;
    private const int MaxLogRows = 4000;
    private readonly Dispatcher _ui = Application.Current.Dispatcher;
    private readonly FileLogger _fileLogger;
    private readonly UiLogBuffer _uiLogBuffer;
    private readonly M57.Core.Diagnostics.MemoryWatchdog _memoryWatchdog;
    private readonly string _profilesDir;
    private readonly Dictionary<string, DiagConfig> _baseProfileDiags = new(StringComparer.OrdinalIgnoreCase);
    private List<TestItemDefinition> _items = new();
    private Dictionary<string, TestNodeViewModel> _nodeById = new();
    private RunRecord? _lastRun;
    private bool _loading;
    private bool _suppressDirty;
    private CancellationTokenSource? _runCancellation;
    private TaskCompletionSource? _runCompletion;
    private readonly SafeShutdownTracker _shutdownTracker = new();
    private Task? _shutdownWorkTask;
    private bool _shutdownCompleted;

    public event Action? LogsFlushed;
    public Func<bool?>? ConfirmDiscardChanges { get; set; }

    public DeviceHub Hub { get; } = new();
    /// <summary>结果库、执行日志和 TestLog 所在的数据目录。</summary>
    public string DataDir { get; }
    public TestEngine Engine { get; }
    public ResultStore Store { get; }
    public MonitorViewModel Monitor { get; }
    public TestProject Project { get; private set; } = new();

    public ObservableCollection<ProductProfile> Profiles { get; } = new();
    public ObservableCollection<TestNodeViewModel> Nodes { get; } = new();
    public ObservableCollection<ParamRow> ParamRows { get; } = new();
    public ObservableCollection<string> LimitRows { get; } = new();
    public ObservableCollection<LogRow> Logs { get; } = new();
    public ObservableCollection<ResultRow> Results { get; } = new();
    public ObservableCollection<MeasurementTraceRow> SingleTraceRows { get; } = new();
    private int _singleTraceRowCounter;
    public ObservableCollection<MeasurementTraceRow> Module1TraceRows =>
        IsDv && Stations.Count > 0 ? Stations[0].TraceRows : SingleTraceRows;
    public ObservableCollection<TestNodeViewModel> FunctionItems { get; } = new();
    /// <summary>右侧 LabVIEW 风格 Function 列表（按测试模块/分组去重展示，运行到当前模块时整行亮黄色高亮）。</summary>
    public ObservableCollection<TestNodeViewModel> FunctionGroups { get; } = new();
    /// <summary>主界面右侧 Sidebar Function 列表（包含 Work 分组及循环 Prepare/Sleep 辅助阶段，不污染 Config 序列勾选）。</summary>
    public ObservableCollection<TestNodeViewModel> SidebarFunctionGroups { get; } = new();
    /// <summary>主界面右侧 Sidebar 测试树节点（包含 Work 树及循环 Prepare/Sleep 辅助阶段）。</summary>
    public ObservableCollection<TestNodeViewModel> SidebarNodes { get; } = new();
    public event Action<TestNodeViewModel>? SidebarGroupActivated;
    public ObservableCollection<RunSummary> History { get; } = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(VersionBadgeText))] private ProductProfile? _selectedProfile;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanRunSelectedItem))] private TestNodeViewModel? _selectedNode;
    [ObservableProperty] private ResultRow? _selectedResult;
    [ObservableProperty] private RunSummary? _selectedHistory;
    [ObservableProperty] private string _projectPath = "";
    [ObservableProperty] private bool _isProjectDirty;
    [ObservableProperty] private string _windowTitle = App.DisplayName;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSecondaryTabSelected))] private int _selectedTab = DefaultTab;
    [ObservableProperty] private bool _autoScroll;
    [ObservableProperty] private bool _showStepTreeInSidebar;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentUserDisplay))] private string _currentUserId = UserRoles.Operator;
    /// <summary>报告和界面上的角色标签。调试授权不读它，只看 <see cref="AdminSession"/>。</summary>
    [ObservableProperty] private string _currentUserRole = UserRoles.Operator;
    /// <summary>软件管理员会话。调试是否放行只看密码校验后的 <see cref="AdminSession.IsAuthenticated"/>。</summary>
    public AdminSession AdminSession { get; }
    /// <summary>专用调试入口和命令使用软件管理员密码会话授权。</summary>
    public IDebugAuthorization DebugAuthorization { get; }

    public static string SoftwareVersionBadge { get; } = ResolveSoftwareVersionBadge();

    private static string ResolveSoftwareVersionBadge()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(MainViewModel).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        string? raw = null;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIndex = info.IndexOf('+');
            raw = (plusIndex >= 0 ? info[..plusIndex] : info).Trim();
        }
        if (string.IsNullOrWhiteSpace(raw))
            raw = assembly.GetName().Version?.ToString(3);
        if (string.IsNullOrWhiteSpace(raw))
            raw = "0.0.0";
        return raw.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? "V" + raw[1..] : "V" + raw;
    }

    public string CurrentUserDisplay => Loc.F("Main.UserPrefix", CurrentUserId);
    public string LogCountDisplay => Loc.F("Main.Log.TotalFormat", Logs.Count);

    [RelayCommand] private void SetLanguageEnglish() => Loc.Instance.SetLanguage(UiLanguage.EnUs);
    [RelayCommand] private void SetLanguageChinese() => Loc.Instance.SetLanguage(UiLanguage.ZhCn);

    public bool IsSecondaryTabSelected => SelectedTab >= 6;
    /// <summary>仅限命令行 --demo 冒烟/长周期老化使用；正常交互启动始终为 false（强制实机硬件模式）。</summary>
    internal bool AllowCliSimulation { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentStatusDisplay), nameof(BottomStatusState), nameof(BottomStatusText), nameof(Module1TabStatus))]
    private bool _isRunning;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentStatusDisplay), nameof(BottomStatusState), nameof(BottomStatusText))]
    private bool _isPaused;
    [ObservableProperty] private bool _canPause;
    [ObservableProperty] private bool _isShuttingDown;
    [ObservableProperty] private string _currentItemText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BottomStatusText), nameof(Module1TabStatus))] private int _passCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BottomStatusText), nameof(Module1TabStatus))] private int _failCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BottomStatusText))] private int _warnCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverallLabel), nameof(CurrentStatusDisplay), nameof(BottomStatusState), nameof(BottomStatusText), nameof(Module1TabStatus))]
    private string _overallText = "—";
    public string OverallLabel => OverallText == "Running" ? "Running" : OverallText;

    public string CurrentStatusDisplay => IsPaused ? Loc.T("Status.Paused")
        : IsRunning ? Loc.T("Status.Testing")
        : OverallText is "—" or "" ? Loc.T("Status.Ready")
        : OverallText == "ABORT" ? Loc.T("Common.Stop") : OverallText;

    public string CurrentModuleDisplay => IsDv
        ? (IsRunning ? Loc.T("Status.AllModule") : (SelectedStation?.DisplayName ?? Loc.T("Status.AllModule")))
        : "Module 1";

    public string VersionBadgeText => SoftwareVersionBadge;

    public string BottomStatusState => IsPaused ? "Paused"
        : IsRunning ? "Running"
        : OverallText == "PASS" ? "Pass"
        : OverallText is "FAIL" or "ERROR" or "ABORT" ? "Fail"
        : "Idle";

    public string BottomStatusText => IsPaused ? Loc.T("Status.TestPaused")
        : IsRunning ? Loc.F("Status.TestRunningDetail", BatchProgressText)
        : OverallText == "PASS" ? Loc.F("Status.TestPass", PassCount, WarnCount)
        : OverallText is "FAIL" or "ERROR" or "ABORT" ? Loc.F("Status.TestFail", FailCount, PassCount)
        : Loc.T("Status.ReadyBanner");

    public TestStatus Module1TabStatus => IsDv && Stations.Count > 0 ? Stations[0].ModuleTabStatus
        : IsRunning ? TestStatus.Running
        : FailCount > 0 || OverallText is "FAIL" or "ERROR" or "ABORT" ? TestStatus.Fail
        : PassCount > 0 ? TestStatus.Pass
        : TestStatus.Warn;
    [ObservableProperty] private string _runInfoText = "";
    [ObservableProperty] private string _loopCountText = "1";
    [ObservableProperty] private string _loopDurationText = "0";


    [ObservableProperty] private string _itemTitle = Loc.T("Item.NoneSelected");
    [ObservableProperty] private string _itemMeta = "";
    [ObservableProperty] private string _itemDescription = "";
    [ObservableProperty] private string _itemAcceptance = "";
    [ObservableProperty] private string _itemTimeout = "";
    [ObservableProperty] private bool _itemSelected;

    public MainViewModel()
    {
        // 环境变量 M57_DATA_DIR 可以把结果库、日志和 TestLog 指到别处（隔离的仿真验证不写进日常使用的数据目录）
        var dataDir = Environment.GetEnvironmentVariable("M57_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "M57TestPlatform");
        Directory.CreateDirectory(dataDir);
        DataDir = dataDir;
        _fileLogger = new FileLogger(Path.Combine(dataDir, "logs"));
        _uiLogBuffer = new UiLogBuffer(Logs, _ui, MaxLogRows);
        _uiLogBuffer.BatchAppended += OnLogBatchAppended;
        Store = new ResultStore(Path.Combine(dataDir, "results.db"));
        Engine = new TestEngine(Hub, store: Store);
        Monitor = new MonitorViewModel(Hub)
        {
            ChamberTempProvider = () => EffectiveTraceTempC(),
            SupplyVoltProvider = () => EffectiveTraceVolt(),
            StationIpProvider = idx => idx >= 0 && idx < Stations.Count ? Stations[idx].EcuIp : EcuIp,
        };
        Monitor.SetPollingContext(SelectedTab == MonitorTabIndex, IsRunning);
        Hub.ScriptCanFrame += (ch, isTx, frame) =>
            Monitor.RecordCanFrame(0, ch, isTx, frame, _bench?.CanBitrate ?? 500_000, _bench?.CanDataBitrate ?? 2_000_000);
        ScriptLabViewExecutor.TsnTrafficReported += OnTsnTrafficReported;
        Loc.LanguageChanged += OnLanguageChanged;
        Logs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(LogCountDisplay));
        AdminSession = new AdminSession(
            AdminPasswordStore.CreateDefault(),
            () => WindowsAdministratorDebugAuthorization.Instance.GetDenialReason() is null);
        AdminSession.Changed += (_, _) =>
            CurrentUserRole = AdminSession.IsAuthenticated ? UserRoles.Admin : UserRoles.Operator;
        DebugAuthorization = new CallbackDebugAuthorization(() =>
            AdminSession.IsAuthenticated ? null : Loc.T("Debug.AppAdminRequired"));
        _profilesDir = Path.Combine(AppContext.BaseDirectory, "profiles");

        Engine.Log += e => { _fileLogger.Write(e); _uiLogBuffer.Enqueue(e); };
        Engine.ItemStarted += item => PostRunUiUpdate(() => OnItemStarted(item));
        Engine.ItemFinished += (item, result) => PostRunUiUpdate(() => OnItemFinished(item, result));
        Hub.StateChanged += () => OnUi(RefreshSingleDutConnectionStatus);
        _memoryWatchdog = new M57.Core.Diagnostics.MemoryWatchdog(
            DataDir,
            log: (level, msg) => Info(level, msg),
            onMemoryPressure: () => OnUi(TrimUiBuffersForMemoryPressure),
            reportDirectory: () => TestLogDir);
        _memoryWatchdog.Start(TimeSpan.FromSeconds(60));
        StartEthStatusPolling();
        StartTempPolling();
    }

    private void OnTsnTrafficReported(ScriptLabViewExecutor.TsnTrafficReport report) =>
        OnUi(() => Monitor.RecordTsnTraffic(report));

    private void OnLanguageChanged(UiLanguage _) => OnUi(() =>
    {
        UpdateTitle();
        UpdateStationAggregate();
        OnPropertyChanged(nameof(CurrentUserDisplay));
        OnPropertyChanged(nameof(CurrentStatusDisplay));
        OnPropertyChanged(nameof(BottomStatusText));
        OnPropertyChanged(nameof(RunNodeLabel));
        OnPropertyChanged(nameof(LogCountDisplay));
        OnPropertyChanged(nameof(CurrentModuleDisplay));
        OnPropertyChanged(nameof(SingleDutEcuStatusDetail));
        OnPropertyChanged(nameof(SingleDutAgentStatusDetail));
        OnPropertyChanged(nameof(ScriptName));
        OnPropertyChanged(nameof(ScriptToolTip));
        OnPropertyChanged(nameof(DiagSummary));
        OnPropertyChanged(nameof(AgentIpHint));
        OnPropertyChanged(nameof(EcuIpHint));
        OnPropertyChanged(nameof(ReportDirectoryHint));
        OnPropertyChanged(nameof(StationIpWarning));
        OnPropertyChanged(nameof(DebugTarget));
    });

    private void TrimUiBuffersForMemoryPressure()
    {
        foreach (var st in Stations)
            st.TrimUiBuffersForMemoryPressure(500);
        while (SingleTraceRows.Count > 500) SingleTraceRows.RemoveAt(0);
        while (Results.Count > 500) Results.RemoveAt(0);
    }

    // 测试步骤的界面更新让用户输入和计时器先执行。收尾前等待同优先级的更新依次处理完。
    private void PostRunUiUpdate(Action action) =>
        _ui.BeginInvoke(DispatcherPriority.Background, action);

    private Task DrainRunUiUpdatesAsync() =>
        _ui.InvokeAsync(static () => { }, DispatcherPriority.Background).Task;

    private void OnUi(Action action)
    {
        if (_ui.CheckAccess()) action();
        else _ui.BeginInvoke(action);
    }

    // ============================ 初始化 / 工程 ============================

    public async Task InitializeAsync(string? projectFile = null)
    {
        try
        {
            ProfileFactory.EnsureDefaultProfiles(_profilesDir);
            foreach (var p in ConfigStore.LoadProfiles(_profilesDir)) Profiles.Add(p);
        }
        catch (Exception e)
        {
            Info("ERROR", "Could not load product profiles: " + e.Message);
        }
        if (Profiles.Count == 0)
        {
            Profiles.Add(ProfileFactory.Create(ProfileFactory.Core8M));
            Profiles.Add(ProfileFactory.Create(ProfileFactory.M57H));
        }
        Info("INFO", $"Loaded {Profiles.Count} product profiles ({_profilesDir})");
        EnsureDefaultScripts();

        if (projectFile is not null && File.Exists(projectFile)) await LoadProjectAsync(projectFile);
        else await ApplyProjectAsync(new TestProject { TestKind = DefaultTestKind }, "");
        SelectedTab = DefaultTab;
        RefreshHistory();
    }

    partial void OnSelectedTabChanged(int value)
    {
        Monitor.SetPollingContext(value == MonitorTabIndex, IsRunning);
        if (IsDv && value >= 0 && value < Stations.Count && !ReferenceEquals(SelectedStation, Stations[value]))
            SelectedStation = Stations[value];
    }

    [RelayCommand] private void ShowWaveformTab() => SelectedTab = SelectedTab == MonitorTabIndex ? (IsDv ? StationTabIndex : DefaultTab) : MonitorTabIndex;
    [RelayCommand]
    private void SelectMonitorStation(StationViewModel? station)
    {
        if (station is null) return;
        if (IsDv)
        {
            if (ReferenceEquals(SelectedStation, station))
                Monitor.SelectChannel(station.Index, StationHub(station) ?? Hub, station.DisplayName);
            else
                SelectedStation = station;
        }
        else
        {
            Monitor.SelectChannel(station.Index, Hub, station.DisplayName);
        }
    }
    [RelayCommand] private void ShowStationsTab() => SelectedTab = StationTabIndex;
    [RelayCommand] private void ReturnToModule1() => SelectedTab = DefaultTab;
    [RelayCommand] private void ToggleSidebarTree() => ShowStepTreeInSidebar = !ShowStepTreeInSidebar;

    partial void OnIsProjectDirtyChanged(bool value) => UpdateTitle();

    internal void MarkProjectDirty()
    {
        if (_loading || _suppressDirty || _cycleRefreshing) return;
        IsProjectDirty = true;
    }

    private async Task ApplyProjectAsync(TestProject project, string path)
    {
        _loading = true;
        _suppressDirty = true;
        try
        {
            project.UseSimulation = AllowCliSimulation;
            await ReleaseStationsAsync();            // 工位运行时绑定的是旧工程的工位配置
            Project = project;
            ProjectPath = path;
            RebuildStations();
            ClearRunDisplay();
            _script = ResolveProjectScript(project);  // 脚本决定产品、测试类型和序列
            var profile = Profiles.FirstOrDefault(p => p.Id == project.ProductId) ?? Profiles.First();
            project.ProductId = profile.Id;
            SelectedProfile = null;                  // 先清空，确保下面的赋值一定触发产品切换逻辑
            _loading = false;
            SelectedProfile = profile;
            OnPropertyChanged(string.Empty);         // 刷新全部“工程设置”绑定
            OnScriptChangedForCycle(restoreProject: true);
            IsProjectDirty = false;
            UpdateTitle();
            SelectedTab = DefaultTab;
            await ApplyRuntimeAsync();
        }
        finally
        {
            _loading = false;
            _suppressDirty = false;
        }
    }

    private void UpdateTitle() =>
        WindowTitle = $"{App.DisplayName} — {(string.IsNullOrEmpty(ProjectPath) ? Loc.T("Main.UntitledProject") : Path.GetFileName(ProjectPath))}{(IsProjectDirty ? " *" : "")}";

    public bool CanProceedWithProjectChange()
    {
        if (!IsProjectDirty || ConfirmDiscardChanges is null) return true;
        var choice = ConfirmDiscardChanges();
        if (choice is null) return false;
        if (choice == true) return TrySaveProject();
        return true;
    }

    public bool TrySaveProject()
    {
        if (string.IsNullOrEmpty(ProjectPath)) return SaveProjectWithDialog();
        return SaveTo(ProjectPath);
    }

    [RelayCommand]
    private async Task NewProjectAsync()
    {
        if (IsRunning || IsShuttingDown || !CanProceedWithProjectChange()) return;
        await ApplyProjectAsync(new TestProject { ProductId = SelectedProfile?.Id ?? ProfileFactory.Core8M, TestKind = DefaultTestKind }, "");
        Info("INFO", "Created a new project");
    }

    [RelayCommand]
    private async Task OpenProjectAsync()
    {
        if (IsRunning || IsShuttingDown || !CanProceedWithProjectChange()) return;
        var projectPattern = $"*{ConfigStore.ProjectExtension};*{ConfigStore.LegacyProjectExtension}";
        var dialog = new OpenFileDialog { Filter = $"FigKey Test Project ({projectPattern})|{projectPattern}|All Files (*.*)|*.*" };
        if (dialog.ShowDialog() == true) await LoadProjectAsync(dialog.FileName);
    }

    public async Task LoadProjectAsync(string file)
    {
        try
        {
            var project = ConfigStore.LoadProject(file);
            await ApplyProjectAsync(project, file);
            Info("INFO", "Loaded project: " + file);
        }
        catch (Exception e)
        {
            Info("ERROR", "Could not load project: " + e.Message);
        }
    }

    [RelayCommand]
    private void SaveProject() => TrySaveProject();

    [RelayCommand]
    private void SaveProjectAs() => SaveProjectWithDialog();

    private bool SaveProjectWithDialog()
    {
        var extension = ConfigStore.ProjectExtension;
        var name = string.IsNullOrEmpty(ProjectPath)
            ? (SelectedProfile?.DisplayName ?? "FigKey").Replace(' ', '_')
            : Path.GetFileNameWithoutExtension(ProjectPath);
        var dialog = new SaveFileDialog
        {
            Filter = $"FigKey Test Project (*{extension})|*{extension}",
            DefaultExt = extension,
            FileName = name + extension,
            InitialDirectory = Path.GetDirectoryName(ProjectPath) ?? "",
        };
        dialog.FileOk += (_, args) =>
        {
            if (Path.GetExtension(dialog.FileName).Equals(extension, StringComparison.OrdinalIgnoreCase)) return;
            args.Cancel = true;
            System.Windows.MessageBox.Show(Loc.F("Project.InvalidExtension", extension), App.DisplayName);
        };
        return dialog.ShowDialog() == true && SaveTo(dialog.FileName);
    }

    public bool SaveTo(string file)
    {
        try
        {
            Project.Name = Path.GetFileNameWithoutExtension(file);
            CaptureSelection();
            CaptureCycleSettings();
            ConfigStore.SaveProject(Project, file);
            ProjectPath = file;
            IsProjectDirty = false;
            UpdateTitle();
            Info("INFO", "Saved project: " + file);
            return true;
        }
        catch (Exception e)
        {
            Info("ERROR", "Could not save project: " + e.Message);
            return false;
        }
    }

    // ============================ 产品切换 / 测试树 ============================

    internal void RegisterBaseProfileDiag(ProductProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.Id))
            _baseProfileDiags[profile.Id] = profile.Diag.Clone();
    }

    internal void ApplyProjectDiagOverride(ProductProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Id)) return;
        if (!_baseProfileDiags.ContainsKey(profile.Id))
            _baseProfileDiags[profile.Id] = profile.Diag.Clone();

        var match = Project.ProductDiagOverrides.FirstOrDefault(kv =>
            string.Equals(kv.Key, profile.Id, StringComparison.OrdinalIgnoreCase));
        profile.Diag = match.Value is not null
            ? match.Value.Clone()
            : _baseProfileDiags[profile.Id].Clone();
    }

    internal void SaveProjectDiagOverride(ProductProfile profile, DiagConfig updated)
    {
        if (!string.IsNullOrWhiteSpace(profile.Id) && !_baseProfileDiags.ContainsKey(profile.Id))
            _baseProfileDiags[profile.Id] = profile.Diag.Clone();
        profile.Diag = updated.Clone();
        if (!string.IsNullOrWhiteSpace(profile.Id))
        {
            var existingKey = Project.ProductDiagOverrides.Keys.FirstOrDefault(k =>
                string.Equals(k, profile.Id, StringComparison.OrdinalIgnoreCase));
            if (existingKey is not null && existingKey != profile.Id)
                Project.ProductDiagOverrides.Remove(existingKey);
            Project.ProductDiagOverrides[profile.Id] = updated.Clone();
        }
        OnPropertyChanged(nameof(DiagSummary));
        OnPropertyChanged(nameof(EcuIpHint));
        OnPropertyChanged(nameof(StationIpWarning));
        MarkProjectDirty();
    }

    partial void OnSelectedProfileChanged(ProductProfile? value)
    {
        if (value is null || _loading) return;
        var changed = Project.ProductId != value.Id;
        Project.ProductId = value.Id;
        if (changed)
        {
            Project.SelectedItems.Clear();       // 不同产品测试集不同，恢复默认勾选
            Project.ParamOverrides.Clear();
            MarkProjectDirty();
        }
        ApplyProjectDiagOverride(value);
        BuildTree(value);
        RefreshStationSteps();
        Monitor.SetProfile(value);
        OnPropertyChanged(nameof(ScriptInfo));
        OnPropertyChanged(nameof(DiagSummary));
        OnPropertyChanged(nameof(ProductDescription));
        OnPropertyChanged(nameof(EcuIpHint));
        OnPropertyChanged(nameof(StationIpWarning));
        if (changed)
        {
            Info("INFO", $"Selected product {value.DisplayName} and loaded {_items.Count} test items");
            ClearRunDisplay();
            _ = ApplyRuntimeAsync(restart: true);
        }
    }

    private void BuildTree(ProductProfile profile)
    {
        ClearTestItemSelection();
        // 序列来源是表格脚本：只有明确刷新/加载脚本后才生成测试组与步骤，默认打开时列表保持为空。
        var roots = new List<(string Title, List<TestItemDefinition> Items)>();
        if (_script is not null && _script.ProductId == profile.Id)
        {
            roots.Add(($"{_script.Name} ({KindLabel})", _script.Items.Select(i => i.Clone()).ToList()));
        }
        _items = roots.SelectMany(r => r.Items).ToList();
        foreach (var item in _items)
            if (Project.ParamOverrides.TryGetValue(item.Id, out var overrides))
                item.Params = (JsonObject)overrides.DeepClone();

        foreach (var oldLeaf in AllLeaves()) oldLeaf.CheckedChanged -= OnTreeLeafCheckedChanged;
        Nodes.Clear();
        _nodeById = new Dictionary<string, TestNodeViewModel>();
        var selected = Project.SelectedItems.Count > 0 ? Project.SelectedItems.ToHashSet() : null;
        var expandGroups = _items.Select(i => i.Group).Distinct().Count() <= 3;
        foreach (var (title, items) in roots)
        {
            var root = new TestNodeViewModel(NodeKind.Category, title) { IsExpanded = true };
            foreach (var group in items.GroupBy(i => i.Group))
            {
                var groupNode = new TestNodeViewModel(NodeKind.Group, group.Key, root) { IsExpanded = expandGroups };
                foreach (var item in group)
                {
                    var node = new TestNodeViewModel(NodeKind.Item, item.Name, groupNode, item) { RunCommand = RunTreeNodesCommand };
                    node.SetCheckedSilently(selected?.Contains(item.Id) ?? item.DefaultSelected);
                    node.CheckedChanged += OnTreeLeafCheckedChanged;
                    groupNode.Children.Add(node);
                    _nodeById[item.Id] = node;
                }
                root.Children.Add(groupNode);
            }
            root.RefreshUpwards();
            root.RefreshGroupStatus();
            Nodes.Add(root);
        }
        FunctionItems.Clear();
        FunctionGroups.Clear();
        foreach (var leaf in AllLeaves()) FunctionItems.Add(leaf);
        foreach (var root in Nodes)
        foreach (var grp in root.Children)
            FunctionGroups.Add(grp);
        RebuildSidebarCycleNodes();
        SelectedNode = null;
    }

    private void ClearCurrentSelections()
    {
        foreach (var leaf in AllLeaves()) leaf.IsCurrent = false;
        foreach (var leaf in AuxLeaves()) leaf.IsCurrent = false;
        foreach (var grp in FunctionGroups) { grp.IsCurrent = false; grp.RuntimeBadge = ""; }
        foreach (var grp in SidebarFunctionGroups) { grp.IsCurrent = false; grp.RuntimeBadge = ""; }
    }

    private void OnTreeLeafCheckedChanged()
    {
        MarkProjectDirty();
        if (IsDv && !_loading && !IsRunning) RefreshStationSteps();
    }

    private IEnumerable<TestNodeViewModel> AllLeaves() => Nodes.SelectMany(n => n.Leaves());

    [RelayCommand]
    private void CheckAll()
    {
        foreach (var n in Nodes) n.IsChecked = true;
        if (Nodes.Count > 0) MarkProjectDirty();
        if (IsDv && !_loading && !IsRunning) RefreshStationSteps();
    }

    [RelayCommand]
    private void UncheckAll()
    {
        foreach (var n in Nodes) n.IsChecked = false;
        if (Nodes.Count > 0) MarkProjectDirty();
        if (IsDv && !_loading && !IsRunning) RefreshStationSteps();
    }

    [RelayCommand]
    private void CheckDefault()
    {
        foreach (var leaf in AllLeaves()) leaf.SetCheckedSilently(leaf.Definition!.DefaultSelected);
        foreach (var n in Nodes) n.RefreshUpwards();
        if (Nodes.Count > 0) MarkProjectDirty();
        if (IsDv && !_loading && !IsRunning) RefreshStationSteps();
    }

    // ============================ 参数面板 ============================

    partial void OnSelectedNodeChanged(TestNodeViewModel? value)
    {
        ParamRows.Clear();
        LimitRows.Clear();
        var item = value?.Definition;
        ItemSelected = item is not null;
        if (item is null)
        {
            ItemTitle = value?.Title ?? Loc.T("Item.NoneSelected");
            ItemMeta = value is null ? "" : Loc.F("Item.Count", value.Leaves().Count());
            ItemDescription = ItemAcceptance = ItemTimeout = "";
            return;
        }
        ItemTitle = $"{item.Id}  {item.Name}";
        ItemMeta = Loc.F(
            "Item.Meta",
            item.Category,
            item.Group,
            item.Executor,
            item.Command is null ? "" : Loc.F("Item.MetaCommand", item.Command),
            item.Priority,
            item.AbortOnFail ? Loc.T("Item.MetaAbortOnFail") : "",
            item.WarnOnly ? Loc.T("Item.MetaWarnOnly") : "");
        ItemDescription = item.Description;
        ItemAcceptance = item.Acceptance;
        ItemTimeout = item.TimeoutMs.ToString();
        foreach (var kv in item.Params)
            ParamRows.Add(new ParamRow { Key = kv.Key, Value = kv.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : kv.Value?.ToJsonString() ?? "null" });
        foreach (var limit in item.Limits)
        {
            var m = new Measurement { Min = limit.Min, Max = limit.Max, Unit = limit.Unit, Expected = limit.Expect, Pass = limit.Judge ? true : null };
            LimitRows.Add($"{limit.Label ?? limit.Field} ({limit.Field}): {(limit.Judge ? m.ExpectedText : Loc.T("Item.LogOnly"))}");
        }
    }

    [RelayCommand]
    private void ApplyParams()
    {
        if (IsRunning) return;
        var item = SelectedNode?.Definition;
        if (item is null) return;
        var obj = new JsonObject();
        foreach (var row in ParamRows)
        {
            var text = row.Value.Trim();
            JsonNode? node;
            var original = item.Params[row.Key];
            if (original is JsonValue ov && ov.TryGetValue<string>(out _)) node = JsonValue.Create(text);   // 原值是字符串：保持字符串
            else
            {
                try { node = JsonNode.Parse(text); }
                catch (System.Text.Json.JsonException) { node = JsonValue.Create(text); }
            }
            obj[row.Key] = node;
        }
        item.Params = obj;
        if (int.TryParse(ItemTimeout, out var timeout) && timeout > 0) item.TimeoutMs = timeout;
        Project.ParamOverrides[item.Id] = (JsonObject)obj.DeepClone();
        MarkProjectDirty();
        Info("INFO", $"Updated parameters for {item.Id}");
    }

    [RelayCommand]
    private void ResetParams()
    {
        if (IsRunning) return;
        var item = SelectedNode?.Definition;
        var original = _script?.Items.FirstOrDefault(i => i.Id == item?.Id) ?? SelectedProfile?.FindItem(item?.Id ?? "");
        if (item is null || original is null) return;
        item.Params = (JsonObject)original.Params.DeepClone();
        item.TimeoutMs = original.TimeoutMs;
        Project.ParamOverrides.Remove(item.Id);
        MarkProjectDirty();
        OnSelectedNodeChanged(SelectedNode);
        Info("INFO", $"Restored default parameters for {item.Id}");
    }

    internal void InspectItem(TestNodeViewModel node)
    {
        if (ReferenceEquals(SelectedNode, node)) OnSelectedNodeChanged(node);
        else SelectedNode = node;
    }

    // ============================ 连接管理 ============================


    /// <summary>正常产线模式关闭内置仿真服务使用实机；仅命令行 --demo 仿真老化时启动单工位仿真器。</summary>
    private async Task ApplySimulationAsync(bool restart = false)
    {
        Project.UseSimulation = AllowCliSimulation;
        if (AllowCliSimulation)
        {
            if (SelectedProfile is not { } profile) return;
            try
            {
                if (restart && Hub.Simulated) await Hub.StopSimulationAsync();
                if (!Hub.Simulated) await Hub.StartSimulationAsync(profile);
            }
            catch (Exception e)
            {
                Info("ERROR", "Could not start CLI simulator: " + e.Message);
            }
            return;
        }
        if (Hub.Simulated)
        {
            try
            {
                await Hub.StopSimulationAsync();
            }
            catch (Exception e)
            {
                Info("ERROR", "Could not stop simulator: " + e.Message);
            }
        }
    }

    // ============================ 执行控制 ============================

    // “启动”命令见 MainViewModel.Script.cs：执行脚本里勾选的步骤

    private bool CanRunSelection => !IsRunning && !_loading && !IsShuttingDown && (!IsDv || SelectedStation is { Enabled: true });

    private bool CanRunNode(TestNodeViewModel? node) =>
        CanRunSelection && node?.Definition is { } item && item.Executor != TestEngine.ReportExecutorKey;

    public bool CanRunSelectedItem => CanRunNode(SelectedNode);
    public string RunNodeLabel => IsDv
        ? Loc.F("Main.Side.RunThisItemOn", SelectedStation?.DisplayName ?? Loc.T("Main.Side.SelectedStation"))
        : Loc.T("Main.Side.RunThisItem");

    private void RefreshRunNodeCommand()
    {
        RunNodeCommand.NotifyCanExecuteChanged();
        RunTreeNodesCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanRunSelectedItem));
    }

    partial void OnIsRunningChanged(bool value)
    {
        RefreshRunNodeCommand();
        Monitor.SetPollingContext(SelectedTab == MonitorTabIndex, value);
    }

    /// <summary>右键菜单或参数窗口中的单项运行。</summary>
    [RelayCommand(CanExecute = nameof(CanRunNode))]
    private Task RunNodeAsync(TestNodeViewModel? node)
    {
        if (!CanRunNode(node)) return Task.CompletedTask;
        return RunRoundsAsync(RunMode.Selected, [node!.Definition!], 1, TimeSpan.Zero, IsDv ? SelectedStation : null);
    }

    private async Task RunRoundsAsync(RunMode mode, IReadOnlyList<TestItemDefinition> items, int count, TimeSpan durationLimit,
        StationViewModel? stationTarget = null)
    {
        var profile = SelectedProfile;
        if (profile is null || IsRunning || _loading || IsShuttingDown) return;
        var dv = mode == RunMode.DvPvAuto || stationTarget is not null;
        if (items.Count == 0)
        {
            RunInfoText = Loc.T(dv ? "Run.NoDvSteps" : "Run.NoSelectedSteps");
            Info("WARN", dv ? "No DV/PV steps are available. Test skipped." : "Select at least one step in the test tree.");
            if (dv) OverallText = "SKIP";
            return;
        }
        if (dv && !Stations.Any(s => s.Enabled))
        {
            Info("WARN", "Enable at least one station in Station Overview.");
            SelectedTab = StationTabIndex;
            return;
        }

        var sequence = items.Select(item => item.Clone()).ToList();
        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runCancellation = cancellation;
        _runCompletion = completion;
        var ct = cancellation.Token;
        var modeName = stationTarget is not null ? $"{stationTarget.Name} · {(sequence.Count == 1 ? "Single Item" : "Selected Items")}"
            : dv ? "Six-Station Run" : TestEngine.ModeName(mode, Project.TestKind.ToString());
        var modeLabel = stationTarget is not null
            ? $"{stationTarget.DisplayName} · {Loc.T(sequence.Count == 1 ? "Run.SingleItem" : "Run.SelectedItems")}"
            : dv ? Loc.T("Run.SixModuleParallel") : RunModeLabel(mode, Project.TestKind.ToString());
        var description = $"{modeLabel} · {profile.DisplayName}";
        var looping = count != 1 || durationLimit > TimeSpan.Zero;
        var batchId = looping ? Guid.NewGuid() : Guid.Empty;
        var finished = 0;
        var passed = 0;
        var aborted = 0;
        var skipped = 0;
        var unsavedRuns = 0;
        IReadOnlyList<RunRecord>? lastRuns = null;
        var elapsed = new Stopwatch();
        var limitReached = false;
        var limitReason = (Log: "", Label: "");
        IsRunning = true;
        IsPaused = false;
        CanPause = false;
        OverallText = "Running";
        RunInfoText = Loc.F("Run.Preparing", description);
        ExportReportCommand.NotifyCanExecuteChanged();
        if (dv && SelectedTab > StationTabIndex) SelectedTab = DefaultTab;
        else if (!dv && SelectedTab > StationTabIndex) SelectedTab = DefaultTab;
        try
        {
            if (stationTarget is not null)
            {
                // 等待加载脚本时正在准备的工位，单项执行只使用选中的工位。
                await _runtimeGate.WaitAsync(ct);
                _runtimeGate.Release();
            }
            else if (dv)
            {
                await ApplyRuntimeAsync(restart: false, startingRun: true);
            }
            ct.ThrowIfCancellationRequested();
            if (IsSingleDut && mode == RunMode.Selected && !sequence.Any(item => item.IsFigKeyStep))
                sequence = AddSingleDutSelectionConnections(profile, sequence);
            var manager = _stationManager;
            if (dv)
            {
                if (manager is null) throw new InvalidOperationException("Station runtime is not ready");
                ApplyStationSteps(sequence);
                if (stationTarget is not null)
                {
                    _runStations = [stationTarget];
                }
                else
                {
                    _runStations = Stations.Where(station => station.Enabled).ToList();
                    if (SelectedStation is not { Enabled: true }) SelectedStation = _runStations[0];
                }
                ApplyInjection(stationTarget);
            }

            if (looping)
                Info("INFO", $"Starting loop test. Batch {batchId:N}, round limit {(count == 0 ? "Unlimited" : count)}, duration limit {(durationLimit == TimeSpan.Zero ? "Unlimited" : $"{durationLimit.TotalMinutes:0.###} min")}");
            elapsed.Start();
            BeginBatchProgress(elapsed, count, durationLimit, sequence.Count, dv);
            var logStations = dv
                ? _runStations.Select(s => new CycleStation(
                    s.Index,
                    ResolveStationDut(s.Index),
                    manager!.Stations.First(r => r.Index == s.Index).Hub)).ToList()
                : new List<CycleStation> { new(0, ResolveStationDut(0), Hub) };
            _activeRunLog = StartNonCycleRunLog(
                logStations,
                _script?.Path ?? Project.ScriptPath ?? "",
                count);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // 在派发下一轮之前复查时长，避免界面调度跨过截止时间后再开一轮。
                if (finished > 0 && (count > 0 && finished >= count || durationLimit > TimeSpan.Zero && elapsed.Elapsed >= durationLimit))
                {
                    limitReached = true;
                    limitReason = count > 0 && finished >= count
                        ? ("Round limit reached", Loc.T("Run.RoundLimitReached"))
                        : ("Duration limit reached", Loc.T("Run.DurationLimitReached"));
                    break;
                }
                _batchRound = checked(finished + 1);
                _batchSingleDone = 0;
                var cycle = looping ? new TestCycle(batchId, _batchRound, count)
                {
                    DurationLimit = durationLimit > TimeSpan.Zero ? durationLimit : null,
                } : null;
                RunInfoText = $"{(cycle is null ? "" : $"{RoundLabel(cycle)} · ")}{description}";
                if (cycle is not null) Info("INFO", $"Starting loop test{cycle}");
                _activeRunLog?.BeginRound(_batchRound, count, description, elapsed.Elapsed);

                lastRuns = dv
                    ? await RunStationsRoundAsync(manager!, profile, sequence, ct, cycle, stationTarget)
                    : await RunSingleRoundAsync(profile, sequence, mode, ct, cycle);
                finished++;
                unsavedRuns += lastRuns.Count(run => !string.IsNullOrEmpty(run.PersistenceError));
                var roundAborted = lastRuns.Any(run => run.Aborted);
                var roundPassed = lastRuns.All(run => run.Overall == "PASS");
                var roundSkipped = lastRuns.All(run => run.Overall == "SKIP");
                if (roundAborted) aborted++;
                else if (roundPassed) passed++;
                else if (roundSkipped) skipped++;

                if (cycle is not null)
                {
                    var result = roundAborted ? "ABORT" : roundPassed ? "PASS" : roundSkipped ? "SKIP" : "FAIL";
                    Info(result, $"Loop test{cycle} finished: {result}");
                    _memoryWatchdog.MaybeCompactBetweenRounds();
                }
                ct.ThrowIfCancellationRequested();
                if (roundAborted)
                {
                    if (stationTarget is not null && sequence.Count == 1) limitReached = true;
                    if (looping) Info("WARN", "This round triggered the abort-on-failure policy. The loop test ended early.");
                    break;
                }
                await _ui.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
            }
            OverallText = stationTarget is not null ? lastRuns![0].Overall
                : limitReached && passed == finished ? "PASS"
                : limitReached && skipped == finished ? "SKIP" : "FAIL";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            OverallText = "ABORT";
        }
        catch (Exception e)
        {
            Info("ERROR", $"{modeName} failed to complete: {e.Message}");
            OverallText = "ERROR";
        }
        finally
        {
            var savedLogDir = "";
            if (_activeRunLog is { } activeLog)
            {
                try { await DrainRunUiUpdatesAsync(); } catch { }
                _activeRunLog = null;
                savedLogDir = activeLog.Directory;
                try
                {
                    activeLog.Close(CurrentEnvironmentReading);
                    if (savedLogDir.Length > 0) CycleLogDirText = savedLogDir;
                }
                catch (Exception e)
                {
                    Info("ERROR", "Failed to finalize test data log: " + e.Message);
                }
            }
            try
            {
                var seconds = elapsed.Elapsed.TotalSeconds;
                var duration = Loc.F("Run.ElapsedSeconds", seconds);
                var persistenceNote = unsavedRuns > 0 ? $" · {Loc.F("Status.UnsavedRuns", unsavedRuns)}" : "";
                var logNote = savedLogDir.Length > 0 ? Loc.F("Run.DataDirSuffix", savedLogDir) : "";
                if (looping)
                {
                    var rounds = count > 0 ? $"{finished} / {count}" : finished.ToString();
                    var failed = finished - passed - aborted - skipped;
                    RunInfoText = Loc.F("Run.LoopFinishedSummary", rounds, persistenceNote, passed, failed, aborted) +
                                  (skipped > 0 ? Loc.F("Run.SkippedSuffix", skipped) : "") + $" · {duration}" +
                                  (limitReason.Label.Length > 0 ? $" · {limitReason.Label}" : "") + logNote;
                    var logSummary = $"Completed {rounds} rounds · PASS {passed} · FAIL {failed} · Aborted {aborted}" +
                                     (skipped > 0 ? $" · Skipped {skipped}" : "") + $" · Elapsed {seconds:0.0} s" +
                                     (limitReason.Log.Length > 0 ? $" · {limitReason.Log}" : "") + persistenceNote;
                    Info(OverallText, $"Loop test batch {batchId:N} finished: {OverallText}. {logSummary}");
                }
                else
                {
                    var result = dv && stationTarget is null && lastRuns is not null
                        ? Loc.F("Run.ModulesPassed", lastRuns.Count(run => run.Overall == "PASS"), lastRuns.Count)
                        : OverallText;
                    var mis = dv ? "" : lastRuns?.FirstOrDefault()?.Mis;
                    RunInfoText = $"{description}{persistenceNote} · {result} · {duration}" + (string.IsNullOrEmpty(mis) ? "" : $" · MIS {mis}") + logNote;
                }
            }
            catch (Exception e)
            {
                Info("ERROR", "Failed to finalize run summary: " + e.Message);
            }
            finally
            {
                try
                {
                    // 单项 / 多选运行（含 DV 单工位选中项）是在已上电的产品上调试，不动电源；
                    // 整批运行与循环测试一致，按台架 power.normalEnd / power.abortEnd 决定结束后是否断电。
                    var normalEnd = !ct.IsCancellationRequested && OverallText != "ERROR" &&
                        lastRuns?.Any(run => run.Aborted) != true;
                    var endState = normalEnd ? _bench.Power.NormalEnd : _bench.Power.AbortEnd;
                    if (mode != RunMode.Selected && (endState.PowerOff || endState.RelaysOff))
                    {
                        bool shutdownSucceeded;
                        try
                        {
                            shutdownSucceeded = await ShutdownAutoPowerAsync(endState.PowerOff, endState.RelaysOff);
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
                            "Hardware power-off or relay reset could not be confirmed after test run.");
                        if (!shutdownSucceeded)
                        {
                            RunInfoText += Loc.T("Run.HardwareShutdownIncomplete");
                            OverallText = "ERROR";
                        }
                    }
                }
                finally
                {
                    IsRunning = false;
                    IsPaused = false;
                    CanPause = false;
                    CurrentItemText = "";
                    try
                    {
                        ClearCurrentSelections();
                        RefreshHistory();
                        ExportReportCommand.NotifyCanExecuteChanged();
                        EndBatchProgress(limitReached);
                    }
                    finally
                    {
                        _runCancellation = null;
                        _runCompletion = null;
                        completion.TrySetResult();
                    }
                }
            }
        }
    }

    private async Task<IReadOnlyList<RunRecord>> RunSingleRoundAsync(ProductProfile profile,
        IReadOnlyList<TestItemDefinition> items, RunMode mode, CancellationToken ct, TestCycle? cycle)
    {
        foreach (var item in items)
            if (_nodeById.TryGetValue(item.Id, out var node)) node.Status = TestStatus.NotRun;
        foreach (var n in Nodes) n.RefreshGroupStatus();
        Results.Clear();
        SingleTraceRows.Clear();
        _singleTraceRowCounter = 0;
        SelectedResult = null;
        PassCount = FailCount = WarnCount = 0;
        UpdateBatchProgress();
        CanPause = true;
        CaptureSelection();
        Project.Uts.EnsureStationBts();
        Project.Uts.SyncMirrorsFromNiMax();
        M57.Core.Comm.Instruments.ScpiSessions.RegisterNiMaxAliases(Project.Uts.NiMaxInstruments);
        Hub.Bench?.ApplyUtsStationBindings(Project.Uts, Project.Stations);
        var project = CreateRunProjectSnapshot();
        try
        {
            var run = await Task.Run(() => Engine.RunAsync(profile, project, items, mode, cancellationToken: ct, cycle: cycle), ct);
            _lastRun = run;
            return [run];
        }
        finally
        {
            await DrainRunUiUpdatesAsync();
            IsPaused = false;
            CanPause = false;
            CurrentItemText = "";
            ClearCurrentSelections();
        }
    }

    private void OnItemStarted(TestItemDefinition item)
    {
        CurrentItemText = $"{item.Id}  {item.Name}";
        ClearCurrentSelections();
        if (_nodeById.TryGetValue(item.Id, out var node))
        {
            node.Status = TestStatus.Running;
            node.IsCurrent = true;
            if (node.Parent is not null)
            {
                node.Parent.IsExpanded = true;
                node.Parent.IsCurrent = true;
                SidebarGroupActivated?.Invoke(node.Parent);
            }
            node.Parent?.Parent?.RefreshGroupStatus();
        }
    }

    private void OnItemFinished(TestItemDefinition item, TestResult result)
    {
        if (result.Status != TestStatus.Aborted) _batchSingleDone++;
        UpdateBatchProgress();
        if (_nodeById.TryGetValue(item.Id, out var node))
        {
            node.Status = result.Status;
            node.Parent?.Parent?.RefreshGroupStatus();
        }
        var row = new ResultRow { Index = Results.Count + 1, Result = result };
        if (Results.Count >= StationViewModel.MaxResultRows) Results.RemoveAt(0);
        Results.Add(row);
        UpdateLiveTelemetryFromResult(result);
        Monitor.RecordTestResult(0, item, result, EffectiveTraceVolt(), EffectiveTraceTempC());
        var round = Math.Max(1, _batchRound);
        if (!IsDv) _activeRunLog?.RecordItem(0, item, result, round, CurrentEnvironmentReading(0));
        var expanded = MeasurementTraceRow.ExpandWithRound(_singleTraceRowCounter + 1, round, result,
            EffectiveTraceVolt(), EffectiveTraceTempC(), EffectiveTraceHumidity(), _latestCoolingTempC, _latestCoolingFlow, row);
        _singleTraceRowCounter += expanded.Count;
        var singleOverflow = SingleTraceRows.Count + expanded.Count - StationViewModel.MaxTraceRows;
        if (singleOverflow > 0)
        {
            var drop = Math.Min(SingleTraceRows.Count, singleOverflow + 200);
            for (var d = 0; d < drop; d++) SingleTraceRows.RemoveAt(0);
        }
        foreach (var trace in expanded)
            SingleTraceRows.Add(trace);
        _ = PollLiveTelemetryAsync();
        if (SelectedResult is null) SelectedResult = row;
        switch (result.Status)
        {
            case TestStatus.Pass: PassCount++; break;
            case TestStatus.Fail or TestStatus.Error: FailCount++; break;
            default: WarnCount++; break;
        }
    }

    [RelayCommand]
    private void PauseResume()
    {
        if (!IsRunning) return;
        if (Engine.IsPaused) { Engine.Resume(); IsPaused = Engine.IsPaused; }
        else if (Engine.Pause()) IsPaused = true;
    }

    [RelayCommand]
    private void Stop()
    {
        if (_runCancellation is not { IsCancellationRequested: false }) return;
        var confirm = MessageBox.Show(
            "确认停止当前测试？停止后将中断当前运行并关闭电源输出。",
            "确认停止测试",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;
        StopCore();
    }

    private void StopCore()
    {
        if (_runCancellation is not { IsCancellationRequested: false } cancellation) return;
        CanPause = false;
        _batchClock?.Stop();
        RunInfoText = Loc.T("Run.Aborting");
        Info("WARN", "Operator requested a test abort");
        cancellation.Cancel();
    }

    // ============================ 日志 / 报告 / 历史 ============================

    private void OnLogBatchAppended() => LogsFlushed?.Invoke();

    private void Info(string level, string message)
    {
        var entry = new LogEntry(DateTime.Now, "", level, message);
        _fileLogger.Write(entry);
        _uiLogBuffer.Enqueue(entry);
    }

    [RelayCommand]
    private void ClearLog() => _uiLogBuffer.Clear();

    [RelayCommand]
    private void OpenExecutionLogDir()
    {
        var logsDir = Path.Combine(DataDir, "logs");
        try
        {
            Directory.CreateDirectory(logsDir);
            var todayLog = Path.Combine(logsDir, $"{DateTime.Now:yyyyMMdd}.log");
            var targetFile = File.Exists(todayLog)
                ? todayLog
                : Directory.EnumerateFiles(logsDir, "*.log")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
            if (!string.IsNullOrEmpty(targetFile) && File.Exists(targetFile))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{targetFile}\"") { UseShellExecute = true });
                return;
            }
            OpenDirectoryInExplorer(logsDir, "application log folder");
        }
        catch (Exception e)
        {
            Info("WARN", $"Failed to open application log folder ({logsDir}): {e.Message}");
        }
    }

    private bool CanExport() => _lastRun is not null && !IsRunning;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private void ExportReport()
    {
        if (_lastRun is null) return;
        try
        {
            var files = ReportService.Export(_lastRun, ReportService.ResolveDirectory(Project.ReportDirectory), Project.ReportPdf, Project.ReportExcel);
            foreach (var f in files) Info("INFO", "Report exported: " + f);
            if (files.Count == 0) Info("WARN", "Select at least one report format in Project Settings.");
        }
        catch (Exception e)
        {
            Info("ERROR", "Could not export report: " + e.Message);
        }
    }

    private TestProject CreateRunProjectSnapshot()
    {
        var project = Project.Clone();
        // 自动导出的 PDF/Excel 汇总放进本次模板运行目录下的 Reports 子目录，避免与顶层时间戳模板目录混杂
        if (_activeRunLog is { } activeLog)
            project.ReportDirectory = Path.Combine(activeLog.Directory, "Reports");
        return project;
    }

    private void OpenDirectoryInExplorer(string directory, string label)
    {
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\"") { UseShellExecute = true });
        }
        catch (Exception e) { Info("ERROR", $"Could not open {label}: " + e.Message); }
    }

    [RelayCommand]
    private void OpenReportDir() => OpenDirectoryInExplorer(ReportService.ResolveDirectory(Project.ReportDirectory), "report folder");

    [RelayCommand]
    private void BrowseReportDir()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.T("Main.Dlg.ReportDirTitle"),
            InitialDirectory = Directory.Exists(ReportDirectory) ? ReportDirectory : ReportService.ResolveDirectory(null)
        };
        if (dialog.ShowDialog() == true) ReportDirectory = dialog.FolderName;
    }

    [RelayCommand]
    private void RefreshHistory()
    {
        try
        {
            History.Clear();
            foreach (var r in Store.ListRuns()) History.Add(r);
        }
        catch (Exception e) { Info("ERROR", "Could not load test history: " + e.Message); }
    }

    [RelayCommand]
    private void LoadHistory()
    {
        if (SelectedHistory is null || IsRunning) return;
        var run = Store.LoadRun(SelectedHistory.RunId);
        if (run is null) return;
        _lastRun = run;
        Results.Clear();
        foreach (var r in run.Results) Results.Add(new ResultRow { Index = Results.Count + 1, Result = r });
        SelectedResult = Results.FirstOrDefault();
        PassCount = run.PassCount;
        FailCount = run.FailCount;
        WarnCount = run.Results.Count - run.PassCount - run.FailCount;
        OverallText = run.Overall;
        RunInfoText = $"{Loc.T("Run.HistoryPrefix")} · {run.ProductName} · {RunModeLabel(run.Mode, run.TestKind)}{(string.IsNullOrEmpty(run.Station) ? "" : " · " + run.Station)}{(run.Cycle is null ? "" : $" · {RoundLabel(run.Cycle)}")} · {run.StartTime:yyyy-MM-dd HH:mm:ss}";
        SelectedTab = ResultsTabIndex;
        ExportReportCommand.NotifyCanExecuteChanged();
    }

    // ============================ 工程设置绑定 ============================

    public string ProductDescription => SelectedProfile?.Description ?? "";

    public string DiagSummary
    {
        get
        {
            var d = SelectedProfile?.Diag;
            if (d is null) return "";
            return $"Transport {d.Transport}    ECU {d.EcuIp}:{d.Port} (VLAN {d.VlanId})    Tester 0x{d.TesterAddress:X4} -> ECU 0x{d.EcuAddress:X4}, Functional 0x{d.FunctionalAddress:X4}\n" +
                   $"P2 {d.P2ClientMs} ms / P2* {d.P2StarClientMs} ms    TesterPresent {d.TesterPresentIntervalMs} ms    Boot Wait {d.BootTimeoutSec} s    DTC Mask 0x{d.DtcStatusMask:X2}    Fault Routine RID 0x{d.FaultRoutineId:X4}\n" +
                   Loc.T("Main.DiagSummaryNote");
        }
    }

    public string OperatorName
    {
        get => Project.Operator;
        set
        {
            var next = value ?? "";
            if (Project.Operator == next) return;
            Project.Operator = next;
            OnPropertyChanged();
            MarkProjectDirty();
        }
    }

    public bool UseSimulation
    {
        get => AllowCliSimulation && Project.UseSimulation;
        set
        {
            Project.UseSimulation = AllowCliSimulation && value;
            OnPropertyChanged();
        }
    }

    public string AgentIp
    {
        get => Project.AgentIp;
        set { var next = value ?? ""; if (Project.AgentIp == next) return; Project.AgentIp = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
    public string AgentPortText
    {
        get => Project.AgentPort > 0 ? Project.AgentPort.ToString() : "";
        set
        {
            var next = int.TryParse(value, out var p) ? p : 0;
            if (Project.AgentPort == next) { OnPropertyChanged(); return; }
            Project.AgentPort = next;
            OnPropertyChanged();
            MarkProjectDirty();
        }
    }
    public string EcuIp
    {
        get => Project.EcuIp;
        set { var next = value ?? ""; if (Project.EcuIp == next) return; Project.EcuIp = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
    public string AgentIpHint => Loc.F("Cfg.Hint.DefaultEndpoint", $"{SelectedProfile?.Agent.Ip}:{SelectedProfile?.Agent.Port}");
    public string EcuIpHint => Loc.F("Cfg.Hint.DefaultEndpoint", SelectedProfile?.Diag.EcuIp ?? "");

    public bool EeAbortOnFail
    {
        get => Project.EePolicy == FailPolicy.Abort;
        set { var next = value ? FailPolicy.Abort : FailPolicy.Skip; if (Project.EePolicy == next) return; Project.EePolicy = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
    public bool PtAbortOnFail
    {
        get => Project.PtPolicy == FailPolicy.Abort;
        set { var next = value ? FailPolicy.Abort : FailPolicy.Skip; if (Project.PtPolicy == next) return; Project.PtPolicy = next; OnPropertyChanged(); MarkProjectDirty(); }
    }

    public string ReportDirectory
    {
        get => Project.ReportDirectory;
        set { var next = value ?? ""; if (Project.ReportDirectory == next) return; Project.ReportDirectory = next; OnPropertyChanged(); OnPropertyChanged(nameof(ReportDirectoryHint)); OnPropertyChanged(nameof(TestLogDir)); MarkProjectDirty(); }
    }
    public string ReportDirectoryHint => Loc.F("Cfg.Hint.CurrentDir", ReportService.GetDirectoryPath(Project.ReportDirectory));
    public bool ReportPdf { get => Project.ReportPdf; set { if (Project.ReportPdf == value) return; Project.ReportPdf = value; OnPropertyChanged(); MarkProjectDirty(); } }
    public bool ReportExcel { get => Project.ReportExcel; set { if (Project.ReportExcel == value) return; Project.ReportExcel = value; OnPropertyChanged(); MarkProjectDirty(); } }
    public string SdkVersion { get => Project.SdkVersion; set { var next = value ?? ""; if (Project.SdkVersion == next) return; Project.SdkVersion = next; OnPropertyChanged(); OnPropertyChanged(nameof(VersionBadgeText)); MarkProjectDirty(); } }
    public string Mcm6cVersion { get => Project.Mcm6cVersion; set { var next = value ?? ""; if (Project.Mcm6cVersion == next) return; Project.Mcm6cVersion = next; OnPropertyChanged(); MarkProjectDirty(); } }

    private string Master(string key) => Project.MasterFile.TryGetValue(key, out var v) ? v : "";
    private void SetMaster(string key, string value, string property)
    {
        var next = (value ?? "").Trim();
        Project.MasterFile.TryGetValue(key, out var current);
        if (next.Length == 0)
        {
            if (current is null) { OnPropertyChanged(property); return; }
            Project.MasterFile.Remove(key);
        }
        else
        {
            if (current == next) { OnPropertyChanged(property); return; }
            Project.MasterFile[key] = next;
        }
        OnPropertyChanged(property);
        MarkProjectDirty();
    }
    public string MasterF180 { get => Master("F180"); set => SetMaster("F180", value, nameof(MasterF180)); }
    public string MasterF189 { get => Master("F189"); set => SetMaster("F189", value, nameof(MasterF189)); }
    public string Master0322 { get => Master("0322"); set => SetMaster("0322", value, nameof(Master0322)); }

    public string AllowedDtcText
    {
        get => string.Join(", ", Project.AllowedDtcs.Count > 0 ? Project.AllowedDtcs : SelectedProfile?.AllowedDtcs ?? new List<string>());
        set
        {
            var next = value.Split(new[] { ',', ';', ' ', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (Project.AllowedDtcs.SequenceEqual(next, StringComparer.Ordinal)) { OnPropertyChanged(); return; }
            Project.AllowedDtcs = next;
            OnPropertyChanged();
            MarkProjectDirty();
        }
    }

    public bool InstrumentsEnabled { get => Project.Instruments.Enabled; set { if (Project.Instruments.Enabled == value) return; Project.Instruments.Enabled = value; OnPropertyChanged(); MarkProjectDirty(); } }
    public double? ManualVoltageV
    {
        get => Project.Instruments.ManualVoltageV;
        set
        {
            if (Project.Instruments.ManualVoltageV == value) return;
            Project.Instruments.ManualVoltageV = value;
            OnPropertyChanged();
            MarkProjectDirty();
        }
    }
    public double? ManualCurrentLimitA
    {
        get => Project.Instruments.ManualCurrentLimitA;
        set
        {
            if (Project.Instruments.ManualCurrentLimitA == value) return;
            Project.Instruments.ManualCurrentLimitA = value;
            OnPropertyChanged();
            MarkProjectDirty();
        }
    }
    public string PowerSupplyAddress { get => Project.Instruments.PowerSupplyAddress; set { var next = value ?? ""; if (Project.Instruments.PowerSupplyAddress == next) return; Project.Instruments.PowerSupplyAddress = next; OnPropertyChanged(); MarkProjectDirty(); } }
    public string PowerSupplyReadCurrentCommand { get => Project.Instruments.PowerSupplyReadCurrentCommand; set { var next = value ?? ""; if (Project.Instruments.PowerSupplyReadCurrentCommand == next) return; Project.Instruments.PowerSupplyReadCurrentCommand = next; OnPropertyChanged(); MarkProjectDirty(); } }
    public string PowerSupplyReadVoltageCommand { get => Project.Instruments.PowerSupplyReadVoltageCommand; set { var next = value ?? ""; if (Project.Instruments.PowerSupplyReadVoltageCommand == next) return; Project.Instruments.PowerSupplyReadVoltageCommand = next; OnPropertyChanged(); MarkProjectDirty(); } }
    public string MeterAddress { get => Project.Instruments.MeterAddress; set { var next = value ?? ""; if (Project.Instruments.MeterAddress == next) return; Project.Instruments.MeterAddress = next; OnPropertyChanged(); MarkProjectDirty(); } }
    public string MeterQueryCommand { get => Project.Instruments.MeterQueryCommand; set { var next = value ?? ""; if (Project.Instruments.MeterQueryCommand == next) return; Project.Instruments.MeterQueryCommand = next; OnPropertyChanged(); MarkProjectDirty(); } }

    // 仿真故障注入（仅仿真模式有效，用于演示 FAIL 判定）
    private bool _injectVoltage, _injectTemperature, _injectDtc, _injectBoot, _injectFault;
    public bool InjectVoltage { get => _injectVoltage; set { _injectVoltage = value; OnPropertyChanged(); ApplyInjection(); } }
    public bool InjectTemperature { get => _injectTemperature; set { _injectTemperature = value; OnPropertyChanged(); ApplyInjection(); } }
    public bool InjectDtc { get => _injectDtc; set { _injectDtc = value; OnPropertyChanged(); ApplyInjection(); } }
    public bool InjectBoot { get => _injectBoot; set { _injectBoot = value; OnPropertyChanged(); ApplyInjection(); } }
    public bool InjectFault { get => _injectFault; set { _injectFault = value; OnPropertyChanged(); ApplyInjection(); } }

    private void ApplyInjection(StationViewModel? station = null)
    {
        if (IsDv)
        {
            // DV 类型：只注入到选中的工位，便于演示“个别工位 FAIL、其余 PASS”
            if (_stationManager is null) return;
            foreach (var runtime in _stationManager.Stations)
                SetInjection(runtime.Hub.SimEcu?.Injection, runtime.Index == (station ?? SelectedStation)?.Index);
            return;
        }
        SetInjection(Hub.SimEcu?.Injection, true);
    }

    public Task BeginOrGetShutdownTask()
    {
        if (_shutdownWorkTask is { IsCompleted: false } existing)
            return existing;
        if (_shutdownCompleted)
            return Task.CompletedTask;

        IsShuttingDown = true;
        _shutdownWorkTask = ExecuteShutdownCoreAsync();
        return _shutdownWorkTask;
    }

    public void ResetShutdownIfIncomplete()
    {
        if (_shutdownCompleted) return;
        if (_shutdownWorkTask is { IsCompleted: false }) return;
        IsShuttingDown = false;
        _shutdownWorkTask = null;
    }

    public void FinalizeShutdownLogs()
    {
        _uiLogBuffer.Dispose();
        _fileLogger.Dispose();
        _shutdownCompleted = true;
    }

    internal bool FlushSoakLogs() => _fileLogger.Flush(TimeSpan.FromSeconds(15)) && _fileLogger.DroppedEntries == 0;

    private async Task ExecuteShutdownCoreAsync()
    {
        // 先等待在途测试完成安全中止与硬件断电，并确认电源/继电器关断成功后再销毁后台监控与设备连接，
        // 避免关断失败或 10s 等待超时返回主界面时进入半销毁状态或静默退场。
        await _shutdownTracker.EnsureHardwareShutdownBeforeExitAsync(
            _runCompletion?.Task,
            StopCore,
            async pending =>
            {
                try
                {
                    return await ShutdownAutoPowerAsync(pending.PowerOff, pending.RelaysOff, pending.CommandRelayLines);
                }
                catch (Exception ex)
                {
                    Info("ERROR", "Hardware shutdown retry failed: " + ex.Message);
                    return false;
                }
            },
            status => RunInfoText = status);
        _memoryWatchdog.Dispose();
        StopEthStatusPolling();
        StopTempPolling();
        ScriptLabViewExecutor.TsnTrafficReported -= OnTsnTrafficReported;
        Loc.LanguageChanged -= OnLanguageChanged;
        Monitor.Stop();
        _cycleTimer?.Stop();
        RunInfoText = Loc.T("App.ExitingReleasing");
        await ReleaseStationsAsync();
        await Hub.DisposeAsync();
        DisposeManualRelays();
        M57.Core.Scripts.ScriptLabViewExecutor.ClearAllSleepQuiet();
        M57.Core.Comm.Instruments.ScpiSessions.CloseAllVisaSessions();
        M57.Core.Comm.Rsu.NativeWorkerHost.ShutdownAllWorkers();
        RunInfoText = Loc.T("App.ExitingReleased");
    }

    public async Task ShutdownAsync()
    {
        await BeginOrGetShutdownTask();
        FinalizeShutdownLogs();
    }
}

