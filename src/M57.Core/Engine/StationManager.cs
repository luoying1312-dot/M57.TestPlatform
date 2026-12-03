using System.Runtime.ExceptionServices;
using M57.Core.Comm.Instruments;
using M57.Core.Data;
using M57.Core.Models;
using M57.Core.Scripts;
using M57.Core.Simulation;

namespace M57.Core.Engine;

/// <summary>一个 DV 工位的运行时：独立的设备连接与执行引擎。</summary>
public sealed class StationRuntime
{
    public required StationConfig Config { get; init; }
    public required DeviceHub Hub { get; init; }
    public required TestEngine Engine { get; init; }
    public RunRecord? LastRun { get; set; }
    public int Index => Config.Index;
}

/// <summary>
/// DV 多工位并行调度：每个启用的工位各自跑一遍 DV/PV 全自动流程，互不阻塞；
/// 程控电源 / 电流表只有一台，由 <see cref="SharedBenchCoordinator"/> 统一协调。
/// </summary>
public sealed class StationManager : IAsyncDisposable
{
    private readonly List<StationRuntime> _stations = new();
    private readonly ResultStore? _store;
    private readonly object _runCtsSync = new();
    private CancellationTokenSource? _runCts;
    private SharedSimulatedBench? _simBench;
    private int _busy;

    public IReadOnlyList<StationRuntime> Stations => _stations;
    public SharedBenchCoordinator Bench { get; private set; } = new(null, null);
    public bool IsRunning => Volatile.Read(ref _busy) != 0;
    public bool Simulated { get; private set; }

    /// <summary>(工位序号, 日志)。工位序号为 -1 表示共享资源（电源）的日志。</summary>
    public event Action<int, LogEntry>? Log;
    public event Action<int, TestItemDefinition>? ItemStarted;
    public event Action<int, TestItemDefinition, TestResult>? ItemFinished;
    /// <summary>(工位序号, 已完成, 总数)。</summary>
    public event Action<int, int, int>? ProgressChanged;
    public event Action<int, RunRecord>? StationFinished;
    /// <summary>工位连接状态变化。</summary>
    public event Action<int>? StateChanged;

    public StationManager(IEnumerable<StationConfig> configs, ResultStore? store = null)
    {
        _store = store;
        foreach (var config in configs)
        {
            var hub = new DeviceHub { Station = config };
            var engine = new TestEngine(hub, store: store);
            var index = config.Index;
            engine.Log += e => Log?.Invoke(index, e);
            engine.ItemStarted += item => ItemStarted?.Invoke(index, item);
            engine.ItemFinished += (item, result) => ItemFinished?.Invoke(index, item, result);
            engine.ProgressChanged += (done, total) => ProgressChanged?.Invoke(index, done, total);
            hub.StateChanged += () => StateChanged?.Invoke(index);
            _stations.Add(new StationRuntime { Config = config, Hub = hub, Engine = engine });
        }
    }

