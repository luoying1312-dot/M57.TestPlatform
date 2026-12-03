using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Simulation;

namespace M57.App.ViewModels;

/// <summary>
/// 测试类型（EE / EMC / DV 三选一）与 DV 六工位并行。
/// EE / EMC 走单 DUT 运行时（<see cref="Hub"/> + <see cref="Engine"/>）；
/// DV 走 <see cref="StationManager"/>：每个工位独立的连接与执行引擎，共享一台程控电源。
/// </summary>
public partial class MainViewModel
{
    /// <summary>“6 工位总览”页签序号。</summary>
    public const int StationTabIndex = 6;
    /// <summary>程序默认界面：EMC 测试 + “Module 1”明细页签（新建工程、未指定工程文件启动时使用）。</summary>
    public const TestKind DefaultTestKind = TestKind.EMC;
    public const int DefaultTab = 0;

    private readonly SemaphoreSlim _runtimeGate = new(1, 1);
    private int _runtimeGeneration;
    private StationManager? _stationManager;
    private TestProject? _stationManagerProject;
    private string _stationsReadyKey = "";
    private List<StationViewModel> _runStations = new();

    public IReadOnlyList<TestKindOption> TestKinds { get; } = new[]
    {
        new TestKindOption(TestKind.EE, "EE TEST"),
        new TestKindOption(TestKind.EMC, "EMC Test"),
        new TestKindOption(TestKind.DV, "DV / PV (6-Station)"),
    };

    public ObservableCollection<StationViewModel> Stations { get; } = new();
    public ObservableCollection<StationMatrixRow> StationMatrix { get; } = new();
    [ObservableProperty] private StationViewModel? _selectedStation;
    [ObservableProperty] private string _stationSummary = "";
    [ObservableProperty] private string _selectedMatrixCellDetail = "Click a station cell in the matrix for details; double-click to jump to Test Results for measurements and raw frames";

    internal M57.Core.Comm.Rsu.LxiRsuClient ActiveDisplayRsu =>
        IsDv ? (StationHub(SelectedStation)?.Rsu ?? _stationManager?.Stations.FirstOrDefault()?.Hub.Rsu ?? Hub.Rsu) : Hub.Rsu;

    public bool IsDv => Project.TestKind == TestKind.DV;
    public bool IsSingleDut => !IsDv;

    /// <summary>
    /// 切换到当前产品某个测试类型的默认脚本（命令行演示用）。
    /// 界面上没有测试类型下拉：测试类型由加载的脚本决定。
    /// </summary>
    public async Task SwitchTestKindAsync(TestKind kind)
    {
        if (IsRunning || (Project.TestKind == kind && _script is not null)) return;
        var profile = SelectedProfile ?? Profiles.First();
        await LoadScriptAsync(DefaultScriptPath(profile, kind), remember: false);
    }

    private void NotifyTestKindChanged()
    {
        OnPropertyChanged(nameof(IsDv));
        RefreshSingleDutConnectionStatus();
        OnPropertyChanged(nameof(IsSingleDut));
        OnPropertyChanged(nameof(Module1TraceRows));
        OnPropertyChanged(nameof(Module1TabStatus));
        OnPropertyChanged(nameof(CurrentModuleDisplay));
        OnPropertyChanged(nameof(VersionBadgeText));
        OnPropertyChanged(nameof(ScriptName));
        OnPropertyChanged(nameof(EditableScriptPath));
        OnPropertyChanged(nameof(ScriptInfo));
        OnPropertyChanged(nameof(ScriptToolTip));
        OnPropertyChanged(nameof(RunNodeLabel));
        RefreshRunNodeCommand();
    }

    private void ClearRunDisplay()
    {
        Results.Clear();
        SingleTraceRows.Clear();
        _singleTraceRowCounter = 0;
        SelectedResult = null;
        PassCount = FailCount = WarnCount = 0;
        OverallText = "—";
        BatchPercent = 0;
        BatchPercentText = "0%";
        BatchProgressText = "Ready";
        RunInfoText = "";
        CurrentItemText = "";
        _lastRun = null;
        ExportReportCommand.NotifyCanExecuteChanged();
    }

    /// <summary>把测试树当前的勾选状态写回工程。</summary>
    private void CaptureSelection()
    {
        if (_nodeById.Count == 0) return;
        Project.SelectedItems = AllLeaves().Where(l => l.IsChecked == true).Select(l => l.Id).ToList();
    }

