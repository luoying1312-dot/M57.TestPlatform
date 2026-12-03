using System.Runtime.ExceptionServices;
using M57.Core.Comm.Instruments;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Engine;

/// <summary>多工位并行时需要按测试分组独占的共享仪器类别。</summary>
internal enum SharedInstrumentLockKind
{
    None,
    /// <summary>CMW100 + SP6T 射频开关。</summary>
    CmwRf,
    /// <summary>RIGOL DSG815 射频信号源（AM/FM/FM_F/RF_OFF）。</summary>
    DsgRf,
    /// <summary>共享程控电源调压窗口（如 BUB_Sleep_8V / BUB_Sleep_N 8V↔14V 测量段）。</summary>
    SharedPower,
}

/// <summary>一次共享电流扫描的结果：各电压下的总电流，以及当时由共享电源供电的工位数。</summary>
public sealed record CurrentSweepResult(IReadOnlyDictionary<double, double> TotalmA, int PoweredStations)
{
    /// <summary>
    /// 各电压下每一路采集通道的电流（mA）。只有使用分路采集（丰柯静态电流采集模块）时才有值，
    /// 此时可以逐工位判定，而不是只判总电流。
    /// </summary>
    public IReadOnlyDictionary<double, IReadOnlyList<double>>? ChannelmA { get; init; }
    /// <summary>工位 1 对应的采集通道，后续工位依次 +1。</summary>
    public int FirstStationChannel { get; init; }
}

/// <summary>
/// 共享程控电源协调器：多个 DV 工位共用一台电源 / 电流表。
/// <list type="bullet">
/// <item>上电只执行一次，对所有工位同时生效；后到的工位等待同一次上电完成。</item>
/// <item>电流记录需要切换电源电压，会影响全部工位：等所有仍在运行的工位都到达该步骤后统一扫描一次，结果分发给每个工位。</item>
/// </list>
/// </summary>
public sealed class SharedBenchCoordinator
{
    private sealed class SweepRoundState
    {
        public TaskCompletionSource<CurrentSweepResult> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HashSet<int> Arrived { get; } = new();
        public List<double> Voltages { get; } = new();
        public int SettleMs { get; init; }
        public double RestoreVoltage { get; init; }
        public bool Started { get; set; }
    }

    private readonly IPowerSupply? _psu;
    private readonly ICurrentMeter? _meter;
    private readonly object _sync = new();
    private readonly HashSet<int> _participants = new();
    private readonly Dictionary<int, int> _stationPowerRound = new();
    private readonly Dictionary<int, Task> _powerRounds = new();
    private readonly Dictionary<int, int> _stationSweepRound = new();
    private readonly Dictionary<int, SweepRoundState> _sweepRounds = new();
    private Task? _legacyPowerCycle;
    private int _poweredStations;
    private int _powerCycleCount;
    private int _sweepCount;
    private CancellationToken _runCancellation;
    private readonly SemaphoreSlim _rfGroupLock = new(1, 1);
    private readonly SemaphoreSlim _dsgGroupLock = new(1, 1);
    private readonly SemaphoreSlim _sharedPowerLock = new(1, 1);
    private int _sharedPowerLockOwner = -1;
    private readonly object _cmwSync = new();
    private Cmw100Session? _cmw100;

    public SharedBenchCoordinator(IPowerSupply? psu, ICurrentMeter? meter)
    {
        _psu = psu;
        _meter = meter;
    }

    /// <summary>分路采集时工位 1 对应的采集通道。</summary>
    public int FirstStationChannel { get; init; }
    public bool HasPowerSupply => _psu is not null;
    /// <summary>共享的程控电源（循环测试按循环表逐阶段设置电压时使用）。</summary>
    public IPowerSupply? PowerSupply => _psu;
    public bool HasMeter => _meter is not null;
    /// <summary>共享的电流采集表/多路静态电流采集模块（供手动调试台读回实时电流）。</summary>
    public ICurrentMeter? CurrentMeter => _meter;
    /// <summary>共享电源的上电循环次数（用于日志与验证“只上电一次”）。</summary>
    public int PowerCycleCount => Volatile.Read(ref _powerCycleCount);
    /// <summary>电流扫描执行次数。</summary>
    public int SweepCount => Volatile.Read(ref _sweepCount);
    /// <summary>当前登记参与并行运行的工位数量。</summary>
    public int ParticipantCount { get { lock (_sync) return _participants.Count; } }
    public event Action<string>? Log;