    /// <summary>
    /// 按工程设置准备各工位：仿真模式下为每个工位启动一台仿真 DUT 并挂到同一台仿真电源上；
    /// 实机模式下创建共享的 SCPI 电源 / 电流表（若已启用）。
    /// </summary>
    public async Task PrepareAsync(ProductProfile profile, TestProject project)
    {
        BeginOperation();
        try { await PrepareCoreAsync(profile, project).ConfigureAwait(false); }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private Comm.Instruments.ICurrentMeter? _collector;
    private ScpiBench? _scpiBench;
    private Comm.Rsu.LxiRsuClient? _sharedRsu;

    /// <summary>实机多工位共享的 LXI RSU 实例（未启用或仿真模式下为 null）。</summary>
    public Comm.Rsu.LxiRsuClient? SharedRsu => _sharedRsu;

    private async Task DisposeBenchResourcesAsync()
    {
        try { await Bench.CloseCmw100Async().ConfigureAwait(false); }
        catch (Exception e) { Log?.Invoke(-1, new LogEntry(DateTime.Now, "", "WARN", "Could not close shared CMW100 session: " + e.Message)); }
        (_collector as IDisposable)?.Dispose();
        _collector = null;
        _scpiBench?.Dispose();
        _scpiBench = null;
        _sharedRsu?.Dispose();
        _sharedRsu = null;
    }

    private async Task PrepareCoreAsync(ProductProfile profile, TestProject project)
    {
        var hasNiMax = project.Uts.NiMaxInstruments is { Count: > 0 };
        project.Uts.EnsureStationBts();
        if (hasNiMax)
        {
            project.Uts.SyncMirrorsFromNiMax();
            Comm.Instruments.ScpiSessions.RegisterNiMaxAliases(project.Uts.NiMaxInstruments);
        }
        var benchCfg = _stations.Select(s => s.Hub.Bench).FirstOrDefault(b => b is not null);
        benchCfg?.ApplyUtsStationBindings(project.Uts, _stations.Select(s => s.Config));

        if (project.UseSimulation)
        {
            await DisposeBenchResourcesAsync().ConfigureAwait(false);
            foreach (var s in _stations)
            {
                s.Hub.UseSharedRsu(null);
                if (!s.Hub.Simulated || !ReferenceEquals(s.Hub.SimEcu!.Profile, profile))
                    await s.Hub.StartSimulationAsync(profile, ownBench: false, unitIndex: s.Index).ConfigureAwait(false);
            }
            _simBench ??= new SharedSimulatedBench();
            _simBench.SetUnits(_stations.Where(s => s.Config.Enabled).Select(s => s.Hub.SimEcu!));
            Bench = new SharedBenchCoordinator(_simBench, _simBench);
            Simulated = true;
        }
        else
        {
            foreach (var s in _stations)
            {
                if (s.Hub.Simulated) await s.Hub.StopSimulationAsync().ConfigureAwait(false);
            }
            _simBench = null;

            var config = project.Instruments;
            await DisposeBenchResourcesAsync().ConfigureAwait(false);
            _scpiBench = config.Enabled ? new ScpiBench(config) : null;
            // 电流：丰柯静态电流采集模块按工位分路测量；否则沿用 SCPI 电流表测总电流
            _collector = project.Tooling.UseFkCollector ? DeviceHub.CreateCollector(project.Tooling, project.Tooling.CollectorDutChannel) : null;
            if (benchCfg?.Rsu is { Enabled: true } rsuCfg)
            {
                _sharedRsu = new Comm.Rsu.LxiRsuClient(simulated: false);
                _sharedRsu.ApplyBenchConfig(rsuCfg, benchCfg.FilePath);
                foreach (var s in _stations) s.Hub.UseSharedRsu(_sharedRsu);
            }
            else
            {
                foreach (var s in _stations)
                {
                    s.Hub.UseSharedRsu(null);
                    s.Hub.Rsu.Simulated = true;
                }
            }
            Bench = new SharedBenchCoordinator(
                string.IsNullOrWhiteSpace(config.PowerSupplyAddress) ? null : _scpiBench,
                _collector ?? (string.IsNullOrWhiteSpace(config.MeterAddress) ? null : _scpiBench))
            {
                FirstStationChannel = project.Tooling.CollectorDutChannel,
            };
            Simulated = false;
        }
        Bench.Log += message => Log?.Invoke(-1, new LogEntry(DateTime.Now, "", "INFO", message));
        foreach (var s in _stations) s.Hub.SharedBench = Bench;
    }

    /// <summary>所有启用的工位并行执行 DV/PV 流程，全部结束后返回各工位的记录。</summary>
    public async Task<IReadOnlyList<RunRecord>> RunDvAsync(ProductProfile profile, TestProject project,
        IReadOnlyList<TestItemDefinition> items, CancellationToken cancellationToken = default, TestCycle? cycle = null)
    {
        if (items.Count == 0) return [];
        cancellationToken.ThrowIfCancellationRequested();
        BeginOperation();
        try
        {
            ThrowIfDebugLeaseBlocksRun();
            if (!project.UseSimulation)
                Cmw100Step.ValidateHardwareRun(_stations.Count(station => station.Config.Enabled), items, project.Uts);
            await PrepareCoreAsync(profile, project).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var enabled = _stations.Where(s => s.Config.Enabled).ToList();
            if (enabled.Count == 0) throw new TestSetupException("Enable at least one station");
            if (!project.UseSimulation)
            {
                ValidateEcuAddresses(enabled, profile, project);
                ValidateCollector(enabled, profile, project);
            }

            // 仿真：未启用的工位视为没有接 DUT
            if (_simBench is not null)
            {
                foreach (var s in _stations.Where(s => !s.Config.Enabled)) s.Hub.SimEcu?.SetPower(false);
                _simBench.SetUnits(enabled.Select(s => s.Hub.SimEcu!));
            }
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_runCtsSync) _runCts = runCts;
            var runToken = runCts.Token;

            Bench.BeginRun(enabled.Select(s => s.Index), runToken);
            Log?.Invoke(-1, new LogEntry(DateTime.Now, "", "INFO",
                $"===== DV/PV parallel run: {enabled.Count} stations ({string.Join(", ", enabled.Select(s => s.Config.Name))}), shared supply {(Bench.HasPowerSupply ? "configured" : "unconfigured")} ====="));

            var tasks = enabled.Select(s => Task.Run(async () =>
            {
                try
                {
                    // 每个工位用自己的测试项副本，避免并行时互相影响
                    var own = items.Select(i => i.Clone()).ToList();
                    return await ExecuteAsync(s, profile, project, own, RunMode.DvPvAuto, runToken, cycle).ConfigureAwait(false);
                }
                finally
                {
                    Bench.Leave(s.Index);       // 结束 / 中止的工位不再让其他工位等待
                }
            })).ToList();
            RunRecord[]? runs = null;
            var cleanupErrors = new List<(string ItemId, string Name, string Message)>();
            Exception? stationError = null;
            try
            {
                runs = await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                stationError = ex;
            }
            finally
            {
                lock (_runCtsSync)
                {
                    if (ReferenceEquals(_runCts, runCts)) _runCts = null;
                }
                try
                {
                    cleanupErrors = await FinishSharedBenchAsync(runToken, isSelectedRun: false).ConfigureAwait(false);
                }
                catch (Exception finishEx)
                {
                    cleanupErrors.Add(("shared_bench.cleanup", "Shared bench cleanup", finishEx.Message));
                    stationError = stationError is null
                        ? finishEx
                        : new AggregateException("A station failed and shared-bench cleanup also failed.", stationError, finishEx);
                }
            }

            if (stationError is not null)
            {
                try
                {
                    var completed = CompletedStationRuns(enabled, tasks);
                    if (cleanupErrors.Count > 0)
                        ApplySharedCleanupErrors(completed, project, cleanupErrors, emitStationFinished: true);
                    else
                        CommitCompletedStationRuns(enabled, tasks, project);
                }
                catch (Exception publishEx)
                {
                    throw new AggregateException(
                        "A station failed and recording shared-bench cleanup for the stations that finished also failed.",
                        stationError, publishEx);
                }
                ExceptionDispatchInfo.Capture(stationError).Throw();
            }

            var completedRuns = runs ?? throw new InvalidOperationException("Station run results were missing.");
            var finished = enabled.Zip(completedRuns, (station, run) => (station, run)).ToArray();
            if (cleanupErrors.Count > 0)
                ApplySharedCleanupErrors(finished, project, cleanupErrors, emitStationFinished: true);
            else
            {
                foreach (var (station, run) in finished)
                    CommitStationRun(station, run, project, mutatedAfterEngine: false, emitStationFinished: true);
            }
            var pass = completedRuns.Count(r => r.Overall == "PASS");
            Log?.Invoke(-1, new LogEntry(DateTime.Now, "", pass == completedRuns.Length ? "PASS" : "FAIL",
                $"===== Parallel run finished: {pass} / {completedRuns.Length} stations passed, {Bench.PowerCycleCount} shared supply power-ons, {Bench.SweepCount} current sweeps ====="));
            return completedRuns;
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    /// <summary>
    /// 检查并行工位的产品地址。所有产品经打流交换机和 T1 转 TX 盒子接到同一条网络上，
    /// 丰柯 DoIP 库又按“服务器 IP + 本地绑定 IP + 端口”识别连接，相同的键会断开旧连接，
    /// 所以地址相同的工位会互相踢线，必须在开始前拦下。
    /// </summary>
    public static void ValidateEcuAddresses(IReadOnlyList<StationRuntime> stations, ProductProfile profile, TestProject project)
    {
        var problem = FindEcuAddressProblem(stations.Select(s => s.Config), profile);
        if (problem is not null)
            throw new TestSetupException(problem + ". Set the addresses under Project Settings → DV Station IPs or disable unused stations.");
    }

    /// <summary>找出启用工位的产品地址问题（格式错误或地址重复），没有问题时返回 null。界面上也用它做实时提示。</summary>
    public static string? FindEcuAddressProblem(IEnumerable<StationConfig> stations, ProductProfile profile)
    {
        if (string.Equals(profile.Diag.Transport, "DoCAN", StringComparison.OrdinalIgnoreCase)) return null;
        var endpoints = stations.Select(s => (s.Name, Endpoint: DeviceHub.ResolveStationEndpoint(s, profile))).ToList();
        foreach (var (name, endpoint) in endpoints)
        {
            if (!IsIpv4(endpoint.Host)) return $"Invalid DUT IP for {name}: {endpoint.Host}";
        }
        foreach (var group in endpoints.GroupBy(e => e.Endpoint))
        {
            if (group.Count() > 1)
                return $"{string.Join(", ", group.Select(e => e.Name))} use the same DUT address ({group.Key.Host}:{group.Key.Port})";
        }
        return null;
    }

    /// <summary>
    /// 检查电流采集设置：通道名能否解析、启用的工位是否都落在采集模块的路数之内、
    /// 采集用的 CAN 通道是否和 DoCAN 诊断占用同一路。否则要跑到电流记录步骤才会 FAIL。
    /// </summary>
    public static void ValidateCollector(IReadOnlyList<StationRuntime> stations, ProductProfile profile, TestProject project)
    {
        var tooling = project.Tooling;
        if (!tooling.UseFkCollector) return;
        (int Device, int Channel, int BindLocal) can;
        try { can = Comm.Fengke.FkVciCanAdapter.ParseChannel(tooling.CollectorChannel); }
        catch (ArgumentException e) { throw new TestSetupException("Invalid collector CAN channel setting: " + e.Message); }

        var total = Math.Max(1, tooling.CollectorModuleCount) * Comm.Fengke.FkCurrentCollector.ChannelsPerModule;
        var last = stations.OrderBy(s => s.Index).Last();
        var lastChannel = tooling.CollectorDutChannel + last.Index;
        if (tooling.CollectorDutChannel < 0 || lastChannel >= total)
            throw new TestSetupException($"{last.Config.Name} is assigned to current input {lastChannel + 1}, but the collector has only {total} inputs." +
                                         "Reduce DUT Input. Station 1 uses the entered input and later stations use consecutive inputs.");
        foreach (var s in stations)
        {
            var bound = s.Hub.Bench?.Station(s.Index)?.CollectorChannel is int bc && bc >= 1
                ? bc
                : project.Uts.GetStationBinding(s.Index)?.CollectorChannel ?? 0;
            if (bound > total)
                throw new TestSetupException($"{s.Config.Name} is explicitly bound to collector input CH{bound}, but the collector has only {total} inputs.");
        }

        if (!tooling.UseFkVci || !string.Equals(profile.Diag.Transport, "DoCAN", StringComparison.OrdinalIgnoreCase)) return;
        (int Device, int Channel, int BindLocal) diag;
        try { diag = Comm.Fengke.FkVciCanAdapter.ParseChannel(tooling.FkVciChannel); }
        catch (ArgumentException e) { throw new TestSetupException("Invalid FKVCI channel setting: " + e.Message); }
        if (diag.Device == can.Device && diag.Channel == can.Channel)
            throw new TestSetupException($"Current collection and DoCAN diagnostics both use CAN{can.Channel + 1} on {Comm.Fengke.FkVciCanAdapter.DeviceIps[can.Device]}. Assign separate channels.");
    }

    private static bool IsIpv4(string text) =>
        text.Count(c => c == '.') == 3 && System.Net.IPAddress.TryParse(text, out var address) &&
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

    /// <summary>在指定工位运行一个测试项，保留该工位的连接并独立记录结果。</summary>
    public Task<RunRecord> RunStationItemAsync(ProductProfile profile, TestProject project, int index,
        TestItemDefinition item, CancellationToken cancellationToken = default) =>
        RunStationItemsAsync(profile, project, index, [item], cancellationToken);

    /// <summary>按传入顺序运行指定工位的测试项，共用本次执行的上下文和记录。</summary>
    public async Task<RunRecord> RunStationItemsAsync(ProductProfile profile, TestProject project, int index,
        IReadOnlyList<TestItemDefinition> items, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BeginOperation();
        try
        {
            var station = _stations.FirstOrDefault(s => s.Index == index && s.Config.Enabled)
                ?? throw new TestSetupException("Enable the target station first");
            if (items.Count == 0)
                throw new TestSetupException("No test items selected");
            if (items.Any(item => item.Executor == TestEngine.ReportExecutorKey))
                throw new TestSetupException("Use Export Report to generate the report");

            if (station.Engine.HoldsDebugLease)
                throw new InvalidOperationException($"{station.Config.Name} holds a debug session. Release it before starting a run so hardware preparation does not start.");
            var hub = station.Hub;
            if (project.UseSimulation)
            {
                if (!hub.Simulated || !ReferenceEquals(hub.SimEcu!.Profile, profile))
                    await hub.StartSimulationAsync(profile, ownBench: false, unitIndex: index).ConfigureAwait(false);
            }
            else if (hub.Simulated)
                await hub.StopSimulationAsync().ConfigureAwait(false);

            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_runCtsSync) _runCts = runCts;
            var runToken = runCts.Token;

            // 维持共享仪器标记，避免执行引擎为单项另建一套程控电源；并用本轮令牌重置协调器轮次，
            // 防止沿用上一轮已取消的令牌导致电流扫描挂起，或连续单跑不断累积轮次状态。
            hub.SharedBench = Bench;
            Bench.BeginRun([station.Index], runToken);
            runToken.ThrowIfCancellationRequested();
            var sequence = items.Select(item => item.Clone()).ToList();
            RunRecord run;
            List<(string ItemId, string Name, string Message)> cleanupErrors;
            try
            {
                run = await station.Engine.RunAsync(profile, project, sequence, RunMode.Selected, station.Config, runToken).ConfigureAwait(false);
            }
            finally
            {
                Bench.Leave(station.Index);
                lock (_runCtsSync)
                {
                    if (ReferenceEquals(_runCts, runCts)) _runCts = null;
                }
                cleanupErrors = await FinishSharedBenchAsync(runToken, isSelectedRun: true).ConfigureAwait(false);
            }
            if (cleanupErrors.Count > 0)
                ApplySharedCleanupErrors([(station, run)], project, cleanupErrors, emitStationFinished: false);
            else
                CommitStationRun(station, run, project, mutatedAfterEngine: false, emitStationFinished: false);
            station.LastRun = run;
            StationFinished?.Invoke(station.Index, run);
            return run;
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    private async Task<List<(string ItemId, string Name, string Message)>> FinishSharedBenchAsync(CancellationToken runToken, bool isSelectedRun)
    {
        var errors = new List<(string ItemId, string Name, string Message)>();
        var scope = isSelectedRun ? "selected run" : "the run";
        var benchError = await WaitForSharedOperationsAsync(runToken).ConfigureAwait(false);
        if (benchError is not null)
        {
            var detail = $"Could not restore shared instruments after {scope}: {benchError.Message}";
            Log?.Invoke(-1, new LogEntry(DateTime.Now, "shared_bench.cleanup", "ERROR", detail));
            errors.Add(("shared_bench.cleanup", "Shared bench cleanup", detail));
        }
        try
        {
            await Bench.CloseCmw100Async().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log?.Invoke(-1, new LogEntry(DateTime.Now, "cmw100.cleanup", "ERROR", $"Could not close shared CMW100 after {scope}: {e.Message}"));
            errors.Add(("cmw100.cleanup", "CMW100 cleanup", e.Message));
        }
        return errors;
    }

    private async Task<Exception?> WaitForSharedOperationsAsync(CancellationToken runToken)
    {
        var waitTask = Bench.WaitForOperationsAsync();
        try
        {
            await waitTask.ConfigureAwait(false);
            return null;
        }
        catch (Exception e)
        {
            return SelectSharedOperationFailure(waitTask, runToken, e);
        }
    }

    /// <summary>
    /// 纯取消不算收尾失败。取消和回退失败同时存在时保留两边，避免只留下其中一边。
    /// </summary>
    internal static Exception? SelectSharedOperationFailure(Task waitTask, CancellationToken runToken, Exception observed)
    {
        var flat = waitTask.Exception?.Flatten().InnerExceptions;
        var nonCancel = flat?.Where(ex => ex is not OperationCanceledException).ToList() ?? [];
        if (runToken.IsCancellationRequested && nonCancel.Count == 0 && observed is OperationCanceledException)
            return null;

        if (flat is { Count: > 1 } && nonCancel.Count > 0 && nonCancel.Count != flat.Count)
            return new AggregateException(flat);

        if (!runToken.IsCancellationRequested || waitTask.Exception is null)
            return observed;

        return nonCancel.Count == 1 ? nonCancel[0] : new AggregateException(nonCancel);
    }

    private void ApplySharedCleanupErrors(
        IReadOnlyList<(StationRuntime Station, RunRecord Run)> targets,
        TestProject project,
        IReadOnlyList<(string ItemId, string Name, string Message)> cleanupErrors,
        bool emitStationFinished)
    {
        foreach (var (station, run) in targets)
        {
            foreach (var (itemId, name, message) in cleanupErrors)
            {
                var result = new TestResult
                {
                    ItemId = itemId,
                    Name = name,
                    Category = TestCategory.DV,
                    Group = "Cleanup",
                    Status = TestStatus.Error,
                    Message = message,
                    StartTime = DateTime.Now,
                };
                run.Results.Add(result);
                ItemFinished?.Invoke(station.Index, new TestItemDefinition
                {
                    Id = itemId,
                    Name = name,
                    Category = TestCategory.DV,
                    Group = "Cleanup",
                }, result);
            }
            CommitStationRun(station, run, project, mutatedAfterEngine: true, emitStationFinished);
        }
    }

    /// <summary>
    /// 共享收尾已经反映到记录上之后，才写入最终结果、补最终报告，然后通知完成。
    /// 引擎在共享台架上不会提前保存可被当成最终 PASS 的记录。
    /// </summary>
    private void CommitStationRun(StationRuntime station, RunRecord run, TestProject project, bool mutatedAfterEngine, bool emitStationFinished)
    {
        run.EndTime = DateTime.Now;
        station.LastRun = run;
        if (run.FinalizationDeferred || mutatedAfterEngine)
        {
            RunFinalizer.TryPersist(_store, run, message =>
                Log?.Invoke(station.Index, new LogEntry(DateTime.Now, "", "ERROR", message)));
            try { station.Engine.PublishFinalReport(run, project); }
            catch (Exception e)
            {
                Log?.Invoke(station.Index, new LogEntry(DateTime.Now, "", "ERROR", "Could not regenerate report after shared-bench finalization: " + e.Message));
            }
            if (run.FinalizationDeferred)
                station.Engine.AnnounceFinished(run);
            else if (mutatedAfterEngine)
            {
                Log?.Invoke(station.Index, new LogEntry(DateTime.Now, "", run.Overall,
                    "Final result after shared cleanup: " + run.Overall +
                    (string.IsNullOrEmpty(run.PersistenceError) ? "" : " (not saved: " + run.PersistenceError + ")")));
            }
        }
        if (emitStationFinished)
            StationFinished?.Invoke(station.Index, run);
    }

    private async Task<RunRecord> ExecuteAsync(StationRuntime station, ProductProfile profile, TestProject project,
        IReadOnlyList<TestItemDefinition> items, RunMode mode, CancellationToken ct, TestCycle? cycle = null)
    {
        var run = await station.Engine.RunAsync(profile, project, items, mode, station.Config, ct, cycle).ConfigureAwait(false);
        station.LastRun = run;
        return run;
    }

    /// <summary>
    /// 并行工位的最终结果只发布一次。调用方必须先完成共享仪器恢复和 CMW100 关闭，
    /// 这样界面不会先看到步骤 PASS，再在收尾失败后变成 FAIL。
    /// </summary>
    private void CommitCompletedStationRuns(IReadOnlyList<StationRuntime> stations, IReadOnlyList<Task<RunRecord>> tasks, TestProject project)
    {
        foreach (var (station, run) in CompletedStationRuns(stations, tasks))
            CommitStationRun(station, run, project, mutatedAfterEngine: false, emitStationFinished: true);
    }

    private static List<(StationRuntime Station, RunRecord Run)> CompletedStationRuns(
        IReadOnlyList<StationRuntime> stations, IReadOnlyList<Task<RunRecord>> tasks)
    {
        var completed = new List<(StationRuntime Station, RunRecord Run)>();
        for (var i = 0; i < tasks.Count; i++)
        {
            if (tasks[i].Status == TaskStatus.RanToCompletion)
                completed.Add((stations[i], tasks[i].Result));
        }
        return completed;
    }

    private void ThrowIfDebugLeaseBlocksRun()
    {
        var holding = _stations.FirstOrDefault(s => s.Config.Enabled && s.Engine.HoldsDebugLease);
        if (holding is not null)
            throw new InvalidOperationException($"{holding.Config.Name} holds a debug session. Release it before starting a run so hardware preparation does not start.");
    }

    private void BeginOperation()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new InvalidOperationException("The station is preparing or running a test");
    }

    /// <summary>查询指定工位当前是否正在运行（或暂停于调试中）。</summary>
    public bool IsStationRunning(int index) =>
        GetStation(index)?.Engine.IsRunning ?? false;

    /// <summary>查询指定工位是否处于暂停调试状态。</summary>
    public bool IsStationPaused(int index) =>
        GetStation(index)?.Engine.IsPaused ?? false;

    /// <summary>获取指定工位运行时对象。</summary>
    public StationRuntime? GetStation(int index) =>
        _stations.FirstOrDefault(s => s.Index == index);

    /// <summary>
    /// 在并行运行期间暂停单个工位进入单独 Debug（等待当前正在执行的步骤完成后安全挂起），
    /// 确认取得暂停后再通知共享电源协调器暂不等待该工位，确保其余工位继续正常测试。
    /// </summary>
    public async Task<bool> PauseStationForDebugAsync(int index, CancellationToken ct = default)
    {
        var station = GetStation(index);
        if (station is null) return false;
        if (!station.Engine.IsRunning || station.Engine.IsPaused) return false;

        var paused = await station.Engine.PauseForDebugAsync(ct).ConfigureAwait(false);
        if (!paused) return false;

        Bench.Leave(index);
        return true;
    }

    /// <summary>退出单工位 Debug 后恢复该工位继续正常执行。</summary>
    public void ResumeStationFromDebug(int index)
    {
        var station = GetStation(index);
        if (station is null || station.Engine.HoldsDebugLease) return;
        if (station.Engine.IsRunning)
            Bench.Rejoin(index);
        station.Engine.Resume();
    }

    /// <summary>中止全部工位。</summary>
    public void Stop()
    {
        CancellationTokenSource? runCts;
        lock (_runCtsSync) runCts = _runCts;
        try { runCts?.Cancel(); } catch (ObjectDisposedException) { }
        foreach (var s in _stations) s.Engine.Stop();
    }

    /// <summary>断开全部工位并停止仿真（切换到 EE / EMC 模式时调用）。</summary>
    public async Task ReleaseAsync()
    {
        Stop();
        try { await Bench.CloseCmw100Async().ConfigureAwait(false); } catch { }
        foreach (var s in _stations)
        {
            s.Hub.SharedBench = null;
            s.Hub.UseSharedRsu(null);
            await s.Hub.DisconnectEcuAsync().ConfigureAwait(false);
            await s.Hub.DisconnectAgentAsync().ConfigureAwait(false);
            await s.Hub.StopSimulationAsync().ConfigureAwait(false);
        }
        await DisposeBenchResourcesAsync().ConfigureAwait(false);
        Bench = new SharedBenchCoordinator(null, null);
        _simBench = null;
        Simulated = false;
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        await DisposeBenchResourcesAsync().ConfigureAwait(false);
        foreach (var s in _stations) await s.Hub.DisposeAsync().ConfigureAwait(false);
    }
}