    // ============================ 运行时切换 ============================

    /// <summary>
    /// 按当前测试类型准备运行时。DV：断开单 DUT 连接与仿真器，准备六个工位；
    /// EE / EMC：释放六个工位，恢复单 DUT 逻辑。
    /// </summary>
    private async Task ApplyRuntimeAsync(bool restart = false, bool startingRun = false)
    {
        if (SelectedProfile is null || (IsRunning && !startingRun)) return;
        var generation = Interlocked.Increment(ref _runtimeGeneration);
        await _runtimeGate.WaitAsync();
        try
        {
            var profile = SelectedProfile;
            if (profile is null || (IsRunning && !startingRun) || generation != Volatile.Read(ref _runtimeGeneration)) return;
            if (!IsDv)
            {
                await ReleaseStationsAsync();
                if (generation != Volatile.Read(ref _runtimeGeneration)) return;
                Monitor.SetHub(Hub);
                await ApplySimulationAsync(restart);
                return;
            }
            try
            {
                await Hub.DisconnectEcuAsync();
                await Hub.DisconnectAgentAsync();
                await Hub.StopSimulationAsync();
                if (generation != Volatile.Read(ref _runtimeGeneration)) return;

                if (_script is not { Items.Count: > 0 })
                {
                    await ReleaseStationsAsync();
                    ShowStation(SelectedStation);
                    return;
                }

                LoadBench();
                if (_stationManager is not null && (restart || !ReferenceEquals(_stationManagerProject, Project))) await ReleaseStationsAsync();
                if (generation != Volatile.Read(ref _runtimeGeneration)) return;
                var manager = _stationManager ??= CreateStationManager();
                foreach (var runtime in manager.Stations) runtime.Hub.Bench = _bench;
                _stationManagerProject = Project;
                Project.UseSimulation = AllowCliSimulation;
                var project = Project.Clone();
                project.UseSimulation = AllowCliSimulation;
                await Task.Run(() => manager.PrepareAsync(profile, project));
                if (generation != Volatile.Read(ref _runtimeGeneration)) return;

                var key = $"{profile.Id}|{project.Instruments.Enabled}";
                if (key != _stationsReadyKey)
                {
                    _stationsReadyKey = key;
                    Info("INFO", $"Six DV/PV stations ready for hardware testing. Shared power supply: {(manager.Bench.HasPowerSupply ? "configured" : "disabled. Step 1 power-on and Step 10 current logging require a configured supply.")}");
                }
            }
            catch (Exception e)
            {
                Info("ERROR", "Could not prepare stations: " + e.Message);
            }
            foreach (var s in Stations) SyncStationState(s);
            ShowStation(SelectedStation);
        }
        finally
        {
            _runtimeGate.Release();
        }
    }

    private StationManager CreateStationManager()
    {
        var manager = new StationManager(Project.Stations, Store);
        foreach (var runtime in manager.Stations)
        {
            runtime.Hub.Bench = _bench;      // 原有台架工作簿的 UDS 节点、DBC、工位 CAN 通道
            var stIdx = runtime.Index;
            runtime.Hub.ScriptCanFrame += (ch, isTx, frame) =>
                Monitor.RecordCanFrame(stIdx, ch, isTx, frame, _bench?.CanBitrate ?? 500_000, _bench?.CanDataBitrate ?? 2_000_000);
        }
        var configs = Project.Stations;
        manager.Log += (index, e) =>
        {
            var name = index < 0 ? "Power Supply" : configs[index].Name;
            _fileLogger.Write(e with { Message = $"[{name}] {e.Message}" });
            _uiLogBuffer.Enqueue(e, name);
        };
        manager.ItemStarted += (index, item) => PostRunUiUpdate(() => OnStationItemStarted(manager, index, item));
        manager.ItemFinished += (index, item, result) => PostRunUiUpdate(() => OnStationItemFinished(manager, index, item, result));
        manager.StationFinished += (index, run) => PostRunUiUpdate(() => OnStationFinished(manager, index, run));
        manager.StateChanged += index => OnUi(() =>
        {
            if (!ReferenceEquals(manager, _stationManager)) return;
            SyncStationState(Stations[index]);
        });
        return manager;
    }

