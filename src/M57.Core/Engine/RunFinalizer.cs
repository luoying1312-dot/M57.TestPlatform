using M57.Core.Data;
using M57.Core.Models;

namespace M57.Core.Engine;

/// <summary>
/// 把一次运行写入结果库。失败只记在 <see cref="RunRecord.PersistenceError"/>，
/// 不往测量结果里追加伪步骤，因此不会用改写 DUT 结论来掩盖写入失败。
/// </summary>
internal static class RunFinalizer
{
    public static bool TryPersist(ResultStore? store, RunRecord run, Action<string>? onError)
    {
        if (store is null)
            return true;

        try
        {
            store.SaveRun(run);
            run.Persisted = true;
            run.PersistenceError = null;
            return true;
        }
        catch (Exception e)
        {
            run.Persisted = false;
            run.PersistenceError = e.GetType().Name + ": " + e.Message;
            onError?.Invoke("Could not save test results: " + run.PersistenceError);
            return false;
        }
    }
}
