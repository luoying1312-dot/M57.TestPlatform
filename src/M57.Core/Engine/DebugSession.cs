namespace M57.Core.Engine;

/// <summary>
/// 调试命令授权。生产环境由 <see cref="M57.Core.Data.AdminSession"/> 的密码校验结果决定是否放行。
/// 操作员名称、<c>CurrentUserRole</c>、<c>AccessLevel</c> 仍只是可编辑标签，不能实现此接口。
/// 自动运行、仿真和调试会话结束后的设备清理不查询此接口。
/// </summary>
public interface IDebugAuthorization
{
    /// <summary>返回 null 表示允许调试命令。非 null 是给操作者看的拒绝原因。</summary>
    string? GetDenialReason();
}

/// <summary>
/// 没有经过 AdminSession 密码校验的管理员身份。调试窗口和调试命令默认拒绝。
/// CurrentUserRole 只是标签，不构成凭据，也不引入默认口令。
/// </summary>
public sealed class NoTrustedAdministratorAuthorization : IDebugAuthorization
{
    public static NoTrustedAdministratorAuthorization Instance { get; } = new();

    public const string Reason =
        "Debug commands require a trusted administrator credential verified by AdminSession. This installation has none. " +
        "Operator name, CurrentUserRole, and AccessLevel are editable labels and are not credentials.";

    public string? GetDenialReason() => Reason;
}

/// <summary>测试或外部宿主注入的授权状态。可在会话打开后改为拒绝。</summary>
public sealed class CallbackDebugAuthorization : IDebugAuthorization
{
    public CallbackDebugAuthorization(Func<string?>? denial = null) => Denial = denial ?? (() => null);

    public Func<string?> Denial { get; set; }

    public string? GetDenialReason() => Denial();
}

/// <summary>进入调试的结果。没有会话时不得发送命令，也不要恢复工位。</summary>
public readonly record struct DebugEntry(bool StationPaused, DebugSession? Session, string? DenialReason)
{
    public bool Accepted => Session is not null && string.IsNullOrEmpty(DenialReason);
}

/// <summary>一次工位调试会话。停止或关窗后 Id 即失效，之后获锁的命令不得再碰驱动。</summary>
public sealed class DebugSession
{
    internal DebugSession(TestEngine engine, long id)
    {
        Engine = engine;
        Id = id;
    }

    public TestEngine Engine { get; }
    public long Id { get; }
    public bool IsCurrent => Engine.IsDebugSessionCurrent(Id);
}

/// <summary>调试命令在获锁后的结果。拒绝时 <see cref="Value"/> 没有意义，驱动未被调用。</summary>
public sealed class DebugCommandResult<T>
{
    public bool Accepted { get; init; }
    public bool Denied { get; init; }
    public T? Value { get; init; }
    public string Reason { get; init; } = "";

    public static DebugCommandResult<T> Ok(T value) => new() { Accepted = true, Value = value };

    public static DebugCommandResult<T> Reject(string reason, bool denied = false) =>
        new() { Reason = reason, Denied = denied };
}

/// <summary>
/// 调试会话释放结果。只有清理已经做完才允许恢复自动运行。
/// 超时或清理失败时保留原因，工位继续处于暂停。
/// </summary>
public sealed record DebugReleaseResult(bool ReadyToResume, string Reason, Exception? Error = null)
{
    public static DebugReleaseResult Ready() => new(true, "");
}