    /// <summary>获取共享 CMW100 会话，供多工位串行复用同一台仪表。</summary>
    internal Cmw100Session RequireCmw100(string address)
    {
        lock (_cmwSync)
        {
            if (_cmw100 is not null && !string.Equals(_cmw100.Address, address, StringComparison.OrdinalIgnoreCase))
                throw new TestSetupException("Close the existing CMW100 session before changing its address.");
            return _cmw100 ??= new Cmw100Session(address);
        }
    }

    internal async Task CloseCmw100Async()
    {
        using var _ = await AcquireRfGroupLockAsync(CancellationToken.None).ConfigureAwait(false);
        Cmw100Session? instrument;
        lock (_cmwSync)
        {
            instrument = _cmw100;
            _cmw100 = null;
        }
        if (instrument is not null)
            await instrument.CloseAsync().ConfigureAwait(false);
    }

    /// <summary>判定某测试步骤在多工位并行时所属的共享仪器独占分组。</summary>
    internal static SharedInstrumentLockKind GetGroupLockKind(TestItemDefinition item)
    {
        var g = item.Group;
        var lvType = item.Params.GetString("lv_type");
        if (Cmw100Step.IsItem(item) ||
            g.StartsWith("RF_TX", StringComparison.OrdinalIgnoreCase) ||
            g.Equals("RF_RX", StringComparison.OrdinalIgnoreCase) ||
            g.Equals("BT_CFG_P", StringComparison.OrdinalIgnoreCase) ||
            g.Equals("BT_GET", StringComparison.OrdinalIgnoreCase) ||
            g.Equals("WIFI_TEST", StringComparison.OrdinalIgnoreCase) ||
            g.Equals("CMW_OFF", StringComparison.OrdinalIgnoreCase) ||
            item.Params.GetString("lv_command").Equals("RF-T", StringComparison.OrdinalIgnoreCase))
            return SharedInstrumentLockKind.CmwRf;

        if (lvType.Equals("AM", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("FM", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("FM_F", StringComparison.OrdinalIgnoreCase) ||
            lvType.Equals("RF_OFF", StringComparison.OrdinalIgnoreCase) ||
            g.Equals("AM", StringComparison.OrdinalIgnoreCase) ||
            g.Equals("FM", StringComparison.OrdinalIgnoreCase) ||
            g.Equals("FM87", StringComparison.OrdinalIgnoreCase) ||
            g.Equals("FM108", StringComparison.OrdinalIgnoreCase))
            return SharedInstrumentLockKind.DsgRf;

        var srcSheet = item.Params.GetString("src_sheet");
        if (lvType.Equals("Power", StringComparison.OrdinalIgnoreCase) ||
            g.Equals("BUB_Sleep_8V", StringComparison.OrdinalIgnoreCase) ||
            g.Equals("BUB_Sleep_N", StringComparison.OrdinalIgnoreCase) ||
            srcSheet.Equals("BUB_Sleep_8V", StringComparison.OrdinalIgnoreCase) ||
            srcSheet.Equals("BUB_Sleep_N", StringComparison.OrdinalIgnoreCase))
            return SharedInstrumentLockKind.SharedPower;

        return SharedInstrumentLockKind.None;
    }

    /// <summary>按共享仪器类别获取分组独占锁。</summary>
    internal Task<IDisposable> AcquireGroupLockAsync(SharedInstrumentLockKind kind, int stationIndex, CancellationToken ct) => kind switch
    {
        SharedInstrumentLockKind.CmwRf => AcquireRfGroupLockAsync(ct),
        SharedInstrumentLockKind.DsgRf => AcquireDsgGroupLockAsync(ct),
        SharedInstrumentLockKind.SharedPower => AcquireSharedPowerLockAsync(stationIndex, ct),
        _ => Task.FromResult<IDisposable>(NoopReleaser.Instance),
    };

    /// <summary>多工位并行时串行独占射频仪器（CMW100 + SP6T 开关），避免跨工位互相覆盖频率、波形和端口。</summary>
    internal async Task<IDisposable> AcquireRfGroupLockAsync(CancellationToken ct)
    {
        await _rfGroupLock.WaitAsync(ct).ConfigureAwait(false);
        return new Releaser(_rfGroupLock);
    }

    /// <summary>多工位并行时串行独占 DSG815 射频信号源（AM/FM/FM_F/RF_OFF），避免跨工位互相切频或关断射频。</summary>
    internal async Task<IDisposable> AcquireDsgGroupLockAsync(CancellationToken ct)
    {
        await _dsgGroupLock.WaitAsync(ct).ConfigureAwait(false);
        return new Releaser(_dsgGroupLock);
    }

    /// <summary>多工位共享程控电源调压锁（同一工位从分组锁进入单步调压时可重入，跨工位严格互斥）。</summary>
    internal async Task<IDisposable> AcquireSharedPowerLockAsync(int stationIndex, CancellationToken ct)
    {
        if (stationIndex >= 0 && Volatile.Read(ref _sharedPowerLockOwner) == stationIndex)
            return NoopReleaser.Instance;
        await _sharedPowerLock.WaitAsync(ct).ConfigureAwait(false);
        if (stationIndex >= 0)
            Volatile.Write(ref _sharedPowerLockOwner, stationIndex);
        return new OwnerReleaser(this);
    }

    private void ReleaseSharedPowerLock()
    {
        Volatile.Write(ref _sharedPowerLockOwner, -1);
        _sharedPowerLock.Release();
    }

    private sealed class NoopReleaser : IDisposable
    {
        public static readonly NoopReleaser Instance = new();
        public void Dispose() { }
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    private sealed class OwnerReleaser(SharedBenchCoordinator coordinator) : IDisposable
    {
        private SharedBenchCoordinator? _coordinator = coordinator;
        public void Dispose() => Interlocked.Exchange(ref _coordinator, null)?.ReleaseSharedPowerLock();
    }

    /// <summary>开始一轮并行执行：登记参与工位，清除上一轮状态。</summary>
    public void BeginRun(IEnumerable<int> stations, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            _participants.Clear();
            foreach (var s in stations) _participants.Add(s);
            _poweredStations = _participants.Count;
            _stationPowerRound.Clear();
            _powerRounds.Clear();
            _stationSweepRound.Clear();
            _sweepRounds.Clear();
            _legacyPowerCycle = null;
            _runCancellation = cancellationToken;
        }
    }

    /// <summary>工位可能已取消等待，但共享仪器已启动的操作仍须完成并恢复电压。</summary>
    internal Task WaitForOperationsAsync()
    {
        List<Task> tasks;
        lock (_sync)
        {
            tasks = new List<Task>(_powerRounds.Count + _sweepRounds.Count + 1);
            if (_legacyPowerCycle is not null) tasks.Add(_legacyPowerCycle);
            tasks.AddRange(_powerRounds.Values);
            foreach (var round in _sweepRounds.Values)
            {
                if (round.Started) tasks.Add(round.Tcs.Task);
            }
        }
        return tasks.Count == 0 ? Task.CompletedTask : Task.WhenAll(tasks);
    }

    /// <summary>工位结束（完成 / 中止 / 失败 / 暂停调试）：不再等待它参与电流扫描。</summary>
    public void Leave(int station)
    {
        lock (_sync)
        {
            _participants.Remove(station);
            foreach (var round in _sweepRounds.Values) round.Arrived.Remove(station);
            TryStartPendingSweeps();
        }
    }

    /// <summary>单工位调试结束后恢复参与运行。</summary>
    public void Rejoin(int station)
    {
        lock (_sync)
        {
            _participants.Add(station);
        }
    }

    /// <summary>共享电源下电再上电。本轮第一次调用真正执行，其余调用等待同一次操作完成。</summary>
    public Task PowerCycleAsync(double voltage, int offMs, CancellationToken ct)
    {
        Task task;
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            var opCt = _runCancellation.CanBeCanceled ? _runCancellation : ct;
            opCt.ThrowIfCancellationRequested();
            task = _legacyPowerCycle ??= DoPowerCycleAsync(voltage, offMs, opCt);
        }
        return task.WaitAsync(ct);
    }

    /// <summary>按工位轮次执行的共享电源下电再上电：同一轮次只真正切换一次，支持单次运行内多轮上电。</summary>
    public Task PowerCycleAsync(int station, double voltage, int offMs, CancellationToken ct)
    {
        Task task;
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            var opCt = _runCancellation.CanBeCanceled ? _runCancellation : ct;
            opCt.ThrowIfCancellationRequested();
            var round = _stationPowerRound.GetValueOrDefault(station);
            _stationPowerRound[station] = round + 1;
            if (!_powerRounds.TryGetValue(round, out task!))
            {
                task = DoPowerCycleAsync(voltage, offMs, opCt);
                _powerRounds[round] = task;
            }
        }
        return task.WaitAsync(ct);
    }

