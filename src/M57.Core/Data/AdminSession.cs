namespace M57.Core.Data;

/// <summary>
/// 软件管理员会话。调试授权只看 <see cref="IsAuthenticated"/>，不看可编辑的角色标签。
/// 构造时若传入提升检查且当前进程未提升，首次写入密码会被拒绝。
/// </summary>
public sealed class AdminSession
{
    private readonly Func<bool>? _isElevated;

    public AdminSession(AdminPasswordStore store, Func<bool>? isElevated = null)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
        _isElevated = isElevated;
    }

    public AdminPasswordStore Store { get; }

    public bool IsAuthenticated { get; private set; }

    public event EventHandler? Changed;

    public AdminAuthResult Login(string? password)
    {
        var result = Store.Verify(password);
        if (result != AdminAuthResult.Success)
            return result;
        IsAuthenticated = true;
        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public void Logout()
    {
        if (!IsAuthenticated)
            return;
        IsAuthenticated = false;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>未提升时返回 <see cref="AdminAuthResult.ElevationRequired"/>，不写文件。成功后进入已登录状态。</summary>
    public AdminAuthResult InitializeAndLogin(string? password)
    {
        if (_isElevated is not null && !_isElevated())
            return AdminAuthResult.ElevationRequired;
        return Complete(Store.SetInitialPassword(password));
    }

    /// <summary>校验当前密码并写入新密码。成功后进入已登录状态。</summary>
    public AdminAuthResult ChangePasswordAndLogin(string? current, string? next) =>
        Complete(Store.ChangePassword(current, next));

    private AdminAuthResult Complete(AdminAuthResult result)
    {
        if (result != AdminAuthResult.Success)
            return result;
        IsAuthenticated = true;
        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }
}
