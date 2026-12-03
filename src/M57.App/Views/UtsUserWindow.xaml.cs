using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using M57.App.Localization;
using M57.App.ViewModels;
using M57.Core.Data;

namespace M57.App.Views;

/// <summary>操作员登录窗口（记录操作员署名，支持带本机加盐密码校验的管理员登录与改密）。</summary>
public partial class UtsUserWindow : Window
{
    private static readonly Brush HintBrush = CreateFrozenBrush(0x1D, 0x4E, 0xD8);
    private static readonly Brush ErrorBrush = CreateFrozenBrush(0xDC, 0x26, 0x26);

    private readonly MainViewModel _vm;
    private bool _initializing = true;

    public UtsUserWindow(MainViewModel vm, int initialTabIndex = 0)
    {
        _ = initialTabIndex;
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        var currentName = string.IsNullOrWhiteSpace(vm.OperatorName) ? vm.CurrentUserId : vm.OperatorName;
        OperatorBox.Text = currentName;
        RoleBox.SelectedIndex = vm.AdminSession.IsAuthenticated ? 1 : 0;
        _initializing = false;
        UpdatePasswordPanel();
        OperatorBox.SelectAll();
        OperatorBox.Focus();
    }

    private string SelectedRole => (RoleBox.SelectedItem as ComboBoxItem)?.Tag as string ?? UserRoles.Operator;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void RoleBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        UpdatePasswordPanel();
    }

    private void ChangePasswordCheck_Changed(object sender, RoutedEventArgs e) => UpdatePasswordPanel();

    private void UpdatePasswordPanel()
    {
        if (AdminPasswordPanel is null) return;
        FeedbackText.Text = "";
        var isAdmin = string.Equals(SelectedRole, UserRoles.Admin, StringComparison.OrdinalIgnoreCase);
        AdminPasswordPanel.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        if (!isAdmin) return;

        switch (_vm.AdminSession.Store.GetState())
        {
            case AdminCredentialState.NotConfigured:
                AdminHintText.Text = Loc.F("User.InitAdminPasswordHint", AdminPasswordStore.MinPasswordLength);
                AdminHintText.Foreground = HintBrush;
                AdminHintText.Visibility = Visibility.Visible;
                CurrentPasswordRow.Visibility = Visibility.Collapsed;
                ChangePasswordCheck.Visibility = Visibility.Collapsed;
                NewPasswordPanel.Visibility = Visibility.Visible;
                break;

            case AdminCredentialState.Configured:
                AdminHintText.Visibility = Visibility.Collapsed;
                CurrentPasswordRow.Visibility = Visibility.Visible;
                ChangePasswordCheck.Visibility = Visibility.Visible;
                NewPasswordPanel.Visibility = ChangePasswordCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
                break;

            case AdminCredentialState.Corrupt:
                AdminHintText.Text = Loc.T("User.CredentialCorrupt");
                AdminHintText.Foreground = ErrorBrush;
                AdminHintText.Visibility = Visibility.Visible;
                CurrentPasswordRow.Visibility = Visibility.Collapsed;
                ChangePasswordCheck.Visibility = Visibility.Collapsed;
                NewPasswordPanel.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private bool TryValidateNewPassword(out string next)
    {
        next = NewPasswordBox.Password;
        var confirm = ConfirmPasswordBox.Password;
        if (!AdminPasswordStore.ValidatePasswordFormat(next))
        {
            FeedbackText.Text = Loc.F("User.PasswordTooShort", AdminPasswordStore.MinPasswordLength);
            NewPasswordBox.Focus();
            return false;
        }
        if (!string.Equals(next, confirm, StringComparison.Ordinal))
        {
            FeedbackText.Text = Loc.T("User.PasswordMismatch");
            ConfirmPasswordBox.Focus();
            return false;
        }
        return true;
    }

    private string Describe(AdminAuthResult r) => r switch
    {
        AdminAuthResult.Success => string.Empty,
        AdminAuthResult.InvalidFormat => Loc.F("User.PasswordTooShort", AdminPasswordStore.MinPasswordLength),
        AdminAuthResult.PasswordMismatch => Loc.T("User.PasswordMismatch"),
        AdminAuthResult.AlreadyConfigured => Loc.T("User.AlreadyConfigured"),
        AdminAuthResult.NotConfigured => Loc.T("User.NotConfigured"),
        AdminAuthResult.CredentialCorrupt => Loc.T("User.CredentialCorrupt"),
        AdminAuthResult.WrongPassword => Loc.T("User.PasswordInvalid"),
        AdminAuthResult.LockedOut => FormatLockedOut(),
        AdminAuthResult.ElevationRequired => Loc.T("User.ElevationRequired"),
        AdminAuthResult.WriteFailed => Loc.T("User.WriteFailed"),
        _ => Loc.T("User.WriteFailed"),
    };

    private string FormatLockedOut()
    {
        var seconds = _vm.AdminSession.Store.IsLockedOut(out var remaining)
            ? Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))
            : 1;
        return Loc.F("User.LockedOut", seconds);
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        FeedbackText.Text = "";
        var op = OperatorBox.Text.Trim();
        if (string.IsNullOrEmpty(op))
        {
            FeedbackText.Text = Loc.T("User.OperatorRequired");
            OperatorBox.Focus();
            return;
        }

        if (string.Equals(SelectedRole, UserRoles.Admin, StringComparison.OrdinalIgnoreCase))
        {
            switch (_vm.AdminSession.Store.GetState())
            {
                case AdminCredentialState.Corrupt:
                    FeedbackText.Text = Describe(AdminAuthResult.CredentialCorrupt);
                    return;

                case AdminCredentialState.NotConfigured:
                {
                    if (!TryValidateNewPassword(out var next))
                        return;
                    var set = _vm.AdminSession.InitializeAndLogin(next);
                    if (set != AdminAuthResult.Success)
                    {
                        FeedbackText.Text = Describe(set);
                        return;
                    }
                    break;
                }

                case AdminCredentialState.Configured when ChangePasswordCheck.IsChecked == true:
                {
                    var current = PasswordBox.Password;
                    if (string.IsNullOrEmpty(current))
                    {
                        FeedbackText.Text = Loc.T("User.PasswordRequired");
                        PasswordBox.Focus();
                        return;
                    }
                    if (!TryValidateNewPassword(out var next))
                        return;
                    var changed = _vm.AdminSession.ChangePasswordAndLogin(current, next);
                    if (changed != AdminAuthResult.Success)
                    {
                        FeedbackText.Text = Describe(changed);
                        PasswordBox.SelectAll();
                        PasswordBox.Focus();
                        return;
                    }
                    break;
                }

                case AdminCredentialState.Configured:
                {
                    var current = PasswordBox.Password;
                    if (string.IsNullOrEmpty(current))
                    {
                        FeedbackText.Text = Loc.T("User.PasswordRequired");
                        PasswordBox.Focus();
                        return;
                    }
                    var verified = _vm.AdminSession.Login(current);
                    if (verified != AdminAuthResult.Success)
                    {
                        FeedbackText.Text = Describe(verified);
                        PasswordBox.SelectAll();
                        PasswordBox.Focus();
                        return;
                    }
                    break;
                }
            }
        }
        else
        {
            _vm.AdminSession.Logout();
        }

        _vm.OperatorName = op;
        _vm.CurrentUserId = op;
        Close();
    }
}
