using System.IO;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using M57.Core.Comm.Can;
using M57.Core.Comm.Uds;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;
using Microsoft.Win32;

namespace M57.App.ViewModels;

/// <summary>
/// 表格脚本：测试序列、产品、测试类型都由加载的脚本（.xlsx）决定，界面上不再有产品 / 测试类型下拉。
/// 程序目录的 scripts 文件夹里为每款产品自动生成 EE / EMC / DV 三份默认脚本，可直接加载，也可复制后修改。
/// </summary>
public partial class MainViewModel
{
    private TestScript? _script;
    private readonly Dictionary<DebugSession, DebugSessionTarget> _debugSessionTargets = new();

    private readonly record struct DebugSessionTarget(DeviceHub Hub, int? StationIndex, StationManager? Manager, bool Paused);

    public string LastScriptError { get; private set; } = "";
    public string ScriptsDir { get; } = Path.Combine(AppContext.BaseDirectory, "scripts");
    public string TestSequenceDir => Directory.Exists(Path.Combine(ScriptsDir, "Test Sequence")) ? Path.Combine(ScriptsDir, "Test Sequence") : ScriptsDir;
    public string TestPowerDir => Directory.Exists(Path.Combine(ScriptsDir, "Test Power")) ? Path.Combine(ScriptsDir, "Test Power") : ScriptsDir;

