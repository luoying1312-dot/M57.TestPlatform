using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using M57.App.ViewModels;
using M57.Core.Comm.Instruments;
using M57.Core.Models;
using M57.Core.Reports;
using Microsoft.Win32;

namespace M57.App.Views;

/// <summary>1:1 复刻 LabVIEW TestMethod/Config.vi：Test Script / System Settings / CAN_UDS Settings / FM/AM/Cell 四页签配置。</summary>
public partial class UtsConfigWindow : Window
{
    private readonly MainViewModel _vm;

    public UtsConfigWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        _vm.Project.EnsureStations();
        _vm.Project.Uts.EnsureStationBts();
        ScpiSessions.RegisterNiMaxAliases(_vm.Project.Uts.NiMaxInstruments);

        if (_vm.HasLoadedScript && string.IsNullOrWhiteSpace(_vm.Project.Uts.TestCaseName) && !string.IsNullOrWhiteSpace(_vm.EditableScriptPath))
            _vm.Project.Uts.TestCaseName = Path.GetFileNameWithoutExtension(_vm.EditableScriptPath);

        DataContext = _vm;

        RefreshFileBoxes();
        SyncAllGroupsCheckbox();
        SyncAllPowerStepsCheckbox();
        LoadDiagToUi();
        PopulateDiscoveredVisaCombo();
        UpdateBindingStatusBadge();
        UpdateConfigStatusBanner();
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        Closed += (_, _) => _vm.PropertyChanged -= OnViewModelPropertyChanged;
    }

    private void UpdateConfigStatusBanner()
    {
        var seqPath = _vm.EditableScriptPath;
        if (_vm.HasLoadedScript)
            ConfigStatusText.Text = $"Sequence: {Path.GetFileName(seqPath)} ({_vm.FunctionGroups.Count} groups)";
        else if (!string.IsNullOrWhiteSpace(seqPath))
            ConfigStatusText.Text = $"Sequence not loaded · click 🔄 Refresh to load: {Path.GetFileName(seqPath)}";
        else
            ConfigStatusText.Text = "No test sequence loaded";
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedProfile))
        {
            RefreshFileBoxes();
            LoadDiagToUi();
        }
        else if (e.PropertyName is nameof(MainViewModel.ScriptName) or nameof(MainViewModel.EditableScriptPath) or nameof(MainViewModel.HasLoadedScript))
        {
            RefreshFileBoxes();
            SyncAllGroupsCheckbox();
            SyncAllPowerStepsCheckbox();
            TestCaseBox.Text = _vm.Project.Uts.TestCaseName;
            GroupsGrid.Items.Refresh();
            PowerStepGrid.Items.Refresh();
            SequenceGrid.Items.Refresh();
            UpdateConfigStatusBanner();
        }
        else if (e.PropertyName is nameof(MainViewModel.HasCycle) or nameof(MainViewModel.CycleName))
        {
            RefreshFileBoxes();
            SyncAllPowerStepsCheckbox();
            PowerStepGrid.Items.Refresh();
        }
    }

    private void RefreshFileBoxes()
    {
        var profileId = _vm.SelectedProfile?.Id ?? _vm.Project.ProductId;
        DutConfigPathBox.Text = Path.Combine(AppContext.BaseDirectory, "profiles", $"{profileId}.profile.json");
        SequencePathBox.Text = _vm.EditableScriptPath;
        PowerScriptPathBox.Text = _vm.Project.CycleScriptPath;
        TestConfigPathBox.Text = _vm.Project.Uts.SelectedTestConfigPath;
        CycleScriptBox.Text = _vm.Project.CycleScriptPath;
    }

    private void SyncAllGroupsCheckbox()
    {
        if (_vm.FunctionGroups.Count == 0)
        {
            ChkSelectAllGroups.IsChecked = false;
            return;
        }
        var allTrue = _vm.FunctionGroups.All(g => g.IsChecked == true);
        var allFalse = _vm.FunctionGroups.All(g => g.IsChecked == false);
        ChkSelectAllGroups.IsChecked = allTrue ? true : allFalse ? false : null;
    }

    private void SyncAllPowerStepsCheckbox()
    {
        if (_vm.PowerSteps.Count == 0)
        {
            ChkSelectAllPowerSteps.IsChecked = false;
            return;
        }
        var allTrue = _vm.PowerSteps.All(p => p.IsChecked);
        var allFalse = _vm.PowerSteps.All(p => !p.IsChecked);
        ChkSelectAllPowerSteps.IsChecked = allTrue ? true : allFalse ? false : null;
    }

    private void RefreshBindings()
    {
        DataContext = null;
        DataContext = _vm;
        RefreshFileBoxes();
        SyncAllGroupsCheckbox();
        SyncAllPowerStepsCheckbox();
        LoadDiagToUi();
        UpdateBindingStatusBadge();
    }

    private void LoadDiagToUi()
    {
        var d = _vm.SelectedProfile?.Diag;
        if (d is null) return;

        var wantDoCan = string.Equals(d.Transport, "DoCAN", StringComparison.OrdinalIgnoreCase);
        TransportCombo.SelectedIndex = wantDoCan ? 1 : 0;

        DiagEcuIpBox.Text = d.EcuIp;
        DiagPortBox.Text = d.Port.ToString();
        DoipVerBox.Text = FormatHex(d.DoIpVersion, 2);
        VlanIdBox.Text = d.VlanId.ToString();
        DoipSourceBox.Text = FormatHex(d.TesterAddress, 4);
        DoipTargetBox.Text = FormatHex(d.EcuAddress, 4);
        DoipFuncBox.Text = FormatHex(d.FunctionalAddress, 4);
        SeedSubFuncBox.Text = FormatHex(d.SecuritySeedSubFunction, 2);
        BootTimeoutBox.Text = d.BootTimeoutSec.ToString();

        CanReqIdBox.Text = FormatHex(d.CanRequestId, 3);
        CanResIdBox.Text = FormatHex(d.CanResponseId, 3);
        CanFuncIdBox.Text = FormatHex(d.CanFunctionalId, 3);
        P2ClientBox.Text = d.P2ClientMs.ToString();
        P2StarBox.Text = d.P2StarClientMs.ToString();
        StMinBox.Text = d.StMinMs.ToString();
        TpIntervalBox.Text = d.TesterPresentIntervalMs.ToString();
        DtcMaskBox.Text = FormatHex(d.DtcStatusMask, 2);
        FaultRoutineBox.Text = FormatHex(d.FaultRoutineId, 4);
        CanBitrateBox.Text = d.CanBitrate.ToString();
        CanDataBitrateBox.Text = d.CanDataBitrate.ToString();
    }

    private bool TrySyncDiagFromUi(out string error)
    {
        error = "";
        var profile = _vm.SelectedProfile;
        var d = profile?.Diag;
        if (profile is null || d is null) return true;

        try
        {
            var transport = (TransportCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "DoIP";
            var ecuIp = string.IsNullOrWhiteSpace(DiagEcuIpBox.Text) ? d.EcuIp : DiagEcuIpBox.Text.Trim();
            var port = ParseInt(DiagPortBox.Text, "ECU Port", 1, 65535);
            var doipVersion = ParseHexRange(DoipVerBox.Text, "DoIP Version", 0, 0xFF);
            var vlanId = ParseInt(VlanIdBox.Text, "VLAN ID", 0, 4094);
            var testerAddress = ParseHexRange(DoipSourceBox.Text, "Tester Address", 0, 0xFFFF);
            var ecuAddress = ParseHexRange(DoipTargetBox.Text, "ECU Address", 0, 0xFFFF);
            var functionalAddress = ParseHexRange(DoipFuncBox.Text, "Functional Address", 0, 0xFFFF);
            var seedSubFunction = ParseHexRange(SeedSubFuncBox.Text, "Security Seed SubFunction", 0, 0xFF);
            var bootTimeoutSec = ParseInt(BootTimeoutBox.Text, "BootTimeoutSec", 1, 3600);

            var canRequestId = ParseHexRange(CanReqIdBox.Text, "CAN Request ID", 0, 0x1FFFFFFF);
            var canResponseId = ParseHexRange(CanResIdBox.Text, "CAN Response ID", 0, 0x1FFFFFFF);
            var canFunctionalId = ParseHexRange(CanFuncIdBox.Text, "CAN Functional ID", 0, 0x1FFFFFFF);
            var p2ClientMs = ParseInt(P2ClientBox.Text, "P2ClientMs", 50, 60000);
            var p2StarClientMs = ParseInt(P2StarBox.Text, "P2*ClientMs", 100, 120000);
            var stMinMs = ParseInt(StMinBox.Text, "STminMs", 0, 255);
            var tpIntervalMs = ParseInt(TpIntervalBox.Text, "3E Interval", 100, 60000);
            var dtcMask = ParseHexRange(DtcMaskBox.Text, "DTC Status Mask", 0, 0xFF);
            var faultRoutineId = ParseHexRange(FaultRoutineBox.Text, "Fault Routine ID", 0, 0xFFFF);
            var canBitrate = ParseInt(CanBitrateBox.Text, "CAN Arb Bitrate", 10000, 1000000);
            var canDataBitrate = ParseInt(CanDataBitrateBox.Text, "CAN Data Bitrate", 50000, 8000000);

            var updated = d.Clone();
            updated.Transport = transport;
            updated.EcuIp = ecuIp;
            updated.Port = port;
            updated.DoIpVersion = doipVersion;
            updated.VlanId = vlanId;
            updated.TesterAddress = testerAddress;
            updated.EcuAddress = ecuAddress;
            updated.FunctionalAddress = functionalAddress;
            updated.SecuritySeedSubFunction = seedSubFunction;
            updated.BootTimeoutSec = bootTimeoutSec;
            updated.CanRequestId = canRequestId;
            updated.CanResponseId = canResponseId;
            updated.CanFunctionalId = canFunctionalId;
            updated.P2ClientMs = p2ClientMs;
            updated.P2StarClientMs = p2StarClientMs;
            updated.StMinMs = stMinMs;
            updated.TesterPresentIntervalMs = tpIntervalMs;
            updated.DtcStatusMask = dtcMask;
            updated.FaultRoutineId = faultRoutineId;
            updated.CanBitrate = canBitrate;
            updated.CanDataBitrate = canDataBitrate;

            _vm.SaveProjectDiagOverride(profile, updated);
            _vm.Project.Uts.EnsureStationBts();
            SyncUtsMirrors();
            _vm.MarkProjectDirty();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private void SyncUtsMirrors()
    {
        var uts = _vm.Project.Uts;
        uts.EnsureStationBts();
        uts.SyncMirrorsFromNiMax();
        ScpiSessions.RegisterNiMaxAliases(uts.NiMaxInstruments);
        _vm.CurrentBench.ApplyUtsStationBindings(uts, _vm.Project.Stations, overwriteCanChannels: true);
        uts.FmSourceMode = uts.FmExternalSource ? 1 : 0;
        uts.FmWaveMode = uts.FmSquareWave ? 1 : 0;

        if (uts.UdsChannels.Count > 0)
        {
            var ch0 = uts.UdsChannels[0];
            uts.TimeoutFcBsMs = ch0.TimeoutFcBs;
            uts.TimeoutCfCrMs = ch0.TimeoutCfCr;
            uts.BlockSize = ch0.BlockSize;
            uts.MaxRspPendingCount = ch0.MaxRspPendingCount;
            uts.TesterPresentSubFunc = ch0.TesterPresentSubFunc;
            uts.FillSize = ch0.FillSize;
            uts.FillByte = ch0.FillByte;
            uts.SaveCanLog = ch0.LogEnabled;
            uts.CanLogDir = ch0.LogDir;
            uts.CanLogBaseName = ch0.LogBaseName;
            uts.CanLogMaxSizeMb = ch0.LogMaxSizeMb;
        }
    }

    private static string FormatHex(int value, int minDigits) =>
        "0x" + value.ToString($"X{minDigits}");

    private static int ParseInt(string text, string field, int min, int max)
    {
        if (!int.TryParse(text.Trim(), out var v) || v < min || v > max)
            throw new FormatException($"{field} must be an integer between {min} and {max} (got: '{text}')");
        return v;
    }

    private static int ParseHexRange(string text, string field, int min, int max)
    {
        int v;
        try { v = HexIntConverter.ParseHex(text); }
        catch (Exception) { throw new FormatException($"{field} must be a valid hex or integer value (got: '{text}')"); }
        if (v < min || v > max)
            throw new FormatException($"{field} is out of range 0x{min:X}..0x{max:X} (got: '{text}')");
        return v;
    }

    private void OnGroupsGridMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (GroupsGrid.SelectedItem is TestNodeViewModel grp &&
            GroupsGrid.CurrentColumn?.DisplayIndex == 2)
        {
            grp.IsChecked = grp.IsChecked != true;
            SyncAllGroupsCheckbox();
            SequenceGrid.Items.Refresh();
        }
    }

    private void OnToggleAllGroups(object sender, RoutedEventArgs e)
    {
        if (ChkSelectAllGroups.IsChecked == true)
            _vm.CheckAllCommand.Execute(null);
        else
            _vm.UncheckAllCommand.Execute(null);

        GroupsGrid.Items.Refresh();
        SequenceGrid.Items.Refresh();
        SyncAllGroupsCheckbox();
    }

    private void OnPowerStepGridMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (PowerStepGrid.SelectedItem is PowerStepRow step &&
            PowerStepGrid.CurrentColumn?.DisplayIndex == 5)
        {
            step.IsChecked = !step.IsChecked;
            SyncAllPowerStepsCheckbox();
            PowerStepGrid.Items.Refresh();
        }
    }

    private void OnToggleAllPowerSteps(object sender, RoutedEventArgs e)
    {
        var checkAll = ChkSelectAllPowerSteps.IsChecked == true;
        foreach (var step in _vm.PowerSteps)
            step.IsChecked = checkAll;
        PowerStepGrid.Items.Refresh();
        SyncAllPowerStepsCheckbox();
    }

    private async void OnBrowseSequence(object sender, RoutedEventArgs e)
    {
        var current = _vm.EditableScriptPath;
        var initialDir = !string.IsNullOrWhiteSpace(current) && Directory.Exists(Path.GetDirectoryName(current))
            ? Path.GetDirectoryName(current)
            : (Directory.Exists(_vm.TestSequenceDir) ? _vm.TestSequenceDir : AppContext.BaseDirectory);
        var dlg = new OpenFileDialog
        {
            Title = "Select Test Sequence File",
            Filter = "Test Sequence (*.xlsx;*.xlsm;*.json)|*.xlsx;*.xlsm;*.json|All Files (*.*)|*.*",
            InitialDirectory = initialDir
        };
        if (dlg.ShowDialog(this) != true) return;
        await SafeSelectPendingSequencePathAsync(dlg.FileName);
    }

    private void OnQuickPickSequence(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        ShowPresetFileMenu(anchor, _vm.GetPresetSequenceFiles(), _vm.EditableScriptPath,
            path => _ = SafeSelectPendingSequencePathAsync(path), emptyText: "No scripts found in scripts\\Test Sequence",
            extraItem: ("Browse other files...", () => OnBrowseSequence(sender, e)));
    }

    private async Task SafeSelectPendingSequencePathAsync(string path)
    {
        try
        {
            await SelectPendingSequencePathAsync(path);
        }
        catch (Exception ex)
        {
            ConfigStatusText.Text = "Failed to switch pending sequence: " + ex.Message;
            MessageBox.Show(this, $"Failed to switch test sequence:\n{ex.Message}", "Test Sequence", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task SelectPendingSequencePathAsync(string path)
    {
        if (_vm.HasLoadedScript)
            await _vm.ClearLoadedScriptAsync(path);
        else
            _vm.SetPendingScriptPath(path);

        RefreshFileBoxes();
        SyncAllGroupsCheckbox();
        TestCaseBox.Text = _vm.Project.Uts.TestCaseName;
        GroupsGrid.Items.Refresh();
        SequenceGrid.Items.Refresh();
        ConfigStatusText.Text = $"Selected pending sequence: {Path.GetFileName(path)} — click 🔄 Refresh to load";
    }

    private async void OnReloadSequence(object sender, RoutedEventArgs e)
    {
        var btn = sender as Button;
        if (btn is not null) btn.IsEnabled = false;
        try
        {
            var seqPath = !string.IsNullOrWhiteSpace(SequencePathBox.Text) && File.Exists(SequencePathBox.Text)
                ? SequencePathBox.Text
                : _vm.EditableScriptPath;
            var pwrPath = !string.IsNullOrWhiteSpace(PowerScriptPathBox.Text)
                ? PowerScriptPathBox.Text.Trim()
                : _vm.Project.CycleScriptPath;

            var hasSeq = !string.IsNullOrWhiteSpace(seqPath) && File.Exists(seqPath);
            var hasPwrPath = !string.IsNullOrWhiteSpace(pwrPath);
            if (!hasSeq && !hasPwrPath)
            {
                ConfigStatusText.Text = "No sequence or power script file found to refresh";
                return;
            }

            if (hasSeq)
            {
                if (!await _vm.LoadScriptAsync(seqPath, remember: true))
                {
                    var reason = string.IsNullOrWhiteSpace(_vm.LastScriptError) ? "See main window log." : _vm.LastScriptError;
                    ConfigStatusText.Text = $"Sequence refresh failed: {Path.GetFileName(seqPath)}";
                    MessageBox.Show(this, $"Failed to refresh test sequence:\n{Path.GetFileName(seqPath)}\n\n{reason}", "Test Sequence",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (string.IsNullOrWhiteSpace(_vm.Project.Uts.TestCaseName))
                {
                    _vm.Project.Uts.TestCaseName = Path.GetFileNameWithoutExtension(seqPath);
                    TestCaseBox.Text = _vm.Project.Uts.TestCaseName;
                }
            }

            if (hasPwrPath)
            {
                if (!_vm.LoadCycleScript(pwrPath, switchToCycleTab: false))
                {
                    var reason = string.IsNullOrWhiteSpace(_vm.LastCycleError)
                        ? "Verify worksheet has Cycle / Step / Voltage / Work / Time columns (see main window log)."
                        : _vm.LastCycleError;
                    ConfigStatusText.Text = $"Power script refresh failed: {Path.GetFileName(pwrPath)}";
                    RefreshFileBoxes();
                    SyncAllPowerStepsCheckbox();
                    PowerStepGrid.Items.Refresh();
                    MessageBox.Show(this, $"Failed to refresh Power Config script:\n{Path.GetFileName(pwrPath)}\n\n{reason}", "Power Config",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            RefreshFileBoxes();
            SyncAllGroupsCheckbox();
            SyncAllPowerStepsCheckbox();
            GroupsGrid.Items.Refresh();
            PowerStepGrid.Items.Refresh();
            SequenceGrid.Items.Refresh();
            ConfigStatusText.Text = $"Refreshed sequence ({_vm.FunctionGroups.Count} groups) · Power steps: {_vm.PowerSteps.Count}";
        }
        catch (Exception ex)
        {
            ConfigStatusText.Text = "Refresh failed: " + ex.Message;
            MessageBox.Show(this, $"Failed to refresh configuration:\n{ex.Message}", "Config", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (btn is not null) btn.IsEnabled = true;
        }
    }

    private void OnBrowsePowerScript(object sender, RoutedEventArgs e)
    {
        var current = _vm.Project.CycleScriptPath;
        var initialDir = !string.IsNullOrWhiteSpace(current) && Directory.Exists(Path.GetDirectoryName(current))
            ? Path.GetDirectoryName(current)
            : (Directory.Exists(_vm.TestPowerDir) ? _vm.TestPowerDir : AppContext.BaseDirectory);
        var dlg = new OpenFileDialog
        {
            Title = "Select Power Config File (.xlsx)",
            Filter = "Power Config Script (*.xlsx;*.xlsm)|*.xlsx;*.xlsm|All Files (*.*)|*.*",
            InitialDirectory = initialDir
        };
        if (dlg.ShowDialog(this) != true) return;
        SelectPendingPowerPath(dlg.FileName);
    }

    private void OnQuickPickPowerScript(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        ShowPresetFileMenu(anchor, _vm.GetPresetPowerFiles(), _vm.Project.CycleScriptPath,
            SelectPendingPowerPath, emptyText: "No scripts found in scripts\\Test Power",
            extraItem: ("Clear Power Config Script", () => OnClearPowerScript(sender, e)));
    }

    private void SelectPendingPowerPath(string path)
    {
        _vm.SetPendingCycleScriptPath(path);
        RefreshFileBoxes();
        SyncAllPowerStepsCheckbox();
        PowerStepGrid.Items.Refresh();
        ConfigStatusText.Text = $"Selected pending power script: {Path.GetFileName(path)} — click 🔄 Refresh to load";
    }

    private static void ShowPresetFileMenu(FrameworkElement anchor, IReadOnlyList<string> files, string currentPath,
        Action<string> onPick, string emptyText, (string Label, Action Action)? extraItem = null)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        if (files.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = emptyText, IsEnabled = false });
        }
        else
        {
            foreach (var file in files)
            {
                var item = new MenuItem
                {
                    Header = Path.GetFileName(file),
                    IsChecked = string.Equals(file, currentPath, StringComparison.OrdinalIgnoreCase),
                    ToolTip = file
                };
                item.Click += (_, _) => onPick(file);
                menu.Items.Add(item);
            }
        }
        if (extraItem is { } extra)
        {
            menu.Items.Add(new Separator());
            var extraMi = new MenuItem { Header = extra.Label };
            extraMi.Click += (_, _) => extra.Action();
            menu.Items.Add(extraMi);
        }
        menu.IsOpen = true;
    }

    private void OnClearPowerScript(object sender, RoutedEventArgs e)
    {
        _vm.UnloadCycleScriptCommand.Execute(null);
        RefreshFileBoxes();
        SyncAllPowerStepsCheckbox();
        PowerStepGrid.Items.Refresh();
        ConfigStatusText.Text = "Power Config script cleared";
    }

    private void OnTotalCycleUp(object sender, RoutedEventArgs e) => AdjustIntBox(TotalCycleBox, delta: 1, min: 1, max: 10000);
    private void OnTotalCycleDown(object sender, RoutedEventArgs e) => AdjustIntBox(TotalCycleBox, delta: -1, min: 1, max: 10000);

    private void OnStartCycleUp(object sender, RoutedEventArgs e)
    {
        var max = int.TryParse(TotalCycleBox.Text, out var t) && t >= 1 ? t : 10000;
        AdjustIntBox(StartCycleBox, delta: 1, min: 1, max: max);
    }

    private void OnStartCycleDown(object sender, RoutedEventArgs e)
    {
        var max = int.TryParse(TotalCycleBox.Text, out var t) && t >= 1 ? t : 10000;
        AdjustIntBox(StartCycleBox, delta: -1, min: 1, max: max);
    }

    private static void AdjustIntBox(TextBox box, int delta, int min, int max)
    {
        var val = int.TryParse(box.Text.Trim(), out var current) ? current : min;
        val = Math.Clamp(val + delta, min, max);
        box.Text = val.ToString();
    }

    private void OnBrowseDutConfig(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select DUT Config File (*.profile.json)",
            Filter = "Product Profile (*.profile.json;*.json)|*.profile.json;*.json|All Files (*.*)|*.*",
            InitialDirectory = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "profiles"))
                ? Path.Combine(AppContext.BaseDirectory, "profiles")
                : AppContext.BaseDirectory
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var profile = JsonSerializer.Deserialize<ProductProfile>(File.ReadAllText(dlg.FileName), ConfigStore.JsonOptions);
            if (profile is null) throw new InvalidDataException("Configuration file is empty or invalid.");

            var existing = _vm.Profiles.FirstOrDefault(p => string.Equals(p.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                var idx = _vm.Profiles.IndexOf(existing);
                _vm.Profiles[idx] = profile;
            }
            else
            {
                _vm.Profiles.Add(profile);
            }
            _vm.RegisterBaseProfileDiag(profile);
            _vm.SelectedProfile = profile;
            DutConfigPathBox.Text = dlg.FileName;
            ConfigStatusText.Text = $"Loaded DUT profile: {profile.DisplayName}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to read DUT config file:\n{ex.Message}", "DUT Config", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnBrowsePowerConfig(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Power Config File",
            Filter = "Power Config File (*.ini;*.json;*.cfg)|*.ini;*.json;*.cfg|All Files (*.*)|*.*",
            InitialDirectory = AppContext.BaseDirectory
        };
        if (dlg.ShowDialog(this) != true) return;

        _vm.Project.Uts.PowerConfigPath = dlg.FileName;
        _vm.MarkProjectDirty();
        RefreshBindings();
        ConfigStatusText.Text = $"Set Power Config: {Path.GetFileName(dlg.FileName)}";
    }

    private void OnBrowseReportDir(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select Test Data Path (Test Data & Report Output Folder)",
            InitialDirectory = Directory.Exists(_vm.ReportDirectory) ? _vm.ReportDirectory : ReportService.ResolveDirectory(null)
        };
        if (dlg.ShowDialog(this) != true) return;

        _vm.ReportDirectory = dlg.FolderName;
        ConfigStatusText.Text = $"Test Data Path: {dlg.FolderName}";
    }

    private void OnBrowseCycleScript(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Cycle Script (.xlsx)",
            Filter = "Excel Test Script (*.xlsx;*.xlsm)|*.xlsx;*.xlsm|All Files (*.*)|*.*",
            InitialDirectory = Directory.Exists(_vm.TestPowerDir) ? _vm.TestPowerDir : AppContext.BaseDirectory
        };
        if (dlg.ShowDialog(this) != true) return;

        _vm.LoadCycleScript(dlg.FileName, switchToCycleTab: false);
        RefreshFileBoxes();
        PowerStepGrid.Items.Refresh();
        ConfigStatusText.Text = $"Loaded Cycle Script: {Path.GetFileName(dlg.FileName)}";
    }

    private void OnStationsAllOn(object sender, RoutedEventArgs e)
    {
        foreach (var st in _vm.Stations) st.Enabled = true;
        ConfigStatusText.Text = "MOD.1 ~ MOD.6 all enabled";
    }

    private void OnStationsAllOff(object sender, RoutedEventArgs e)
    {
        foreach (var st in _vm.Stations) st.Enabled = false;
        ConfigStatusText.Text = "MOD.1 ~ MOD.6 all disabled";
    }

    private void OnSequenceSelectAll(object sender, RoutedEventArgs e)
    {
        _vm.CheckAllCommand.Execute(null);
        GroupsGrid.Items.Refresh();
        SequenceGrid.Items.Refresh();
        SyncAllGroupsCheckbox();
    }

    private void OnSequenceDefault(object sender, RoutedEventArgs e)
    {
        _vm.CheckDefaultCommand.Execute(null);
        GroupsGrid.Items.Refresh();
        SequenceGrid.Items.Refresh();
        SyncAllGroupsCheckbox();
    }

    private void OnSequenceSelectNone(object sender, RoutedEventArgs e)
    {
        _vm.UncheckAllCommand.Execute(null);
        GroupsGrid.Items.Refresh();
        SequenceGrid.Items.Refresh();
        SyncAllGroupsCheckbox();
    }

    private void OnBrowseTestConfigFile(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Test Config File (*.uts.json / *.json)",
            Filter = "Bench Config (*.uts.json;*.json)|*.uts.json;*.json|All Files (*.*)|*.*",
            InitialDirectory = AppContext.BaseDirectory
        };
        if (dlg.ShowDialog(this) != true) return;
        LoadBenchConfigFromPath(dlg.FileName);
    }

    private void OnLoadTestConfigClick(object sender, RoutedEventArgs e)
    {
        var candidate = TestConfigPathBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
        {
            LoadBenchConfigFromPath(candidate);
            return;
        }
        OnLoadBenchConfig(sender, e);
    }

    private void OnLoadBenchConfig(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Load UTS Bench Config (*.uts.json / *.json)",
            Filter = "Bench Config (*.uts.json;*.json)|*.uts.json;*.json|All Files (*.*)|*.*",
            InitialDirectory = AppContext.BaseDirectory
        };
        if (dlg.ShowDialog(this) != true) return;
        LoadBenchConfigFromPath(dlg.FileName);
    }

    private void LoadBenchConfigFromPath(string path)
    {
        try
        {
            var cfg = JsonSerializer.Deserialize<UtsBenchConfig>(File.ReadAllText(path), ConfigStore.JsonOptions);
            if (cfg is null) throw new InvalidDataException("Configuration file is empty or invalid.");
            cfg.EnsureStationBts();
            cfg.SelectedTestConfigPath = path;
            _vm.Project.Uts = cfg;
            ScpiSessions.RegisterNiMaxAliases(cfg.NiMaxInstruments);
            _vm.CurrentBench.ApplyUtsStationBindings(cfg, _vm.Project.Stations, overwriteCanChannels: true);
            _vm.CycleStartText = Math.Max(1, cfg.StartCycle).ToString();
            _vm.MarkProjectDirty();
            PopulateDiscoveredVisaCombo();
            RefreshBindings();
            ConfigStatusText.Text = $"Imported config: {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to import bench config:\n{ex.Message}", "Load Config", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnSaveBenchConfig(object sender, RoutedEventArgs e)
    {
        if (!TrySyncDiagFromUi(out var err))
        {
            MessageBox.Show(this, $"CAN/DoIP parameter format error:\n{err}", "Save Config", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Save UTS Bench Config",
            Filter = "Bench Config (*.uts.json)|*.uts.json|JSON File (*.json)|*.json",
            FileName = string.IsNullOrWhiteSpace(_vm.Project.Uts.SelectedTestConfigPath)
                ? "bench_config.uts.json"
                : Path.GetFileName(_vm.Project.Uts.SelectedTestConfigPath)
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            _vm.Project.Uts.SelectedTestConfigPath = dlg.FileName;
            if (int.TryParse(_vm.CycleStartText, out var sc) && sc >= 1)
                _vm.Project.Uts.StartCycle = sc;
            SyncUtsMirrors();
            ConfigStore.WriteAllTextAtomic(dlg.FileName, JsonSerializer.Serialize(_vm.Project.Uts, ConfigStore.JsonOptions));
            RefreshFileBoxes();
            ConfigStatusText.Text = $"Saved bench config: {Path.GetFileName(dlg.FileName)} (Note: .uts.json saves bench fields only; save project file for Diag params)";
        }
        catch (Exception ex)
        {
            ConfigStatusText.Text = "Failed to save bench config: " + ex.Message;
            MessageBox.Show(this, "Failed to save bench config:\n" + ex.Message, "Save Bench Config", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnUpdateApply(object sender, RoutedEventArgs e)
    {
        if (!TrySyncDiagFromUi(out var err))
        {
            MessageBox.Show(this, $"CAN/DoIP parameter validation failed:\n{err}", "Update Config", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var conflicts = UpdateBindingStatusBadge();
        if (!string.IsNullOrEmpty(_vm.ProjectPath))
            _vm.TrySaveProject();
        var enabledCount = _vm.Stations.Count(s => s.Enabled);
        var conflictSuffix = conflicts.Count > 0 ? $" · ⚠️ {conflicts.Count} station binding conflict(s)" : "";
        ConfigStatusText.Text = $"Applied · {enabledCount}/6 stations · {_vm.SelectedProfile?.Diag.Transport ?? "DoIP"}{conflictSuffix} (OCP/OVP are record-only)";
    }

    private void OnOpenNiMaxWindow(object sender, RoutedEventArgs e)
    {
        var niMax = new UtsNiMaxWindow(_vm) { Owner = this };
        if (niMax.ShowDialog() != true) return;
        PopulateDiscoveredVisaCombo();
        RefreshBindings();
        RefreshGridSafely(NiMaxGrid);
        RefreshGridSafely(StationBindingGrid);
        ConfigStatusText.Text = "Synced instruments & station bindings from NI-MAX";
    }

    private void OnSaveAndClose(object sender, RoutedEventArgs e)
    {
        var seqMissing = !_vm.HasLoadedScript || _vm.FunctionGroups.Count == 0;
        var seqUnchecked = !seqMissing && _vm.FunctionGroups.All(g => g.IsChecked == false);
        var pwrPath = !string.IsNullOrWhiteSpace(PowerScriptPathBox.Text)
            ? PowerScriptPathBox.Text.Trim()
            : _vm.Project.CycleScriptPath?.Trim() ?? "";
        var pwrMissing = _vm.PowerSteps.Count == 0 && (pwrPath.Length > 0 || _vm.IsDv);
        var pwrUnchecked = _vm.PowerSteps.Count > 0 && _vm.PowerSteps.All(p => !p.IsChecked);

        if (seqMissing || pwrMissing)
        {
            if (seqMissing && pwrMissing)
            {
                MessageBox.Show(this, "Neither Test Sequence nor Power Step is loaded!\n\nSelect a Test Sequence and Power Config script, click 🔄 Refresh, then click OK.",
                    "Scripts Not Loaded", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (seqMissing)
            {
                MessageBox.Show(this, "Test Sequence is not loaded yet!\n\nSelect a Test Sequence file and click 🔄 Refresh before clicking OK.",
                    "Test Sequence Not Loaded", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (pwrPath.Length > 0)
            {
                MessageBox.Show(this, "Power Step (Power Config) is not loaded yet!\n\nClick 🔄 Refresh to load Power Step before clicking OK.",
                    "Power Step Not Loaded", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var confirm = MessageBox.Show(this, "Power Config is not loaded (Power Step is empty)!\n\nSave Test Sequence without loading a Power Config script?",
                "Power Config Not Loaded", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
        }

        if (seqUnchecked)
        {
            MessageBox.Show(this, "No test groups are checked in Test Sequence (all TEST? are ×)!\n\nCheck at least 1 test group before clicking OK.",
                "Test Sequence Unchecked", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (pwrUnchecked)
        {
            MessageBox.Show(this, "No power steps are checked in Power Step (all TEST? are ×)!\n\nCheck at least 1 Power Step before clicking OK.",
                "Power Step Unchecked", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!TrySyncDiagFromUi(out var err))
        {
            MessageBox.Show(this, $"CAN/DoIP parameter validation failed:\n{err}", "Config", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_vm.HasCycle || !string.IsNullOrWhiteSpace(_vm.Project.CycleScriptPath))
        {
            if (!int.TryParse(_vm.LoopCountText.Trim(), out var total) || total < 1)
            {
                MessageBox.Show(this, "Test Total Cycle for cycle testing must be an integer >= 1.", "Config", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!int.TryParse(_vm.CycleStartText.Trim(), out var start) || start < 1 || start > total)
            {
                MessageBox.Show(this, $"Start Cycle ({_vm.CycleStartText}) must be between 1 and Test Total Cycle ({total}).", "Config", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_vm.Project.CycleRoundsOverride != total)
            {
                _vm.Project.CycleRoundsOverride = total;
                _vm.MarkProjectDirty();
            }
            _vm.Project.Uts.StartCycle = start;
        }
        else if (int.TryParse(_vm.LoopCountText.Trim(), out var total) && total >= 1 &&
                 int.TryParse(_vm.CycleStartText.Trim(), out var start))
        {
            if (start < 1 || start > total)
            {
                MessageBox.Show(this, $"Start Cycle ({start}) must be between 1 and Test Total Cycle ({total}).", "Config", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _vm.Project.Uts.StartCycle = start;
        }
        for (var i = 0; i < Math.Min(_vm.Stations.Count, _vm.Project.Uts.DutInfos.Count); i++)
        {
            var info = (_vm.Project.Uts.DutInfos[i] ?? "").Trim();
            if (!string.IsNullOrEmpty(info))
                _vm.Stations[i].Mis = info;
        }
        SyncUtsMirrors();
        _vm.MarkProjectDirty();
        var warnings = UpdateBindingStatusBadge();
        if (warnings.Count > 0)
        {
            var res = MessageBox.Show(this,
                $"Detected {warnings.Count} instrument/channel binding conflicts on enabled stations:\n\n" +
                string.Join("\n", warnings.Take(8)) +
                (warnings.Count > 8 ? $"\n... and {warnings.Count} total" : "") +
                "\n\nSave and close anyway?",
                "Station Binding Conflict Warning",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes) return;
        }
        if (!string.IsNullOrEmpty(_vm.ProjectPath) && !_vm.TrySaveProject())
            return;
        CloseSafely(true);
    }

    // ============================ NI-MAX 仪器 & 工位绑定 ============================

    private void PopulateDiscoveredVisaCombo()
    {
        var resources = NiMaxInstrumentManager.DiscoverResources(_vm.Project.Uts);
        DiscoveredVisaCombo.ItemsSource = resources;
        if (string.IsNullOrWhiteSpace(DiscoveredVisaCombo.Text) && resources.Count > 0)
            DiscoveredVisaCombo.Text = resources[0];
    }

    private void OnScanNiMaxResources(object sender, RoutedEventArgs e)
    {
        var resources = NiMaxInstrumentManager.DiscoverResources(_vm.Project.Uts);
        DiscoveredVisaCombo.ItemsSource = resources;
        if (resources.Count > 0)
            DiscoveredVisaCombo.Text = resources[0];
        ConfigStatusText.Text = resources.Count > 0
            ? $"Scanned {resources.Count} VISA / COM / configured resources"
            : "No VISA or COM resources detected; enter TCP/VISA address manually (e.g. TCPIP0::192.168.1.50::inst0::INSTR)";
    }

    private void OnApplyDiscoveredResource(object sender, RoutedEventArgs e)
    {
        var res = DiscoveredVisaCombo.Text?.Trim() ?? "";
        if (res.Length == 0)
        {
            ConfigStatusText.Text = "Scan or enter a VISA/COM resource address first";
            return;
        }
        if (NiMaxGrid.SelectedItem is not NiMaxInstrumentConfig item)
        {
            MessageBox.Show(this, "Select an instrument row in the NI-MAX table first.", "NI-MAX", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        item.VisaResource = res;
        item.StatusText = "Pending Probe";
        _vm.Project.Uts.SyncMirrorsFromNiMax();
        ScpiSessions.RegisterNiMaxAliases(_vm.Project.Uts.NiMaxInstruments);
        _vm.MarkProjectDirty();
        RefreshBindings();
        RefreshGridSafely(NiMaxGrid);
        ConfigStatusText.Text = $"Updated {item.Alias} resource to: {res}";
    }

    private async void OnProbeNiMaxInstruments(object sender, RoutedEventArgs e)
    {
        ProbeNiMaxBtn.IsEnabled = false;
        try
        {
            ScpiSessions.RegisterNiMaxAliases(_vm.Project.Uts.NiMaxInstruments);
            var targets = NiMaxGrid.SelectedItem is NiMaxInstrumentConfig selected
                ? new[] { selected }
                : _vm.Project.Uts.NiMaxInstruments.Where(x => x.Enabled).ToArray();

            if (targets.Length == 0)
            {
                ConfigStatusText.Text = "No enabled instruments to probe";
                return;
            }

            ConfigStatusText.Text = $"Probing {targets.Length} instrument(s) *IDN? ...";
            foreach (var inst in targets)
                await NiMaxInstrumentManager.ProbeInstrumentAsync(inst, false);

            _vm.Project.Uts.SyncMirrorsFromNiMax();
            _vm.MarkProjectDirty();
            RefreshGridSafely(NiMaxGrid);
            ConfigStatusText.Text = targets.Length == 1
                ? $"Probe complete [{targets[0].Alias}]: {targets[0].StatusText}"
                : $"Probed {targets.Length} instrument(s)";
        }
        catch (Exception ex)
        {
            ConfigStatusText.Text = "Probe failed: " + ex.Message;
        }
        finally
        {
            ProbeNiMaxBtn.IsEnabled = true;
        }
    }

    private void OnAddNiMaxInstrument(object sender, RoutedEventArgs e)
    {
        _vm.Project.Uts.EnsureNiMaxInstruments();
        var item = new NiMaxInstrumentConfig
        {
            Enabled = true,
            Alias = $"INST_{_vm.Project.Uts.NiMaxInstruments.Count + 1}",
            InstrumentType = "VISA",
            VisaResource = DiscoveredVisaCombo.Text?.Trim() ?? "",
            ChannelOrSlot = "CH1",
            StatusText = "Not Probed",
        };
        _vm.Project.Uts.NiMaxInstruments.Add(item);
        _vm.MarkProjectDirty();
        RefreshGridSafely(NiMaxGrid);
        NiMaxGrid.SelectedItem = item;
        ConfigStatusText.Text = $"Added NI-MAX instrument: {item.Alias}";
    }

    private void OnRemoveNiMaxInstrument(object sender, RoutedEventArgs e)
    {
        if (NiMaxGrid.SelectedItem is not NiMaxInstrumentConfig item) return;
        _vm.Project.Uts.NiMaxInstruments.Remove(item);
        ScpiSessions.RegisterNiMaxAliases(_vm.Project.Uts.NiMaxInstruments);
        _vm.MarkProjectDirty();
        RefreshGridSafely(NiMaxGrid);
        ConfigStatusText.Text = $"Removed NI-MAX instrument: {item.Alias}";
    }

    private void OnSyncNiMaxFromMirrors(object sender, RoutedEventArgs e)
    {
        _vm.Project.Uts.SyncNiMaxFromMirrors();
        ScpiSessions.RegisterNiMaxAliases(_vm.Project.Uts.NiMaxInstruments);
        _vm.MarkProjectDirty();
        RefreshGridSafely(NiMaxGrid);
        ConfigStatusText.Text = "Synced NI-MAX list from bottom-right 8 instrument boxes";
    }

    private void OnSyncMirrorsFromNiMax(object sender, RoutedEventArgs e)
    {
        _vm.Project.Uts.SyncMirrorsFromNiMax();
        ScpiSessions.RegisterNiMaxAliases(_vm.Project.Uts.NiMaxInstruments);
        _vm.MarkProjectDirty();
        RefreshBindings();
        ConfigStatusText.Text = "Pushed NI-MAX addresses back to bottom-right 8 instrument boxes";
    }

    private void OnNiMaxCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _vm.Project.Uts.SyncMirrorsFromNiMax();
            ScpiSessions.RegisterNiMaxAliases(_vm.Project.Uts.NiMaxInstruments);
            _vm.MarkProjectDirty();
            UpdateBindingStatusBadge();
        });
    }

    private void OnLegacyInstrumentBoxLostFocus(object sender, RoutedEventArgs e)
    {
        _vm.Project.Uts.SyncNiMaxFromMirrors();
        ScpiSessions.RegisterNiMaxAliases(_vm.Project.Uts.NiMaxInstruments);
        _vm.MarkProjectDirty();
        RefreshGridSafely(NiMaxGrid);
    }

    private void OnAutoAssignStationBindings(object sender, RoutedEventArgs e)
    {
        _vm.Project.Uts.ResetDefaultStationBindings();
        _vm.CurrentBench.ApplyUtsStationBindings(_vm.Project.Uts, _vm.Project.Stations, overwriteCanChannels: true);
        _vm.MarkProjectDirty();
        RefreshGridSafely(StationBindingGrid);
        UpdateBindingStatusBadge();
        ConfigStatusText.Text = "Auto-assigned independent Power/DMM/Collector/RSU/CAN/LIN/Switch channels for Module 1 ~ Module 6";
    }

    private void OnImport34922AIni(object sender, RoutedEventArgs e)
    {
        var initialDir = Path.GetDirectoryName(_vm.Project.Uts.PowerConfigPath);
        if (string.IsNullOrWhiteSpace(initialDir) || !Directory.Exists(initialDir))
            initialDir = AppContext.BaseDirectory;

        var dlg = new OpenFileDialog
        {
            Title = "Import 34922A.ini Station DMM Channel Mapping",
            Filter = "INI Config File (*.ini)|*.ini|All Files (*.*)|*.*",
            InitialDirectory = initialDir,
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var count = _vm.Project.Uts.ImportStationBindingsFrom34922AIni(File.ReadAllText(dlg.FileName));
            if (count == 0)
            {
                MessageBox.Show(this, "No [DUT1]..[DUT6] channel mapping sections found in file.", "Import 34922A.ini", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _vm.Project.Uts.PowerConfigPath = dlg.FileName;
            _vm.CurrentBench.ApplyUtsStationBindings(_vm.Project.Uts, _vm.Project.Stations);
            _vm.MarkProjectDirty();
            RefreshBindings();
            RefreshGridSafely(StationBindingGrid);
            ConfigStatusText.Text = $"Imported 34922A DMM channel mappings for {count} stations from {Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to read 34922A.ini:\n{ex.Message}", "Import 34922A.ini", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnValidateStationBindings(object sender, RoutedEventArgs e)
    {
        var warnings = UpdateBindingStatusBadge();
        if (warnings.Count == 0)
        {
            MessageBox.Show(this, "No Power, DMM, Collector, RSU, CAN, LIN, Switch, or DAQ conflicts across all enabled stations.",
                "Station Binding Check", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            MessageBox.Show(this, string.Join("\n", warnings),
                $"Found {warnings.Count} binding conflict(s)", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnStationBindingCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _vm.CurrentBench.ApplyUtsStationBindings(_vm.Project.Uts, _vm.Project.Stations, overwriteCanChannels: true);
            _vm.MarkProjectDirty();
            UpdateBindingStatusBadge();
        });
    }

    private List<string> UpdateBindingStatusBadge()
    {
        var warnings = _vm.Project.Uts.ValidateStationBindings(_vm.Stations.Select(s => s.Enabled));
        if (warnings.Count == 0)
        {
            BindingStatusBadge.Text = "No conflicts across enabled stations";
            BindingStatusBadge.Foreground = TryFindResource("PassBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(46, 158, 91));
        }
        else
        {
            BindingStatusBadge.Text = $"Found {warnings.Count} channel conflict(s): {warnings[0]}";
            BindingStatusBadge.Foreground = TryFindResource("FailBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(214, 69, 69));
        }
        return warnings;
    }

    private static void RefreshGridSafely(DataGrid grid)
    {
        if (grid.Items is IEditableCollectionView view && (view.IsAddingNew || view.IsEditingItem))
            return;
        grid.Items.Refresh();
    }

    private void CloseSafely(bool result)
    {
        try
        {
            DialogResult = result;
        }
        catch (InvalidOperationException)
        {
            Close();
        }
    }

    internal void ExerciseConfigDemo(int tabIndex)
    {
        if (tabIndex >= 0 && tabIndex < ConfigTabs.Items.Count)
            ConfigTabs.SelectedIndex = tabIndex;
        RefreshFileBoxes();
        SyncAllGroupsCheckbox();
        SyncAllPowerStepsCheckbox();
        LoadDiagToUi();
    }
}