    private async Task ReleaseStationsAsync()
    {
        var manager = _stationManager;
        if (manager is null) return;
        _stationManager = null;
        _stationManagerProject = null;
        _stationsReadyKey = "";
        foreach (var station in Stations) SyncStationState(station);
        try { await Task.Run(async () => await manager.DisposeAsync()); }
        catch (Exception e) { Info("WARN", "Error closing station connections: " + e.Message); }
    }

    /// <summary>工程变化后按工程文件里的工位配置重建工位卡片。</summary>
    private void RebuildStations()
    {
        Project.EnsureStations();
        foreach (var old in Stations)
        {
            old.EnabledChanged -= OnStationEnabledChanged;
            old.EcuIpChanged -= OnStationEcuIpChanged;
            old.ConfigChanged -= OnStationConfigChanged;
            old.PropertyChanged -= OnPrimaryStationPropertyChanged;
        }
        Stations.Clear();
        _runStations = new List<StationViewModel>();
        foreach (var config in Project.Stations)
        {
            var station = new StationViewModel(config);
            station.EnabledChanged += OnStationEnabledChanged;
            station.EcuIpChanged += OnStationEcuIpChanged;
            station.ConfigChanged += OnStationConfigChanged;
            Stations.Add(station);
        }
        SelectedStation = Stations.FirstOrDefault(s => s.Enabled) ?? Stations.FirstOrDefault();
        if (Stations.Count > 0)
            Stations[0].PropertyChanged += OnPrimaryStationPropertyChanged;
        OnPropertyChanged(nameof(Module1TraceRows));
        OnPropertyChanged(nameof(Module1TabStatus));
        UpdateStationAggregate();
        OnStationEcuIpChanged();
    }

    internal void ApplyStationSteps(IReadOnlyList<TestItemDefinition> steps)
    {
        foreach (var station in Stations) station.SetSteps(steps);
        StationMatrix.Clear();
        for (var rowIdx = 0; rowIdx < steps.Count; rowIdx++)
        {
            var item = steps[rowIdx];
            var cells = Stations.Select(s => s.StepCells[rowIdx]).ToArray();
            StationMatrix.Add(new StationMatrixRow
            {
                Index = rowIdx + 1,
                ItemId = item.Id,
                Name = item.Name,
                Cells = cells,
            });
        }
        SelectedMatrixCellDetail = steps.Count > 0
            ? "Click a station cell in the matrix for details; double-click to jump to Test Results for measurements and raw frames"
            : (IsDv ? "No DV / PV test steps checked" : "Single-station EE / EMC script active; load a DV / PV script to display the 6-station parallel comparison matrix");
    }

    public void SelectMatrixCell(StationStepCell? cell)
    {
        if (cell is null) return;
        SelectedMatrixCellDetail = cell.CellToolTip.Replace("\n", "    ");
        if (cell.StationIndex >= 0 && cell.StationIndex < Stations.Count)
            SelectedStation = Stations[cell.StationIndex];
        if (cell.ResultRow is not null)
            SelectedResult = cell.ResultRow;
    }

