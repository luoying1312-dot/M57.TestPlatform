namespace M57.Core.Engine;

/// <summary>记录尚未确认完成的硬件断电/继电器复位要求。</summary>
public sealed record PendingHardwareShutdown(
    bool PowerOff,
    bool RelaysOff,
    string Reason,
    IReadOnlyList<string>? CommandRelayLines = null);

/// <summary>
/// 跟踪测试结束后的硬件关断状态，确保电源或继电器关断失败时阻断应用正常退出，
/// 并在用户选择重试退出时重新执行硬件关断确认。
/// </summary>
public sealed class SafeShutdownTracker
{
    private readonly object _sync = new();
    private PendingHardwareShutdown? _pending;
    private long _attemptVersion;

    public PendingHardwareShutdown? Pending
    {
        get { lock (_sync) return _pending; }
    }

    public bool HasPendingFailure => Pending is not null;

    /// <summary>记录一次硬件关断尝试的结果：成功则清除待处理状态，失败则保留以便退出流程阻断并重试。</summary>
    public void RecordAttempt(bool succeeded, bool powerOff, bool relaysOff, string failureReason,
        IReadOnlyList<string>? commandRelayLines = null)
    {
        lock (_sync)
        {
            _attemptVersion++;
            _pending = succeeded
                ? null
                : new PendingHardwareShutdown(powerOff, relaysOff, failureReason, commandRelayLines?.ToArray());
        }
    }

    /// <summary>
    /// 在应用退出释放设备前调用：先等待在途测试完成安全中止与断电；
    /// 若存在未确认完成的硬件关断（且本次退出尚未对其发起过重试），立即重试一次；
    /// 若仍未确认关断成功，抛出异常以阻断退出并触发窗口重试提示。
    /// </summary>
    public async Task EnsureHardwareShutdownBeforeExitAsync(
        Task? activeRunCompletion,
        Action requestStop,
        Func<PendingHardwareShutdown, Task<bool>> retryShutdown,
        Action<string>? reportStatus = null)
    {
        long versionBefore;
        lock (_sync) versionBefore = _attemptVersion;

        if (activeRunCompletion is not null)
        {
            reportStatus?.Invoke("Exiting: waiting for test abort and safe power-off...");
            requestStop();
            await activeRunCompletion;
        }

        PendingHardwareShutdown? pending;
        bool attemptedDuringWait;
        lock (_sync)
        {
            pending = _pending;
            attemptedDuringWait = _attemptVersion != versionBefore;
        }

        if (pending is null)
            return;

        if (!attemptedDuringWait)
        {
            reportStatus?.Invoke("Exiting: retrying hardware power-off and relay reset...");
            bool retriedOk;
            try
            {
                retriedOk = await retryShutdown(pending);
            }
            catch (Exception ex)
            {
                RecordAttempt(false, pending.PowerOff, pending.RelaysOff,
                    $"{pending.Reason} Retry error: {ex.Message}", pending.CommandRelayLines);
                reportStatus?.Invoke("Hardware shutdown incomplete");
                throw new InvalidOperationException($"{pending.Reason} Retry error: {ex.Message}", ex);
            }

            RecordAttempt(retriedOk, pending.PowerOff, pending.RelaysOff, pending.Reason, pending.CommandRelayLines);
            if (retriedOk)
                return;
        }

        var stillPending = Pending;
        if (stillPending is not null)
        {
            reportStatus?.Invoke("Hardware shutdown incomplete");
            throw new InvalidOperationException(stillPending.Reason);
        }
    }
}