    private async Task DoPowerCycleAsync(double voltage, int offMs, CancellationToken runCt)
    {
        if (_psu is null) return;
        runCt.ThrowIfCancellationRequested();
        using var _ = await AcquireSharedPowerLockAsync(-1, runCt).ConfigureAwait(false);
        runCt.ThrowIfCancellationRequested();
        Log?.Invoke($"Shared power supply: power off for {offMs} ms, then power on at {voltage:0.0} V for all stations");
        await _psu.SetOutputAsync(false, CancellationToken.None).ConfigureAwait(false);
        // ON 一经调用就可能已经送达。此后无论是取消还是其他异常，都要尝试回退，不能假定输出仍是 OFF。
        var outputOnAttempted = false;
        try
        {
            if (offMs > 0)
                await Task.Delay(offMs, runCt).ConfigureAwait(false);
            runCt.ThrowIfCancellationRequested();
            await _psu.SetVoltageAsync(voltage, runCt).ConfigureAwait(false);
            runCt.ThrowIfCancellationRequested();
            outputOnAttempted = true;
            await _psu.SetOutputAsync(true, runCt).ConfigureAwait(false);
            if (runCt.IsCancellationRequested)
                throw new OperationCanceledException(runCt);
            Interlocked.Increment(ref _powerCycleCount);
        }
        catch (Exception ex) when (outputOnAttempted)
        {
            await RollbackOutputOffOrThrowAsync(ex).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// ON 之后的回退只表示已发出 OFF 命令。回退调用失败时同时保留原始异常和回退异常，不把输出状态说成已经确认。
    /// </summary>
    private async Task RollbackOutputOffOrThrowAsync(Exception original)
    {
        Exception? rollback = null;
        try
        {
            await _psu!.SetOutputAsync(false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception offEx)
        {
            rollback = offEx;
        }

        if (rollback is null)
        {
            Log?.Invoke(original is OperationCanceledException
                ? "Shared power supply: power-on aborted because the run was canceled. Output OFF was commanded; the output state was not physically confirmed."
                : "Shared power supply: power-on failed. Output OFF was commanded; the output state was not physically confirmed.");
            ExceptionDispatchInfo.Capture(original).Throw();
            return;
        }

        Log?.Invoke($"Shared power supply: output OFF rollback failed ({rollback.Message}). Output state was not physically confirmed.");
        throw new AggregateException(
            "Shared power supply power-on failed and output OFF rollback failed. Output state was not physically confirmed.",
            original, rollback);
    }

    /// <summary>
    /// 请求电流扫描。同一轮次内所有仍在运行的工位都到达后才切换电压并测量，支持单次运行内多次扫描并分发各自轮次结果。
    /// </summary>
    public async Task<CurrentSweepResult> MeasureSweepAsync(int station, IReadOnlyList<double> voltages, int settleMs,
        double restoreVoltage, CancellationToken ct)
    {
        if (_meter is null) throw new TestSetupException("Configure a current measurement instrument in Project Settings");
        Task<CurrentSweepResult> task;
        int roundIndex;
        SweepRoundState round;
        CancellationToken runCt;
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            runCt = _runCancellation;
            runCt.ThrowIfCancellationRequested();
            roundIndex = _stationSweepRound.GetValueOrDefault(station);
            _stationSweepRound[station] = roundIndex + 1;
            if (!_sweepRounds.TryGetValue(roundIndex, out round!))
            {
                round = new SweepRoundState
                {
                    SettleMs = settleMs,
                    RestoreVoltage = restoreVoltage,
                };
                round.Voltages.AddRange(voltages.Distinct());
                _sweepRounds[roundIndex] = round;
            }
            round.Arrived.Add(station);
            task = round.Tcs.Task;
            TryStartPendingSweeps();
        }
        using var linkedCts = runCt.CanBeCanceled && runCt != ct
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, runCt)
            : null;
        var waitCt = linkedCts?.Token ?? ct;
        try
        {
            return await task.WaitAsync(waitCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (waitCt.IsCancellationRequested)
        {
            lock (_sync)
            {
                if (!round.Started)
                {
                    round.Arrived.Remove(station);
                    if (_stationSweepRound.TryGetValue(station, out var current) && current == roundIndex + 1)
                        _stationSweepRound[station] = roundIndex;
                    TryStartPendingSweeps();
                }
            }
            throw;
        }
    }

    /// <summary>调用方需持有 _sync。</summary>
    private void TryStartPendingSweeps()
    {
        if (_runCancellation.IsCancellationRequested) return;
        var powered = Math.Max(1, _poweredStations);
        foreach (var (roundIndex, round) in _sweepRounds.OrderBy(kv => kv.Key))
        {
            if (round.Started || round.Arrived.Count == 0) continue;
            // 只要仍在运行的参与工位都已经到达或越过了该轮次，就可以启动该轮次扫描
            if (!_participants.All(p => round.Arrived.Contains(p) || _stationSweepRound.GetValueOrDefault(p) > roundIndex)) continue;
            round.Started = true;
            _ = Task.Run(async () =>
            {
                try { round.Tcs.TrySetResult(await DoSweepAsync(round, powered).ConfigureAwait(false)); }
                catch (Exception e)
                {
                    // 用序列重载，避免 TrySetException(Exception) 把 AggregateException 拆成内层后只传播测量异常。
                    round.Tcs.TrySetException([e]);
                }
            });
        }
    }

    private async Task<CurrentSweepResult> DoSweepAsync(SweepRoundState round, int poweredStations)
    {
        using var _ = await AcquireSharedPowerLockAsync(-1, CancellationToken.None).ConfigureAwait(false);
        var result = new Dictionary<double, double>();
        var channels = _meter is IChannelCurrentMeter ? new Dictionary<double, IReadOnlyList<double>>() : null;
        Log?.Invoke($"Shared power supply: starting current sweep ({string.Join(" / ", round.Voltages.Select(v => $"{v:0.#} V"))}) with {poweredStations} stations powered");
        Exception? sweepError = null;
        try
        {
            foreach (var voltage in round.Voltages)
            {
                if (_psu is not null)
                {
                    await _psu.SetVoltageAsync(voltage).ConfigureAwait(false);
                    await Task.Delay(round.SettleMs).ConfigureAwait(false);
                }
                if (_meter is IChannelCurrentMeter multi)
                {
                    // 分路采集：每个工位一路，总电流取各有效通道之和
                    var values = await multi.MeasureChannelsmAAsync().ConfigureAwait(false);
                    channels![voltage] = values;
                    result[voltage] = values.Where(v => !double.IsNaN(v)).Sum();
                }
                else result[voltage] = await _meter!.MeasureCurrentmAAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            sweepError = ex;
        }

        if (_psu is not null)
        {
            try
            {
                await _psu.SetVoltageAsync(round.RestoreVoltage).ConfigureAwait(false);
            }
            catch (Exception restoreEx)
            {
                Log?.Invoke($"Shared power supply: failed to command restore to {round.RestoreVoltage:0.#} V ({restoreEx.Message}). Voltage was not physically confirmed.");
                if (sweepError is not null)
                {
                    throw new AggregateException(
                        "Current sweep failed and restoring the shared supply voltage failed. Voltage was not physically confirmed.",
                        sweepError, restoreEx);
                }
                throw;
            }
        }

        if (sweepError is not null)
            ExceptionDispatchInfo.Capture(sweepError).Throw();

        Interlocked.Increment(ref _sweepCount);
        return new CurrentSweepResult(result, poweredStations) { ChannelmA = channels, FirstStationChannel = FirstStationChannel };
    }
}