    private void OnPrimaryStationPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(StationViewModel.ModuleTabStatus))
            OnPropertyChanged(nameof(Module1TabStatus));
    }

    private void OnStationConfigChanged() => MarkProjectDirty();

    private void OnStationEnabledChanged()
    {
        UpdateStationAggregate();
        RefreshRunNodeCommand();
        OnStationEcuIpChanged();
    }

    private void OnStationEcuIpChanged() => OnPropertyChanged(nameof(StationIpWarning));

    /// <summary>启用工位的产品地址问题（格式错误或重复），显示在“工程设置 → DV 工位产品 IP”里。</summary>
    public string StationIpWarning
    {
        get
        {
            if (SelectedProfile is null) return "";
            var problem = StationManager.FindEcuAddressProblem(Stations.Where(s => s.Enabled).Select(s => s.Config), SelectedProfile);
            return problem is null ? "" : problem + "\nHardware parallel testing requires distinct DUT IPs; update addresses or disable unused stations.";
        }
    }

    [RelayCommand]
    private void EnableAllStations()
    {
        if (IsRunning) return;
        foreach (var s in Stations) s.Enabled = true;
    }

    private DeviceHub? StationHub(StationViewModel? station) =>
        station is null ? null : _stationManager?.Stations.FirstOrDefault(r => r.Index == station.Index)?.Hub;

    private void SyncStationState(StationViewModel station)
    {
        var hub = StationHub(station);
        station.EcuConnected = hub?.EcuConnected ?? false;
        station.AgentConnected = hub?.AgentConnected ?? false;
    }

    // ============================ 选中工位联动 ============================

    partial void OnSelectedStationChanged(StationViewModel? value)
    {
        if (IsDv)
        {
            ShowStation(value);
        }
        else if (value is not null)
        {
            Monitor.SelectChannel(value.Index, Hub, value.DisplayName);
        }
        OnPropertyChanged(nameof(RunNodeLabel));
        RefreshRunNodeCommand();
    }

    /// <summary>测试树状态、结果页、实时监控、连接状态跟随选中的工位。</summary>
    private void ShowStation(StationViewModel? station)
    {
        if (!IsDv) return;
        foreach (var leaf in AllLeaves())
        {
            leaf.Status = station is not null && station.ItemStatus.TryGetValue(leaf.Id, out var status) ? status : TestStatus.NotRun;
            leaf.IsCurrent = station is { IsBusy: true } && station.CurrentItemId == leaf.Id;
        }
        foreach (var n in Nodes) n.RefreshGroupStatus();
        foreach (var grp in FunctionGroups) { grp.IsCurrent = false; grp.RuntimeBadge = ""; }
        foreach (var grp in SidebarFunctionGroups) { grp.IsCurrent = false; grp.RuntimeBadge = ""; }
        if (_cycleState is not null)
            SyncCycleUiToSidebar(station, forceScroll: true);
        else if (station is { IsBusy: true } && !string.IsNullOrEmpty(station.CurrentItemId) &&
                 _nodeById.TryGetValue(station.CurrentItemId, out var curNode) && curNode.Parent is not null)
        {
            curNode.Parent.IsExpanded = true;
            curNode.Parent.IsCurrent = true;
            SidebarGroupActivated?.Invoke(curNode.Parent);
        }

        Results.Clear();
        if (station is not null)
            foreach (var row in station.Results) Results.Add(row);
        SelectedResult = Results.LastOrDefault();
        _lastRun = station?.LastRun;
        ExportReportCommand.NotifyCanExecuteChanged();
        CurrentItemText = station is { } activeStation &&
                          (activeStation is { IsBusy: true, CurrentStep.Length: > 0 } ||
                           !string.IsNullOrEmpty(activeStation.LastRun?.PersistenceError))
            ? $"{activeStation.DisplayName}：{activeStation.CurrentStep}"
            : "";

        Monitor.SelectChannel(station?.Index ?? 0, StationHub(station) ?? Hub, station?.DisplayName ?? "Module 1");
        OnPropertyChanged(nameof(CurrentModuleDisplay));
        if (IsDv && station is not null && SelectedTab is >= 0 and < 6 && SelectedTab != station.Index)
            SelectedTab = station.Index;
        if (!IsRunning) ApplyInjection();          // 运行中不移动故障注入的目标工位
    }

    // ============================ 并行执行 ============================

    private int _currentStationRound = 1;

    private async Task<IReadOnlyList<RunRecord>> RunStationsRoundAsync(StationManager manager, ProductProfile profile,
        IReadOnlyList<TestItemDefinition> sequence, CancellationToken ct, TestCycle? cycle, StationViewModel? stationTarget)
    {
        _currentStationRound = cycle?.Round ?? Math.Max(1, _batchRound);
        foreach (var s in _runStations)
        {
            s.Reset();
            s.OnStarted();
        }
        ShowStation(SelectedStation);
        UpdateStationAggregate();
        UpdateBatchProgress();
        try
        {
            LoadBench();
            if (!Project.UseSimulation && _benchLoadError.Length > 0)
                throw new TestSetupException($"Bench configuration {BenchPath} could not be read: {_benchLoadError}");
            CaptureSelection();
            var project = CreateRunProjectSnapshot();
            if (stationTarget is not null)
                return [await Task.Run(() => manager.RunStationItemsAsync(profile, project, stationTarget.Index, sequence, ct), ct)];
            return await Task.Run(() => manager.RunDvAsync(profile, project, sequence, ct, cycle), ct);
        }
        finally
        {
            await DrainRunUiUpdatesAsync();
            foreach (var s in _runStations)
            {
                s.IsBusy = false;
                if (s.Overall == "Running")
                {
                    s.Overall = ct.IsCancellationRequested ? "ABORT" : "ERROR";
                    s.CurrentStep = ct.IsCancellationRequested ? "Round Aborted" : "Round Error";
                }
                SyncStationState(s);
            }
            ShowStation(SelectedStation);
            UpdateStationAggregate();
        }
    }

    private void OnStationItemStarted(StationManager manager, int index, TestItemDefinition item)
    {
        if (!ReferenceEquals(manager, _stationManager)) return;
        var station = Stations[index];
        station.OnItemStarted(item);
        if (!ReferenceEquals(station, SelectedStation)) return;
        OnItemStarted(item);
        CurrentItemText = $"{station.DisplayName}：{station.CurrentStep}";
    }

    private void OnStationItemFinished(StationManager manager, int index, TestItemDefinition item, TestResult result)
    {
        if (!ReferenceEquals(manager, _stationManager)) return;
        var station = Stations[index];
        var row = station.OnItemFinished(item, result, _currentStationRound,
            fallbackVolt: EffectiveTraceVolt(),
            fallbackTemp: EffectiveTraceTempC(),
            fallbackHumidity: EffectiveTraceHumidity());
        var mis = manager.Stations[index].Engine.CurrentRun?.Mis;
        if (!string.IsNullOrEmpty(mis)) station.Mis = mis;
        _activeRunLog?.RecordItem(index, item, result, _currentStationRound, CurrentEnvironmentReading(index));
        Monitor.RecordTestResult(index, item, result, EffectiveTraceVolt(), EffectiveTraceTempC());
        if (ReferenceEquals(station, SelectedStation) || index == 0)
        {
            UpdateLiveTelemetryFromResult(result);
            _ = PollLiveTelemetryAsync();
        }
        if (ReferenceEquals(station, SelectedStation))
        {
            if (_nodeById.TryGetValue(item.Id, out var node))
            {
                node.Status = result.Status;
                node.IsCurrent = false;
                node.Parent?.Parent?.RefreshGroupStatus();
            }
            if (Results.Count >= StationViewModel.MaxResultRows) Results.RemoveAt(0);
            Results.Add(row);
            if (SelectedResult is null) SelectedResult = row;
        }
        UpdateStationAggregate();
        UpdateBatchProgress();
    }

    private void OnStationFinished(StationManager manager, int index, RunRecord run)
    {
        if (!ReferenceEquals(manager, _stationManager)) return;
        var station = Stations[index];
        station.OnFinished(run);
        if (ReferenceEquals(station, SelectedStation))
        {
            _lastRun = run;
            CurrentItemText = string.IsNullOrEmpty(run.PersistenceError) ? "" : station.CurrentStep;
        }
        UpdateStationAggregate();
    }

    /// <summary>底部进度与统计：汇总本轮参与执行的全部工位。</summary>
    private void UpdateStationAggregate()
    {
        var enabledCount = Stations.Count(s => s.Enabled);
        var run = _runStations;
        if (run.Count == 0)
        {
            StationSummary = M57.App.Localization.Loc.F("Status.EnabledStations", enabledCount, Stations.Count);
            return;
        }
        var pass = run.Count(s => s.Overall == "PASS");
        var busy = run.Count(s => s.IsBusy);
        var fail = run.Count(s => s.Overall is "FAIL" or "ERROR" or "ABORT");
        var unsaved = run.Count(s => !string.IsNullOrEmpty(s.LastRun?.PersistenceError));
        var other = run.Count - pass - fail - busy;
        StationSummary = M57.App.Localization.Loc.F("Status.EnabledStationsRound", enabledCount, Stations.Count, pass, fail) +
                         (unsaved > 0 ? $" · {M57.App.Localization.Loc.F("Status.UnsavedRuns", unsaved)}" : "") +
                         (other > 0 ? $" · Warn/Skip {other}" : "") + $" · Running {busy}";
        if (!IsDv) return;
        PassCount = run.Sum(s => s.PassCount);
        FailCount = run.Sum(s => s.FailCount);
        WarnCount = run.Sum(s => s.WarnCount);
    }

    private void SetInjection(FaultInjection? injection, bool on)
    {
        if (injection is null) return;
        injection.VoltageRail = on && _injectVoltage ? "DVDD_3V3" : null;
        injection.OverTemperature = on && _injectTemperature;
        injection.UnexpectedDtc = on && _injectDtc;
        injection.BootFailure = on && _injectBoot;
        injection.ActiveFault = on && _injectFault;
    }
}
