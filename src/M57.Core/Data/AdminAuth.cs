namespace M57.Core.Data;

/// <summary>管理员密码操作的结果。界面确认两次输入不一致时使用 <see cref="PasswordMismatch"/>。</summary>
public enum AdminAuthResult
{
    Success,
    InvalidFormat,
    PasswordMismatch,
    AlreadyConfigured,
    NotConfigured,
    CredentialCorrupt,
    WrongPassword,
    LockedOut,
    ElevationRequired,
    WriteFailed,
}

/// <summary>磁盘上的管理员凭据状态。损坏不等于未设置，不能据此重写初始密码。</summary>
public enum AdminCredentialState
{
    NotConfigured,
    Configured,
    Corrupt,
}

/// <summary>报告和界面使用的角色标签。调试授权不读取这些字符串。</summary>
public static class UserRoles
{
    public const string Operator = "Operator";
    public const string Admin = "Admin";
}
