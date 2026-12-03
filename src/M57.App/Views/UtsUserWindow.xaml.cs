using System.Windows;
using M57.App.ViewModels;

namespace M57.App.Views;

/// <summary>操作员登记窗口（仅记录测试报告与日志的操作员署名，无权限控制用途）。</summary>
public partial class UtsUserWindow : Window
{
    private readonly MainViewModel _vm;

    public UtsUserWindow(MainViewModel vm, int initialTabIndex = 0)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        OperatorBox.Text = string.IsNullOrWhiteSpace(vm.OperatorName) ? vm.CurrentUserId : vm.OperatorName;
        OperatorBox.SelectAll();
        OperatorBox.Focus();
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        var op = OperatorBox.Text.Trim();
        if (string.IsNullOrEmpty(op))
        {
            FeedbackText.Text = "Please enter operator name";
            return;
        }
        _vm.OperatorName = op;
        _vm.CurrentUserId = op;
        _vm.CurrentUserRole = "Operator";
        Close();
    }
}
