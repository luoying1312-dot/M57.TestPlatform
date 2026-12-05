using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using M57.App.ViewModels;
using M57.App.Views;

namespace M57.App;

public sealed class MissingTelemetryTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is null || value is string text && string.Equals(text, "NaN", StringComparison.OrdinalIgnoreCase)
            ? "—"
            : value;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class StepDurationTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string text)
            return value;

        const string separator = "Hour:";
        const string suffix = "Minute";
        int separatorIndex = text.IndexOf(separator, StringComparison.Ordinal);
        if (separatorIndex < 1 || !text.EndsWith(suffix, StringComparison.Ordinal))
            return text;

        int minutesStart = separatorIndex + separator.Length;
        int minutesLength = text.Length - minutesStart - suffix.Length;
        if (minutesLength < 1 ||
            !long.TryParse(text.AsSpan(0, separatorIndex), NumberStyles.None, CultureInfo.InvariantCulture, out long hours) ||
            !int.TryParse(text.AsSpan(minutesStart, minutesLength), NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
            minutes >= 60)
            return text;

        return FormattableString.Invariant($"{hours:00}:{minutes:00}:00");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _closing;
    private bool _shutdownConfirmed;
    private bool _suppressTreeContextMenu;

    /// <summary>自动化命令行模式（--demo / --shot / --editor / --exit）下抑制退出弹窗。</summary>
    public bool SuppressClosePrompts { get; set; }

    public MainWindow(MainViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        vm.LogsFlushed += Logs_Flushed;
        vm.SidebarGroupActivated += SidebarGroup_Activated;
        vm.ConfirmDiscardChanges = PromptSaveBeforeDiscard;
    }

    private void SidebarGroup_Activated(TestNodeViewModel grp)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (FunctionGroupListBox.Items.Contains(grp))
                FunctionGroupListBox.ScrollIntoView(grp);
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private ScriptEditorWindow? _scriptEditor;

    /// <summary>打开脚本编辑窗口（只开一个）。不挡住主界面，方便边改边看执行日志。</summary>
    private void EditScript_Click(object sender, RoutedEventArgs e) => OpenScriptEditor();

    public ScriptEditorWindow? OpenScriptEditor()
    {
        if (_scriptEditor is not null)
        {
            _scriptEditor.Activate();
            return _scriptEditor;
        }
        var path = _vm.EditableScriptPath;
        if (path.Length == 0 || !System.IO.File.Exists(path))
        {
            MessageBox.Show(this, "No script loaded for editing; click 'Load Script' first.", "Edit Script", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        try
        {
            _scriptEditor = new ScriptEditorWindow(new ScriptEditorViewModel(_vm, path)) { Owner = this };
            _scriptEditor.Closed += (_, _) => _scriptEditor = null;
            _scriptEditor.Show();
        }
        catch (Exception error)
        {
            _scriptEditor = null;
            MessageBox.Show(this, "Failed to open script: " + error.Message, "Edit Script", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        return _scriptEditor;
    }

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        _vm.SelectedNode = e.NewValue as TestNodeViewModel;

    private void Tree_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _suppressTreeContextMenu = false;
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Right) ||
            FindClickedTreeItem(e.OriginalSource) is not { DataContext: TestNodeViewModel { IsItem: true } node } container) return;

        var modifiers = Keyboard.Modifiers;
        var control = (modifiers & ModifierKeys.Control) != 0;
        if (control && (modifiers & ModifierKeys.Shift) != 0)
        {
            _vm.SelectTestItemRange(node);
            e.Handled = true;
        }
        else if (control && e.ChangedButton == MouseButton.Right)
        {
            _vm.ToggleTestItemSelection(node);
            e.Handled = true;
        }
        else if (e.ChangedButton == MouseButton.Left || !node.IsMultiSelected)
        {
            _vm.ClearTestItemSelection(node);
        }

        if (e.ChangedButton == MouseButton.Right) _suppressTreeContextMenu = e.Handled;
        if (e.Handled || e.ChangedButton == MouseButton.Right) FocusTreeItem(container);
    }

    private TreeViewItem? FindClickedTreeItem(object source)
    {
        for (var element = source as DependencyObject; element is not null && element != Tree;)
        {
            if (element is ButtonBase) return null;
            if (element is TreeViewItem item) return item;
            element = element switch
            {
                FrameworkContentElement content => content.Parent,
                Visual or Visual3D => VisualTreeHelper.GetParent(element),
                _ => LogicalTreeHelper.GetParent(element),
            };
        }
        return null;
    }

    private void Tree_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        const ModifierKeys range = ModifierKeys.Control | ModifierKeys.Shift;
        if ((modifiers & range) == range && e.Key is Key.Up or Key.Down)
        {
            if (_vm.ExtendTestItemRange(e.Key == Key.Up ? -1 : 1) is { } node)
            {
                if (FindTreeContainer(node) is { } container) FocusTreeItem(container);
                else node.IsSelected = true;
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Escape)
        {
            _vm.ClearTestItemSelection(_vm.SelectedNode);
        }
        else if (modifiers == ModifierKeys.None && e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            _vm.ClearTestItemSelection();
        }
    }

    private TreeViewItem? FindTreeContainer(TestNodeViewModel node)
    {
        var path = new Stack<TestNodeViewModel>();
        for (TestNodeViewModel? item = node; item is not null; item = item.Parent) path.Push(item);
        ItemsControl owner = Tree;
        while (path.TryPop(out var item))
        {
            if (owner.ItemContainerGenerator.ContainerFromItem(item) is not TreeViewItem container) return null;
            owner = container;
        }
        return owner as TreeViewItem;
    }

    private static void FocusTreeItem(TreeViewItem container)
    {
        container.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
        container.Focus();
        container.BringIntoView();
    }

    private void Tree_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_suppressTreeContextMenu || (Keyboard.Modifiers & ModifierKeys.Control) != 0) e.Handled = true;
        _suppressTreeContextMenu = false;
    }

    private void TestItemMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu { PlacementTarget: FrameworkElement { DataContext: TestNodeViewModel node } } menu &&
            menu.Items[0] is MenuItem run)
            run.Header = _vm.GetTreeRunLabel(node);
    }

    private async void TestItem_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not FrameworkElement { DataContext: TestNodeViewModel { IsItem: true } node }) return;
        e.Handled = true;
        _vm.InspectItem(node);
        var parameters = new TestItemParametersWindow { Owner = this, DataContext = _vm };
        if (parameters.ShowDialog() == true)
        {
            try
            {
                await _vm.RunNodeCommand.ExecuteAsync(node);
            }
            catch (Exception ex)
            {
                _vm.RunInfoText = "Failed to run test item: " + ex.Message;
                MessageBox.Show(this, "Failed to run test item:\n" + ex.Message, App.DisplayName, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    /// <summary>日志实时滚动到最新一行。</summary>
    private void Logs_Flushed()
    {
        if (!_vm.AutoScroll || _vm.Logs.Count == 0 || !LogGrid.IsVisible) return;
        LogGrid.ScrollIntoView(_vm.Logs[^1]);
    }

    private void HistoryGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.LoadHistoryCommand.CanExecute(null)) _vm.LoadHistoryCommand.Execute(null);
    }

    private StationStepCell? SelectedMatrixCell()
    {
        if (StationMatrixGrid.SelectedCells.Count == 0) return null;
        var cellInfo = StationMatrixGrid.SelectedCells[0];
        if (cellInfo.Item is not StationMatrixRow row) return null;
        var stationIdx = cellInfo.Column.DisplayIndex - 3;
        return stationIdx >= 0 && stationIdx < row.Cells.Count ? row.Cells[stationIdx] : null;
    }

    private void StationMatrixGrid_SelectedCellsChanged(object sender, SelectedCellsChangedEventArgs e)
    {
        if (SelectedMatrixCell() is { } cell) _vm.SelectMatrixCell(cell);
    }

    private void StationMatrixGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedMatrixCell() is not { } cell) return;
        _vm.SelectMatrixCell(cell);
        _vm.SelectedTab = MainViewModel.ResultsTabIndex;
    }

    private void ModuleTraceGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid { SelectedItem: MeasurementTraceRow { ParentRow: { } row } })
        {
            _vm.SelectedResult = row;
            _vm.SelectedTab = MainViewModel.ResultsTabIndex;
        }
    }

    private void UserButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } btn)
        {
            menu.PlacementTarget = btn;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void DisplayButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } btn)
        {
            menu.PlacementTarget = btn;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void ConfigButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsRunning || _vm.IsShuttingDown) return;
        new UtsConfigWindow(_vm) { Owner = this }.ShowDialog();
    }

    private void ManualButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsRunning || _vm.IsShuttingDown) return;
        new UtsManualWindow(_vm) { Owner = this }.ShowDialog();
    }

    private void ModuleTabDebugMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Parent: ContextMenu { PlacementTarget: TabItem tab } } &&
            int.TryParse(tab.Tag?.ToString(), out var idx))
        {
            OpenDebugWindowForStation(idx);
        }
    }

    private void DebugStationButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int idx })
        {
            if (idx >= 0 && idx < _vm.Stations.Count)
                _vm.SelectedStation = _vm.Stations[idx];
            OpenDebugWindowForStation(idx);
        }
    }

    private void OpenDebugWindowForStation(int? stationIndex)
    {
        var denial = _vm.DebugEntryDenial();
        if (denial is not null)
        {
            MessageBox.Show(this, denial, M57.App.Localization.Loc.T("Debug.PermissionTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var target = stationIndex ?? 0;
        var existing = Application.Current.Windows.OfType<UtsDebugWindow>()
            .FirstOrDefault(w => w.StationIndex == target);
        if (existing is not null)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        new UtsDebugWindow(_vm, stationIndex) { Owner = this }.Show();
    }

    private void OpenDisplayRelay_Click(object sender, RoutedEventArgs e) =>
        new UtsDisplayRelayWindow(() => _vm.ActiveDisplayRsu, () => _vm.IsRunning) { Owner = this }.Show();

    private void OpenScreenDisplay_Click(object sender, RoutedEventArgs e) =>
        new UtsScreenDisplayWindow(() => _vm.AllScriptItems) { Owner = this }.Show();

    private void OpenNiMax_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsRunning || _vm.IsShuttingDown) return;
        new UtsNiMaxWindow(_vm) { Owner = this }.ShowDialog();
    }

    private void OpenUserLogin_Click(object sender, RoutedEventArgs e) =>
        new UtsUserWindow(_vm, 0) { Owner = this }.ShowDialog();

    private void OpenUserChangePass_Click(object sender, RoutedEventArgs e) =>
        new UtsUserWindow(_vm, 1) { Owner = this }.ShowDialog();

    private void OpenUserMgmt_Click(object sender, RoutedEventArgs e) =>
        new UtsUserWindow(_vm, 2) { Owner = this }.ShowDialog();

    private void SelectTabMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && int.TryParse(tag, out var idx))
            _vm.SelectedTab = idx;
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e) => Close();

    private bool? PromptSaveBeforeDiscard()
    {
        if (SuppressClosePrompts) return false;
        var result = MessageBox.Show(
            this,
            "The current project has unsaved changes. Save before continuing?",
            App.DisplayName,
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);
        return result switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null,
        };
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_shutdownConfirmed) return;
        if (_closing)
        {
            e.Cancel = true;
            return;
        }
        if (!SuppressClosePrompts && _vm.IsRunning &&
            MessageBox.Show(this, "A test is currently running. Abort and exit?", App.DisplayName, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        if (!SuppressClosePrompts && !_vm.CanProceedWithProjectChange())
        {
            e.Cancel = true;
            return;
        }
        // 先关闭已打开的非模态子窗口（如脚本编辑器 / 调试窗），若用户取消子窗口保存则中止退出
        if (!SuppressClosePrompts)
        {
            var childWindows = Application.Current.Windows.OfType<Window>()
                .Where(w => !ReferenceEquals(w, this) && w.IsLoaded)
                .ToArray();
            foreach (var child in childWindows)
            {
                child.Close();
                if (child.IsLoaded && child.IsVisible)
                {
                    e.Cancel = true;
                    return;
                }
            }
        }
        // 先取消本次关闭，等连接与仿真器释放完成后再真正退出
        e.Cancel = true;
        _closing = true;
        var prevTitle = Title;
        Title = prevTitle + " — Safe Shutdown...";

        try
        {
            while (true)
            {
                var shutdownTask = _vm.BeginOrGetShutdownTask();
                if (SuppressClosePrompts)
                {
                    await shutdownTask;
                    break;
                }

                var finished = await Task.WhenAny(shutdownTask, Task.Delay(TimeSpan.FromSeconds(10)));
                if (!ReferenceEquals(finished, shutdownTask))
                {
                    var keepWaiting = MessageBox.Show(
                        this,
                        $"Safe stop or device release is still in progress (stage: {_vm.RunInfoText}).\n\nSelect 'Yes' to keep waiting for shutdown; select 'No' to return to main window (will not force exit before hardware power-off is confirmed).",
                        "Waiting for Safe Shutdown",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning,
                        MessageBoxResult.Yes);
                    if (keepWaiting == MessageBoxResult.Yes)
                        continue;

                    _vm.ResetShutdownIfIncomplete();
                    return;
                }

                try
                {
                    await shutdownTask;
                    break;
                }
                catch (Exception ex)
                {
                    var retry = MessageBox.Show(
                        this,
                        $"Exit cleanup failed: {ex.Message}\n\nHardware power-off or device release not confirmed. Select 'Yes' to retry cleanup; select 'No' to return to main window.",
                        "Exit Cleanup Failed",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Error,
                        MessageBoxResult.Yes);
                    _vm.ResetShutdownIfIncomplete();
                    if (retry == MessageBoxResult.Yes)
                        continue;
                    return;
                }
            }

            _shutdownConfirmed = true;
            _vm.LogsFlushed -= Logs_Flushed;
            _vm.SidebarGroupActivated -= SidebarGroup_Activated;
            _vm.ConfirmDiscardChanges = null;
            _vm.FinalizeShutdownLogs();
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            if (SuppressClosePrompts)
            {
                _shutdownConfirmed = true;
                _vm.LogsFlushed -= Logs_Flushed;
                _vm.SidebarGroupActivated -= SidebarGroup_Activated;
                _vm.ConfirmDiscardChanges = null;
                _vm.FinalizeShutdownLogs();
                Application.Current.Shutdown();
            }
            else
            {
                _vm.ResetShutdownIfIncomplete();
                MessageBox.Show(this, $"Exit cleanup error: {ex.Message}", App.DisplayName, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            if (!_shutdownConfirmed)
            {
                _closing = false;
                Title = prevTitle;
            }
        }
    }

    internal void FinishAutomatedShutdown(int exitCode)
    {
        _shutdownConfirmed = true;
        _vm.LogsFlushed -= Logs_Flushed;
        _vm.SidebarGroupActivated -= SidebarGroup_Activated;
        _vm.ConfirmDiscardChanges = null;
        Application.Current.Shutdown(exitCode);
    }
}
