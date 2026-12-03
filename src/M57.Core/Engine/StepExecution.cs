using M57.Core.Models;

namespace M57.Core.Engine;

/// <summary>
/// 等待测试项执行器结束。步骤超时或被中止后不立即丢下执行器：先给它一段时间响应取消、做完收尾，
/// 免得它和下一步或执行结束时的收尾（回默认会话、关闭脚本 CAN 通道等）同时操作同一台设备。
/// </summary>
internal static class StepExecution
{
    /// <summary>步骤取消后等执行器停下来的默认时长，覆盖丰柯 DoIP 连接这类不能中途取消的库调用（约 6 s）。</summary>
    public static readonly TimeSpan DefaultStopGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 等 <paramref name="execution"/> 结束。执行器在 <paramref name="stepCt"/> 取消前结束时原样抛出它的异常；
    /// 取消后不抛出，返回 false 表示它在 <paramref name="stopGrace"/> 内没有停下来、仍在后台运行。
    /// 调用方随后检查令牌，按超时或中止记录结果。
    /// </summary>
    public static async Task<bool> WaitAsync(Task execution, CancellationToken stepCt, TimeSpan stopGrace)
    {
        try
        {
            await execution.WaitAsync(stepCt).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (stepCt.IsCancellationRequested && !execution.IsCompleted)
        {
        }
        try
        {
            await execution.WaitAsync(stopGrace).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!execution.IsCompleted)
        {
            // 之后它抛出的异常没人再等，标记为已观察，免得触发 UnobservedTaskException
            _ = execution.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return false;
        }
        catch (Exception)
        {
            // 执行器响应取消时抛出的异常（OperationCanceledException、超时等）不单独处理，按步骤超时 / 中止记录
        }
        return true;
    }

    /// <summary>
    /// 换一个结果对象给执行记录用：没有停下来的执行器还拿着原来的对象，之后再写也不会改动已经记录、入库和出报告的结果。
    /// 已经得到的测量值和原始报文复制过来，便于排查。
    /// </summary>
    public static TestResult Detach(TestResult running)
    {
        var copy = new TestResult
        {
            ItemId = running.ItemId, Name = running.Name, Category = running.Category, Group = running.Group,
            Section = running.Section, StartTime = running.StartTime, Status = TestStatus.Running,
        };
        try
        {
            copy.Measurements.AddRange(running.Measurements.ToArray().Where(m => m is not null));
            copy.Raw.AddRange(running.Raw.ToArray().Where(r => r is not null));
        }
        catch (Exception)
        {
            // 执行器可能正在同时改这两个列表；复制不成就只保留步骤本身的结论
        }
        return copy;
    }

    /// <summary>执行器没有停下来时附在结果信息后面的说明。</summary>
    public static string StillRunningNote(TimeSpan stopGrace) =>
        $" The step did not stop within {stopGrace.TotalSeconds:0.#} s after cancellation and may still be using its devices.";
}
