using System.Diagnostics;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using M57.App.Localization;
using M57.Core.Comm.Instruments;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.App.ViewModels;

public partial class MainViewModel
{
    private DispatcherTimer? _batchProgressTimer;
    private Stopwatch? _batchClock;
    private DateTime? _batchStartTime;
    private TimeSpan _batchDurationLimit;
    private int _batchRoundLimit;
    private int _batchRound;
    private int _batchSteps;
    private int _batchSingleDone;
    private bool _batchIsDv;

    [ObservableProperty] private double _batchPercent;
    [ObservableProperty] private string _batchPercentText = "0.0 %";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BottomStatusText))]
    private string _batchProgressText = Loc.T("Status.Ready");

    [ObservableProperty] private string _testStartText = "—";
    [ObservableProperty] private string _estimatedEndText = "—";
    [ObservableProperty] private string _stepTotalTimeText = "00:00:00";
    [ObservableProperty] private string _stepRemainingTimeText = "00:00:00";
    [ObservableProperty] private string _currentStepTotalTimeText = "0Hour:0Minute";
    [ObservableProperty] private string _currentStepRemainingTimeText = "0Hour:0Minute";
    [ObservableProperty] private string _liveVoltText = "—";
    [ObservableProperty] private string _liveCurrText = "—";
    [ObservableProperty] private string _liveTempText = "—";
    [ObservableProperty] private string _liveMaxTempText = "—";
    [ObservableProperty] private string _liveChamberTempText = "—";
    [ObservableProperty] private string _liveHumidityText = "—";
    [ObservableProperty] private string _liveCoolingTempText = "NaN";
    [ObservableProperty] private string _liveCoolingFlowText = "NaN";
    [ObservableProperty] private string _currentStepCounterText = "0 / 0";

    private double? _latestBusVolt;
    private double? _latestTempC;
    private double? _latestCabinetTempC;
    private double? _maxTempC;
    private double? _latestCurrA;
    private double? _latestChamberTempC;
    private double? _latestHumidity;
    private double? _latestCoolingTempC;
    private double? _latestCoolingFlow;
    private int _telemetryPollInFlight;
    private long _lastTelemetryPollTick;

    private void ResetLiveTelemetry()
    {
        _latestBusVolt = null;
        _latestTempC = null;
        _latestCabinetTempC = null;
        _maxTempC = null;
        _latestCurrA = null;
        _latestChamberTempC = null;
        _latestHumidity = null;
        _latestCoolingTempC = null;
        _latestCoolingFlow = null;
        _lastTelemetryPollTick = 0;
        CurrentStepTotalTimeText = "0Hour:0Minute";
        CurrentStepRemainingTimeText = "0Hour:0Minute";
        LiveVoltText = "—";
        LiveCurrText = "—";
        LiveMaxTempText = "—";
        LiveHumidityText = "—";
        LiveCoolingTempText = "NaN";
        LiveCoolingFlowText = "NaN";
        if (_latestChamberTempC is null) LiveChamberTempText = "—";
        if (_latestCabinetTempC is null) LiveTempText = "—";
        _ = PollTempSensorsAsync();
    }

    private void PrimeSimulationTelemetry()
    {
    }

    internal double? EffectiveTraceVolt() => _latestBusVolt;

    internal double? EffectiveTraceTempC() =>
        _latestChamberTempC ?? _latestCabinetTempC ?? ParseLiveNumeric(LiveTempText) ?? _latestTempC;

    internal double? EffectiveTraceHumidity() =>
        _latestHumidity ?? ParseLiveNumeric(LiveHumidityText);

    private static double? ParseLiveNumeric(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;
    }

    private void BeginBatchProgress(Stopwatch clock, int rounds, TimeSpan duration, int steps, bool dv)
    {
        _batchClock = clock;
        _batchStartTime = DateTime.Now;
        _batchRoundLimit = rounds;
        _batchDurationLimit = duration;
        _batchSteps = steps;
        _batchRound = 1;
        _batchSingleDone = 0;
        _batchIsDv = dv;
        ResetLiveTelemetry();
        PrimeSimulationTelemetry();
        TestStartText = _batchStartTime.Value.ToString("yyyy/MM/dd HH:mm:ss");
        EstimatedEndText = duration > TimeSpan.Zero ? (_batchStartTime.Value + duration).ToString("yyyy/MM/dd HH:mm:ss") : "—";
        _batchProgressTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal,
            (_, _) => UpdateBatchProgress(), _ui);
        UpdateBatchProgress();
    }

    private void UpdateBatchProgress(bool completed = false)
    {
        if (_batchClock is null) return;
        var elapsed = _batchClock.Elapsed;
        var timeFraction = _batchDurationLimit > TimeSpan.Zero ? elapsed / _batchDurationLimit : 0.0;
        var elapsedText = FormatElapsed(elapsed);
        var hasTimeLimit = _batchDurationLimit > TimeSpan.Zero;
        var durationText = hasTimeLimit ? FormatElapsed(_batchDurationLimit) : "";
        var timeText = hasTimeLimit ? Loc.F("Progress.ElapsedOfTotal", elapsedText, durationText) : Loc.F("Progress.Elapsed", elapsedText);
        var roundText = _batchRoundLimit > 0 ? Loc.F("Progress.RoundOfTotal", _batchRound, _batchRoundLimit) : Loc.F("Progress.Round", _batchRound);
        var done = _batchSingleDone;
        var total = _batchSteps;
        if (_batchIsDv)
        {
            foreach (var station in _runStations)
            {
                station.BatchPercent = CalculatePercent(station.Done, station.Total);
                station.BatchPercentText = $"{station.BatchPercent:0}%";
                var time = hasTimeLimit ? $"{elapsedText}/{durationText}" : elapsedText;
                var round = _batchRoundLimit > 0 ? $"{_batchRound}/{_batchRoundLimit}" : Loc.F("Progress.Round", _batchRound);
                station.BatchProgressText = Loc.F("Progress.StationSteps", time, round, station.Done, station.Total);
            }
            done = _runStations.Sum(s => s.Done);
            total = _batchSteps * _runStations.Count;
        }
        BatchPercent = CalculatePercent(done, total);
        BatchPercentText = $"{BatchPercent:0.0} %";
        BatchProgressText = Loc.F("Progress.BatchStep", timeText, roundText, done, total);
        CurrentStepCounterText = $"{done} / {total}";
        StepTotalTimeText = hasTimeLimit ? FormatHourMin(_batchDurationLimit) : FormatHourMin(elapsed);
        if (completed)
        {
            EstimatedEndText = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss");
            StepRemainingTimeText = "00:00:00";
        }
        else if (hasTimeLimit)
        {
            var rem = _batchDurationLimit - elapsed;
            StepRemainingTimeText = FormatHourMin(rem > TimeSpan.Zero ? rem : TimeSpan.Zero);
        }
        else if (BatchPercent > 0 && BatchPercent < 100 && _batchStartTime is DateTime st)
        {
            var estTotal = TimeSpan.FromSeconds(elapsed.TotalSeconds / (BatchPercent / 100.0));
            StepTotalTimeText = FormatHourMin(estTotal);
            EstimatedEndText = (st + estTotal).ToString("yyyy/MM/dd HH:mm:ss");
            var rem = estTotal - elapsed;
            StepRemainingTimeText = FormatHourMin(rem > TimeSpan.Zero ? rem : TimeSpan.Zero);
        }
        else
        {
            StepRemainingTimeText = "00:00:00";
        }

        if (!completed && IsRunning)
            _ = PollLiveTelemetryAsync();

        double CalculatePercent(int doneSteps, int totalSteps)
        {
            if (completed) return 100;
            var stepFraction = totalSteps > 0 ? (double)doneSteps / totalSteps : 0.0;
            var roundFraction = _batchRoundLimit > 0 ? (_batchRound - 1 + stepFraction) / _batchRoundLimit : 0.0;
            return Math.Clamp(Math.Max(timeFraction, roundFraction) * 100, 0, 99);
        }
    }

    private void UpdateLiveTelemetryFromResult(TestResult result)
    {
        StationViewModel.ExtractTelemetrySnapshot(result, out var volt, out var temp, out var currMa,
            out var chamberTemp, out var humidity, out var coolingTemp, out var coolingFlow);
        if (volt is double v)
        {
            _latestBusVolt = v;
            LiveVoltText = $"{v:0.00}";
        }
        if (temp is double t)
        {
            _latestTempC = t;
            if (_maxTempC is null || t > _maxTempC.Value) _maxTempC = t;
            LiveMaxTempText = $"{_maxTempC.Value:0.0}";
        }
        if (MeasurementTraceRow.ExtractCabinetTemp(result) is double cabinetTemp)
        {
            _latestCabinetTempC = cabinetTemp;
            LiveTempText = $"{cabinetTemp:0.0}";
        }
        if (currMa is double ma)
        {
            _latestCurrA = ma / 1000.0;
            LiveCurrText = $"{_latestCurrA.Value:0.00}";
        }
        if (chamberTemp is double ct)
        {
            _latestChamberTempC = ct;
            LiveChamberTempText = $"{ct:0.0}";
        }
        if (humidity is double hm)
        {
            _latestHumidity = hm;
            LiveHumidityText = $"{hm:0.0}";
        }
        if (coolingTemp is double clt)
        {
            _latestCoolingTempC = clt;
            LiveCoolingTempText = $"{clt:0.0}";
        }
        if (coolingFlow is double clf)
        {
            _latestCoolingFlow = clf;
            LiveCoolingFlowText = $"{clf:0.0}";
        }
    }

    /// <summary>周期回读程控电源输出电流，并刷新温箱传感器温度与机柜温度遥测。</summary>
    internal async Task PollLiveTelemetryAsync(bool force = false)
    {
        if (!IsRunning) return;
        var nowTick = Environment.TickCount64;
        if (!force && nowTick - _lastTelemetryPollTick < 750) return;
        if (Interlocked.CompareExchange(ref _telemetryPollInFlight, 1, 0) != 0) return;

        _lastTelemetryPollTick = nowTick;
        try
        {
            var psu = _stationManager?.Bench.PowerSupply ?? StationHub(SelectedStation)?.PowerSupply ?? Hub.PowerSupply;
            double? measuredAmps = null;
            // 查询不带超时取消，读完之前不发下一次（_telemetryPollInFlight）；"写命令可能没送到"记错误日志，其他失败忽略
            if (psu is not null)
                measuredAmps = await Task.Run(() => InstrumentCommands.PollOutputCurrentAsync(psu, Info)).ConfigureAwait(false);

            await _ui.InvokeAsync(() =>
            {
                if (!IsRunning) return;
                if (measuredAmps is double a)
                {
                    _latestCurrA = a;
                    LiveCurrText = $"{a:0.00}";
                }
                if (Project.UseSimulation)
                    PrimeSimulationTelemetry();
            }, DispatcherPriority.Background);
        }
        finally
        {
            Volatile.Write(ref _telemetryPollInFlight, 0);
        }
    }

    private DispatcherTimer? _tempPollTimer;
    private int _tempPollInFlight;

    internal void StartTempPolling()
    {
        if (_tempPollTimer is not null) return;
        _tempPollTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => _ = PollTempSensorsAsync(), _ui);
        _tempPollTimer.Start();
        _ = PollTempSensorsAsync();
    }

    internal void StopTempPolling()
    {
        _tempPollTimer?.Stop();
        _tempPollTimer = null;
    }

    internal async Task PollTempSensorsAsync()
    {
        if (IsShuttingDown || Project.UseSimulation) return;
        if (Interlocked.CompareExchange(ref _tempPollInFlight, 1, 0) != 0) return;
        try
        {
            var uts = Project.Uts;
            var port = uts.TempSerial;
            var baud = uts.TempBaudRate > 0 ? uts.TempBaudRate : 9600;
            var chamberSlave = uts.ChamberTempSlaveId;
            var cabinetSlave = uts.CabinetTempSlaveId;
            var regAddr = (ushort)Math.Clamp(uts.TempRegisterAddress, 0, ushort.MaxValue);
            var offset = double.IsFinite(uts.TemperatureOffset) ? uts.TemperatureOffset : 0.0;

            var reading = await Task.Run(() =>
                ModbusTempSensor.ReadDualTemperatures(port, chamberSlave, cabinetSlave, regAddr, offset, baud))
                .ConfigureAwait(false);

            if (reading.ChamberTempC is null && reading.CabinetTempC is null)
                return;

            await _ui.InvokeAsync(() =>
            {
                if (IsShuttingDown) return;
                if (reading.ChamberTempC is double ch)
                {
                    _latestChamberTempC = ch;
                    LiveChamberTempText = $"{ch:0.0}";
                }
                if (reading.CabinetTempC is double cab)
                {
                    _latestCabinetTempC = cab;
                    LiveTempText = $"{cab:0.0}";
                }
            }, DispatcherPriority.Background);
        }
        catch { /* 后台温度轮询异常不影响主流程 */ }
        finally
        {
            Volatile.Write(ref _tempPollInFlight, 0);
        }
    }

    private DispatcherTimer? _ethStatusTimer;
    private int _ethPollInFlight;

    internal void StartEthStatusPolling()
    {
        if (_ethStatusTimer is not null) return;
        _ethStatusTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Background, (_, _) => _ = PollStationEthernetStatusAsync(), _ui);
        _ethStatusTimer.Start();
        _ = PollStationEthernetStatusAsync();
    }

    internal void StopEthStatusPolling()
    {
        _ethStatusTimer?.Stop();
        _ethStatusTimer = null;
    }

    private (string T1P5Ip, string T1P6Ip, string TxIp) ResolveScriptEthernetTargets()
    {
        var t1P5 = "172.20.20.44";
        var t1P6 = "172.20.20.45";
        var tx = "172.20.20.33";
        if (_script is null) return (t1P5, t1P6, tx);
        foreach (var item in _script.Items)
        {
            var lvType = item.Params.GetString("lv_type");
            if (lvType.Equals("TSNS1", StringComparison.OrdinalIgnoreCase))
            {
                var m = System.Text.RegularExpressions.Regex.Match(item.Params.GetString("tsn_cmd"), @"\b\d{1,3}(?:\.\d{1,3}){3}\b");
                if (m.Success) t1P5 = m.Value;
            }
            else if (lvType.Equals("TSNS2", StringComparison.OrdinalIgnoreCase))
            {
                var m = System.Text.RegularExpressions.Regex.Match(item.Params.GetString("tsn_cmd"), @"\b\d{1,3}(?:\.\d{1,3}){3}\b");
                if (m.Success) t1P6 = m.Value;
            }
            else if (lvType.Equals("EthP7", StringComparison.OrdinalIgnoreCase))
            {
                var m = System.Text.RegularExpressions.Regex.Match(item.Params.GetString("lv_command"), @"\b\d{1,3}(?:\.\d{1,3}){3}\b");
                if (m.Success) tx = m.Value;
            }
        }
        return (t1P5, t1P6, tx);
    }

    internal async Task PollStationEthernetStatusAsync()
    {
        if (IsShuttingDown || !IsDv || Stations.Count == 0) return;
        if (Interlocked.CompareExchange(ref _ethPollInFlight, 1, 0) != 0) return;
        try
        {
            var simulated = Project.UseSimulation;
            var (t1P5Ip, t1P6Ip, defaultTxIp) = ResolveScriptEthernetTargets();
            var snapshot = Stations.Select(s =>
            {
                var sw = _bench.Station(s.Index)?.LegacySwitchEndpoints;
                var ep1 = sw is not null && sw.TryGetValue("TestIP_1", out var v1) ? v1 : $"192.168.246.201/{s.Index + 1}";
                var ep2 = sw is not null && sw.TryGetValue("TestIP_2", out var v2) ? v2 : $"192.168.246.202/{s.Index + 1}";
                var txIp = !string.IsNullOrWhiteSpace(s.EcuIp) && System.Net.IPAddress.TryParse(s.EcuIp.Trim(), out _)
                    ? s.EcuIp.Trim()
                    : defaultTxIp;
                return (Station: s, Index: s.Index, Enabled: s.Enabled, EcuConnected: s.EcuConnected,
                    PrevT1P5: s.EthT1P5Online, PrevT1P6: s.EthT1P6Online, Ep1: ep1, Ep2: ep2, TxIp: txIp);
            }).ToArray();

            var results = new (StationViewModel Station, bool T1P5, bool T1P6, bool Tx, string L1, string L2, string Ltx)[snapshot.Length];
            await Task.Run(async () =>
            {
                for (var i = 0; i < snapshot.Length; i++)
                {
                    var item = snapshot[i];
                    var l1 = $"{item.Ep1} → {t1P5Ip}";
                    var l2 = $"{item.Ep2} → {t1P6Ip}";
                    var ltx = item.TxIp;
                    if (!item.Enabled)
                    {
                        results[i] = (item.Station, false, false, false, l1, l2, ltx);
                        continue;
                    }
                    if (simulated)
                    {
                        results[i] = (item.Station, item.EcuConnected, item.EcuConnected, item.EcuConnected, l1, l2, ltx);
                        continue;
                    }
                    if (ScriptLabViewExecutor.IsStationSleepQuiet(item.Index))
                    {
                        // 休眠静音期禁止发送任何以太网 Ping / 交换机探活帧，避免周期网络包唤醒休眠中的 DUT
                        results[i] = (item.Station, false, false, false, l1, l2, ltx);
                        continue;
                    }
                    using var cts = new CancellationTokenSource(1200);
                    bool txOk = false;
                    try { txOk = await ScriptLabViewExecutor.ProbeStationTxOnlineAsync(item.TxIp, item.Index, 250, cts.Token).ConfigureAwait(false); }
                    catch { txOk = false; }

                    bool t1P5Ok = ScriptLabViewExecutor.IsTsnJobActive(item.Index, 1)
                        ? item.PrevT1P5
                        : ScriptLabViewExecutor.ProbeStationSwitchT1Online(item.Ep1, t1P5Ip);
                    bool t1P6Ok = ScriptLabViewExecutor.IsTsnJobActive(item.Index, 2)
                        ? item.PrevT1P6
                        : ScriptLabViewExecutor.ProbeStationSwitchT1Online(item.Ep2, t1P6Ip);

                    results[i] = (item.Station, t1P5Ok, t1P6Ok, txOk, l1, l2, ltx);
                }
            }).ConfigureAwait(false);

            await _ui.InvokeAsync(() =>
            {
                foreach (var r in results)
                {
                    r.Station.EthT1P5Endpoint = r.L1;
                    r.Station.EthT1P6Endpoint = r.L2;
                    r.Station.EthTxEndpoint = r.Ltx;
                    r.Station.EthT1P5Online = r.T1P5;
                    r.Station.EthT1P6Online = r.T1P6;
                    r.Station.EthTxOnline = r.Tx;
                }
            }, DispatcherPriority.Background);
        }
        catch { /* 后台探测异常不影响主流程 */ }
        finally
        {
            Volatile.Write(ref _ethPollInFlight, 0);
        }
    }

    private void EndBatchProgress(bool completed)
    {
        _batchProgressTimer?.Stop();
        _batchProgressTimer = null;
        _batchClock?.Stop();
        UpdateBatchProgress(completed);
        _batchClock = null;
    }

    private static string FormatHourMin(TimeSpan d)
    {
        if (d < TimeSpan.Zero) d = TimeSpan.Zero;
        return $"{(long)d.TotalHours:00}:{d.Minutes:00}:{d.Seconds:00}";
    }

    /// <summary>将当前供电阶段时长格式化为无补零的 HHour:MMinute（正时长按整分钟向上取整，零或负值归零）。</summary>
    private static string FormatStepHourMinute(TimeSpan d)
    {
        if (d <= TimeSpan.Zero) return "0Hour:0Minute";
        var totalMinutes = (d.Ticks - 1) / TimeSpan.TicksPerMinute + 1;
        return $"{totalMinutes / 60}Hour:{totalMinutes % 60}Minute";
    }

    private static string FormatElapsed(TimeSpan duration)
    {
        if (duration.TotalSeconds < 60) return $"{duration.TotalSeconds:0.#}s";
        return $"{(long)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
    }

    private static string RoundLabel(TestCycle cycle) => cycle.TotalRounds > 0
        ? Loc.F("Progress.RoundOfTotal", cycle.Round, cycle.TotalRounds)
        : Loc.F("Progress.Round", cycle.Round);

    private static string RunModeLabel(RunMode mode, string testKind) => mode switch
    {
        RunMode.EeBatch => Loc.T(testKind == nameof(TestKind.EMC) ? "RunMode.EmcBatch" : "RunMode.EeBatch"),
        RunMode.PtBatch => Loc.T("RunMode.PtBatch"),
        RunMode.DvPvAuto => Loc.T("RunMode.DvPvAuto"),
        _ => Loc.T("RunMode.Selected"),
    };
}