    /// <summary>列出软件内置的可直接加载测试序列脚本（优先 Test Sequence 目录，支持 .xlsx/.xlsm/.json）。</summary>
    public IReadOnlyList<string> GetPresetSequenceFiles()
    {
        var files = new List<string>();
        static bool IsSeqFile(string path)
        {
            var ext = Path.GetExtension(path);
            return ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".xlsm", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
        }
        var seqDir = Path.Combine(ScriptsDir, "Test Sequence");
        if (Directory.Exists(seqDir))
            files.AddRange(Directory.EnumerateFiles(seqDir, "*.*", SearchOption.TopDirectoryOnly).Where(IsSeqFile).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
        if (Directory.Exists(ScriptsDir))
            files.AddRange(Directory.EnumerateFiles(ScriptsDir, "*.*", SearchOption.TopDirectoryOnly).Where(IsSeqFile).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
        return files;
    }

    /// <summary>列出软件内置的可直接加载电源自动脚本（Test Power 目录）。</summary>
    public IReadOnlyList<string> GetPresetPowerFiles()
    {
        var pwrDir = Path.Combine(ScriptsDir, "Test Power");
        return Directory.Exists(pwrDir)
            ? Directory.EnumerateFiles(pwrDir, "*.xlsx", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
            : Array.Empty<string>();
    }

    private string KindLabel => TestKinds.First(k => k.Kind == Project.TestKind).Label;
    public string ScriptName => _script?.Name ?? "No Script Loaded";
    public string ScriptInfo => $"{SelectedProfile?.DisplayName} · {KindLabel}";
    public string ScriptToolTip => _script is null ? "Click 🔄 Refresh in Config to load test sequence" : $"{_script.Path}\n{_script.Groups.Count} groups, {_script.Items.Count} steps";

    public string DefaultScriptPath(ProductProfile profile, TestKind kind) =>
        Path.Combine(ScriptsDir, ScriptTemplateWriter.DefaultFileName(profile, kind));

    /// <summary>为每款产品生成 EE / EMC / DV 默认脚本（已存在的不覆盖，用户的修改会保留）。</summary>
    private void EnsureDefaultScripts()
    {
        foreach (var profile in Profiles)
        foreach (var kind in Enum.GetValues<TestKind>())
        {
            if (profile.Items.Count == 0) continue;      // 序列全部来自原有工作簿的产品（L243）没有默认脚本
            var path = DefaultScriptPath(profile, kind);
            if (File.Exists(path)) continue;
            try { ScriptTemplateWriter.Write(profile, kind, path); }
            catch (Exception e) { Info("ERROR", $"Could not generate default script {Path.GetFileName(path)}: {e.Message}"); }
        }
    }

    private TestScript? TryLoadScript(string path)
    {
        LastScriptError = "";
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            LastScriptError = $"Test script file not found: {path}";
            Info("ERROR", LastScriptError);
            return null;
        }
        try
        {
            var script = ExcelScriptLoader.Load(path, Profiles, LoadBench(), SelectedProfile);
            foreach (var w in script.Warnings) Info("WARN", $"Script {script.Name}: {w}");
            Info("INFO", $"Loaded script {script.Name}: {script.Groups.Count} groups, {script.Items.Count} steps ({path})");
            return script;
        }
        catch (ScriptFormatException e)
        {
            // 若误将 Test Power（电源循环表）作为 Test Sequence 加载，给出明确提示
            if (IsPowerCycleWorkbook(path))
            {
                LastScriptError = $"'{Path.GetFileName(path)}' is a Power Config script; load it in 'Select Power Config File', not 'Test Sequence'.";
                Info("ERROR", LastScriptError);
                return null;
            }
            LastScriptError = e.Message;
            foreach (var line in e.Message.Split('\n')) Info("ERROR", line);
        }
        catch (Exception e)
        {
            LastScriptError = $"Failed to read script {Path.GetFileName(path)}: {e.Message}";
            Info("ERROR", $"Could not load script {path}: {e.Message}");
        }
        return null;
    }

    private static bool IsPowerCycleWorkbook(string path)
    {
        if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            _ = M57.Core.Cycle.PowerCycleLoader.Load(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private ProductProfile? ResolveOrEnsureProfile(string productId)
    {
        var existing = Profiles.FirstOrDefault(p => string.Equals(p.Id, productId, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return existing;
        ProductProfile? created = string.Equals(productId, ProfileFactory.L243, StringComparison.OrdinalIgnoreCase)
            ? ProfileFactory.CreateL243()
            : (string.Equals(productId, ProfileFactory.Core8M, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(productId, ProfileFactory.M57H, StringComparison.OrdinalIgnoreCase))
                ? ProfileFactory.Create(productId)
                : null;
        if (created is not null) Profiles.Add(created);
        return created;
    }

    /// <summary>打开工程时确定脚本：仅当工程文件明确保存了脚本路径时才自动加载；默认新建/打开时不自动加载。</summary>
    private TestScript? ResolveProjectScript(TestProject project)
    {
        var path = project.ScriptPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            _pendingScriptPath = "";
            return null;
        }
        if (!File.Exists(path))
        {
            Info("WARN", $"The project script is missing: {path}.");
            _pendingScriptPath = "";
            return null;
        }
        var script = TryLoadScript(path);
        if (script is null) return null;
        project.ProductId = script.ProductId;
        project.TestKind = script.TestKind;
        _pendingScriptPath = path;
        return script;
    }

    private string _pendingScriptPath = "";

    /// <summary>当前是否已真正加载任务脚本（区分“路径框中显示了默认/待加载路径”与“已刷新加载”）。</summary>
    public bool HasLoadedScript => _script is not null;

    /// <summary>当前脚本的全部步骤（主序列 + Initial/Sleep 等附表），供屏幕采集显示取 LVDS 通道名称。</summary>
    public IReadOnlyList<TestItemDefinition> AllScriptItems =>
        _script is null ? [] : _script.Items.Concat(_script.AuxSheets.Values.SelectMany(steps => steps)).ToList();

    /// <summary>Manual.vi 独立记住的脚本路径与目标工位索引（与主界面自动测试完全隔离、互不干扰）。</summary>
    public string ManualScriptPath { get; set; } = "";
    public int ManualStationIndex { get; set; }

    /// <summary>Manual 窗口默认待加载脚本路径（独立于主界面当前加载的自动脚本）。</summary>
    public string DefaultManualScriptPath =>
        SelectedProfile is { } profile ? DefaultScriptPath(profile, DefaultTestKind) : "";

    /// <summary>仅设置待加载脚本路径（显示在 Config 路径框），不解析不加载，点击 🔄 刷新后才真正加载。</summary>
    public void SetPendingScriptPath(string path)
    {
        _pendingScriptPath = path ?? "";
        OnPropertyChanged(nameof(EditableScriptPath));
    }

    /// <summary>清空当前已加载的自动测试脚本并保留新的待加载路径，等待点击 🔄 刷新加载。</summary>
    public async Task ClearLoadedScriptAsync(string pendingPath)
    {
        if (IsRunning || IsShuttingDown) return;
        var prevLoadedPath = _script?.Path ?? "";
        _script = null;
        _pendingScriptPath = pendingPath ?? "";
        Project.ScriptPath = "";
        Project.SelectedItems.Clear();
        Project.ParamOverrides.Clear();
        if (string.Equals(Project.Uts.TestCaseName, Path.GetFileNameWithoutExtension(prevLoadedPath), StringComparison.OrdinalIgnoreCase))
            Project.Uts.TestCaseName = "";
        if (SelectedProfile is { } profile)
            BuildTree(profile);
        RefreshStationSteps();
        ClearRunDisplay();
        NotifyTestKindChanged();
        OnPropertyChanged(nameof(HasLoadedScript));
        OnScriptChangedForCycle(restoreProject: false);
        await ApplyRuntimeAsync(restart: true);
    }

    /// <summary>仅供 Manual 窗口独立加载和刷新脚本使用，不修改主界面的自动测试脚本、Function 列表或工程状态。</summary>
    public (TestScript? Script, string Error) LoadManualScriptStandalone(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return (null, $"Test script file not found: {path}");
        try
        {
            var script = ExcelScriptLoader.Load(path, Profiles, LoadBench(), SelectedProfile);
            foreach (var w in script.Warnings) Info("WARN", $"[Manual] Script {script.Name}: {w}");
            Info("INFO", $"[Manual] Loaded manual script {script.Name}: {script.Groups.Count} groups, {script.Items.Count} steps ({path})");
            return (script, "");
        }
        catch (ScriptFormatException e)
        {
            var err = IsPowerCycleWorkbook(path)
                ? $"'{Path.GetFileName(path)}' is a Power Config script; load it in 'Select Power Config File', not 'Test Sequence'."
                : e.Message;
            Info("ERROR", $"[Manual] {err}");
            return (null, err);
        }
        catch (Exception e)
        {
            var err = $"Failed to read script {Path.GetFileName(path)}: {e.Message}";
            Info("ERROR", $"[Manual] Could not load script {path}: {e.Message}");
            return (null, err);
        }
    }

    /// <summary>加载脚本并切换到它指定的产品、测试类型和序列。</summary>
    /// <param name="path">脚本文件。</param>
    /// <param name="remember">是否把路径记到工程文件里（加载默认脚本时不记，工程文件保持可移植）。</param>
    public async Task<bool> LoadScriptAsync(string path, bool remember = true)
    {
        if (IsRunning || IsShuttingDown)
        {
            LastScriptError = IsShuttingDown ? "Application is shutting down; cannot switch script." : "Test is running; stop the test before switching scripts.";
            return false;
        }
        var script = TryLoadScript(path);
        if (script is null) return false;

        var profile = ResolveOrEnsureProfile(script.ProductId);
        if (profile is null)
        {
            LastScriptError = $"Product configuration '{script.ProductId}' specified by script was not found.";
            Info("ERROR", LastScriptError);
            return false;
        }

        var prevLoadedPath = _script?.Path ?? "";
        var prevScript = Project.ScriptPath;
        var prevProduct = Project.ProductId;
        var prevKind = Project.TestKind;
        _script = script;
        _pendingScriptPath = path;
        Project.ScriptPath = remember ? path : "";
        Project.ProductId = script.ProductId;
        Project.TestKind = script.TestKind;
        Project.SelectedItems.Clear();           // 勾选状态和参数覆盖是针对上一份脚本的
        Project.ParamOverrides.Clear();
        if (string.IsNullOrWhiteSpace(Project.Uts.TestCaseName) ||
            string.Equals(Project.Uts.TestCaseName, Path.GetFileNameWithoutExtension(prevLoadedPath), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Project.Uts.TestCaseName, Path.GetFileNameWithoutExtension(prevScript), StringComparison.OrdinalIgnoreCase))
        {
            Project.Uts.TestCaseName = Path.GetFileNameWithoutExtension(script.Path);
        }
        _loading = true;
        SelectedProfile = null;
        _loading = false;
        SelectedProfile = profile;               // 重建测试树、工位步骤、监控布局
        ClearRunDisplay();
        NotifyTestKindChanged();
        OnPropertyChanged(nameof(HasLoadedScript));
        OnScriptChangedForCycle(restoreProject: false);
        if (remember || prevScript != Project.ScriptPath || prevProduct != Project.ProductId || prevKind != Project.TestKind)
            MarkProjectDirty();
        SelectedTab = DefaultTab;
        await ApplyRuntimeAsync(restart: true);
        return true;
    }

    [RelayCommand]
    private async Task LoadScriptAsync()
    {
        if (IsRunning) return;
        var current = _script?.Path;
        var dialog = new OpenFileDialog
        {
            Title = "Load Test Sequence",
            Filter = "Test Sequence (*.xlsx;*.xlsm;*.json)|*.xlsx;*.xlsm;*.json|All Files (*.*)|*.*",
            InitialDirectory = current is not null && Directory.Exists(Path.GetDirectoryName(current)) ? Path.GetDirectoryName(current) : TestSequenceDir,
        };
        if (dialog.ShowDialog() == true) await LoadScriptAsync(dialog.FileName);
    }

    /// <summary>在 Excel 里改完脚本后重新读一遍。</summary>
    [RelayCommand]
    private async Task ReloadScriptAsync()
    {
        if (IsRunning || IsShuttingDown || _script is null) return;
        await LoadScriptAsync(_script.Path, remember: !string.IsNullOrEmpty(Project.ScriptPath));
    }

    [RelayCommand]
    private void OpenScriptsDir() => OpenDirectoryInExplorer(ScriptsDir, "script folder");

    /// <summary>启动：执行脚本里勾选的步骤。单 DUT 按顺序执行；DV 类型下所有启用的工位并行执行。</summary>
    [RelayCommand]
    private Task StartAsync()
    {
        if (IsRunning || _loading || IsShuttingDown) return Task.CompletedTask;
        if (_script is null)
        {
            RunInfoText = "Click 🔄 Refresh in Config to load test sequence first";
            Info("WARN", "No test sequence script loaded. Refresh and load a script in Config first.");
            return Task.CompletedTask;
        }
        var powerPath = Project.CycleScriptPath;
        if (!string.IsNullOrWhiteSpace(powerPath) && (!HasCycle || !File.Exists(powerPath)))
        {
            if (HasCycle)
            {
                CaptureCycleSettings();
                SetPendingCycleScriptPath(powerPath);
            }
            var msg = File.Exists(powerPath)
                ? "Power Config script selected but not loaded yet (or last refresh failed); click 🔄 Refresh in Config, or clear Power Config before running."
                : $"Power Config script file not found: {powerPath}; re-select and refresh in Config, or clear it before running.";
            RunInfoText = msg;
            Info("WARN", msg);
            return Task.CompletedTask;
        }
        // 加载了循环脚本：按循环表分阶段供电并执行，日志按 FigKey TestLog 的格式存放
        if (HasCycle) return RunCycleAsync();
        if (!int.TryParse(LoopCountText, out var count) || count < 0)
        {
            RunInfoText = "Test rounds must be a non-negative integer (0 = unlimited)";
            Info("WARN", "Enter a nonnegative whole number of rounds. Use 0 for unlimited rounds.");
            return Task.CompletedTask;
        }
        if (!double.TryParse(LoopDurationText, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
                CultureInfo.InvariantCulture, out var minutes) || !double.IsFinite(minutes) || minutes < 0 || minutes >= TimeSpan.MaxValue.TotalMinutes)
        {
            RunInfoText = "Test duration must be non-negative minutes (0 = unlimited)";
            Info("WARN", "Enter a nonnegative duration in minutes. Use 0 for unlimited duration.");
            return Task.CompletedTask;
        }
        var duration = TimeSpan.FromMinutes(minutes);
        if (count == 0 && duration == TimeSpan.Zero)
        {
            RunInfoText = "Please set test duration or round count";
            Info("WARN", "Set a duration limit or a round limit.");
            return Task.CompletedTask;
        }
        return RunRoundsAsync(IsDv ? RunMode.DvPvAuto : RunMode.EeBatch, CheckedItems(), count, duration);
    }

    // ============================ 脚本编辑器 / 单步调试 ============================

    private readonly M57.Core.Engine.ExecutorRegistry _debugRegistry = M57.Core.Engine.ExecutorRegistry.CreateDefault();

    /// <summary>“编辑脚本 / 待加载序列框”显示的文件：已加载脚本优先，其次是已选待加载路径或默认脚本路径。</summary>
    public string EditableScriptPath =>
        _script?.Path
        ?? (!string.IsNullOrWhiteSpace(_pendingScriptPath)
            ? _pendingScriptPath
            : (SelectedProfile is { } profile ? DefaultScriptPath(profile, Project.TestKind) : ""));

    /// <summary>调试单步用的设备连接：单 DUT 的连接，DV 类型下是选中工位的连接。</summary>
    private M57.Core.Engine.DeviceHub? DebugHub => IsDv ? StationHub(SelectedStation) : Hub;

    public string DebugTarget => IsDv ? SelectedStation?.Name ?? "No station selected" : "Single DUT";

    internal M57.Core.Engine.TestEngine? ResolveDebugEngine(int? stationIndex) =>
        IsDv && stationIndex is int idx
            ? _stationManager?.GetStation(idx)?.Engine
            : (IsDv ? (SelectedStation is { } st ? _stationManager?.GetStation(st.Index)?.Engine : null) : Engine);

    public bool IsStationRunning(int? stationIndex) =>
        ResolveDebugEngine(stationIndex)?.IsRunning == true;

    public bool IsStationPaused(int? stationIndex) =>
        ResolveDebugEngine(stationIndex)?.IsPaused == true;

    /// <summary>
    /// 工位是否允许手动或调试操作（循环测试、未暂停的自动运行）。
    /// 这里不判断管理员。调试授权来自 <see cref="M57.Core.Data.AdminSession"/> 的密码校验结果。
    /// 操作员名称、CurrentUserRole、AccessLevel 仍只是标签，不是凭据。
    /// 调试窗口的命令走 <see cref="EnterStationDebugAsync"/> 和带 <see cref="DebugSession"/> 的入口。
    /// </summary>
    internal bool CanDebugStation(int? stationIndex, out string blockReason)
    {
        if (IsCycleRunning)
        {
            blockReason = "Cycle test is running; manual/debug connect, transmit, and CAN close are blocked.";
            return false;
        }
        var eng = ResolveDebugEngine(stationIndex);
        if (eng is { IsRunning: true, IsPaused: false })
        {
            blockReason = "This station is running automatically; click Start in the Debug window to pause this station before debugging.";
            return false;
        }
        if (IsRunning && eng is null)
        {
            blockReason = "Test is running; stop or wait for the current run to finish.";
            return false;
        }
        blockReason = "";
        return true;
    }

    /// <summary>调试入口当前的拒绝原因。null 表示注入的授权允许调试命令。</summary>
    public string? DebugEntryDenial()
    {
        var reason = DebugAuthorization.GetDenialReason();
        return string.IsNullOrWhiteSpace(reason) ? null : reason;
    }

    internal Task<T> RunOnDebugStationAsync<T>(int? stationIndex, Func<Task<T>> action, CancellationToken ct = default)
    {
        var eng = ResolveDebugEngine(stationIndex);
        return eng is not null ? eng.RunUnderDebugLockAsync(action, ct) : action();
    }

    internal Task RunOnDebugStationAsync(int? stationIndex, Func<Task> action, CancellationToken ct = default)
    {
        var eng = ResolveDebugEngine(stationIndex);
        return eng is not null ? eng.RunUnderDebugLockAsync(action, ct) : action();
    }

    /// <summary>暂停工位并打开调试会话。没有可信授权时不暂停、不打开会话。</summary>
    public async Task<DebugEntry> EnterStationDebugAsync(int? stationIndex, CancellationToken ct = default)
    {
        var denial = DebugEntryDenial();
        if (denial is not null)
            return new DebugEntry(false, null, denial);
        if (IsCycleRunning)
            return new DebugEntry(false, null, "Cycle test is running; single-station Debug is blocked.");

        var manager = IsDv ? _stationManager : null;
        int? index = IsDv ? stationIndex ?? SelectedStation?.Index ?? 0 : null;
        var runtime = index is int station ? manager?.GetStation(station) : null;
        var engine = IsDv ? runtime?.Engine : Engine;
        if (engine is null)
            return new DebugEntry(false, null, "No station engine is available for Debug.");

        var paused = false;
        if (index is int idx)
        {
            if (manager is null || idx < 0 || idx >= Stations.Count)
                return new DebugEntry(false, null, "Select a valid station before Debug.");
            if (engine.IsRunning)
            {
                paused = await manager.PauseStationForDebugAsync(idx, ct).ConfigureAwait(true);
                if (!paused)
                    return new DebugEntry(false, null, "Could not pause this station for Debug.");
                if (ReferenceEquals(manager, _stationManager))
                {
                    Stations[idx].Overall = "Debug";
                    Stations[idx].CurrentStep = "Single-Station Debug Paused";
                }
            }
        }
        else if (engine.IsRunning)
        {
            paused = await engine.PauseForDebugAsync(ct).ConfigureAwait(true);
            if (!paused)
                return new DebugEntry(false, null, "Could not pause the test for Debug.");
        }

        var target = new DebugSessionTarget(runtime?.Hub ?? Hub, index, manager, paused);
        try
        {
            var session = engine.OpenDebugSession();
            lock (_debugSessionTargets)
                _debugSessionTargets.Add(session, target);
            return new DebugEntry(paused, session, null);
        }
        catch (Exception e)
        {
            ResumeDebugTarget(engine, target);
            return new DebugEntry(false, null, e.Message);
        }
    }

    /// <summary>
    /// 拒绝新的调试命令，等在途命令结束，再关 CAN。清理不检查授权，权限撤销后仍要做完。
    /// 清理成功后在原工位恢复运行。
    /// </summary>
    public async Task<DebugReleaseResult> ReleaseStationDebugAsync(DebugSession session, TimeSpan idleTimeout, CancellationToken ct = default)
    {
        if (!TryGetDebugTarget(session, out var target))
        {
            return new DebugReleaseResult(false,
                "The station connection for this debug session is no longer the one that was opened. CAN was not closed. The station stays paused.");
        }
        var release = await session.Engine.ReleaseDebugSessionAsync(
            session,
            () => ClosePinnedDebugCanAsync(target.Hub),
            idleTimeout,
            ct).ConfigureAwait(true);
        if (release.ReadyToResume)
        {
            bool removed;
            lock (_debugSessionTargets) removed = _debugSessionTargets.Remove(session);
            if (removed)
                ResumeDebugTarget(session.Engine, target);
        }
        return release;
    }

    private bool TryGetDebugTarget(DebugSession session, out DebugSessionTarget target)
    {
        lock (_debugSessionTargets)
            return _debugSessionTargets.TryGetValue(session, out target);
    }

    /// <summary>退出单工位 Debug 并恢复该工位继续运行（若是由本调试会话暂停的）。</summary>
    private void ResumeDebugTarget(TestEngine engine, DebugSessionTarget target)
    {
        if (!target.Paused) return;
        if (target.Manager is { } manager && target.StationIndex is int idx)
        {
            if (!ReferenceEquals(manager.GetStation(idx)?.Engine, engine)) return;
            manager.ResumeStationFromDebug(idx);
            if (ReferenceEquals(manager, _stationManager) && idx < Stations.Count && engine.IsRunning && !engine.IsPaused)
            {
                Stations[idx].Overall = "Running";
                Stations[idx].CurrentStep = "Parallel Run Resumed";
            }
            return;
        }
        engine.Resume();
    }

    /// <summary>在当前连接上单独执行一步，不入库、不出报告。</summary>
    public Task<TestResult> DebugStepAsync(TestItemDefinition item, CancellationToken ct = default) =>
        DebugStepAsync(item, stationIndex: null, ct);

    /// <summary>在指定工位连接上单独执行一步，不入库、不出报告。手动窗口和脚本编辑器仍走这条不带调试会话的路径。</summary>
    public Task<TestResult> DebugStepAsync(TestItemDefinition item, int? stationIndex, CancellationToken ct = default) =>
        RunManualDebugStepAsync(item, stationIndex, ct);

    /// <summary>调试窗口的单步。获锁后如果会话或授权已经失效，不会调用驱动。</summary>
    public async Task<TestResult> RunDebugSessionStepAsync(DebugSession session, TestItemDefinition item, int? stationIndex, CancellationToken ct = default)
    {
        var failed = new TestResult { ItemId = item.Id, Name = item.Name, Status = TestStatus.Error };
        var pinned = TryGetDebugTarget(session, out var target);
        var outcome = await session.Engine.RunDebugCommandAsync(
            session,
            DebugAuthorization,
            () => ExecuteDebugStepUnderLockAsync(item, pinned ? target.StationIndex ?? stationIndex : stationIndex, ct, pinned ? target.Hub : null, pinned),
            ct).ConfigureAwait(true);
        if (!outcome.Accepted)
        {
            failed.Message = outcome.Reason;
            return failed;
        }
        return outcome.Value ?? failed;
    }

    /// <summary>调试窗口的直发。在会话锁内发送，避免停止后仍进入手动发送路径。</summary>
    public async Task<(bool Ok, string Summary)> RunDebugSessionTransmitAsync(
        DebugSession session, int? stationIndex, string payload, int channel, CanFrameKind kind, int periodMs, CancellationToken ct = default)
    {
        var pinned = TryGetDebugTarget(session, out var target);
        var outcome = await session.Engine.RunDebugCommandAsync(
            session,
            DebugAuthorization,
            () => TransmitUnderDebugLockAsync(pinned ? target.StationIndex ?? stationIndex : stationIndex, payload, channel, kind, periodMs, ct, pinned ? target.Hub : null, pinned),
            ct).ConfigureAwait(true);
        if (!outcome.Accepted)
            return (false, outcome.Reason);
        return outcome.Value;
    }

    private async Task<TestResult> RunManualDebugStepAsync(TestItemDefinition item, int? stationIndex, CancellationToken ct)
    {
        var failed = new TestResult { ItemId = item.Id, Name = item.Name, Status = TestStatus.Error };
        if (item.IsFigKeyStep && IsRunning)
        {
            failed.Message = "Active test holds FigKey sequence resources. Stop the current test to use Manual.";
            return failed;
        }
        if (!CanDebugStation(stationIndex, out var reason))
        {
            failed.Message = reason;
            return failed;
        }
        return await RunOnDebugStationAsync(stationIndex, () => ExecuteDebugStepUnderLockAsync(item, stationIndex, ct), ct).ConfigureAwait(true);
    }

    private async Task<TestResult> ExecuteDebugStepUnderLockAsync(TestItemDefinition item, int? stationIndex, CancellationToken ct,
        DeviceHub? pinnedHub = null, bool hubPinned = false)
    {
        var failed = new TestResult { ItemId = item.Id, Name = item.Name, Status = TestStatus.Error };
        var hub = hubPinned ? pinnedHub : ResolveManualHub(stationIndex) ?? DebugHub;
        if (SelectedProfile is not { } profile || hub is null)
        {
            failed.Message = "No device connection is available. Select a valid station first.";
            return failed;
        }
        hub.ConfigureInstruments(Project.Instruments, Project.Tooling);
        var project = BuildManualProject(stationIndex);
        if ((hub.EcuConnected || RequiresDoipEcu(item)) && !hub.IsConnectedTo(profile, project))
        {
            try
            {
                // 调试命令要等到底层连接结束。WaitAsync(ct) 会在取消时先返回，让会话以为命令已经退出。
                await Task.Run(() => hub.ConnectEcuAsync(profile, project, ct), ct).ConfigureAwait(true);
                OnUi(() => SyncManualStationState(stationIndex));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                failed.Message = $"Failed to connect to target ECU: {e.Message}";
                return failed;
            }
        }
        return await Task.Run(() => ScriptDebugRunner.RunAsync(hub, _debugRegistry, profile, project, item, null, ct), ct).ConfigureAwait(true);
    }

    private async Task<(bool Ok, string Summary)> TransmitUnderDebugLockAsync(
        int? stationIndex, string payload, int channel, CanFrameKind kind, int periodMs, CancellationToken ct,
        DeviceHub? pinnedHub = null, bool hubPinned = false)
    {
        var text = (payload ?? "").Trim();
        if (string.IsNullOrWhiteSpace(text))
            return (false, "Command cannot be empty");
        if (SelectedProfile is not { } profile)
            return (false, "No device connection is available. Select a valid station first.");
        var hub = hubPinned ? pinnedHub : ResolveManualHub(stationIndex) ?? DebugHub;
        if (hub is null)
            return (false, hubPinned ? "The station connection for this debug session is not available." : "Device connection is not ready.");

        if (CanMessage.LooksLike(text))
        {
            var colon = text.IndexOf(':');
            var idHex = text[..colon].Trim();
            var dataHex = text[(colon + 1)..].Trim();
            var id = CanMessage.ParseId(idHex);
            var data = string.IsNullOrWhiteSpace(dataHex) ? Array.Empty<byte>() : ScriptFormat.ParseHex(dataHex);
            var frame = new CanFrame(
                id,
                data,
                Extended: id > 0x7FF,
                Fd: kind is CanFrameKind.CanFd or CanFrameKind.CanFdBrs,
                Brs: kind == CanFrameKind.CanFdBrs);
            var bus = await Task.Run(() => hub.RequireScriptCan(profile, Project), ct).ConfigureAwait(true);
            if (periodMs > 0)
            {
                await Task.Run(() => bus.StartCyclic(channel, frame, periodMs), ct).ConfigureAwait(true);
                return (true, $"CAN{channel} cyclic send started ({periodMs} ms)");
            }
            await Task.Run(() => bus.Send(channel, frame), ct).ConfigureAwait(true);
            return (true, $"CAN{channel} single frame sent");
        }

        var req = UdsClient.ParseHex(text);
        if (req.Length == 0)
            return (false, "Hex command is empty");
        var project = BuildManualProject(stationIndex);
        if (!hub.IsConnectedTo(profile, project))
        {
            await Task.Run(() => hub.ConnectEcuAsync(profile, project, ct), ct).ConfigureAwait(true);
            OnUi(() => SyncManualStationState(stationIndex));
        }
        if (hub.Uds is null)
            return (false, "ECU is not connected.");
        await Task.Run(() => hub.Uds.RequestAsync(req, ct), ct).ConfigureAwait(true);
        return (true, "Direct send done");
    }

    private static Task ClosePinnedDebugCanAsync(DeviceHub? hub)
    {
        if (hub is null) return Task.CompletedTask;
        return Task.Run(async () =>
        {
            await hub.CloseScriptCanAsync().ConfigureAwait(false);
        });
    }

    internal async Task<IReadOnlyList<TestResult>> DebugFigKeySelectionAsync(IReadOnlyList<TestItemDefinition> items, int? stationIndex,
        Func<TestItemDefinition, TestResult, CancellationToken, Task> afterStep, CancellationToken ct)
    {
        if (IsRunning) throw new TestSetupException("Active test holds FigKey sequence resources. Stop the current test to use Manual.");
        var hub = ResolveManualHub(stationIndex) ?? DebugHub;
        if (SelectedProfile is not { } profile || hub is null)
            throw new TestSetupException("Please select a valid station and engineering product.");
        var project = BuildManualProject(stationIndex);
        return await RunOnDebugStationAsync(stationIndex,
            () => Task.Run(() => ScriptDebugRunner.RunFigKeySelectionAsync(hub, _debugRegistry, profile, project, items, ct: ct, afterStep: afterStep), ct),
            ct);
    }

    internal static bool RequiresDoipEcu(TestItemDefinition item) =>
        M57.Core.Scripts.ScriptDebugRunner.RequiresEcuConnection(item);

    /// <summary>调试前连接 ECU；返回说明文字。</summary>
    public async Task<string> DebugConnectEcuAsync()
    {
        if (!CanDebugStation(null, out var reason)) return reason;
        if (SelectedProfile is not { } profile || DebugHub is not { } hub) return "No device connection is available. In DV mode, select a station first.";
        try
        {
            await RunOnDebugStationAsync(null, () => Task.Run(() => hub.ConnectEcuAsync(profile, Project)));
            return $"ECU connected: {hub.EcuEndpoint}";
        }
        catch (Exception e) { return "Could not connect to ECU: " + e.Message; }
    }

    /// <summary>停止调试时开始的周期报文并关闭脚本用的 CAN 通道。</summary>

    /// <summary>在后台线程停止调试时开始的周期报文并关闭脚本用的 CAN 通道。</summary>
    public async Task<int> DebugCloseCanAsync(int? stationIndex = null)
    {
        if (!CanDebugStation(stationIndex, out _)) return 0;
        var hub = ResolveManualHub(stationIndex) ?? DebugHub;
        if (hub is null) return 0;
        return await RunOnDebugStationAsync(stationIndex, () => Task.Run(hub.CloseScriptCanAsync));
    }

    private List<TestItemDefinition> CheckedItems() =>
        AllLeaves().Where(l => l.IsChecked == true).Select(l => l.Definition!).ToList();

    /// <summary>六工位矩阵预览跟随当前常规序列或循环计划。</summary>
    private void RefreshStationSteps()
    {
        var steps = IsDv ? CheckedItems() : new List<TestItemDefinition>();
        if (IsDv && HasCycle && _script is { } script)
        {
            try { steps = CycleOverviewSteps(BuildCycleSequences(script)); }
            catch (ScriptFormatException) { /* 循环计划页负责报告配置错误。 */ }
        }
        ApplyStationSteps(steps);
        _runStations = new List<StationViewModel>();
        UpdateStationAggregate();
    }
}
