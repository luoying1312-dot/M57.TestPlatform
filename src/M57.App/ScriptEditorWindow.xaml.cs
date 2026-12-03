using System.ComponentModel;
using System.Data;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using M57.App.ViewModels;

namespace M57.App;

/// <summary>脚本编辑与单步调试窗口。</summary>
public partial class ScriptEditorWindow : Window
{
    private readonly ScriptEditorViewModel _vm;

    public ScriptEditorWindow(ScriptEditorViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        InputBindings.Add(new KeyBinding(vm.SaveCommand, Key.S, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(vm.SendRowCommand, Key.F5, ModifierKeys.None));
    }

    /// <summary>
    /// 命令行演示（--editor 工作表:行号[,行号…]）：依次选中这些行并发送，用于冒烟验证和截图。行号与 Excel 里一致（第 2 行是第一步）。
    /// </summary>
    public async Task DemoAsync(string target)
    {
        var parts = target.Split(':', 2);
        var tab = _vm.Sheets.FirstOrDefault(s => s.Name.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
        if (tab is null) return;
        _vm.SelectedSheet = tab;
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (parts.Length < 2) return;
        foreach (var text in parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(text, out var row) || row < 2 || row - 2 >= tab.View.Count) continue;
            _vm.SelectedItem = tab.View[row - 2];
            Grid.ScrollIntoView(_vm.SelectedItem);
            await _vm.SendRowCommand.ExecuteAsync(null);
        }
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    /// <summary>表头显示脚本里的列名（内部列名是 C0、C1…）。</summary>
    private void Grid_AutoGeneratingColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (Grid.ItemsSource is DataView view && view.Table?.Columns[e.PropertyName] is { } column)
            e.Column.Header = column.Caption;
    }

    private void OutputBox_TextChanged(object sender, TextChangedEventArgs e) => OutputBox.ScrollToEnd();

    private void RemoveGroup_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedSheet is not { Kind: "Group" } tab)
        {
            MessageBox.Show(this, "Select a group sheet on the left first. Configuration, Command Dictionary, and Check sheets cannot be deleted.", "Delete Group", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var answer = MessageBox.Show(this, $"Delete group '{tab.Name}' and its {tab.Table.Rows.Count} rows?\nBefore saving, you can close the window to discard changes.", "Delete Group",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer == MessageBoxResult.OK) _vm.RemoveSelectedGroup();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        Grid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_vm.IsDirty)
        {
            var answer = MessageBox.Show(this, "The script has unsaved changes. Save before closing?", "Script Editor", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) { e.Cancel = true; return; }
            if (answer == MessageBoxResult.Yes)
            {
                // 保存是异步的：先取消这次关闭，保存成功后再关
                e.Cancel = true;
                _ = SaveThenCloseAsync();
                return;
            }
        }
        base.OnClosing(e);
    }

    private async Task SaveThenCloseAsync()
    {
        await _vm.SaveCommand.ExecuteAsync(null);
        if (!_vm.IsDirty) Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.OnClosed();
        base.OnClosed(e);
    }
}
