using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using M57.App.Localization;
using M57.App.ViewModels;
using M57.Core.Bench;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;
using Microsoft.Win32;

namespace M57.App.Views;

/// <summary>
/// 1:1 复刻 LabVIEW TestMethod/Manual.vi：
/// 先加载/刷新测试脚本，再选择对应工位 (Module 1..6)，点击 Start 开始后方可点击 Send >> 发送，支持 Ctrl/Shift 多选发送测试项。
/// </summary>
public partial class UtsManualWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _telemetryTimer;
    private readonly ObservableCollection<ManualStepQueueItem> _stepItems = new();
    private readonly ObservableCollection<ManualFunctionGroupItem> _functionItems = new();
    private readonly ObservableCollection<ManualDisplayRow> _displayRows = new();

    private DeviceHub? _subscribedHub;
    private CancellationTokenSource? _execCts;
    private Task? _sendExecution;
    private Task<IReadOnlyList<TestResult>>? _figKeyExecution;
    private readonly SemaphoreSlim _powerGate = new(1, 1);
    private CancellationTokenSource? _powerCts;
    private int _shutdownRequests;
    private bool _closing;
    private bool _closeReady;
    private string _selectedScriptPath = "";
    private bool _sessionStarted;
    private bool _dmcRelayCleanupPending;
    private string? _activeCanRelay;
    private bool _activeCanCycle;
    private bool _canRelayCleanupFailed;
    private bool _dmcCleanupPending;
    private bool _dmcExplicitStop;
    private DmcPowerStatus? _dmcPower;
    private double? _dmcRestoreCurrentAmps;
    private string? _dmcPendingStartFailure;
    private bool _isExecuting;
    private bool _telemetryBusy;
    private int _telemetryFailStreak;
    private string _telemetryNote = "";
    private bool _updatingPowerUi;
    private bool _initializing = true;
    private int _cycleCounter;

    public UtsManualWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;

        StepListGrid.ItemsSource = _stepItems;
        FunctionListGrid.ItemsSource = _functionItems;
        DisplayTableGrid.ItemsSource = _displayRows;

        // 无论当前主界面是什么测试模式、当前选中哪个工位，Manual.vi 均使用自身独立的工位选择，互不干扰
        TargetModuleCombo.IsEnabled = true;
        var initIdx = _vm.ManualStationIndex;
        TargetModuleCombo.SelectedIndex = Math.Clamp(initIdx, 0, Math.Max(0, TargetModuleCombo.Items.Count - 1));

        InitializeManualScript();

        QuickPresetCombo.ItemsSource = ManualDebugHelper.Presets;
        QuickPresetCombo.SelectedIndex = 0;

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _telemetryTimer.Tick += async (_, _) => await RefreshTelemetryAsync(silent: true);

        Loaded += async (_, _) =>
        {
            if (_closing) return;
            try
            {
                var shutRes = await ShutdownManualPowerUiAsync(silent: true);
                if (_closing) return;
                if (!shutRes.Success)
                    CurrentExecStateText.Text = shutRes.Message;
                else if (_vm.HasDmcManualMode && File.Exists(_selectedScriptPath))
                    ReloadManualScript();
                RebindHubSubscription();
                await RefreshDmcRelaysAsync();
                await RefreshTelemetryAsync(silent: false);
            }
            catch (Exception ex)
            {
                CurrentExecStateText.Text = Loc.F("Manual.InitFailed", ex.Message);
            }
            finally
            {
                if (!_closing) _telemetryTimer.Start();
            }
        };
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;

        _initializing = false;
        CurrentTargetText.Text = TargetLabel;
        UpdateControlStates();
        UpdateSelectionSummary();
        CurrentExecStateText.Text = !string.IsNullOrWhiteSpace(_selectedScriptPath)
            ? Loc.T("Manual.SeqNotLoaded")
            : Loc.T("Manual.DefaultSeqMissing");
    }

    private int? CurrentStationIndex => Math.Clamp(TargetModuleCombo.SelectedIndex, 0, 5);

    private string TargetLabel => TargetModuleCombo.SelectedItem is ComboBoxItem cbi
        ? cbi.Content?.ToString() ?? "Module 1"
        : $"Module {CurrentStationIndex + 1}";

    private void UpdateControlStates()
    {
        var hasSteps = _stepItems.Count > 0;
        var stopping = _closing || _shutdownRequests > 0;
        var powerBusy = _powerCts is not null;
        var dmcMode = _vm.HasDmcManualMode;
        var hasDmcMapping = dmcMode && _vm.HasDmcManualMapping(CurrentStationIndex);
        var needsDmcStop = hasDmcMapping && (_dmcPower?.IsVerifiedOff != true || _dmcRelayCleanupPending);
        var canSetup = !_sessionStarted && !_dmcCleanupPending && !_isExecuting && !powerBusy && !stopping;

        TargetModuleCombo.IsEnabled = canSetup && !needsDmcStop;
        BtnBrowseSeq.IsEnabled = canSetup;
        BtnQuickPickSeq.IsEnabled = canSetup;
        BtnReloadSeq.IsEnabled = canSetup;

        BtnStart.IsEnabled = canSetup && (dmcMode ? hasDmcMapping && !needsDmcStop : hasSteps);
        BtnStop.IsEnabled = !stopping && (_sessionStarted || _dmcCleanupPending || _isExecuting || powerBusy || needsDmcStop);

        // 必须点击 Start 开始后，才允许 Send >> 与 Debug Send >> 发送测试项；Pause 仅在测试执行期间用于中途中断
        BtnSendSingle.IsEnabled = _sessionStarted && !_isExecuting && !powerBusy && !stopping && hasSteps;
        BtnDebugSend.IsEnabled = _sessionStarted && !_isExecuting && !powerBusy && !stopping;
        BtnPauseResume.IsEnabled = _sessionStarted && _isExecuting && !stopping;

        var canSetPower = !powerBusy && !stopping;
        var canSwitchDmcRelays = canSetPower && _sessionStarted && !_isExecuting && hasDmcMapping;
        IgnitionLabel.Text = dmcMode ? "IGON_CDCU" : "IG1";
        BatteryLabel.Text = dmcMode ? "KL30" : "VBAT";
        Ig1Toggle.IsEnabled = VbatToggle.IsEnabled = dmcMode ? canSwitchDmcRelays : canSetPower;
        VoltageInputBox.IsEnabled = canSetPower && !dmcMode;
        LegacyVoltageEntry.Visibility = dmcMode ? Visibility.Collapsed : Visibility.Visible;
        BtnPowerNominal.IsEnabled = BtnPowerQuiescent.IsEnabled = canSetPower && !dmcMode;
        SupplyChannelsPanel.IsEnabled = RelayMatrixGrid.IsEnabled = canSetPower && !dmcMode;
        BtnPowerAllOff.IsEnabled = !stopping && (!dmcMode || _vm.HasDmcManualMapping(CurrentStationIndex));
        DmcPowerPanel.Visibility = dmcMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InitializeManualScript()
    {
        // 每次打开 Manual 默认不加载任务脚本（列表为空），与自动界面完全独立；
        // 路径框保留独立记忆或默认待加载路径，待用户点击 🔄 刷新后才真正解析加载。
        _stepItems.Clear();
        _functionItems.Clear();

        _selectedScriptPath = !string.IsNullOrWhiteSpace(_vm.ManualScriptPath)
            ? _vm.ManualScriptPath
            : _vm.HasDmcManualMode && File.Exists(_vm.Project.ScriptPath) ? _vm.Project.ScriptPath : _vm.DefaultManualScriptPath;
        SequenceFilePathBox.Text = _selectedScriptPath;

        FinalizeScriptListSelection();
    }

    private void PopulateManualScript(TestScript script, string path)
    {
        _stepItems.Clear();
        _functionItems.Clear();

        var order = 1;
        // Manual 界面加载当前脚本并优先前置未在 TestGroup 启用的 Initial 初始化步骤
        foreach (var def in script.GetManualSteps())
        {
            _stepItems.Add(new ManualStepQueueItem(order++, def, def.Group) { Include = def.DefaultSelected });
        }

        foreach (var grp in _stepItems.GroupBy(s => s.Function))
        {
            var group = new ManualFunctionGroupItem(grp.Key, grp.Count(), grp.Any(x => x.Include))
            {
                StatusText = Loc.T("Common.Ready")
            };
            _functionItems.Add(group);
        }

        _selectedScriptPath = path;
        _vm.ManualScriptPath = path;
        SequenceFilePathBox.Text = path;

        FinalizeScriptListSelection();
    }

    private void FinalizeScriptListSelection()
    {
        if (_stepItems.Count > 0)
        {
            StepListGrid.SelectedIndex = 0;
            PopulateDebugEditor(_stepItems[0]);
        }
        if (_functionItems.Count > 0)
            FunctionListGrid.SelectedIndex = 0;

        UpdateControlStates();
        UpdateSelectionSummary();
    }

    private List<ManualStepQueueItem> GetSendTargets()
    {
        if (LeftModeTabs.SelectedIndex == 1)
        {
            var selectedFuncs = FunctionListGrid.SelectedItems
                .OfType<ManualFunctionGroupItem>()
                .Select(f => f.Function)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (selectedFuncs.Count == 0 && FunctionListGrid.SelectedItem is ManualFunctionGroupItem singleFunc)
                selectedFuncs.Add(singleFunc.Function);

            return _stepItems.Where(s => selectedFuncs.Contains(s.Function)).ToList();
        }

        var selected = StepListGrid.SelectedItems
            .OfType<ManualStepQueueItem>()
            .OrderBy(s => s.Order)
            .ToList();

        if (selected.Count > 0) return selected;

        return StepListGrid.SelectedItem is ManualStepQueueItem cur ? [cur] : [];
    }

    private void UpdateSelectionSummary()
    {
        if (LeftModeTabs.SelectedIndex == 2)
        {
            BtnSendSingle.Content = Loc.T("Common.SendArrows");
            SelectionHintText.Text = Loc.T("Manual.Hint.RelayCanUds");
            return;
        }

        var targets = GetSendTargets();
        if (targets.Count > 1)
        {
            BtnSendSingle.Content = Loc.F("Manual.SendCount", targets.Count);
            SelectionHintText.Text = Loc.F("Manual.Hint.Steps", targets.Count);
        }
        else if (targets.Count == 1)
        {
            BtnSendSingle.Content = Loc.T("Common.SendArrows");
            SelectionHintText.Text = Loc.T("Manual.SelectionHint");
        }
        else
        {
            BtnSendSingle.Content = Loc.T("Common.SendArrows");
            SelectionHintText.Text = Loc.T("Manual.Hint.SelectSteps");
        }
    }

    private void PopulateDebugEditor(ManualStepQueueItem item)
    {
        DebugTypeBox.Text = item.Type;
        DebugStepNoBox.Text = item.StepNo;
        DebugCommandBox.Text = item.Command;
        DebugResponseBox.Text = item.Response;
        CurrentFunctionText.Text = item.Function;
        CurrentStepText.Text = item.StepNo;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _telemetryTimer.Stop();
        if (!_closeReady && !_closing)
        {
            _closing = true;
            _ = ShutdownPowerOnCloseAsync();
        }
        if (_subscribedHub is not null)
        {
            _subscribedHub.UdsExchanged -= OnHubUdsExchanged;
            _subscribedHub = null;
        }
    }

    private async void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_closeReady) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        _telemetryTimer.Stop();
        if (_vm.HasDmcManualMode && _vm.HasDmcManualMapping(CurrentStationIndex) &&
            (_sessionStarted || _dmcCleanupPending || _dmcRestoreCurrentAmps.HasValue || _powerCts is not null || _dmcPower?.IsVerifiedOff == false))
            RequestDmcStop();
        CurrentExecStateText.Text = Loc.T("Manual.ClosingPowerOff");
        if (!await ShutdownPowerOnCloseAsync() && !_vm.Project.UseSimulation)
        {
            var forceClose = System.Windows.MessageBox.Show(
                this,
                Loc.T("Manual.ForceCloseBody"),
                Loc.T("Manual.ForceCloseTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (forceClose != MessageBoxResult.Yes)
            {
                _closing = false;
                _telemetryTimer.Start();
                UpdateControlStates();
                return;
            }
        }
        await System.Windows.Threading.Dispatcher.Yield();
        _closeReady = true;
        Close();
    }

    private async Task<bool> ShutdownPowerOnCloseAsync()
    {
        try
        {
            var res = await ShutdownManualPowerUiAsync(silent: true);
            if (!res.Success)
            {
                CurrentExecStateText.Text = res.Message;
                _vm.LogManualWarning($"[Manual] Power-off cleanup on window close did not fully succeed: {res.Message}");
            }
            return res.Success;
        }
        catch (Exception ex)
        {
            _vm.LogManualWarning($"[Manual] Power-off cleanup error on window close: {ex.Message}");
            CurrentExecStateText.Text = Loc.F("Manual.PowerOffCleanupError", ex.Message);
            return false;
        }
    }

    private async Task<ManualOpResult> ShutdownManualPowerAsync(int? stationIndex, CancellationToken ct)
    {
        var failures = new List<string>();
        var dmcMode = _vm.HasDmcManualMode;
        if (dmcMode && (_dmcRestoreCurrentAmps.HasValue || _dmcExplicitStop || _dmcCleanupPending))
        {
            try
            {
                await TurnDmcPowerOffAsync(stationIndex, ct);
                _dmcExplicitStop = false;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failures.Add(Loc.F("Manual.PowerOffVerifyFailed", ex.Message));
            }
        }
        var execution = _sendExecution;
        if (_figKeyExecution is { } pending)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var finished = await pending.WaitAsync(waitCts.Token);
                foreach (var result in finished.Where(result => result.Group == "Cleanup" && result.Status is TestStatus.Error or TestStatus.Fail))
                    failures.Add(result.Message);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && waitCts.IsCancellationRequested)
            {
                failures.Add(Loc.T("Manual.FigKeyStopTimeout"));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (Exception e) when (!ct.IsCancellationRequested) { failures.Add(Loc.F("Manual.FigKeyCleanupError", e.Message)); }
        }
        if (execution is not null)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(3));
            try { await execution.WaitAsync(waitCts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && waitCts.IsCancellationRequested)
            {
                failures.Add(Loc.T("Manual.StepStopTimeout"));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (Exception e) when (!ct.IsCancellationRequested) { failures.Add(Loc.F("Manual.SendCleanupError", e.Message)); }
        }

        var dmcReset = false;
        if (dmcMode)
        {
            if (_activeCanRelay is not null)
            {
                try { await CloseManualCanRouteAsync(stationIndex, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { failures.Add(ex.Message); }
            }
            if (_dmcRelayCleanupPending)
            {
                try
                {
                    UpdateDmcOutputs(await _vm.OperateDmcManualAsync(stationIndex, "RESET", false, ct));
                    _dmcRelayCleanupPending = false;
                    dmcReset = true;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { failures.Add(Loc.F("Manual.DmcResetFailed", ex.Message)); }
            }
            if (failures.Count == 0)
                _dmcCleanupPending = false;
        }
        else
        {
            try
            {
                var pwrRes = await _vm.ManualSetPowerResultAsync(0, false, stationIndex);
                if (!pwrRes.Success) failures.Add(pwrRes.Message);
            }
            catch (Exception ex) { failures.Add(Loc.F("Manual.PowerOffError", ex.Message)); }

            try
            {
                var relayRes = await _vm.ManualSetRelayResultAsync("ALL", false);
                if (!relayRes.Success) failures.Add(relayRes.Message);
            }
            catch (Exception ex) { failures.Add(Loc.F("Manual.RelayOffError", ex.Message)); }
        }

        try
        {
            await _vm.DebugCloseCanAsync(stationIndex);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            failures.Add(Loc.F("Manual.CanCleanupError", ex.Message));
        }

        try
        {
            if (_vm.ResolveManualHub(stationIndex) is { EcuConnected: true })
            {
                var ecuRes = await _vm.ManualDisconnectEcuResultAsync(stationIndex, ct);
                if (!ecuRes.Success) failures.Add(ecuRes.Message);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            failures.Add(Loc.F("Manual.EcuDisconnectError", ex.Message));
        }

        return failures.Count == 0
            ? new(true, dmcReset ? Loc.T("Manual.PowerVerifiedOff")
                : dmcMode ? Loc.T("Manual.DmcSessionStopped") : Loc.T("Manual.AllPowerOffReset"))
            : new(false, Loc.F("Manual.PowerOffHadFailures", string.Join("; ", failures)));
    }

    private void ResetPowerTogglesOff()
    {
        _updatingPowerUi = true;
        try
        {
            Ig1Toggle.IsChecked = false;
            Ig1Toggle.Content = OnOff(false);
            VbatToggle.IsChecked = false;
            VbatToggle.Content = OnOff(false);
            RelayAccCheck.IsChecked = false;
            RelayVbat2Check.IsChecked = false;
            RelayVbat3Check.IsChecked = false;
            RelayVbat4Check.IsChecked = false;
            foreach (var child in RelayMatrixGrid.Children)
                if (child is ToggleButton tb) tb.IsChecked = false;
        }
        finally
        {
            _updatingPowerUi = false;
        }
    }

    private async Task<ManualOpResult> ShutdownManualPowerUiAsync(bool silent)
    {
        var stationIndex = CurrentStationIndex;
        if (stationIndex is int stIdx)
            ScriptLabViewExecutor.SetStationSleepQuiet(stIdx, false);
        using var timeout = new CancellationTokenSource();
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        _shutdownRequests++;
        _telemetryTimer.Stop();
        try
        {
            CancelActiveExecution();
            _powerCts?.Cancel();
            UpdateControlStates();
            await _powerGate.WaitAsync(timeout.Token);
            try
            {
                var res = await ResetManualPowerUiAsync(stationIndex, silent, timeout.Token);
                if (Interlocked.Exchange(ref _dmcPendingStartFailure, null) is { } startFailure)
                {
                    if (!res.Success)
                        return new(false, $"{res.Message}; {startFailure}");
                    _vm.LogManualWarning($"[Manual] DMC start rollback error prior to shutdown: {startFailure}");
                    return new(true, Loc.F("Manual.PriorStartError", res.Message, startFailure));
                }
                return res;
            }
            finally { _powerGate.Release(); }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (_vm.HasDmcManualMode && (_dmcCleanupPending || _dmcRestoreCurrentAmps.HasValue || _dmcExplicitStop || _dmcPower?.IsVerifiedOff != true))
                UpdateDmcPower(null, Loc.T("Manual.CleanupTimedOutTip"));
            var startFailure = Interlocked.Exchange(ref _dmcPendingStartFailure, null);
            var msg = startFailure is null
                ? Loc.T("Manual.CleanupTimedOut")
                : Loc.F("Manual.CleanupTimedOutDetail", startFailure);
            return new(false, msg);
        }
        finally
        {
            _shutdownRequests--;
            if (!_closing) _telemetryTimer.Start();
            UpdateControlStates();
        }
    }

    private async Task<ManualOpResult> ResetManualPowerUiAsync(int? stationIndex, bool silent, CancellationToken ct = default)
    {
        var res = await ShutdownManualPowerAsync(stationIndex, ct);
        if (res.Success && !_vm.HasDmcManualMode)
            ResetPowerTogglesOff();
        if (!silent && !_vm.HasDmcManualMode)
            await RefreshTelemetryAsync(silent: false);
        return res;
    }

    private async Task RunPowerOperationAsync(Func<CancellationToken, Task> operation)
    {
        if (_closing || _shutdownRequests > 0 || !_powerGate.Wait(0)) return;
        using var cancellation = new CancellationTokenSource();
        _powerCts = cancellation;
        UpdateControlStates();
        try { await operation(cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            CurrentExecStateText.Text = cancellation.IsCancellationRequested
                ? Loc.F("Manual.PowerRollbackFailed", ex.Message)
                : Loc.F("Manual.PowerOpFailed", ex.Message);
            _vm.LogManualWarning($"[Manual] Power operation error: {ex.Message}");
        }
        finally
        {
            _powerCts = null;
            _powerGate.Release();
            UpdateControlStates();
        }
    }

    private async Task<(bool Ok, bool AnyOn, string PowerMessage)> ApplyConfiguredPowerAsync(int? stationIndex,
        CancellationToken ct, bool? prevAcc = null, bool? prevIg1 = null, bool? prevVbat = null)
    {
        var accOn = RelayAccCheck.IsChecked == true;
        var ig1On = Ig1Toggle.IsChecked == true;
        var vbatOn = VbatToggle.IsChecked == true;
        var volts = ParseTargetVoltage(13.8);

        var failures = new List<string>();
        var accRes = await _vm.ManualSetRelayResultAsync("ACC", accOn, ct);
        if (!accRes.Success)
        {
            failures.Add(accRes.Message);
            if (prevAcc.HasValue)
            {
                _updatingPowerUi = true;
                try { RelayAccCheck.IsChecked = prevAcc.Value; }
                finally { _updatingPowerUi = false; }
            }
        }

        var vbat1Res = await _vm.ManualSetRelayResultAsync("VBAT1", vbatOn, ct);
        if (!vbat1Res.Success)
            failures.Add(vbat1Res.Message);

        var ig1Res = await _vm.ManualSetRelayResultAsync("IG1", ig1On, ct);
        if (!ig1Res.Success)
        {
            failures.Add(ig1Res.Message);
            if (prevIg1.HasValue)
            {
                _updatingPowerUi = true;
                try { Ig1Toggle.IsChecked = prevIg1.Value; Ig1Toggle.Content = OnOff(prevIg1.Value); }
                finally { _updatingPowerUi = false; }
            }
        }

        ManualOpResult pwrRes;
        if (vbatOn && !vbat1Res.Success)
        {
            pwrRes = new(false, Loc.T("Manual.Vbat1RelaySkipped"));
        }
        else
        {
            pwrRes = await _vm.ManualSetPowerResultAsync(vbatOn ? volts : 0, vbatOn, stationIndex, ct);
            if (!pwrRes.Success)
                failures.Add(pwrRes.Message);
        }

        if ((!vbat1Res.Success || !pwrRes.Success) && prevVbat.HasValue)
        {
            _updatingPowerUi = true;
            try { VbatToggle.IsChecked = prevVbat.Value; VbatToggle.Content = OnOff(prevVbat.Value); }
            finally { _updatingPowerUi = false; }
        }

        var anyOn = (accRes.Success ? accOn : (prevAcc ?? false))
                    || (ig1Res.Success ? ig1On : (prevIg1 ?? false))
                    || (vbat1Res.Success && pwrRes.Success ? vbatOn : (prevVbat ?? false));
        if (failures.Count > 0)
            return (false, anyOn, string.Join("；", failures));
        return (true, anyOn, pwrRes.Message);
    }

    private void CancelActiveExecution()
    {
        _execCts?.Cancel();
    }

    private void RebindHubSubscription()
    {
        var next = _vm.ResolveManualHub(CurrentStationIndex);
        if (ReferenceEquals(_subscribedHub, next)) return;

        if (_subscribedHub is not null)
            _subscribedHub.UdsExchanged -= OnHubUdsExchanged;

        _subscribedHub = next;
        if (_subscribedHub is not null)
            _subscribedHub.UdsExchanged += OnHubUdsExchanged;
    }

    private const int MaxManualDisplayRows = 5000;
    private const int MaxCanMonitorChars = 128_000;
    private const int TrimCanMonitorChars = 64_000;

    private void AppendCanMonitorText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (CanMonitorBox.Text.Length + text.Length > MaxCanMonitorChars)
        {
            var combined = CanMonitorBox.Text + text;
            var start = Math.Max(0, combined.Length - TrimCanMonitorChars);
            var nl = combined.IndexOf('\n', start);
            CanMonitorBox.Text = nl >= 0 && nl + 1 < combined.Length ? combined[(nl + 1)..] : combined[start..];
        }
        else
        {
            CanMonitorBox.AppendText(text);
        }
        CanMonitorBox.ScrollToEnd();
    }

    private void OnHubUdsExchanged(RawExchange raw)
    {
        var line = ManualDebugHelper.FormatRawExchange(raw);
        Dispatcher.BeginInvoke(() => AppendCanMonitorText(line));
    }

    private void SyncTargetStationSelection()
    {
        if (CurrentStationIndex is int idx)
            _vm.ManualStationIndex = idx;
        RebindHubSubscription();
    }

    private async Task RefreshTelemetryAsync(bool silent)
    {
        if (_telemetryBusy) return;
        _telemetryBusy = true;
        var station = CurrentStationIndex;
        try
        {
            if (_vm.HasDmcManualMode)
            {
                if (_vm.HasDmcManualMapping(station))
                {
                    var power = silent
                        ? await _vm.TryReadDmcManualPowerAsync(station, _dmcPower?.SetpointVolts, CancellationToken.None)
                        : await _vm.ReadDmcManualPowerAsync(station, CancellationToken.None);
                    if (power is not null && station == CurrentStationIndex)
                    {
                        _telemetryFailStreak = 0;
                        UpdateDmcPower(power);
                    }
                }
                else
                    UpdateDmcPower(null, Loc.T("Manual.NoPowerMapping"));
                return;
            }
            var snap = await _vm.ManualMeasureTelemetryAsync(station);
            if (station != CurrentStationIndex) return;
            OutputVoltBox.Text = snap.VoltageV?.ToString("0.00", CultureInfo.InvariantCulture) ?? "—";
            OutputCurrBox.Text = (snap.CurrentMa / 1000.0)?.ToString("0.00", CultureInfo.InvariantCulture) ?? "—";
            ShowTelemetryNotes(snap.VoltageNote, snap.CurrentNote);
        }
        catch (Exception ex)
        {
            if (station != CurrentStationIndex) return;
            if (_vm.HasDmcManualMode)
            {
                _telemetryFailStreak++;
                // 静默轮询偶发单次超时时保留上一次有效读数，连续失败 3 次再标为 Unavailable，避免瞬间把 Start/Module 锁灰
                if (!silent || _telemetryFailStreak >= 3)
                    UpdateDmcPower(null, ex.Message);
            }
            else
            {
                OutputVoltBox.Text = "—";
                OutputCurrBox.Text = "—";
                if (!silent)
                    CurrentExecStateText.Text = Loc.F("Manual.TelemetryFailed", ex.Message);
            }
        }
        finally
        {
            _telemetryBusy = false;
        }
    }

    /// <summary>
    /// 遥测说明（读数失败、采集通道越界等）放在对应读数框的提示里，说明变化时记一条日志。
    /// 不写 CurrentExecStateText：那里显示的是执行状态，每秒刷新会把它覆盖掉。
    /// </summary>
    private void ShowTelemetryNotes(string voltageNote, string currentNote)
    {
        OutputVoltBox.ToolTip = voltageNote.Length > 0 ? voltageNote : null;
        OutputCurrBox.ToolTip = currentNote.Length > 0 ? currentNote : null;
        var note = string.Join("; ", new[] { voltageNote, currentNote }.Where(n => n.Length > 0).Distinct());
        if (note.Length > 0 && note != _telemetryNote)
            _vm.LogManualWarning("Manual telemetry: " + note);
        _telemetryNote = note;
    }

    private async void OnTargetModuleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (_sessionStarted || _isExecuting || _powerCts is not null || _shutdownRequests > 0 || _closing) return;

        try
        {
            SyncTargetStationSelection();
            CurrentTargetText.Text = TargetLabel;
            var shutRes = await ShutdownManualPowerUiAsync(silent: true);
            CurrentExecStateText.Text = shutRes.Success
                ? Loc.F("Manual.SelectedClickStart", TargetLabel)
                : Loc.F("Manual.SelectedResetFailed", TargetLabel, shutRes.Message);
            await RefreshDmcRelaysAsync();
            await RefreshTelemetryAsync(silent: false);
        }
        catch (Exception ex)
        {
            CurrentExecStateText.Text = Loc.F("Manual.SwitchStationFailed", ex.Message);
        }
    }

    private async void OnIg1Toggle(object sender, RoutedEventArgs e) =>
        await RunPowerOperationAsync(async ct =>
        {
            if (_updatingPowerUi) return;
            var on = Ig1Toggle.IsChecked == true;
            if (_vm.HasDmcManualMode)
            {
                await SetDmcToggleAsync(Ig1Toggle, "IGON_CDCU", on, ct);
                return;
            }
            Ig1Toggle.Content = OnOff(on);
            if (!_sessionStarted)
            {
                CurrentExecStateText.Text = Loc.F("Manual.PresetIg1", OnOff(on));
                return;
            }
            try
            {
                var res = await _vm.ManualSetRelayResultAsync("IG1", on, ct);
                if (!res.Success)
                    SetToggleUi(Ig1Toggle, !on, updateContent: true);
                CurrentExecStateText.Text = res.Message;
                await RefreshTelemetryAsync(silent: true);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                SetToggleUi(Ig1Toggle, !on, updateContent: true);
                CurrentExecStateText.Text = Loc.F("Manual.Ig1Failed", ex.Message);
            }
        });

    private async void OnVbatToggle(object sender, RoutedEventArgs e) =>
        await RunPowerOperationAsync(async ct =>
        {
            if (_updatingPowerUi) return;
            var on = VbatToggle.IsChecked == true;
            if (_vm.HasDmcManualMode)
            {
                await SetDmcToggleAsync(VbatToggle, "KL30", on, ct);
                return;
            }
            VbatToggle.Content = OnOff(on);
            if (!_sessionStarted)
            {
                CurrentExecStateText.Text = Loc.F("Manual.PresetVbat", OnOff(on));
                return;
            }
            var volts = ParseTargetVoltage(13.8);
            try
            {
                var relayRes = await _vm.ManualSetRelayResultAsync("VBAT1", on, ct);
                if (on && !relayRes.Success)
                {
                    SetToggleUi(VbatToggle, false, updateContent: true);
                    CurrentExecStateText.Text = relayRes.Message;
                    await RefreshTelemetryAsync(silent: false);
                    return;
                }

                var pwrRes = await _vm.ManualSetPowerResultAsync(on ? volts : 0, on, CurrentStationIndex, ct);
                if (on && !pwrRes.Success)
                {
                    var rollbackRes = await _vm.ManualSetRelayResultAsync("VBAT1", false);
                    SetToggleUi(VbatToggle, false, updateContent: true);
                    CurrentExecStateText.Text = rollbackRes.Success
                        ? pwrRes.Message
                        : Loc.F("Manual.RollbackVbat1Failed", pwrRes.Message, rollbackRes.Message);
                }
                else if (!on && (!relayRes.Success || !pwrRes.Success))
                {
                    if (!pwrRes.Success)
                        SetToggleUi(VbatToggle, true, updateContent: true);
                    var errs = new[] { relayRes, pwrRes }.Where(r => !r.Success).Select(r => r.Message);
                    CurrentExecStateText.Text = string.Join("; ", errs);
                }
                else
                {
                    CurrentExecStateText.Text = pwrRes.Message;
                }
                await RefreshTelemetryAsync(silent: false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                SetToggleUi(VbatToggle, !on, updateContent: true);
                CurrentExecStateText.Text = Loc.F("Manual.Vbat1Failed", ex.Message);
            }
        });

    private static string OnOff(bool on) => on ? Loc.T("Manual.ToggleOn") : Loc.T("Manual.ToggleOff");

    private void SetToggleUi(ToggleButton tb, bool isChecked, bool updateContent = false)
    {
        _updatingPowerUi = true;
        try
        {
            tb.IsChecked = isChecked;
            if (updateContent) tb.Content = OnOff(isChecked);
        }
        finally
        {
            _updatingPowerUi = false;
        }
    }

    private void UpdateDmcOutputs((bool Kl30, bool Ignition) outputs)
    {
        SetToggleUi(VbatToggle, outputs.Kl30, updateContent: true);
        SetToggleUi(Ig1Toggle, outputs.Ignition, updateContent: true);
        UpdateControlStates();
    }

    private void UpdateDmcPower(DmcPowerStatus? status, string? error = null)
    {
        var wasVerifiedOff = _dmcPower?.IsVerifiedOff;
        _dmcPower = status;
        if (status is null)
        {
            DmcPowerStatusText.Text = Loc.T("Manual.It6726Unavailable");
            DmcPowerStatusText.ToolTip = error;
            DmcPowerStatusText.Foreground = (Brush)FindResource("FailBrush");
            OutputVoltBox.Text = OutputCurrBox.Text = "—";
        }
        else
        {
            DmcPowerStatusText.Text = status.OutputOn ? Loc.T("Manual.It6726OutputOn")
                : status.IsVerifiedOff ? Loc.T("Manual.It6726OutputOff") : Loc.T("Manual.It6726VoltagePresent");
            DmcPowerStatusText.ToolTip = Loc.T("Manual.It6726Tooltip");
            DmcPowerStatusText.Foreground = status.OutputOn ? (Brush)FindResource("PassBrush")
                : status.IsVerifiedOff ? (Brush)FindResource("MutedBrush") : (Brush)FindResource("WarnBrush");
            OutputVoltBox.Text = status.MeasuredVolts.ToString("0.00", CultureInfo.InvariantCulture);
            OutputCurrBox.Text = status.MeasuredAmps.ToString("0.00", CultureInfo.InvariantCulture);
        }
        if (status is { IsVerifiedOff: true } && !_sessionStarted && !_dmcRelayCleanupPending &&
            _powerCts is null && _shutdownRequests == 0 && !_closing && !_dmcRestoreCurrentAmps.HasValue)
        {
            _dmcCleanupPending = false;
            _dmcExplicitStop = false;
        }
        if (status is { IsVerifiedOff: false } && wasVerifiedOff != false && !_sessionStarted &&
            _powerCts is null && _shutdownRequests == 0 && !_closing)
            CurrentExecStateText.Text = Loc.T("Manual.BenchOutputLive");
        UpdateControlStates();
    }

    private async Task TurnDmcPowerOffAsync(int? stationIndex, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        DmcPowerStatus status;
        try
        {
            status = await _vm.DisableDmcManualPowerAsync(stationIndex, _dmcRestoreCurrentAmps, timeout.Token)
                .WaitAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            UpdateDmcPower(null, ex.Message);
            throw;
        }
        UpdateDmcPower(status);
        if (!status.IsVerifiedOff)
            throw new IOException("IT6726C did not confirm output OFF at near-zero voltage.");
        _dmcRestoreCurrentAmps = null;
        UpdateDmcPower(status);
    }

    private async Task RefreshDmcRelaysAsync()
    {
        var stationIndex = CurrentStationIndex;
        if (!_vm.HasDmcManualMapping(stationIndex)) return;
        try
        {
            var outputs = await _vm.OperateDmcManualAsync(stationIndex, null, false, CancellationToken.None);
            if (CurrentStationIndex == stationIndex)
                UpdateDmcOutputs(outputs);
        }
        catch (Exception ex)
        {
            CurrentExecStateText.Text = Loc.F("Manual.DmcRelayReadbackFailed", ex.Message);
        }
    }

    private async Task SetDmcToggleAsync(ToggleButton toggle, string signal, bool on, CancellationToken ct)
    {
        try
        {
            if (!_sessionStarted || _isExecuting)
                throw new InvalidOperationException("Start or stop the current step before switching DMC relays.");
            _dmcRelayCleanupPending = true;
            var outputs = await _vm.OperateDmcManualAsync(CurrentStationIndex, signal, on, ct);
            UpdateDmcOutputs(outputs);
            CurrentExecStateText.Text = Loc.F("Manual.DmcReadback", outputs.Kl30 ? 1 : 0, outputs.Ignition ? 1 : 0);
        }
        catch
        {
            SetToggleUi(toggle, !on, updateContent: true);
            throw;
        }
    }

    private static string DmcReadback((bool Kl30, bool Ignition) outputs) =>
        $"DMC readback: KL30={(outputs.Kl30 ? 1 : 0)}, IGON_CDCU={(outputs.Ignition ? 1 : 0)}";

    private async Task<TestResult> ExecuteManualStepAsync(TestItemDefinition item, CancellationToken ct)
    {
        if (!_vm.HasDmcManualMode)
            return await _vm.DebugStepAsync(item, CurrentStationIndex, ct);

        var type = item.Params.GetString("lv_type", item.Params.GetString("src_type")).Trim();
        var stationIndex = CurrentStationIndex;
        if (_canRelayCleanupFailed) await CloseManualCanRouteAsync(stationIndex);
        var command = item.Params.GetString("lv_command").Trim().ToUpperInvariant();
        var route = item.Params.GetString("legacy_can_forward_relay");
        var reserveRoute = item.Params.GetString("legacy_can_reserve_relay");
        var isReserveWait = type.Equals("Wait", StringComparison.OrdinalIgnoreCase) && _activeCanCycle &&
            item.Params.GetString("src_function").Equals("CAN", StringComparison.OrdinalIgnoreCase);
        var isDbcStep = type.Equals("CANDBC", StringComparison.OrdinalIgnoreCase);
        var isRelayCommand = command.Length > 2 && command[^2] == '-' && command[^1] is 'T' or 'F' &&
            _vm.HasDmcCanRelay(stationIndex, command[..^2]);
        if (_activeCanRelay is not null && !isReserveWait && !isDbcStep &&
            !string.Equals(_activeCanRelay, isRelayCommand ? command[..^2] : route + reserveRoute, StringComparison.OrdinalIgnoreCase))
            await CloseManualCanRouteAsync(stationIndex);

        if (!type.Equals("ADO", StringComparison.OrdinalIgnoreCase) && !type.Equals("Power", StringComparison.OrdinalIgnoreCase))
        {
            var ownsRoute = (route.Length > 0 || reserveRoute.Length > 0 || isReserveWait || isDbcStep) && _activeCanRelay is not null;
            var closeAfter = route.Length > 0 || isDbcStep || item.Params.GetBool("legacy_can_reserve_finish", false);
            var startsCycle = ownsRoute && reserveRoute.Length > 0 && item.Params.GetInt("period_ms", 0) > 0;
            if (startsCycle) _activeCanCycle = true;
            TestResult? stepResult = null;
            try
            {
                stepResult = await _vm.DebugStepAsync(item, stationIndex, ct);
                return stepResult;
            }
            finally
            {
                if (ownsRoute && (closeAfter || ct.IsCancellationRequested || stepResult?.Status is not (TestStatus.Pass or TestStatus.Warn)))
                {
                    var relay = _activeCanRelay;
                    try
                    {
                        await CloseManualCanRouteAsync(stationIndex);
                        stepResult?.Measurements.Add(Measurement.Text($"{relay} relay cleanup", "OFF", "OFF", true));
                    }
                    catch (Exception ex) when (stepResult is not null)
                    {
                        stepResult.Measurements.Add(Measurement.Text($"{relay} relay cleanup", ex.Message, "OFF", false));
                        stepResult.Status = TestStatus.Error;
                        stepResult.Message = ex.Message;
                    }
                }
            }
        }

        var result = new TestResult
        {
            ItemId = item.Id, Name = item.Name, Category = item.Category, Group = item.Group, Status = TestStatus.Error
        };
        if (type.Equals("Power", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var requested = ScriptLabViewExecutor.ParsePowerVoltage(item.Params.GetString("src_command"));
                var status = await _vm.ReadDmcManualPowerAsync(CurrentStationIndex, ct);
                UpdateDmcPower(status);
                if (!_dmcRestoreCurrentAmps.HasValue || !status.OutputOn)
                    throw new InvalidOperationException("Power step requires active manual power output to be ON.");
                var targetRounded = Math.Round(requested, 2, MidpointRounding.AwayFromZero);
                if (Math.Round(status.SetpointVolts, 2, MidpointRounding.AwayFromZero) != targetRounded)
                {
                    var (configuredVolts, _) = _vm.GetDmcManualPowerSettings(CurrentStationIndex);
                    var maxAllowed = Math.Max(configuredVolts, 16.0);
                    if (requested < 0.01 || requested > maxAllowed)
                        throw new InvalidOperationException($"Requested voltage {requested:0.##} V is outside safe manual range (0.01..{maxAllowed:0.##} V).");
                    status = await _vm.SetActiveDmcManualVoltageAsync(CurrentStationIndex, requested, ct);
                    UpdateDmcPower(status);
                    // Allow DUT BUB boost/buck rails to settle after a dynamic voltage step (e.g. 14V -> 8V).
                    await Task.Delay(500, ct);
                }
                result.Measurements.Add(Measurement.Number("Voltage setpoint", status.SetpointVolts, "V", null, null, true));
                var sourceSheet = item.Params.GetString("src_sheet");
                if (sourceSheet is "BUB_Sleep_8V" or "BUB_Sleep_N")
                {
                    status = await _vm.ReadDmcManualPowerAsync(CurrentStationIndex, ct);
                    UpdateDmcPower(status);
                    result.Measurements.Add(Measurement.Number("Measured supply voltage", status.MeasuredVolts, "V", null, null, judge: false));
                    result.Measurements.Add(Measurement.Number("Measured supply current", status.MeasuredAmps, "A", null, null, judge: false));
                    if (!status.OutputOn || Math.Abs(status.MeasuredVolts - targetRounded) > _vm.Project.Instruments.PowerSupplyVoltageToleranceV)
                        throw new IOException($"BUB supply did not hold {targetRounded:0.##} V (read {status.MeasuredVolts:0.##} V, output {(status.OutputOn ? "ON" : "OFF")}).");
                }
                result.JudgeFromMeasurements($"Power supply verified at {status.MeasuredVolts:0.##} V.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                result.Message = $"Power setpoint failed: {ex.Message}";
            }
            return result;
        }

        if (isRelayCommand)
        {
            var relay = command[..^2];
            var enabled = command[^1] == 'T';
            if (!enabled && _activeCanRelay is not null)
                await CloseManualCanRouteAsync(stationIndex);
            if (enabled) _activeCanRelay = relay;
            try
            {
                var readback = await _vm.OperateDmcCanRelayAsync(stationIndex, relay, enabled, ct);
                if (!enabled) _activeCanRelay = null;
                await Task.Delay(50, ct);
                result.Measurements.Add(Measurement.Text(command, readback ? "ON" : "OFF", null, true));
                result.Status = TestStatus.Pass;
                result.Message = $"CAN relay readback: {(readback ? "ON" : "OFF")}";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                result.Message = $"{command} relay failed: {ex.Message}";
            }
            finally
            {
                if (enabled && (result.Status != TestStatus.Pass || ct.IsCancellationRequested))
                    await CloseManualCanRouteAsync(stationIndex);
            }
            return result;
        }

        if (command == "RF-T")
        {
            try
            {
                if (!_vm.HasDmcRfSwitch(stationIndex))
                    throw new InvalidOperationException("No verified SP6T RF switch mapping for this module.");
                var switched = await _vm.OperateDmcRfSwitchAsync(stationIndex, ct);
                await Task.Delay(100, ct);
                result.Measurements.Add(Measurement.Text(command, $"SP6T ({switched} lines)", null, true));
                result.Status = TestStatus.Pass;
                result.Message = $"RF SP6T switch verified ({switched} lines)";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                result.Message = $"{command} failed: {ex.Message}";
            }
            return result;
        }

        if (command == "SLEEP-T")
        {
            try
            {
                if (stationIndex is int stIdx)
                    ScriptLabViewExecutor.SetStationSleepQuiet(stIdx, true);
                _dmcRelayCleanupPending = true;
                await CloseManualCanRouteAsync(stationIndex, ct);
                var sleepOps = DmcManualConfig.IdleSafeIoStates
                    .Where(op => _vm.HasDmcNamedRelay(stationIndex, op.Name))
                    .ToList();
                if (sleepOps.Count > 0)
                    await _vm.OperateDmcNamedRelaysAsync(stationIndex, sleepOps, ct);
                Exception? pwmError = null;
                try { await _vm.StopDmcManualPwmAndLinAsync(stationIndex, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { pwmError = ex; }
                var outputs = await _vm.OperateDmcManualAsync(stationIndex, "IGON_CDCU", false, ct);
                UpdateDmcOutputs(outputs);
                if (pwmError is not null) throw pwmError;
                await Task.Delay(150, ct);
                result.Measurements.Add(Measurement.Text(command, "IGON OFF", null, true));
                result.Measurements.Add(Measurement.Text("Sleep KL30 readback", outputs.Kl30 ? "ON" : "OFF", null, null));
                result.Measurements.Add(Measurement.Text("Sleep IGN readback", outputs.Ignition ? "ON" : "OFF", null, null));
                result.Status = TestStatus.Pass;
                result.Message = DmcReadback(outputs);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                result.Message = $"{command} failed: {ex.Message}";
            }
            return result;
        }

        var (signal, high) = command switch
        {
            "KL30-T" => ("KL30", true),
            "KL30-F" => ("KL30", false),
            "IGON_CDCU-T" => ("IGON_CDCU", true),
            "IGON_CDCU-F" => ("IGON_CDCU", false),
            _ => ("", false)
        };
        if (signal.Length == 0)
        {
            var namedOps = ResolveDmcNamedAdoOps(command);
            if (namedOps is null)
            {
                result.Message = $"No verified DMC mapping for ADO {command}.";
                return result;
            }
            try
            {
                var readback = await _vm.OperateDmcNamedRelaysAsync(stationIndex, namedOps, ct);
                var settleMs = command is "AI1-T" or "AI2-T" or "AI3-T" ? 350 : 150;
                await Task.Delay(settleMs, ct);
                result.Measurements.Add(Measurement.Text(command, readback ? "ON" : "OFF", null, true));
                result.Status = TestStatus.Pass;
                result.Message = $"DMC ADO readback: {(readback ? "ON" : "OFF")}";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                result.Message = $"{command} failed: {ex.Message}";
            }
            return result;
        }

        try
        {
            if (high && CurrentStationIndex is int stIdx)
                ScriptLabViewExecutor.SetStationSleepQuiet(stIdx, false);
            _dmcRelayCleanupPending = true;
            var outputs = await _vm.OperateDmcManualAsync(CurrentStationIndex, signal, high, ct);
            UpdateDmcOutputs(outputs);
            result.Message = DmcReadback(outputs);
            result.Measurements.Add(Measurement.Text(command, high ? "ON" : "OFF", null, true));
            result.Status = TestStatus.Pass;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            result.Message = $"{command} failed: {ex.Message}";
        }
        return result;
    }

    private static (string Name, bool High)[]? ResolveDmcNamedAdoOps(string command) => command.ToUpperInvariant() switch
    {
        "BLP_ALARM-T" or "BLP-ALARM-T" => [("BLP_Alarm", true)],
        "BLP_ALARM-F" or "BLP-ALARM-F" => [("BLP_Alarm", false)],
        "WLP_ALARM-T" => [("WLP_Alarm", true)],
        "WLP_ALARM-F" => [("WLP_Alarm", false)],
        "DOIP_ACT_IN-T" => [("DOIP_ACT_IN", true)],
        "DOIP_ACT_IN-F" => [("DOIP_ACT_IN", false)],
        "ECALLKEY_IN-T" => [("ECALLKEY_IN", true)],
        "ECALLKEY_IN-F" => [("ECALLKEY_IN", false)],
        "HORNRLYCTRSW-T" => [("ECALLKEY_IN", true)],
        "HORNRLYCTRSW-F" => [("ECALLKEY_IN", false)],
        "EXTERN_TBOX_MUTE_IN-T" => [("ResSingle", true)],
        "EXTERN_TBOX_MUTE_IN-F" => [("ResSingle", false)],
        "A2B1-T" => [("0-A2B1_1-A2B2", false)],
        "A2B2-T" => [("0-A2B1_1-A2B2", true)],
        "BUTTON_BOX_IN1-T" => [("BUTTON_BOX_IN_510R", false), ("BUTTON_BOX_IN_6.92K", false)],
        "BUTTON_BOX_IN2-T" => [("BUTTON_BOX_IN_510R", true), ("BUTTON_BOX_IN_6.92K", false)],
        "BUTTON_BOX_IN3-T" => [("BUTTON_BOX_IN_510R", false), ("BUTTON_BOX_IN_6.92K", true)],
        "AI1-T" => [("IO1", false), ("IO2", false)],
        "AI2-T" => [("IO1", true), ("IO2", false)],
        "AI3-T" => [("IO1", true), ("IO2", true)],
        _ => null
    };

    private async Task CloseManualCanRouteAsync(int? stationIndex, CancellationToken ct = default)
    {
        if (_activeCanRelay is not { } relay) return;
        try
        {
            if (_activeCanCycle)
            {
                _vm.ManualStopCanCyclic(2, stationIndex);
                _activeCanCycle = false;
            }
            var on = await _vm.OperateDmcCanRelayAsync(stationIndex, relay, false, ct);
            if (on) throw new InvalidOperationException("DMC still reads ON.");
            _activeCanRelay = null;
            _canRelayCleanupFailed = false;
            await Task.Delay(50);
        }
        catch (Exception ex)
        {
            _canRelayCleanupFailed = true;
            throw new InvalidOperationException($"{relay} could not be verified OFF: {ex.Message}", ex);
        }
    }

    private async void OnVoltageBoxKeyDown(object sender, KeyEventArgs e) =>
        await RunPowerOperationAsync(async ct =>
        {
            if (e.Key != Key.Enter) return;
            if (_vm.HasDmcManualMode) return;
            var volts = ParseTargetVoltage(13.8);
            if (!_sessionStarted)
            {
                CurrentExecStateText.Text = Loc.F("Manual.PresetVoltage", volts);
                return;
            }
            if (VbatToggle.IsChecked == true)
            {
                try
                {
                    var res = await _vm.ManualSetPowerResultAsync(volts, true, CurrentStationIndex, ct);
                    CurrentExecStateText.Text = res.Message;
                    await RefreshTelemetryAsync(silent: false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    CurrentExecStateText.Text = Loc.F("Manual.SetVoltageFailed", ex.Message);
                }
            }
        });

    private double ParseTargetVoltage(double fallback) =>
        double.TryParse(VoltageInputBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? Math.Clamp(v, 0.0, 24.0)
            : fallback;

    private void OnBrowseSequenceClick(object sender, RoutedEventArgs e)
    {
        if (_sessionStarted || _isExecuting) return;

        var initialDir = Directory.Exists(_vm.TestSequenceDir) ? _vm.TestSequenceDir : AppContext.BaseDirectory;
        var dlg = new OpenFileDialog
        {
            Title = Loc.T("Manual.OpenSeqTitle"),
            Filter = Loc.T("Manual.OpenSeqFilter"),
            InitialDirectory = initialDir
        };
        if (dlg.ShowDialog(this) != true) return;
        StageManualSequencePath(dlg.FileName);
    }

    private void OnQuickPickSequenceClick(object sender, RoutedEventArgs e)
    {
        if (_sessionStarted || _isExecuting || sender is not FrameworkElement anchor) return;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var files = _vm.GetPresetSequenceFiles();
        if (files.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = Loc.T("Manual.NoScripts"), IsEnabled = false });
        }
        else
        {
            foreach (var file in files)
            {
                var item = new MenuItem
                {
                    Header = Path.GetFileName(file),
                    IsChecked = string.Equals(file, _selectedScriptPath, StringComparison.OrdinalIgnoreCase),
                    ToolTip = file
                };
                item.Click += (_, _) => StageManualSequencePath(file);
                menu.Items.Add(item);
            }
        }
        menu.IsOpen = true;
    }

    private void StageManualSequencePath(string path)
    {
        _stepItems.Clear();
        _functionItems.Clear();
        _displayRows.Clear();
        _selectedScriptPath = path;
        _vm.ManualScriptPath = path;
        SequenceFilePathBox.Text = path;
        FinalizeScriptListSelection();
        CurrentExecStateText.Text = Loc.F("Manual.PendingScript", Path.GetFileName(path));
    }

    private void OnReloadSequenceClick(object sender, RoutedEventArgs e) => ReloadManualScript();

    private void ReloadManualScript()
    {
        if (_sessionStarted || _isExecuting) return;

        var path = !string.IsNullOrWhiteSpace(_selectedScriptPath) && File.Exists(_selectedScriptPath)
            ? _selectedScriptPath
            : (!string.IsNullOrWhiteSpace(SequenceFilePathBox.Text) && File.Exists(SequenceFilePathBox.Text)
                ? SequenceFilePathBox.Text
                : _vm.DefaultManualScriptPath);

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            CurrentExecStateText.Text = Loc.T("Manual.ScriptNotFound");
            return;
        }

        var (script, err) = _vm.LoadManualScriptStandalone(path);
        if (script is null)
        {
            var reason = string.IsNullOrWhiteSpace(err) ? Loc.T("Manual.SeeMainLog") : err;
            CurrentExecStateText.Text = Loc.F("Manual.RefreshFailed", Path.GetFileName(path), reason);
            return;
        }
        PopulateManualScript(script, path);
        CurrentExecStateText.Text = Loc.F("Manual.Refreshed", _stepItems.Count);
    }

    private void OnLeftTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, LeftModeTabs))
            UpdateSelectionSummary();
    }

    private void OnFunctionSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateSelectionSummary();

    private void OnStepRowSelected(object sender, SelectionChangedEventArgs e)
    {
        if (StepListGrid.SelectedItems.OfType<ManualStepQueueItem>().LastOrDefault() is { } last)
            PopulateDebugEditor(last);
        else if (StepListGrid.SelectedItem is ManualStepQueueItem item)
            PopulateDebugEditor(item);

        UpdateSelectionSummary();
    }

    private void OnStepRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_sessionStarted)
        {
            CurrentExecStateText.Text = Loc.T("Manual.ClickStartBeforeSend");
            return;
        }
        if (!_isExecuting && StepListGrid.SelectedItems.Count > 0)
            OnSendStepClick(sender, new RoutedEventArgs());
    }

    private void AppendDisplayRows(IReadOnlyList<ManualDisplayRow> rows)
    {
        if (rows.Count == 0) return;
        var overflow = _displayRows.Count + rows.Count - MaxManualDisplayRows;
        if (overflow > 0)
        {
            var drop = Math.Min(_displayRows.Count, overflow + 500);
            for (var i = 0; i < drop; i++) _displayRows.RemoveAt(0);
        }
        foreach (var row in rows)
            _displayRows.Add(row);
        if (_displayRows.Count > 0)
            DisplayTableGrid.ScrollIntoView(_displayRows[^1]);
    }

    private void RecordStepResult(TestItemDefinition def, TestResult result, int cycleNo)
    {
        var rows = ManualDebugHelper.BuildDisplayRows(def, result, cycleNo).ToList();
        AppendDisplayRows(rows);
    }

    // ▶ Start：锁定所选脚本与工位，初始化单工位会话连接并解锁 Send >> / Debug Send >>
    private async void OnStartSemiAutoClick(object sender, RoutedEventArgs e) =>
        await RunPowerOperationAsync(StartManualSessionAsync);

    private async Task StartManualSessionAsync(CancellationToken ct)
    {
        if (_sessionStarted || _isExecuting) return;
        if (!_vm.HasDmcManualMode && _stepItems.Count == 0)
        {
            CurrentExecStateText.Text = Loc.T("Manual.LoadScriptFirst");
            return;
        }

        if (!_vm.CanDebugStation(CurrentStationIndex, out var blockReason))
        {
            CurrentExecStateText.Text = blockReason;
            return;
        }

        var stationIndex = CurrentStationIndex;
        SyncTargetStationSelection();
        CurrentTargetText.Text = TargetLabel;
        CurrentExecStateText.Text = Loc.F("Manual.Starting", TargetLabel);

        if (_vm.HasDmcManualMode)
        {
            var stateTouched = false;
            try
            {
                var readback = await _vm.ReadDmcManualPowerAsync(stationIndex, ct);
                UpdateDmcPower(readback);
                if (!readback.IsVerifiedOff)
                {
                    CurrentExecStateText.Text = Loc.T("Manual.BenchOutputLive");
                    return;
                }
                var (volts, limit) = _vm.GetDmcManualPowerSettings(stationIndex);
                _dmcCleanupPending = true;
                stateTouched = true;
                await _vm.SetDmcManualVoltageAsync(stationIndex, volts, ct);
                var power = await _vm.EnableDmcManualPowerAsync(stationIndex, volts, limit,
                    previous => _dmcRestoreCurrentAmps = previous, ct);
                UpdateDmcPower(power);
                ct.ThrowIfCancellationRequested();
                _sessionStarted = true;
                CurrentExecStateText.Text = Loc.F("Manual.StartedIt6726", TargetLabel);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (stateTouched)
                    UpdateDmcPower(null, ex.Message);
                var cleanup = _dmcCleanupPending ? await ResetManualPowerUiAsync(stationIndex, silent: true) : new ManualOpResult(true, "");
                await RefreshTelemetryAsync(silent: true);
                CurrentExecStateText.Text = cleanup.Success
                    ? Loc.F("Manual.StartFailed", ex.Message)
                    : Loc.F("Manual.StartFailedCleanup", ex.Message, cleanup.Message);
                _vm.LogManualWarning($"[Manual] DMC start failed: {ex.Message}");
            }
            catch (Exception ex)
            {
                if (stateTouched)
                    UpdateDmcPower(null, ex.Message);
                var isRollbackFailure = ex is not OperationCanceledException;
                if (isRollbackFailure)
                    _vm.LogManualWarning($"[Manual] DMC start canceled with rollback failure: {ex.Message}");
                if (_shutdownRequests > 0)
                {
                    if (isRollbackFailure)
                    {
                        _dmcPendingStartFailure = ex.Message;
                        CurrentExecStateText.Text = Loc.F("Manual.StartCanceledRollback", ex.Message);
                    }
                }
                else if (_dmcCleanupPending)
                {
                    using var cleanupTimeout = new CancellationTokenSource(DmcManualConfig.DefaultPowerRecoveryTimeout);
                    var cleanup = await ResetManualPowerUiAsync(stationIndex, silent: true, cleanupTimeout.Token);
                    var logMsg = isRollbackFailure
                        ? (cleanup.Success ? $"Start canceled; rollback failed: {ex.Message}" : $"Start canceled; rollback failed: {ex.Message}; {cleanup.Message}")
                        : (cleanup.Success ? "Start canceled (safely reset)" : $"Start canceled; {cleanup.Message}");
                    CurrentExecStateText.Text = isRollbackFailure
                        ? (cleanup.Success
                            ? Loc.F("Manual.StartCanceledRollback", ex.Message)
                            : Loc.F("Manual.StartCanceledRollbackCleanup", ex.Message, cleanup.Message))
                        : (cleanup.Success
                            ? Loc.T("Manual.StartCanceledReset")
                            : Loc.F("Manual.StartCanceledCleanup", cleanup.Message));
                    if (!cleanup.Success || isRollbackFailure)
                        _vm.LogManualWarning($"[Manual] {logMsg}");
                }
            }
            return;
        }

        try
        {
            var (pwrOk, anyOn, pwrMsg) = await ApplyConfiguredPowerAsync(stationIndex, ct);
            ct.ThrowIfCancellationRequested();
            if (!pwrOk)
            {
                var shutRes = await ResetManualPowerUiAsync(stationIndex, silent: true);
                CurrentExecStateText.Text = shutRes.Success
                    ? Loc.F("Manual.StartFailedReset", pwrMsg)
                    : Loc.F("Manual.StartFailedCleanup", pwrMsg, shutRes.Message);
                return;
            }

            var hub = _vm.ResolveManualHub(stationIndex);
            if (hub is { AgentConnected: false } && !_vm.IsDv &&
                _stepItems.Any(s => s.Type.Equals("agent", StringComparison.OrdinalIgnoreCase)))
            {
                var agentRes = await _vm.ManualConnectAgentResultAsync(stationIndex);
                ct.ThrowIfCancellationRequested();
                if (!agentRes.Success)
                {
                    var shutRes = await ResetManualPowerUiAsync(stationIndex, silent: true);
                    CurrentExecStateText.Text = shutRes.Success
                        ? Loc.F("Manual.StartFailedReset", agentRes.Message)
                        : Loc.F("Manual.StartFailedCleanup", agentRes.Message, shutRes.Message);
                    return;
                }
            }

            RebindHubSubscription();
            await RefreshTelemetryAsync(silent: false);

            ct.ThrowIfCancellationRequested();
            _sessionStarted = true;
            CurrentExecStateText.Text = anyOn
                ? Loc.F("Manual.StartedWithPower", TargetLabel, pwrMsg)
                : Loc.F("Manual.StartedPowerOff", TargetLabel);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _sessionStarted = false;
            var shutRes = await ResetManualPowerUiAsync(stationIndex, silent: true);
            CurrentExecStateText.Text = shutRes.Success
                ? Loc.F("Manual.StartFailedReset", ex.Message)
                : Loc.F("Manual.StartFailedCleanup", ex.Message, shutRes.Message);
        }
    }

    // Send >>：必须先 Start 开始才可点击；支持单步发送或 Ctrl+Click / Shift+Click 多选批量按序发送
    private async Task RunSendAsync(Func<Task> send)
    {
        if (_sendExecution is not null || _powerCts is not null || _shutdownRequests > 0 || _closing) return;
        var execution = send();
        _sendExecution = execution;
        try { await execution; }
        finally { _sendExecution = null; }
    }

    private async void OnSendStepClick(object sender, RoutedEventArgs e) =>
        await RunSendAsync(SendSelectedStepsAsync);

    private async Task SendSelectedStepsAsync()
    {
        if (!_sessionStarted)
        {
            CurrentExecStateText.Text = Loc.T("Manual.ClickStartBeforeSendBtn");
            return;
        }
        if (_isExecuting) return;

        var targets = GetSendTargets();
        if (targets.Count == 0)
        {
            CurrentExecStateText.Text = Loc.T("Manual.SelectItems");
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _execCts = cancellation;
        var ct = cancellation.Token;
        _isExecuting = true;
        UpdateControlStates();
        SyncTargetStationSelection();

        try
        {
            if (targets[0].Definition.IsFigKeyStep)
            {
                CurrentExecStateText.Text = Loc.F("Manual.RunningFigKey", TargetLabel, targets.Count);
                var byId = targets
                    .GroupBy(target => target.Id, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                var recorded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                void Record(TestResult result)
                {
                    if (!byId.TryGetValue(result.ItemId, out var target)) return;
                    target.StateText = result.Status.ToString().ToUpperInvariant();
                    RecordStepResult(target.Definition, result, ++_cycleCounter);
                    recorded.Add(result.ItemId);
                }
                Task AfterStep(TestItemDefinition step, TestResult result, CancellationToken token) => Dispatcher.InvokeAsync(() =>
                {
                    Record(result);
                }).Task;

                _figKeyExecution = _vm.DebugFigKeySelectionAsync(targets.Select(target => target.Definition).ToArray(),
                    CurrentStationIndex, AfterStep, ct);
                var completed = await _figKeyExecution;
                foreach (var result in completed)
                    if (byId.ContainsKey(result.ItemId) && !recorded.Contains(result.ItemId)) Record(result);
                var issue = completed.FirstOrDefault(result => result.Status is TestStatus.Error or TestStatus.Fail or TestStatus.Aborted);
                CurrentExecStateText.Text = ct.IsCancellationRequested
                    ? Loc.T("Manual.PausedPowerOn")
                    : issue is null ? Loc.F("Manual.FigKeyFinished", TargetLabel) : $"{issue.Name} · {issue.Status} · {issue.Message}";
                await RefreshTelemetryAsync(silent: true);
                return;
            }
            string? activeIoGroup = null;
            async Task CloseManualIoGroupAsync(CancellationToken cleanupCt)
            {
                if (activeIoGroup is null) return;
                activeIoGroup = null;
                if (!_vm.HasDmcManualMode || !_vm.HasDmcManualMapping(CurrentStationIndex)) return;
                var ops = DmcManualConfig.IdleSafeIoStates
                    .Where(op => _vm.HasDmcNamedRelay(CurrentStationIndex, op.Name))
                    .ToList();
                if (ops.Count > 0)
                    await _vm.OperateDmcNamedRelaysAsync(CurrentStationIndex, ops, cleanupCt);
            }
            try
            {
            for (var i = 0; i < targets.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var item = targets[i];
                if (activeIoGroup is not null && !string.Equals(activeIoGroup, item.Function, StringComparison.OrdinalIgnoreCase))
                    await CloseManualIoGroupAsync(ct);
                if (DmcManualConfig.IsIoRelayTestGroup(item.Function))
                    activeIoGroup = item.Function;
                if (CurrentStationIndex is int sleepStIdx &&
                    (item.Function.Equals("Sleep", StringComparison.OrdinalIgnoreCase) ||
                     item.Function.Equals("CurrentQ", StringComparison.OrdinalIgnoreCase)))
                    ScriptLabViewExecutor.SetStationSleepQuiet(sleepStIdx, true);
                if (LeftModeTabs.SelectedIndex == 0 && targets.Count == 1)
                {
                    StepListGrid.SelectedItem = item;
                    StepListGrid.ScrollIntoView(item);
                }

                PopulateDebugEditor(item);
                item.StateText = "RUNNING";
                CurrentExecStateText.Text = targets.Count == 1
                    ? Loc.F("Manual.Sending", TargetLabel, item.Id)
                    : Loc.F("Manual.BatchSend", i + 1, targets.Count, item.Id);

                _cycleCounter++;
                var res = await ExecuteManualStepAsync(item.Definition, ct);
                item.StateText = res.Status == TestStatus.Pass ? "PASS" : res.Status.ToString().ToUpperInvariant();
                RecordStepResult(item.Definition, res, _cycleCounter);
                await RefreshTelemetryAsync(silent: true);
                if (_canRelayCleanupFailed)
                {
                    CurrentExecStateText.Text = res.Message;
                    break;
                }
                if (ct.IsCancellationRequested)
                {
                    CurrentExecStateText.Text = Loc.T("Manual.PausedPowerOn");
                    break;
                }

                var hasMore = i < targets.Count - 1;
                if (!hasMore)
                {
                    CurrentExecStateText.Text = targets.Count == 1
                        ? Loc.F("Manual.Sent", item.Id, res.Status)
                        : Loc.F("Manual.BatchDone", targets.Count);
                    break;
                }

                await Task.Delay(120, ct);
            }
            }
            finally
            {
                if (targets.Count > 1 && activeIoGroup is not null)
                {
                    try { await CloseManualIoGroupAsync(CancellationToken.None); }
                    catch { /* 收尾关闭 IO 继电器异常不掩盖主流程 */ }
                }
            }
        }
        catch (OperationCanceledException)
        {
            CurrentExecStateText.Text = Loc.T("Manual.PausedPowerOn");
        }
        catch (Exception ex)
        {
            CurrentExecStateText.Text = Loc.F("Manual.SendFailed", ex.Message);
        }
        finally
        {
            if (ct.IsCancellationRequested && _activeCanRelay is not null)
            {
                try { await CloseManualCanRouteAsync(CurrentStationIndex); }
                catch (Exception ex) { CurrentExecStateText.Text = ex.Message; }
            }
            _execCts = null;
            _figKeyExecution = null;
            _isExecuting = false;
            UpdateControlStates();
        }
    }

    private void OnPauseResumeClick(object sender, RoutedEventArgs e)
    {
        if (!_sessionStarted || !_isExecuting) return;
        CurrentExecStateText.Text = Loc.T("Manual.Interrupting");
        CancelActiveExecution();
    }

    private async void OnStopSemiAutoClick(object sender, RoutedEventArgs e)
    {
        if (_shutdownRequests > 0 || _closing) return;
        if (_vm.HasDmcManualMode && _vm.HasDmcManualMapping(CurrentStationIndex))
            RequestDmcStop();
        _sessionStarted = false;
        CurrentExecStateText.Text = Loc.T("Manual.Stopping");
        try
        {
            var shutRes = await ShutdownManualPowerUiAsync(silent: false);
            CurrentExecStateText.Text = shutRes.Success
                ? (_vm.HasDmcManualMode ? shutRes.Message : Loc.T("Manual.StoppedReady"))
                : Loc.F("Manual.StoppedBut", shutRes.Message);
        }
        catch (Exception ex)
        {
            CurrentExecStateText.Text = Loc.F("Manual.StopCleanupError", ex.Message);
        }
        finally
        {
            UpdateControlStates();
        }
    }

    private void RequestDmcStop()
    {
        _dmcExplicitStop = true;
        _dmcCleanupPending = true;
        _dmcRelayCleanupPending = true;
        _sessionStarted = false;
    }

    // Bottom-left Debug Send >>: gated by Start state, sends Type / Step No. / Command to selected station
    private async void OnDebugSendClick(object sender, RoutedEventArgs e) =>
        await RunSendAsync(DebugSendAsync);

    private async Task DebugSendAsync()
    {
        if (!_sessionStarted)
        {
            CurrentExecStateText.Text = Loc.T("Manual.ClickStartBeforeDebug");
            return;
        }
        if (_isExecuting) return;

        var type = DebugTypeBox.Text.Trim();
        var stepNo = string.IsNullOrWhiteSpace(DebugStepNoBox.Text) ? "DebugCmd" : DebugStepNoBox.Text.Trim();
        var cmd = DebugCommandBox.Text.Trim();

        using var cancellation = new CancellationTokenSource();
        _execCts = cancellation;
        _isExecuting = true;
        UpdateControlStates();
        SyncTargetStationSelection();
        CurrentFunctionText.Text = string.IsNullOrWhiteSpace(type) ? Loc.T("Common.Debug") : type;
        CurrentStepText.Text = stepNo;
        CurrentExecStateText.Text = Loc.F("Manual.DebugSendStatus", TargetLabel, cmd);

        try
        {
            if (_vm.HasDmcManualMode && type.Equals("Power", StringComparison.OrdinalIgnoreCase))
            {
                await DebugDmcPowerAsync(DebugStepNoBox.Text.Trim(), cancellation.Token);
            }
            else if (StepListGrid.SelectedItem is ManualStepQueueItem forwardedCan &&
                forwardedCan.Definition.Params.GetString("legacy_can_forward_relay").Length > 0 &&
                string.Equals(stepNo, forwardedCan.StepNo, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(type, forwardedCan.Type, StringComparison.OrdinalIgnoreCase))
            {
                var edited = forwardedCan.Definition.Clone();
                edited.Params["message"] = cmd;
                var result = await ExecuteManualStepAsync(edited, cancellation.Token);
                RecordStepResult(edited, result, ++_cycleCounter);
                CurrentExecStateText.Text = Loc.F("Manual.DebugResult", edited.Id, result.Status);
            }
            else if (!string.IsNullOrWhiteSpace(cmd) &&
                (CanMessage.LooksLike(cmd) || type.Contains("UDS", StringComparison.OrdinalIgnoreCase) || type.Contains("CAN", StringComparison.OrdinalIgnoreCase)))
            {
                var outcome = await ManualDebugHelper.SendDirectPayloadAsync(
                    _vm, CurrentStationIndex, cmd, SelectedCanChannel(), SelectedCanKind(), 0);
                AppendCanMonitorText(outcome.MonitorLine + outcome.DisplaySummary + "\r\n");

                AppendDisplayRows([new ManualDisplayRow
                {
                    Function = string.IsNullOrWhiteSpace(type) ? "Debug" : type,
                    StepNo = stepNo,
                    Command = cmd,
                    Response = DebugResponseBox.Text.Trim(),
                    Data = outcome.Ok ? "OK" : outcome.DisplaySummary.Split('\n')[0].Trim(),
                    Result = outcome.Ok ? "Pass" : "Fail"
                }]);
                CurrentExecStateText.Text = outcome.Ok ? Loc.T("Manual.DebugPass") : Loc.T("Manual.DebugFail");
            }
            else if (StepListGrid.SelectedItem is ManualStepQueueItem sel)
            {
                _cycleCounter++;
                var res = await ExecuteManualStepAsync(sel.Definition, cancellation.Token);
                RecordStepResult(sel.Definition, res, _cycleCounter);
                CurrentExecStateText.Text = Loc.F("Manual.DebugResult", sel.Id, res.Status);
            }
            else
            {
                CurrentExecStateText.Text = Loc.T("Manual.EnterCommand");
            }

            await RefreshTelemetryAsync(silent: true);
        }
        catch (OperationCanceledException)
        {
            CurrentExecStateText.Text = Loc.T("Manual.DebugPaused");
        }
        catch (Exception ex)
        {
            CurrentExecStateText.Text = Loc.F("Manual.DebugSendFailed", ex.Message);
        }
        finally
        {
            if (cancellation.IsCancellationRequested && _activeCanRelay is not null)
            {
                try { await CloseManualCanRouteAsync(CurrentStationIndex); }
                catch (Exception ex) { CurrentExecStateText.Text = ex.Message; }
            }
            _execCts = null;
            _isExecuting = false;
            UpdateControlStates();
        }
    }

    private async Task DebugDmcPowerAsync(string voltageText, CancellationToken ct)
    {
        string sent = "";
        string response = "";
        string data;
        string result;
        try
        {
            if (!_dmcRestoreCurrentAmps.HasValue)
                throw new InvalidOperationException("Start a Manual power session before adjusting the output voltage.");
            var volts = ScriptLabViewExecutor.ParsePowerVoltage(voltageText);
            var status = await _vm.SetActiveDmcManualVoltageAsync(CurrentStationIndex, volts, ct);
            UpdateDmcPower(status);
            sent = FormattableString.Invariant($"VOLT {status.SetpointVolts:0.##}");
            response = status.SetpointVolts.ToString("0.00", CultureInfo.InvariantCulture);
            data = status.MeasuredVolts.ToString("0.00", CultureInfo.InvariantCulture);
            result = "Pass";
            CurrentExecStateText.Text = Loc.F("Manual.PowerSetpoint", status.SetpointVolts, status.MeasuredVolts);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            data = ex.Message;
            result = "Error";
            CurrentExecStateText.Text = Loc.F("Manual.PowerDebugFailed", ex.Message);
        }

        AppendDisplayRows([new ManualDisplayRow
        {
            CyclesNo = (++_cycleCounter).ToString(CultureInfo.InvariantCulture),
            Function = "Power",
            StepNo = voltageText,
            Command = sent,
            Response = response,
            Data = data,
            Unit = "V",
            Result = result
        }]);
    }

    private void OnClearDataGrid(object sender, RoutedEventArgs e)
    {
        _displayRows.Clear();
        _cycleCounter = 0;
        CurrentExecStateText.Text = Loc.T("Manual.ResultsCleared");
    }

    private void OnSaveDisplayCsv(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = ManualDebugHelper.SaveDisplayCsv(this, _displayRows);
            if (path is not null)
                CurrentExecStateText.Text = Loc.F("Manual.SavedCsv", Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            CurrentExecStateText.Text = Loc.F("Manual.SaveCsvFailed", ex.Message);
            MessageBox.Show(this, Loc.F("Manual.SaveCsvDialog", ex.Message), Loc.T("Manual.Title"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ==================== Relay & CAN/UDS Auxiliary Tab Handlers ====================

    private async void OnPowerNominalClick(object sender, RoutedEventArgs e) =>
        await RunPowerOperationAsync(async ct =>
        {
            var prevAcc = RelayAccCheck.IsChecked == true;
            var prevIg1 = Ig1Toggle.IsChecked == true;
            var prevVbat = VbatToggle.IsChecked == true;
            VoltageInputBox.Text = "13.8";
            SetToggleUi(Ig1Toggle, true, updateContent: true);
            SetToggleUi(VbatToggle, true, updateContent: true);
            SetToggleUi(RelayAccCheck, true);
            if (!_sessionStarted)
            {
                CurrentExecStateText.Text = Loc.T("Manual.PresetPowerN");
                return;
            }
            try
            {
                var (ok, _, pwrMsg) = await ApplyConfiguredPowerAsync(CurrentStationIndex, ct, prevAcc, prevIg1, prevVbat);
                CurrentExecStateText.Text = ok ? pwrMsg : Loc.F("Manual.PowerNFailed", pwrMsg);
                await RefreshTelemetryAsync(silent: false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                SetToggleUi(Ig1Toggle, prevIg1, updateContent: true);
                SetToggleUi(VbatToggle, prevVbat, updateContent: true);
                SetToggleUi(RelayAccCheck, prevAcc);
                CurrentExecStateText.Text = Loc.F("Manual.PowerNError", ex.Message);
            }
        });

    private async void OnPowerQuiescentClick(object sender, RoutedEventArgs e) =>
        await RunPowerOperationAsync(async ct =>
        {
            var prevAcc = RelayAccCheck.IsChecked == true;
            var prevIg1 = Ig1Toggle.IsChecked == true;
            var prevVbat = VbatToggle.IsChecked == true;
            VoltageInputBox.Text = "12.0";
            SetToggleUi(Ig1Toggle, false, updateContent: true);
            SetToggleUi(VbatToggle, true, updateContent: true);
            SetToggleUi(RelayAccCheck, false);
            if (!_sessionStarted)
            {
                CurrentExecStateText.Text = Loc.T("Manual.PresetPowerQ");
                return;
            }
            try
            {
                var (ok, _, pwrMsg) = await ApplyConfiguredPowerAsync(CurrentStationIndex, ct, prevAcc, prevIg1, prevVbat);
                CurrentExecStateText.Text = ok ? pwrMsg : Loc.F("Manual.PowerQFailed", pwrMsg);
                await RefreshTelemetryAsync(silent: false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                SetToggleUi(Ig1Toggle, prevIg1, updateContent: true);
                SetToggleUi(VbatToggle, prevVbat, updateContent: true);
                SetToggleUi(RelayAccCheck, prevAcc);
                CurrentExecStateText.Text = Loc.F("Manual.PowerQError", ex.Message);
            }
        });

    private async void OnPowerAllOffClick(object sender, RoutedEventArgs e)
    {
        if (_vm.HasDmcManualMode)
        {
            if (_vm.HasDmcManualMapping(CurrentStationIndex)) OnStopSemiAutoClick(sender, e);
            return;
        }
        try
        {
            var shutRes = await ShutdownManualPowerUiAsync(silent: false);
            CurrentExecStateText.Text = shutRes.Message;
        }
        catch (Exception ex)
        {
            CurrentExecStateText.Text = Loc.F("Manual.AllPowerOffError", ex.Message);
        }
    }

    private async void OnWakeKeepAliveClick(object sender, RoutedEventArgs e)
    {
        var idx = CurrentStationIndex;
        try
        {
            if (_subscribedHub is not { EcuConnected: true })
            {
                var ecuRes = await _vm.ManualConnectEcuResultAsync(idx);
                RebindHubSubscription();
                if (!ecuRes.Success)
                {
                    SetToggleUi(TesterPresentToggle, false);
                    TesterPresentToggle.Content = Loc.T("Manual.TesterPresentOff");
                    CurrentExecStateText.Text = ecuRes.Message;
                    return;
                }
            }
            var canMsg = await _vm.ManualSendCanAsync(1, "0x501", "01 00 00 00 00 00 00 00", CanFrameKind.Can, 0, idx);
            if (canMsg.StartsWith("CAN transmit failed") || canMsg.StartsWith("Test is running") || canMsg.StartsWith("Device connection is not ready"))
            {
                CurrentExecStateText.Text = canMsg;
                return;
            }
            CurrentExecStateText.Text = await _vm.ManualSetTesterPresentAsync(true, idx);
            SetToggleUi(TesterPresentToggle, _subscribedHub?.EcuConnected == true);
            TesterPresentToggle.Content = TesterPresentToggle.IsChecked == true ? Loc.T("Manual.TesterPresentOn") : Loc.T("Manual.TesterPresentOff");
            await RefreshTelemetryAsync(silent: true);
        }
        catch (Exception ex)
        {
            SetToggleUi(TesterPresentToggle, false);
            TesterPresentToggle.Content = Loc.T("Manual.TesterPresentOff");
            CurrentExecStateText.Text = Loc.F("Manual.WakeFailed", ex.Message);
        }
    }

    private async void OnRelayToggled(object sender, RoutedEventArgs e) =>
        await RunPowerOperationAsync(async ct =>
        {
            if (_updatingPowerUi || sender is not ToggleButton tb) return;
            var tag = tb.Tag?.ToString() ?? "";
            var wantOn = tb.IsChecked == true;
            if (!_sessionStarted)
            {
                if (string.Equals(tag, "ACC", StringComparison.OrdinalIgnoreCase))
                {
                    CurrentExecStateText.Text = Loc.F("Manual.PresetAcc", OnOff(wantOn));
                    return;
                }
                SetToggleUi(tb, !wantOn);
                CurrentExecStateText.Text = Loc.T("Manual.ClickStartBeforeRelay");
                return;
            }
            try
            {
                var res = await _vm.ManualSetRelayResultAsync(tag, wantOn, ct);
                if (!res.Success)
                    SetToggleUi(tb, !wantOn);
                CurrentExecStateText.Text = res.Message;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                SetToggleUi(tb, !wantOn);
                CurrentExecStateText.Text = Loc.F("Manual.RelayError", tag, ex.Message);
            }
        });

    private async void OnAllRelaysOff(object sender, RoutedEventArgs e) =>
        await RunPowerOperationAsync(async ct =>
        {
            if (!_sessionStarted)
            {
                _updatingPowerUi = true;
                try
                {
                    foreach (var child in RelayMatrixGrid.Children)
                        if (child is ToggleButton tb) tb.IsChecked = false;
                }
                finally
                {
                    _updatingPowerUi = false;
                }
                return;
            }
            try
            {
                var res = await _vm.ManualSetRelayResultAsync("ALL", false, ct);
                if (res.Success)
                {
                    _updatingPowerUi = true;
                    try
                    {
                        foreach (var child in RelayMatrixGrid.Children)
                            if (child is ToggleButton tb) tb.IsChecked = false;
                    }
                    finally
                    {
                        _updatingPowerUi = false;
                    }
                }
                CurrentExecStateText.Text = res.Message;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                CurrentExecStateText.Text = Loc.F("Manual.AllRelaysFailed", ex.Message);
            }
        });

    private void OnQuickPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QuickPresetCombo.SelectedItem is QuickProtocolPreset preset)
            DirectHexBox.Text = preset.Payload;
    }

    private int SelectedCanChannel() =>
        CanChannelCombo.SelectedItem is ComboBoxItem cbi && int.TryParse(cbi.Tag?.ToString(), out var ch) ? ch : 1;

    private CanFrameKind SelectedCanKind() =>
        CanKindCombo.SelectedItem is ComboBoxItem cbi && Enum.TryParse<CanFrameKind>(cbi.Tag?.ToString(), out var k)
            ? k
            : CanFrameKind.Can;

    private async void OnDirectSendClick(object sender, RoutedEventArgs e)
    {
        try
        {
            ManualDebugHelper.TryParsePositiveInt(CanPeriodBox.Text, 0, 0, 60000, out var periodMs);
            var outcome = await ManualDebugHelper.SendDirectPayloadAsync(
                _vm, CurrentStationIndex, DirectHexBox.Text, SelectedCanChannel(), SelectedCanKind(), periodMs);
            AppendCanMonitorText(outcome.MonitorLine + outcome.DisplaySummary + "\r\n");
        }
        catch (Exception ex)
        {
            CurrentExecStateText.Text = Loc.F("Manual.DirectSendFailed", ex.Message);
        }
    }

    private async void OnToggleTesterPresent(object sender, RoutedEventArgs e)
    {
        try
        {
            var msg = await _vm.ManualSetTesterPresentAsync(TesterPresentToggle.IsChecked == true, CurrentStationIndex);
            if (_subscribedHub is not { EcuConnected: true })
                SetToggleUi(TesterPresentToggle, false);
            TesterPresentToggle.Content = TesterPresentToggle.IsChecked == true ? Loc.T("Manual.TesterPresentOn") : Loc.T("Manual.TesterPresentOff");
            CurrentExecStateText.Text = msg;
        }
        catch (Exception ex)
        {
            SetToggleUi(TesterPresentToggle, false);
            TesterPresentToggle.Content = Loc.T("Manual.TesterPresentOff");
            CurrentExecStateText.Text = Loc.F("Manual.TesterPresentFailed", ex.Message);
        }
    }

    private void OnStopCanCyclic(object sender, RoutedEventArgs e) =>
        CurrentExecStateText.Text = _vm.ManualStopCanCyclic(0, CurrentStationIndex);

    private async void OnCloseCan(object sender, RoutedEventArgs e)
    {
        var btn = sender as Button;
        if (btn is not null) btn.IsEnabled = false;
        try
        {
            var closed = await _vm.DebugCloseCanAsync(CurrentStationIndex);
            CurrentExecStateText.Text = Loc.F("Manual.ClosedCan", closed);
        }
        catch (Exception ex)
        {
            CurrentExecStateText.Text = Loc.F("Manual.CloseCanFailed", ex.Message);
        }
        finally
        {
            if (btn is not null) btn.IsEnabled = true;
        }
    }

    // ==================== Automated Smoke Demo Helper ====================

    internal Task ExerciseDemoAsync(int tabIndex)
    {
        if (_stepItems.Count == 0)
            OnReloadSequenceClick(this, new RoutedEventArgs());

        LeftModeTabs.SelectedIndex = Math.Clamp(tabIndex, 0, Math.Max(0, LeftModeTabs.Items.Count - 1));
        SetToggleUi(Ig1Toggle, true, updateContent: true);
        SetToggleUi(VbatToggle, true, updateContent: true);
        RebindHubSubscription();

        _sessionStarted = true;
        UpdateControlStates();
        if (_stepItems.Count > 2)
        {
            StepListGrid.SelectedItems.Clear();
            StepListGrid.SelectedItems.Add(_stepItems[1]);
            StepListGrid.SelectedItems.Add(_stepItems[2]);
            PopulateDebugEditor(_stepItems[1]);
            UpdateSelectionSummary();
        }
        CurrentExecStateText.Text = Loc.F("Manual.StartedReady", TargetLabel);
        return Task.CompletedTask;
    }
}
