using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using M57.App.ViewModels;
using M57.Core.Comm.Instruments;
using M57.Core.Models;
using Microsoft.Win32;

namespace M57.App.Views;

/// <summary>
/// 独立 NI-MAX（Measurement &amp; Automation Explorer）风格界面：
/// 左侧 My System 设备树 · 中部仪器配置与 6 工位绑定矩阵 · 右侧属性编辑器与交互式 VISA Test Panel。
/// </summary>
public partial class UtsNiMaxWindow : Window
{
    private enum TreeNodeKind { Root, Category, Instrument, StationBinding, DiscoveredResource }

    private sealed class NiMaxTreeNode
    {
        public string Icon { get; init; } = "•";
        public string Title { get; init; } = "";
        public string Subtitle { get; init; } = "";
        public FontWeight FontWeight { get; init; } = FontWeights.Normal;
        public Brush Foreground { get; init; } = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A));
        public bool IsExpanded { get; set; } = true;
        public TreeNodeKind Kind { get; init; }
        public object? Tag { get; init; }
        public List<NiMaxTreeNode> Children { get; } = new();
    }

    private readonly MainViewModel _vm;
    private readonly UtsBenchConfig _draft;
    private IReadOnlyList<string> _discovered = Array.Empty<string>();
    private NiMaxInstrumentConfig? _selectedInstrument;
    private bool _syncingUi;

    public UtsNiMaxWindow(MainViewModel vm)
    {
        _vm = vm;
        _draft = CopyConfig(vm.Project.Uts);
        _draft.EnsureStationBts();
        InitializeComponent();

        NiMaxGrid.ItemsSource = _draft.NiMaxInstruments;
        StationBindingGrid.ItemsSource = _draft.StationBindings;

        RefreshModeAndConflictBadges();
        RefreshDiscoveredResources(logToTrace: false);
        RebuildSystemTree();
        LoadInitialIniPreview();

        if (_draft.NiMaxInstruments.Count > 0)
            NiMaxGrid.SelectedIndex = 0;

        AppendTrace("INFO", $"NI-MAX Ready: {_draft.NiMaxInstruments.Count} instrument configs, 6-station binding matrix loaded.");
    }

    private static UtsBenchConfig CopyConfig(UtsBenchConfig config) =>
        JsonSerializer.Deserialize<UtsBenchConfig>(JsonSerializer.Serialize(config, ConfigStore.JsonOptions), ConfigStore.JsonOptions)!;

    internal void ExerciseDemo(int centerTabIndex = 0)
    {
        if (centerTabIndex >= 0 && centerTabIndex < CenterTabs.Items.Count)
            CenterTabs.SelectedIndex = centerTabIndex;
        RefreshModeAndConflictBadges();
        RebuildSystemTree();
        if (_draft.NiMaxInstruments.Count > 0 && NiMaxGrid.SelectedItem is null)
            NiMaxGrid.SelectedIndex = 0;
    }

    private void RefreshModeAndConflictBadges()
    {
        var warnings = _draft.ValidateStationBindings(_vm.Stations.Select(s => s.Enabled));
        ConflictBadgeText.Text = warnings.Count == 0 ? "No Channel Conflicts" : $"{warnings.Count} Channel Conflict(s)";
        ConflictBadgeBorder.SetResourceReference(StyleProperty, warnings.Count == 0 ? "NiPassBadge" : "NiFailBadge");

        var enabledStations = _vm.Stations.Count(s => s.Enabled);
        var enabledInsts = _draft.NiMaxInstruments.Count(i => i.Enabled);
        FooterSummaryText.Text = $"Enabled Instruments {enabledInsts}/{_draft.NiMaxInstruments.Count} · Enabled Stations {enabledStations}/6 · {(warnings.Count == 0 ? "No channel conflicts" : warnings[0])}";
        FooterPathText.Text = $"34922A Mapping: {_draft.PowerConfigPath}";
    }

    private void RefreshDiscoveredResources(bool logToTrace)
    {
        _discovered = NiMaxInstrumentManager.DiscoverResources(_draft);
        var prevText = PropResourceCombo.Text;
        PropResourceCombo.ItemsSource = _discovered;
        if (!string.IsNullOrEmpty(prevText))
            PropResourceCombo.Text = prevText;

        if (logToTrace)
            AppendTrace("SCAN", _discovered.Count > 0
                ? $"Scan complete, found {_discovered.Count} resource(s): {string.Join(", ", _discovered.Take(6))}{(_discovered.Count > 6 ? " ..." : "")}"
                : "No VISA/COM hardware detected; enter TCPIP0::IP::inst0::INSTR or IP:Port manually.");
    }

    private void RebuildSystemTree()
    {
        var uts = _draft;
        var muted = (Brush)FindResource("MutedBrush");
        var accent = (Brush)FindResource("AccentBrush");
        var text = (Brush)FindResource("TextBrush");

        var root = new NiMaxTreeNode
        {
            Icon = "🖥",
            Title = "My System (UTS Bench)",
            FontWeight = FontWeights.SemiBold,
            Kind = TreeNodeKind.Root,
        };

        var devRoot = new NiMaxTreeNode
        {
            Icon = "📡",
            Title = "Devices & Interfaces",
            FontWeight = FontWeights.SemiBold,
            Kind = TreeNodeKind.Category,
        };

        var visaNode = new NiMaxTreeNode { Icon = "🔌", Title = "VISA / Network Instruments", Foreground = accent, Kind = TreeNodeKind.Category };
        var serialNode = new NiMaxTreeNode { Icon = "🔗", Title = "Serial Devices (COM)", Foreground = accent, Kind = TreeNodeKind.Category };
        var cardNode = new NiMaxTreeNode { Icon = "🎛", Title = "Cards & Chassis (DAQ/RSU)", Foreground = accent, Kind = TreeNodeKind.Category };

        foreach (var inst in uts.NiMaxInstruments)
        {
            var leaf = new NiMaxTreeNode
            {
                Icon = inst.Enabled ? "●" : "○",
                Title = string.IsNullOrWhiteSpace(inst.Alias) ? "(Unnamed)" : inst.Alias,
                Subtitle = string.IsNullOrWhiteSpace(inst.VisaResource) ? "[Unbound Addr]" : inst.VisaResource,
                Foreground = inst.Enabled ? text : muted,
                Kind = TreeNodeKind.Instrument,
                Tag = inst,
            };

            if (IsCardInstrument(inst))
                cardNode.Children.Add(leaf);
            else if (IsSerialInstrument(inst))
                serialNode.Children.Add(leaf);
            else
                visaNode.Children.Add(leaf);
        }

        devRoot.Children.Add(visaNode);
        devRoot.Children.Add(serialNode);
        devRoot.Children.Add(cardNode);

        var stationsRoot = new NiMaxTreeNode
        {
            Icon = "🏭",
            Title = "Stations (MOD1 ~ MOD6)",
            FontWeight = FontWeights.SemiBold,
            Kind = TreeNodeKind.Category,
        };
        foreach (var b in uts.StationBindings)
        {
            stationsRoot.Children.Add(new NiMaxTreeNode
            {
                Icon = "▪",
                Title = b.Station,
                Subtitle = $"RSU#{b.RsuSlot} · Coll CH{b.CollectorChannel} · {b.PowerChannel}",
                Kind = TreeNodeKind.StationBinding,
                Tag = b,
            });
        }

        var discoveredRoot = new NiMaxTreeNode
        {
            Icon = "🔍",
            Title = $"Discovered Resources ({_discovered.Count})",
            FontWeight = FontWeights.SemiBold,
            IsExpanded = false,
            Kind = TreeNodeKind.Category,
        };
        foreach (var res in _discovered)
        {
            discoveredRoot.Children.Add(new NiMaxTreeNode
            {
                Icon = "▹",
                Title = res,
                Foreground = muted,
                Kind = TreeNodeKind.DiscoveredResource,
                Tag = res,
            });
        }

        root.Children.Add(devRoot);
        root.Children.Add(stationsRoot);
        root.Children.Add(discoveredRoot);

        SystemTree.ItemsSource = new[] { root };
    }

    private static bool IsCardInstrument(NiMaxInstrumentConfig inst)
    {
        var type = inst.InstrumentType ?? "";
        var res = inst.VisaResource ?? "";
        return type.Contains("DAQ", StringComparison.OrdinalIgnoreCase) ||
               type.Equals("Collector", StringComparison.OrdinalIgnoreCase) ||
               type.Equals("RSU", StringComparison.OrdinalIgnoreCase) ||
               res.StartsWith("Dev", StringComparison.OrdinalIgnoreCase) ||
               res.StartsWith("FKVCI", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSerialInstrument(NiMaxInstrumentConfig inst)
    {
        var type = inst.InstrumentType ?? "";
        var res = inst.VisaResource ?? "";
        return type is "Serial" or "DIO" or "PLC" or "DAB" ||
               res.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
               res.StartsWith("ASRL", StringComparison.OrdinalIgnoreCase);
    }

    private void OnRefreshTreeClick(object sender, RoutedEventArgs e)
    {
        RefreshDiscoveredResources(logToTrace: false);
        RebuildSystemTree();
        RefreshModeAndConflictBadges();
    }

    private void OnSystemTreeSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_syncingUi || e.NewValue is not NiMaxTreeNode node) return;

        switch (node.Kind)
        {
            case TreeNodeKind.Instrument when node.Tag is NiMaxInstrumentConfig inst:
                CenterTabs.SelectedIndex = 0;
                NiMaxGrid.SelectedItem = inst;
                NiMaxGrid.ScrollIntoView(inst);
                break;

            case TreeNodeKind.StationBinding when node.Tag is StationInstrumentBinding binding:
                CenterTabs.SelectedIndex = 0;
                StationBindingGrid.SelectedItem = binding;
                StationBindingGrid.ScrollIntoView(binding);
                break;

            case TreeNodeKind.DiscoveredResource when node.Tag is string res:
                PropResourceCombo.Text = res;
                AppendTrace("SELECT", $"Filled scanned resource '{res}' into right resource address field; click 'Save Properties' to save.");
                break;
        }
    }

    private void OnNiMaxSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedInstrument = NiMaxGrid.SelectedItem as NiMaxInstrumentConfig;
        LoadSelectedInstrumentToProperties();
    }

    private void OnStationSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StationBindingGrid.SelectedItem is StationInstrumentBinding b)
        {
            var matched = _draft.NiMaxInstruments.FirstOrDefault(i =>
                string.Equals(i.Alias?.Trim(), b.PowerInstrumentAlias?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (matched is not null && !ReferenceEquals(NiMaxGrid.SelectedItem, matched))
                NiMaxGrid.SelectedItem = matched;
        }
    }

    private void LoadSelectedInstrumentToProperties()
    {
        _syncingUi = true;
        try
        {
            if (_selectedInstrument is null)
            {
                PropHeaderText.Text = "Device Properties (Unselected)";
                PropEnabledCheck.IsChecked = false;
                PropAliasBox.Text = "";
                PropTypeCombo.Text = "";
                PropResourceCombo.Text = "";
                PropChannelBox.Text = "";
                PropModelBox.Text = "";
                PropStatusBox.Text = "";
                return;
            }

            PropHeaderText.Text = $"Device Properties — {_selectedInstrument.Alias}";
            PropEnabledCheck.IsChecked = _selectedInstrument.Enabled;
            PropAliasBox.Text = _selectedInstrument.Alias;
            PropTypeCombo.Text = _selectedInstrument.InstrumentType;
            PropResourceCombo.Text = _selectedInstrument.VisaResource;
            PropChannelBox.Text = _selectedInstrument.ChannelOrSlot;
            PropModelBox.Text = _selectedInstrument.Model;
            PropStatusBox.Text = _selectedInstrument.StatusText;
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void OnApplyPropertyEdits(object sender, RoutedEventArgs e)
    {
        if (_selectedInstrument is null)
        {
            MessageBox.Show(this, "Select an instrument in the table or left device tree first.", "NI-MAX", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _selectedInstrument.Enabled = PropEnabledCheck.IsChecked == true;
        _selectedInstrument.Alias = PropAliasBox.Text.Trim();
        _selectedInstrument.InstrumentType = PropTypeCombo.Text.Trim();
        _selectedInstrument.VisaResource = PropResourceCombo.Text.Trim();
        _selectedInstrument.ChannelOrSlot = PropChannelBox.Text.Trim();
        _selectedInstrument.Model = PropModelBox.Text.Trim();

        RefreshDraft();
        RefreshGridSafely(NiMaxGrid);
        RebuildSystemTree();
        LoadSelectedInstrumentToProperties();
        AppendTrace("EDIT", $"Updated [{_selectedInstrument.Alias}] -> {_selectedInstrument.VisaResource}");
    }

    private async void OnProbeSelectedInstrument(object sender, RoutedEventArgs e)
    {
        var target = _selectedInstrument;
        if (target is null)
        {
            MessageBox.Show(this, "Select an instrument to probe first.", "NI-MAX", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 先应用右侧栏尚未点“保存”的临时编辑
        target.Enabled = PropEnabledCheck.IsChecked == true;
        target.Alias = PropAliasBox.Text.Trim();
        target.InstrumentType = PropTypeCombo.Text.Trim();
        target.VisaResource = PropResourceCombo.Text.Trim();
        target.ChannelOrSlot = PropChannelBox.Text.Trim();
        target.Model = PropModelBox.Text.Trim();

        ProbeSelectedBtn.IsEnabled = false;
        try
        {
            var status = await NiMaxInstrumentManager.ProbeInstrumentAsync(target, false,
                draftAliases: _draft.NiMaxInstruments);
            RefreshDraft();
            RefreshGridSafely(NiMaxGrid);
            LoadSelectedInstrumentToProperties();
            RebuildSystemTree();
            AppendTrace("PROBE", $"[{target.Alias}] {status}");
        }
        catch (Exception ex)
        {
            AppendTrace("ERR", $"Probe [{target.Alias}] failed: {ex.Message}");
        }
        finally
        {
            ProbeSelectedBtn.IsEnabled = true;
        }
    }

    private void OnScanResources(object sender, RoutedEventArgs e)
    {
        RefreshDiscoveredResources(logToTrace: true);
        RebuildSystemTree();
        RefreshModeAndConflictBadges();
    }

    private async void OnProbeAll(object sender, RoutedEventArgs e)
    {
        ProbeAllBtn.IsEnabled = false;
        try
        {
            var targets = _draft.NiMaxInstruments.Where(i => i.Enabled).ToArray();
            if (targets.Length == 0)
            {
                AppendTrace("PROBE", "No enabled instruments to probe.");
                return;
            }

            AppendTrace("PROBE", $"Batch probing {targets.Length} enabled instrument(s)...");
            foreach (var inst in targets)
            {
                var status = await NiMaxInstrumentManager.ProbeInstrumentAsync(inst, false,
                    draftAliases: _draft.NiMaxInstruments);
                AppendTrace("PROBE", $"[{inst.Alias}] {status}");
            }

            RefreshDraft();
            RefreshGridSafely(NiMaxGrid);
            LoadSelectedInstrumentToProperties();
            RebuildSystemTree();
        }
        catch (Exception ex)
        {
            AppendTrace("ERR", $"Batch probe failed: {ex.Message}");
        }
        finally
        {
            ProbeAllBtn.IsEnabled = true;
        }
    }

    private void OnAddInstrument(object sender, RoutedEventArgs e)
    {
        _draft.EnsureNiMaxInstruments();
        var item = new NiMaxInstrumentConfig
        {
            Enabled = true,
            Alias = $"INST_{_draft.NiMaxInstruments.Count + 1}",
            InstrumentType = "VISA",
            VisaResource = string.IsNullOrWhiteSpace(PropResourceCombo.Text) ? "" : PropResourceCombo.Text.Trim(),
            ChannelOrSlot = "CH1",
            StatusText = "Not Probed",
        };
        _draft.NiMaxInstruments.Add(item);
        RefreshGridSafely(NiMaxGrid);
        NiMaxGrid.SelectedItem = item;
        NiMaxGrid.ScrollIntoView(item);
        RebuildSystemTree();
        RefreshModeAndConflictBadges();
        AppendTrace("ADD", $"Added instrument alias {item.Alias}");
    }

    private void OnRemoveInstrument(object sender, RoutedEventArgs e)
    {
        if (NiMaxGrid.SelectedItem is not NiMaxInstrumentConfig item) return;
        _draft.NiMaxInstruments.Remove(item);
        RefreshGridSafely(NiMaxGrid);
        RebuildSystemTree();
        RefreshModeAndConflictBadges();
        AppendTrace("DEL", $"Removed instrument {item.Alias}");
    }

    private void OnSyncFromMirrors(object sender, RoutedEventArgs e)
    {
        _draft.SyncNiMaxFromMirrors();
        RefreshDraft();
        RefreshGridSafely(NiMaxGrid);
        LoadSelectedInstrumentToProperties();
        RebuildSystemTree();
        AppendTrace("SYNC", "Synced from Config bottom 8 instrument boxes into NI-MAX instrument list.");
    }

    private void OnSyncToMirrors(object sender, RoutedEventArgs e)
    {
        RefreshDraft();
        LoadSelectedInstrumentToProperties();
        AppendTrace("SYNC", "Updated the draft instrument addresses.");
    }

    private void OnNiMaxCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            RefreshDraft();
            LoadSelectedInstrumentToProperties();
            RebuildSystemTree();
        });
    }

    private void OnStationCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            RefreshDraft();
            RebuildSystemTree();
        });
    }

    private void OnAutoAssignStations(object sender, RoutedEventArgs e)
    {
        _draft.ResetDefaultStationBindings();
        StationBindingGrid.ItemsSource = _draft.StationBindings;
        RefreshDraft();
        RefreshGridSafely(StationBindingGrid);
        RebuildSystemTree();
        RefreshIniPreviewFromBindings();
        AppendTrace("BIND", "Auto-assigned conflict-free Power, DMM, Collector, RSU, CAN, LIN, and Switch channels for Module 1 ~ Module 6.");
    }

    private void OnImportIni(object sender, RoutedEventArgs e)
    {
        var initialDir = ResolveIniDirectory();
        var dlg = new OpenFileDialog
        {
            Title = "Import 34922A.ini Station DMM Channel Mapping",
            Filter = "INI Config File (*.ini)|*.ini|All Files (*.*)|*.*",
            InitialDirectory = initialDir,
        };
        if (dlg.ShowDialog(this) != true) return;

        ApplyIniFile(dlg.FileName);
    }

    private void OnLoadIniFileIntoPreview(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open 34922A.ini Channel Mapping File",
            Filter = "INI Config File (*.ini)|*.ini|All Files (*.*)|*.*",
            InitialDirectory = ResolveIniDirectory(),
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            IniPathBox.Text = dlg.FileName;
            IniPreviewBox.Text = File.ReadAllText(dlg.FileName);
            AppendTrace("INI", $"Loaded file preview: {dlg.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to read INI file:\n{ex.Message}", "NI-MAX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnGenerateIniPreview(object sender, RoutedEventArgs e) => RefreshIniPreviewFromBindings();

    private void OnApplyIniPreview(object sender, RoutedEventArgs e)
    {
        var count = _draft.ImportStationBindingsFrom34922AIni(IniPreviewBox.Text);
        if (count == 0)
        {
            MessageBox.Show(this, "No [DUT1]..[DUT6] channel mappings parsed from preview text.", "34922A.ini Parse", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!string.IsNullOrWhiteSpace(IniPathBox.Text))
            _draft.PowerConfigPath = IniPathBox.Text.Trim();
        RefreshDraft();
        RefreshGridSafely(StationBindingGrid);
        RebuildSystemTree();
        AppendTrace("INI", $"Updated DMM channel mappings for {count} stations from 34922A.ini text.");
    }

    private void ApplyIniFile(string filePath)
    {
        try
        {
            var content = File.ReadAllText(filePath);
            var count = _draft.ImportStationBindingsFrom34922AIni(content);
            if (count == 0)
            {
                MessageBox.Show(this, "No [DUT1]..[DUT6] channel mapping sections found in file.", "Import 34922A.ini", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _draft.PowerConfigPath = filePath;
            IniPathBox.Text = filePath;
            IniPreviewBox.Text = content;
            RefreshDraft();
            RefreshGridSafely(StationBindingGrid);
            RebuildSystemTree();
            AppendTrace("INI", $"Imported DMM mappings for {count} stations from {Path.GetFileName(filePath)}.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to import 34922A.ini:\n{ex.Message}", "Import 34922A.ini", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LoadInitialIniPreview()
    {
        var configured = (_draft.PowerConfigPath ?? "").Trim();
        var candidates = new[]
        {
            configured,
            string.IsNullOrWhiteSpace(configured) ? "" : Path.Combine(AppContext.BaseDirectory, configured),
            Path.Combine(AppContext.BaseDirectory, "data", "34922A.ini"),
        };
        var found = candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
        if (found is not null)
        {
            try
            {
                IniPathBox.Text = found;
                IniPreviewBox.Text = File.ReadAllText(found);
                return;
            }
            catch
            {
                // 读取失败时回退到由当前绑定生成预览
            }
        }
        IniPathBox.Text = string.IsNullOrWhiteSpace(configured) ? "data\\34922A.ini" : configured;
        RefreshIniPreviewFromBindings();
    }

    private void RefreshIniPreviewFromBindings()
    {
        var sb = new StringBuilder();
        sb.AppendLine("; 34922A channel mapping preview generated from current 6-station bindings");
        for (var i = 0; i < _draft.StationBindings.Count; i++)
        {
            var b = _draft.StationBindings[i];
            sb.AppendLine($"[DUT{i + 1}]");
            sb.AppendLine($"Channels = {b.DmmChannelSpec}");
            sb.AppendLine();
        }
        IniPreviewBox.Text = sb.ToString();
    }

    private string ResolveIniDirectory()
    {
        var dir = Path.GetDirectoryName(_draft.PowerConfigPath);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) return dir;
        var baseData = Path.Combine(AppContext.BaseDirectory, "data");
        return Directory.Exists(baseData) ? baseData : AppContext.BaseDirectory;
    }

    private void OnValidateConflicts(object sender, RoutedEventArgs e)
    {
        RefreshModeAndConflictBadges();
        var warnings = _draft.ValidateStationBindings(_vm.Stations.Select(s => s.Enabled));
        if (warnings.Count == 0)
        {
            MessageBox.Show(this, "No Power, DMM, Collector, RSU, CAN, LIN, Switch, or DAQ conflicts across all enabled stations.",
                "NI-MAX Conflict Check", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            MessageBox.Show(this, string.Join("\n", warnings),
                $"Found {warnings.Count} conflict(s)", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnExportUts(object sender, RoutedEventArgs e)
    {
        RefreshDraft();
        var dlg = new SaveFileDialog
        {
            Title = "Export NI-MAX & Bench Config",
            Filter = "Bench Config (*.uts.json)|*.uts.json|JSON File (*.json)|*.json",
            FileName = string.IsNullOrWhiteSpace(_draft.SelectedTestConfigPath)
                ? "bench_config.uts.json"
                : Path.GetFileName(_draft.SelectedTestConfigPath),
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            _draft.SelectedTestConfigPath = dlg.FileName;
            ConfigStore.WriteAllTextAtomic(dlg.FileName, JsonSerializer.Serialize(_draft, ConfigStore.JsonOptions));
            AppendTrace("SAVE", $"Exported bench config file: {dlg.FileName}");
        }
        catch (Exception ex)
        {
            AppendTrace("ERR", $"Failed to export bench config: {ex.Message}");
            MessageBox.Show(this, "Failed to export bench config:\n" + ex.Message, "NI-MAX", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnQuickCmdClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string cmd })
        {
            TestCmdBox.Text = cmd;
            TestCmdBox.Focus();
            TestCmdBox.CaretIndex = cmd.Length;
        }
    }

    private async void OnTestCmdBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var isQuery = TestCmdBox.Text.Trim().EndsWith('?');
        await RunTestPanelCommandAsync(isQuery);
    }

    private async void OnTestPanelQuery(object sender, RoutedEventArgs e) => await RunTestPanelCommandAsync(isQuery: true);
    private async void OnTestPanelWrite(object sender, RoutedEventArgs e) => await RunTestPanelCommandAsync(isQuery: false);

    private async Task RunTestPanelCommandAsync(bool isQuery)
    {
        if (_selectedInstrument is null)
        {
            AppendTrace("WARN", "Select an instrument from the list before sending a VISA Test Panel command.");
            return;
        }

        var cmd = TestCmdBox.Text.Trim();
        if (cmd.Length == 0) return;

        QueryBtn.IsEnabled = false;
        WriteBtn.IsEnabled = false;
        try
        {
            AppendTrace(isQuery ? "TX?" : "TX>", $"[{_selectedInstrument.Alias}] {cmd}");
            var resp = await NiMaxInstrumentManager.ExecuteTestCommandAsync(
                _selectedInstrument, cmd, isQuery, false, draftAliases: _draft.NiMaxInstruments);
            AppendTrace("RX<", resp);
            RefreshGridSafely(NiMaxGrid);
            LoadSelectedInstrumentToProperties();
        }
        catch (Exception ex)
        {
            AppendTrace("ERR", ex.Message);
        }
        finally
        {
            QueryBtn.IsEnabled = true;
            WriteBtn.IsEnabled = true;
        }
    }

    private void OnClearTrace(object sender, RoutedEventArgs e) => IoTraceBox.Clear();

    private void AppendTrace(string tag, string message)
    {
        const int maxTraceChars = 128 * 1024;
        var line = $"[{DateTime.Now:HH:mm:ss}] [{tag}] {message}{Environment.NewLine}";
        if (IoTraceBox.Text.Length + line.Length > maxTraceChars)
        {
            var kept = IoTraceBox.Text;
            var keepStart = Math.Max(0, kept.Length - maxTraceChars / 2);
            var nl = kept.IndexOf('\n', keepStart);
            IoTraceBox.Text = (nl >= 0 ? kept[(nl + 1)..] : kept[keepStart..]) + line;
        }
        else
        {
            IoTraceBox.AppendText(line);
        }
        IoTraceBox.ScrollToEnd();
    }

    private void RefreshDraft()
    {
        _draft.EnsureStationBts();
        _draft.SyncMirrorsFromNiMax();
        RefreshModeAndConflictBadges();
    }

    private void OnApplyAndClose(object sender, RoutedEventArgs e)
    {
        if (!NiMaxGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !NiMaxGrid.CommitEdit(DataGridEditingUnit.Row, true) ||
            !StationBindingGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !StationBindingGrid.CommitEdit(DataGridEditingUnit.Row, true))
            return;
        RefreshDraft();
        var warnings = _draft.ValidateStationBindings(_vm.Stations.Select(s => s.Enabled));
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

        var saved = CopyConfig(_draft);
        var uts = _vm.Project.Uts;
        uts.NiMaxInstruments = saved.NiMaxInstruments;
        uts.StationBindings = saved.StationBindings;
        uts.PowerConfigPath = saved.PowerConfigPath;
        uts.SelectedTestConfigPath = saved.SelectedTestConfigPath;
        _vm.CurrentBench.ApplyUtsStationBindings(uts, _vm.Project.Stations, overwriteCanChannels: true);
        _vm.MarkProjectDirty();
        CloseSafely(true);
    }

    private void OnCancelClose(object sender, RoutedEventArgs e) => CloseSafely(false);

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
}
