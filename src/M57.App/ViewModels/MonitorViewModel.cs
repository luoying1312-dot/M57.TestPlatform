using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using M57.App.Controls;
using M57.App.Localization;
using M57.Core.Comm.Can;
using M57.Core.Diagnostics;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.App.ViewModels;

/// <summary>电压/电流监控卡片。</summary>
public partial class RailTile : ObservableObject
{
    public string Name { get; init; } = "";
    public string RangeText { get; set; } = "";
    [ObservableProperty] private string _valueText = "—";
    [ObservableProperty] private bool _isAlarm;
    [ObservableProperty] private bool _hasData;
}

/// <summary>CAN 负载率柱（含实时帧率）。</summary>
public partial class BarItem : ObservableObject
{
    public string Name { get; init; } = "";
    [ObservableProperty] private double _value;
    [ObservableProperty] private string _valueText = "—";
    [ObservableProperty] private string _subText = "0 fps";
    [ObservableProperty] private string _toolTipText = "";
}

/// <summary>
/// 多通道实时数据监控（1 Hz）：
/// - 为 6 个测试工位（Module 1..6）各自独立维护 5 分钟温度曲线、电压/电流卡片、CAN1..3 实时负载与帧率、以太网吞吐量与 CPU/NPU/DDR 缓存；
/// - 切换通道时保留全部历史曲线与读数，绝不清空；
/// - 测试运行中零侵入旁路统计 CAN 实时帧率/总线负载、本机绑定网卡实时以太网流量、环境温箱与步骤实测温度/电压/吞吐量；
/// - 非测试运行中同时支持 ECU UDS (0x0366 / 0x0367 / 0x0326) 与 Agent (mon_snapshot) 主动轮询。
/// </summary>
public partial class MonitorViewModel : ObservableObject
{
    private const int MaxChannels = 6;
    private const int MaxDynamicRails = 18;
    private static readonly Color[] Palette =
    [
        Color.FromRgb(0xD6, 0x45, 0x45),
        Color.FromRgb(0x2E, 0x9E, 0x5B),
        Color.FromRgb(0x2F, 0x7E, 0xD8),
        Color.FromRgb(0xD9, 0x8E, 0x1F),
    ];

    private sealed class CanAtomicCounter
    {
        public long TxFrames;
        public long RxFrames;
        public long UsedMicroseconds;
    }

    private sealed class EthNicSample
    {
        public string NicId = "";
        public long LastBytesSent;
        public long LastBytesRecv;
        public DateTime LastTime;
        public bool Initialized;
    }

    private sealed class ChannelState
    {
        public int Index;
        public string DisplayName = "";
        public List<ChartSeries> TemperatureSeries = new();
        public ChartSeries[] EthernetSeries;
        public List<RailTile> Rails = new();
        public List<BarItem> CanLoads = new();
        public CanAtomicCounter[] CanCounters = Enumerable.Range(0, 8).Select(_ => new CanAtomicCounter()).ToArray();
        public EthNicSample NicSample = new();
        public List<double> TxHistory = new();
        public List<double> RxHistory = new();
        public double CpuLoad = double.NaN;
        public double NpuLoad = double.NaN;
        public string DdrText = "—";
        public string EthText = "TX —  /  RX —";
        public string TempSummaryText = "—";
        public string CanSummaryText = "0 fps";
        public string SupplySummaryText = "";
        public int AlarmCount;
        public double? LatestSocTemp;
        public double? LatestSensorTemp;
        public double? LatestChamberTemp;
        public string? TempWarningNote;
        public DateTime LastTestEthSampleUtc = DateTime.MinValue;
        public string? P5EthStatus;
        public string? P6EthStatus;
        public double LatestNicMbps = double.NaN;

        public ChannelState(int index)
        {
            Index = index;
            DisplayName = $"Module {index + 1}";
            EthernetSeries =
            [
                new ChartSeries { Name = "P5/TX", Color = Color.FromRgb(0x2F, 0x7E, 0xD8) },
                new ChartSeries { Name = "P6/RX", Color = Color.FromRgb(0x2E, 0x9E, 0x5B) },
                new ChartSeries { Name = "PC NIC", Color = Color.FromRgb(0xD9, 0x8E, 0x1F) },
            ];
            EnsureDefaultTemperatureSeries();
            EnsureCanBars(3);
        }

        public void EnsureDefaultTemperatureSeries()
        {
            if (TemperatureSeries.Count > 0) return;
            TemperatureSeries =
            [
                new ChartSeries { Name = "SoC", Color = Palette[0] },
                new ChartSeries { Name = "Sensor", Color = Palette[1] },
                new ChartSeries { Name = "Chamber", Color = Palette[2] },
            ];
        }

        public void EnsureCanBars(int count)
        {
            var target = Math.Max(3, count);
            while (CanLoads.Count < target)
                CanLoads.Add(new BarItem { Name = $"CAN{CanLoads.Count + 1}" });
            while (CanLoads.Count > target)
                CanLoads.RemoveAt(CanLoads.Count - 1);
        }
    }

    private DeviceHub _hub;
    private readonly DispatcherTimer _timer;
    private readonly TimeSpan _window = TimeSpan.FromMinutes(5);
    private readonly ChannelState[] _channels;
    private int _activeChannelIndex;
    private ProductProfile? _profile;
    private bool _busy;
    private bool _isTabActive;
    private bool _isTestRunning;
    private bool _stopped;
    private DateTime _lastTickUtc = DateTime.UtcNow;

    /// <summary>可选外部环境温度提供者（温箱/机柜 ℃）。</summary>
    public Func<double?>? ChamberTempProvider { get; set; }
    /// <summary>可选外部供电电压提供者（母线 V）。</summary>
    public Func<double?>? SupplyVoltProvider { get; set; }
    /// <summary>可选工位以太网目标 IP 提供者，用于匹配本机绑定网卡。</summary>
    public Func<int, string?>? StationIpProvider { get; set; }

    public IReadOnlyList<ChartSeries> TemperatureSeries { get; private set; } = Array.Empty<ChartSeries>();
    public IReadOnlyList<ChartSeries> EthernetSeries { get; private set; } = Array.Empty<ChartSeries>();
    public ObservableCollection<RailTile> Rails { get; } = new();
    public ObservableCollection<BarItem> CanLoads { get; } = new();

    [ObservableProperty] private int _version;
    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private double _cpuLoad = double.NaN;
    [ObservableProperty] private double _npuLoad = double.NaN;
    [ObservableProperty] private string _ddrText = "—";
    [ObservableProperty] private string _ethText = "TX —  /  RX —";
    [ObservableProperty] private string _tempSummaryText = "—";
    [ObservableProperty] private string _canSummaryText = "0 fps";
    [ObservableProperty] private string _supplySummaryText = "";
    [ObservableProperty] private string _statusText = "Ready";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AlarmCountDisplay))] private int _alarmCount;
    [ObservableProperty] private int _activeChannelIndexDisplay;
    /// <summary>当前查看的数据源通道名称（如 Module 1 / Station 1）。</summary>
    [ObservableProperty] private string _sourceName = "Module 1";

    public string AlarmCountDisplay => Loc.F("Main.Wave.OutOfLimit", AlarmCount);

    public MonitorViewModel(DeviceHub hub)
    {
        _hub = hub;
        _channels = Enumerable.Range(0, MaxChannels).Select(i => new ChannelState(i)).ToArray();
        BindActiveChannelToUi();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += async (_, _) => await TickAsync();
        Loc.LanguageChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged(UiLanguage _)
    {
        OnPropertyChanged(nameof(AlarmCountDisplay));
        if (!_stopped)
        {
            if (!Enabled || !_isTabActive)
            {
                StatusText = $"{FormatPrefix()}" + (!Enabled ? Loc.T("Mon.Disabled") : Loc.T("Mon.PausedTab"));
            }
            else
            {
                UpdateStatusText();
            }
        }
    }

    partial void OnEnabledChanged(bool value) => UpdatePollingState();

    /// <summary>控制 1 Hz 监控定时器：处于 Waveform 页签且启用刷新时始终运行（测试中仅做零侵入被动统计，不抢占 UDS/Agent）。</summary>
    public void SetPollingContext(bool tabActive, bool isRunning)
    {
        _isTabActive = tabActive;
        _isTestRunning = isRunning;
        UpdatePollingState();
    }

    public void Stop()
    {
        _stopped = true;
        _timer.Stop();
        Loc.LanguageChanged -= OnLanguageChanged;
    }

    private void UpdatePollingState()
    {
        if (_stopped || !Enabled || !_isTabActive)
        {
            _timer.Stop();
            if (!_stopped)
            {
                StatusText = $"{FormatPrefix()}" + (!Enabled
                    ? Loc.T("Mon.Disabled")
                    : Loc.T("Mon.PausedTab"));
            }
            return;
        }
        _lastTickUtc = DateTime.UtcNow;
        if (!_timer.IsEnabled)
        {
            _timer.Start();
            _ = TickAsync();
        }
        else
        {
            UpdateStatusText();
        }
    }

    private string FormatPrefix() => SourceName.Length > 0 ? SourceName + ": " : "";

    /// <summary>兼容旧调用入口：切换到指定通道并保留该通道已有 5 分钟历史。</summary>
    public void SetHub(DeviceHub hub, string sourceName = "")
    {
        var idx = TryParseStationIndex(sourceName, _activeChannelIndex);
        SelectChannel(idx, hub, sourceName);
    }

    /// <summary>切换当前展示的通道（0..5），不清空任何通道的历史曲线与读数。</summary>
    public void SelectChannel(int channelIndex, DeviceHub? hub = null, string? sourceName = null)
    {
        var idx = Math.Clamp(channelIndex, 0, MaxChannels - 1);
        if (hub is not null) _hub = hub;
        var label = string.IsNullOrWhiteSpace(sourceName) ? $"Module {idx + 1}" : sourceName;
        _channels[idx].DisplayName = label;
        SourceName = label;
        _activeChannelIndex = idx;
        ActiveChannelIndexDisplay = idx;
        BindActiveChannelToUi();
        UpdateStatusText();
        Version++;
    }

    public void SetProfile(ProductProfile profile)
    {
        _profile = profile;
        var hasProfileTemps = profile.Temperatures.Count > 0;
        var hasProfileVolts = profile.Voltages.Any(r => !r.Reserved);
        var canCount = Math.Max(3, profile.CanChannelCount);

        foreach (var ch in _channels)
        {
            if (hasProfileTemps)
            {
                ch.TemperatureSeries = profile.Temperatures
                    .Select((t, i) => new ChartSeries { Name = t.Name.Replace(" Temperature", ""), Color = Palette[i % Palette.Length] })
                    .ToList();
            }
            else
            {
                ch.TemperatureSeries.Clear();
                ch.EnsureDefaultTemperatureSeries();
            }

            if (hasProfileVolts)
            {
                ch.Rails = profile.Voltages.Where(r => !r.Reserved).Select(r => new RailTile
                {
                    Name = r.Name,
                    RangeText = r.Min is not null && r.Max is not null
                        ? $"{r.Min:0.###} ~ {r.Max:0.###} V{(r.Judge ? "" : " (Log Only)")}"
                        : "Log Only",
                }).ToList();
            }
            ch.EnsureCanBars(canCount);
        }

        BindActiveChannelToUi();
        Version++;
    }

    /// <summary>
    /// 零侵入被动记录 CAN 帧（可从任意后台线程高频调用，纯原子操作，零锁不阻塞总线线程）。
    /// </summary>
    public void RecordCanFrame(int stationIndex, int canChannel, bool isTx, CanFrame frame, int arbBitrate = 500_000, int dataBitrate = 2_000_000)
    {
        if (stationIndex is < 0 or >= MaxChannels) return;
        if (canChannel is < 1 or > 8) return;
        var counter = _channels[stationIndex].CanCounters[canChannel - 1];
        if (isTx) Interlocked.Increment(ref counter.TxFrames);
        else Interlocked.Increment(ref counter.RxFrames);

        var arb = Math.Max(10_000, arbBitrate);
        var data = Math.Max(arb, dataBitrate);
        var bytes = frame.Data?.Length ?? 0;
        double us;
        if (frame.Fd && frame.Brs)
        {
            var arbBits = frame.Extended ? 48.0 : 29.0;
            var dataBits = (20.0 + bytes * 8.0) * 1.15;
            us = arbBits * 1_000_000.0 / arb + dataBits * 1_000_000.0 / data;
        }
        else
        {
            var totalBits = ((frame.Extended ? 67.0 : 47.0) + bytes * 8.0) * 1.15;
            us = totalBits * 1_000_000.0 / arb;
        }
        Interlocked.Add(ref counter.UsedMicroseconds, Math.Max(1L, (long)Math.Round(us)));
    }

    /// <summary>
    /// 从测试步骤结果中被动提取温度、电压/电流、以太网吞吐量与 CPU/NPU 指标，按工位独立缓存（UI 线程调用）。
    /// </summary>
    public void RecordTestResult(int stationIndex, TestItemDefinition item, TestResult result, double? supplyVolt = null, double? chamberTempC = null)
    {
        if (stationIndex is < 0 or >= MaxChannels) return;
        var ch = _channels[stationIndex];
        var now = DateTime.Now;
        var updated = false;

        if (supplyVolt is double sv && !double.IsNaN(sv))
        {
            UpsertRail(ch, "Supply Bus", $"{sv:0.00} V", "Power Supply", isAlarm: false);
            ch.SupplySummaryText = $"Bus {sv:0.00} V";
            updated = true;
        }

        foreach (var m in result.Measurements)
        {
            if (m.Numeric is not double num || double.IsNaN(num) || double.IsInfinity(num)) continue;
            var unit = (m.Unit ?? "").Trim();
            var rawName = !string.IsNullOrWhiteSpace(m.Name) ? m.Name : (item.Name ?? "");
            var upperName = rawName.ToUpperInvariant();
            var upperItem = (item.Name ?? "").ToUpperInvariant();

            // 1. 温度指标（℃ / °C / SocTemp / IMU_*_Temp / NTC）
            if (IsTemperatureMeasurement(upperName, upperItem, unit))
            {
                if (num is >= -60 and <= 200)
                {
                    var isSoc = upperName.Contains("SOC") || upperItem.Contains("SOC") || upperName.Contains("CPU") || upperName.Contains("MCU");
                    var seriesIdx = isSoc ? 0 : (ch.TemperatureSeries.Count > 1 ? 1 : 0);
                    ch.EnsureDefaultTemperatureSeries();
                    ch.TemperatureSeries[Math.Min(seriesIdx, ch.TemperatureSeries.Count - 1)].Add(now, num, _window);
                    if (isSoc) ch.LatestSocTemp = num;
                    else ch.LatestSensorTemp = num;
                }
                else
                {
                    ch.TempWarningNote = $"{ShortenLabel(rawName)}={num:0.#}℃ (OOR)";
                }
                RefreshTempSummary(ch);
                updated = true;
                continue;
            }

            // 2. 以太网吞吐量（Mbps / Mbits）
            if (unit.Contains("MBPS", StringComparison.OrdinalIgnoreCase) ||
                unit.Contains("MBITS", StringComparison.OrdinalIgnoreCase) ||
                ((upperName.Contains("IPERF") || upperItem.Contains("TSNR") || upperName.Contains("THROUGHPUT")) && num >= 0))
            {
                var isRx = upperName.Contains("RX") || upperName.Contains("DOWN") || upperItem.Contains("RX");
                var isTx = upperName.Contains("TX") || upperName.Contains("UP") || upperItem.Contains("TX");
                if (isRx && !isTx)
                {
                    ch.EthernetSeries[1].Add(now, num, _window);
                    ch.RxHistory.Add(num);
                    if (ch.RxHistory.Count > 300) ch.RxHistory.RemoveAt(0);
                }
                else
                {
                    ch.EthernetSeries[0].Add(now, num, _window);
                    ch.TxHistory.Add(num);
                    if (ch.TxHistory.Count > 300) ch.TxHistory.RemoveAt(0);
                    if (!isTx)
                    {
                        ch.EthernetSeries[1].Add(now, num, _window);
                        ch.RxHistory.Add(num);
                        if (ch.RxHistory.Count > 300) ch.RxHistory.RemoveAt(0);
                    }
                }
                ch.LastTestEthSampleUtc = DateTime.UtcNow;
                RefreshEthSummary(ch);
                updated = true;
                continue;
            }

            // 3. CPU / NPU / DDR
            if (upperName.Contains("CPU") && unit == "%")
            {
                ch.CpuLoad = Math.Clamp(num, 0, 100);
                updated = true;
                continue;
            }
            if (upperName.Contains("NPU") && unit == "%")
            {
                ch.NpuLoad = Math.Clamp(num, 0, 100);
                updated = true;
                continue;
            }
            if (upperName.Contains("DDR") && unit.Contains("GB", StringComparison.OrdinalIgnoreCase))
            {
                ch.DdrText = $"{num:0.00} GB/s";
                updated = true;
                continue;
            }

            // 4. 电压 / 电流轨监控（V / mV / A / mA，排除占空比与频率）
            if (IsVoltageOrCurrentMeasurement(upperName, upperItem, unit))
            {
                var label = ShortenLabel(rawName);
                var valText = FormatRailValue(num, unit);
                var rangeText = m.Min is double lo && m.Max is double hi
                    ? $"{lo:0.###} ~ {hi:0.###} {unit}".Trim()
                    : "Measured";
                var alarm = m.Pass == false ||
                    (m.Min is double minV && num < minV) ||
                    (m.Max is double maxV && num > maxV);
                UpsertRail(ch, label, valText, rangeText, alarm);
                if (upperItem.Contains("I_CURRENT") || upperName.Contains("I_CURRENT"))
                    ch.SupplySummaryText = supplyVolt is double v ? $"Bus {v:0.00} V · {valText}" : valText;
                updated = true;
            }
        }

        if (chamberTempC is double ct && !double.IsNaN(ct))
        {
            ch.LatestChamberTemp = ct;
            RefreshTempSummary(ch);
        }

        if (updated && stationIndex == _activeChannelIndex)
        {
            SyncScalarAndCollectionsFromActiveChannel();
            Version++;
        }
    }

    /// <summary>接收 TSN (1000M T1 交换机 P5/P6 iperf3) 打流启动与逐秒吞吐量解析结果（UI 线程调用）。</summary>
    public void RecordTsnTraffic(ScriptLabViewExecutor.TsnTrafficReport report)
    {
        if (report.StationIndex is < 0 or >= MaxChannels) return;
        var ch = _channels[report.StationIndex];
        var isP6 = report.Slot == 2 || report.Label.Contains("P6", StringComparison.OrdinalIgnoreCase);
        var seriesIdx = isP6 ? 1 : 0;
        var history = isP6 ? ch.RxHistory : ch.TxHistory;

        if (report.IsRunning)
        {
            var runningText = double.IsNaN(report.TargetMbps)
                ? "Running iperf3..."
                : $"Running ({report.TargetMbps:0}M)...";
            if (isP6) ch.P6EthStatus = runningText;
            else ch.P5EthStatus = runningText;
        }
        else
        {
            var series = ch.EthernetSeries[seriesIdx];
            var baseTime = report.StartedAt;
            var lastPointTime = series.Points.Count > 0 ? series.Points[^1].Time : DateTime.MinValue;
            if (report.Samples.Count > 0)
            {
                foreach (var (offsetSec, mbps) in report.Samples)
                {
                    var ptTime = baseTime.AddSeconds(offsetSec);
                    if (ptTime <= lastPointTime) ptTime = lastPointTime.AddMilliseconds(100);
                    if (ptTime > report.FinishedAt) ptTime = report.FinishedAt;
                    series.Add(ptTime, mbps, _window);
                    lastPointTime = ptTime;
                    history.Add(mbps);
                    if (history.Count > 300) history.RemoveAt(0);
                }
            }
            else if (!double.IsNaN(report.AvgMbps))
            {
                var ptTime = report.FinishedAt > lastPointTime ? report.FinishedAt : lastPointTime.AddMilliseconds(100);
                series.Add(ptTime, report.AvgMbps, _window);
                history.Add(report.AvgMbps);
                if (history.Count > 300) history.RemoveAt(0);
            }

            var status = !double.IsNaN(report.AvgMbps)
                ? $"{report.AvgMbps:0.0} Mbps (Loss {report.LossPct:0.##}%)"
                : $"Loss {report.LossPct:0.##}%";
            if (isP6) ch.P6EthStatus = status;
            else ch.P5EthStatus = status;
            ch.LastTestEthSampleUtc = DateTime.UtcNow;
        }

        RefreshEthSummary(ch);
        if (report.StationIndex == _activeChannelIndex)
        {
            SyncScalarAndCollectionsFromActiveChannel();
            Version++;
        }
    }

    private static bool IsTemperatureMeasurement(string upperName, string upperItem, string unit)
    {
        if (unit.Contains('℃') || unit.Equals("C", StringComparison.OrdinalIgnoreCase) || unit.Equals("°C", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(unit))
            return false;
        return upperName.Contains("SOCTEMP") || upperName.Contains("_TEMP") || upperName.Contains("NTC_DET") ||
               (string.IsNullOrEmpty(upperName) && upperItem.Contains("SOCTEMP"));
    }

    private static bool IsVoltageOrCurrentMeasurement(string upperName, string upperItem, string unit)
    {
        if (upperName.Contains("DUTY") || upperName.Contains("FREQ") || upperName.Contains("_FRE")) return false;
        if (unit.Equals("V", StringComparison.OrdinalIgnoreCase) ||
            unit.Equals("mV", StringComparison.OrdinalIgnoreCase) ||
            unit.Equals("A", StringComparison.OrdinalIgnoreCase) ||
            unit.Equals("mA", StringComparison.OrdinalIgnoreCase))
            return true;
        return upperItem.StartsWith("POC_VOLT", StringComparison.OrdinalIgnoreCase) ||
               upperItem.StartsWith("DC_", StringComparison.OrdinalIgnoreCase) ||
               upperItem.Contains("I_CURRENT", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatRailValue(double num, string unit) =>
        unit.Equals("mV", StringComparison.OrdinalIgnoreCase) ? $"{num:0.#} mV"
        : unit.Equals("mA", StringComparison.OrdinalIgnoreCase) ? $"{num:0.#} mA"
        : unit.Equals("A", StringComparison.OrdinalIgnoreCase) ? $"{num:0.000} A"
        : $"{num:0.000} V";

    private static string ShortenLabel(string name)
    {
        var s = name.Trim();
        var idx = s.IndexOf("::", StringComparison.Ordinal);
        if (idx >= 0 && idx + 2 < s.Length) s = s[(idx + 2)..];
        s = Regex.Replace(s, @"^read\s+", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"(_ReSult|_ReS|\|DC)$", "", RegexOptions.IgnoreCase);
        s = s.Replace("MCU_", "", StringComparison.OrdinalIgnoreCase);
        return s.Length > 26 ? s[..26] : s;
    }

    private static void UpsertRail(ChannelState ch, string name, string valueText, string rangeText, bool isAlarm)
    {
        var tile = ch.Rails.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (tile is null)
        {
            if (ch.Rails.Count >= MaxDynamicRails)
            {
                // 优先替换最早的非告警非供电卡片，避免无限增长
                var dropIdx = ch.Rails.FindIndex(r => !r.IsAlarm && !r.Name.Equals("Supply Bus", StringComparison.OrdinalIgnoreCase));
                ch.Rails.RemoveAt(dropIdx >= 0 ? dropIdx : 0);
            }
            tile = new RailTile { Name = name, RangeText = rangeText };
            ch.Rails.Add(tile);
        }
        else if (!string.IsNullOrWhiteSpace(rangeText))
        {
            tile.RangeText = rangeText;
        }
        tile.ValueText = valueText;
        tile.HasData = true;
        tile.IsAlarm = isAlarm;
        ch.AlarmCount = ch.Rails.Count(r => r.IsAlarm);
    }

    private static void RefreshTempSummary(ChannelState ch)
    {
        var parts = new List<string>(4);
        if (ch.LatestSocTemp is double s) parts.Add($"SoC {s:0.0}℃");
        if (ch.LatestSensorTemp is double n) parts.Add($"Sensor {n:0.0}℃");
        if (ch.LatestChamberTemp is double c) parts.Add($"Chamber {c:0.0}℃");
        if (!string.IsNullOrEmpty(ch.TempWarningNote)) parts.Add(ch.TempWarningNote);
        ch.TempSummaryText = parts.Count > 0 ? string.Join("  ·  ", parts) : "—";
    }

    private static void RefreshEthSummary(ChannelState ch)
    {
        if (!string.IsNullOrEmpty(ch.P5EthStatus) || !string.IsNullOrEmpty(ch.P6EthStatus))
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrEmpty(ch.P5EthStatus)) parts.Add($"P5(T1-1): {ch.P5EthStatus}");
            if (!string.IsNullOrEmpty(ch.P6EthStatus)) parts.Add($"P6(T1-2): {ch.P6EthStatus}");
            if (!double.IsNaN(ch.LatestNicMbps)) parts.Add($"PC NIC: {ch.LatestNicMbps:0.00} Mbps");
            ch.EthText = string.Join("   |   ", parts);
            return;
        }
        if (ch.TxHistory.Count == 0 && ch.RxHistory.Count == 0)
        {
            ch.EthText = double.IsNaN(ch.LatestNicMbps) ? "P5/TX —  /  P6/RX —" : $"PC NIC: {ch.LatestNicMbps:0.00} Mbps (Waiting for T1 iperf3)";
            return;
        }
        var txPeak = ch.TxHistory.Count > 0 ? ch.TxHistory.Max() : 0;
        var txAvg = ch.TxHistory.Count > 0 ? ch.TxHistory.Average() : 0;
        var rxPeak = ch.RxHistory.Count > 0 ? ch.RxHistory.Max() : 0;
        var rxAvg = ch.RxHistory.Count > 0 ? ch.RxHistory.Average() : 0;
        ch.EthText = $"P5/TX Peak {txPeak:0.0} / Avg {txAvg:0.0} Mbps     P6/RX Peak {rxPeak:0.0} / Avg {rxAvg:0.0} Mbps";
    }

    private void BindActiveChannelToUi()
    {
        var ch = _channels[_activeChannelIndex];
        TemperatureSeries = ch.TemperatureSeries;
        EthernetSeries = ch.EthernetSeries;
        OnPropertyChanged(nameof(TemperatureSeries));
        OnPropertyChanged(nameof(EthernetSeries));
        SyncScalarAndCollectionsFromActiveChannel();
    }

    private void SyncScalarAndCollectionsFromActiveChannel()
    {
        var ch = _channels[_activeChannelIndex];

        // 同步 Rails（避免不必要 Clear 引起滚动抖动）
        if (Rails.Count != ch.Rails.Count || !Rails.SequenceEqual(ch.Rails))
        {
            Rails.Clear();
            foreach (var r in ch.Rails) Rails.Add(r);
        }

        if (CanLoads.Count != ch.CanLoads.Count || !CanLoads.SequenceEqual(ch.CanLoads))
        {
            CanLoads.Clear();
            foreach (var c in ch.CanLoads) CanLoads.Add(c);
        }

        CpuLoad = ch.CpuLoad;
        NpuLoad = ch.NpuLoad;
        DdrText = ch.DdrText;
        EthText = ch.EthText;
        TempSummaryText = ch.TempSummaryText;
        CanSummaryText = ch.CanSummaryText;
        SupplySummaryText = ch.SupplySummaryText;
        AlarmCount = ch.AlarmCount;
    }

    private async Task TickAsync()
    {
        if (_stopped || _busy || !Enabled || !_isTabActive) return;
        _busy = true;
        try
        {
            var now = DateTime.Now;
            var nowUtc = DateTime.UtcNow;
            var elapsedSec = Math.Clamp((nowUtc - _lastTickUtc).TotalSeconds, 0.2, 5.0);
            _lastTickUtc = nowUtc;

            // 1. 零侵入本地 1 Hz 实时统计（测试中与空闲中均持续生效）
            SamplePassiveCanLoads(elapsedSec);
            SamplePassiveEnvironmentAndSupply(now);
            SampleLocalEthernetThroughput(now);

            // 2. 仅非测试运行中才主动轮询 ECU UDS 与板端 Agent（防止抢占测试通道）
            var hub = _hub;
            if (!_isTestRunning && _profile is not null)
            {
                if (hub.EcuConnected) await PollEcuAsync(hub, _channels[_activeChannelIndex], now);
                if (hub.AgentConnected) await PollAgentAsync(hub, _channels[_activeChannelIndex], now);
            }

            UpdateStatusText();
            SyncScalarAndCollectionsFromActiveChannel();
            Version++;
        }
        finally
        {
            _busy = false;
        }
    }

    private void UpdateStatusText()
    {
        var hub = _hub;
        var ecu = hub.EcuConnected;
        var agent = hub.AgentConnected;
        if (_isTestRunning)
        {
            StatusText = $"{FormatPrefix()}{Loc.T("Mon.Passive")}";
            return;
        }
        StatusText = FormatPrefix() + (ecu, agent) switch
        {
            (true, true) => Loc.Instance.IsChinese ? "ECU + Agent 实时刷新中 (1 Hz)" : "ECU + Agent live refreshing (1 Hz)",
            (true, false) => Loc.Instance.IsChinese ? "ECU + 被动 CAN/ETH 实时监控 (1 Hz)" : "ECU + passive CAN/ETH live (1 Hz)",
            (false, true) => Loc.Instance.IsChinese ? "Agent + 被动 CAN/ETH 实时监控 (1 Hz)" : "Agent + passive CAN/ETH live (1 Hz)",
            _ => Loc.Instance.IsChinese ? "被动监控运行中（1 Hz · CAN / 以太网 / 温箱）" : "Passive monitor active (1 Hz · CAN / ETH / Chamber)",
        };
    }

    private void SamplePassiveCanLoads(double elapsedSec)
    {
        for (var s = 0; s < _channels.Length; s++)
        {
            var ch = _channels[s];
            long totalTx = 0, totalRx = 0;
            for (var c = 0; c < ch.CanLoads.Count && c < ch.CanCounters.Length; c++)
            {
                var counter = ch.CanCounters[c];
                var tx = Interlocked.Exchange(ref counter.TxFrames, 0);
                var rx = Interlocked.Exchange(ref counter.RxFrames, 0);
                var usedUs = Interlocked.Exchange(ref counter.UsedMicroseconds, 0);
                totalTx += tx;
                totalRx += rx;

                var fps = (tx + rx) / elapsedSec;
                var loadPct = Math.Clamp(usedUs / (elapsedSec * 10_000.0), 0.0, 100.0);

                // 如果非测试中 Agent 刚上报过更高负载且本地无流量，保留原值；否则使用实时硬件统计
                if (_isTestRunning || tx + rx > 0 || !_hub.AgentConnected || s != _activeChannelIndex)
                {
                    ch.CanLoads[c].Value = loadPct;
                    ch.CanLoads[c].ValueText = fps > 0 ? $"{loadPct:0.0}%" : "0%";
                    ch.CanLoads[c].SubText = $"{fps:0} fps";
                    ch.CanLoads[c].ToolTipText = $"{ch.CanLoads[c].Name}: Load {loadPct:0.2}% · TX {tx / elapsedSec:0} fps / RX {rx / elapsedSec:0} fps";
                }
            }
            var totalFps = (totalTx + totalRx) / elapsedSec;
            ch.CanSummaryText = $"{totalFps:0} fps (TX {totalTx / elapsedSec:0} / RX {totalRx / elapsedSec:0})";
        }
    }

    private void SamplePassiveEnvironmentAndSupply(DateTime now)
    {
        var chamber = ChamberTempProvider?.Invoke();
        var supply = SupplyVoltProvider?.Invoke();
        foreach (var ch in _channels)
        {
            if (chamber is double ct && !double.IsNaN(ct))
            {
                ch.LatestChamberTemp = ct;
                if (ch.TemperatureSeries.Count >= 3 && ch.TemperatureSeries[2].Name == "Chamber")
                    ch.TemperatureSeries[2].Add(now, ct, _window);
                RefreshTempSummary(ch);
            }
            if (supply is double sv && !double.IsNaN(sv))
            {
                UpsertRail(ch, "Supply Bus", $"{sv:0.00} V", "Power Supply", isAlarm: false);
                if (string.IsNullOrEmpty(ch.SupplySummaryText))
                    ch.SupplySummaryText = $"Bus {sv:0.00} V";
            }
        }
    }

    private void SampleLocalEthernetThroughput(DateTime now)
    {
        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); }
        catch { return; }

        var nicByIp = new Dictionary<string, NetworkInterface>(StringComparer.OrdinalIgnoreCase);
        foreach (var ni in nics)
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            try
            {
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        nicByIp[ua.Address.ToString()] = ni;
            }
            catch { }
        }
        if (nicByIp.Count == 0) return;

        for (var i = 0; i < _channels.Length; i++)
        {
            var ch = _channels[i];
            // 如果过去 3 秒内刚由 iperf / TSNR 步骤更新过真实测速点，不覆盖它
            if ((DateTime.UtcNow - ch.LastTestEthSampleUtc).TotalSeconds < 3.0) continue;

            // 优先匹配该工位专属网卡：172.20.20.(231+i) (EthP7) 或 172.20.20.(241+i) (EthP8)
            var matched = FindStationNics(i, nicByIp);
            if (matched.Count == 0) continue;

            long totalSent = 0, totalRecv = 0;
            var nicKey = string.Join("|", matched.Select(n => n.Id));
            foreach (var ni in matched)
            {
                try
                {
                    var stats = ni.GetIPv4Statistics();
                    totalSent += stats.BytesSent;
                    totalRecv += stats.BytesReceived;
                }
                catch { }
            }

            var sample = ch.NicSample;
            if (!sample.Initialized || sample.NicId != nicKey)
            {
                sample.NicId = nicKey;
                sample.LastBytesSent = totalSent;
                sample.LastBytesRecv = totalRecv;
                sample.LastTime = now;
                sample.Initialized = true;
                continue;
            }

            var dt = (now - sample.LastTime).TotalSeconds;
            if (dt < 0.2) continue;
            var txMbps = Math.Max(0.0, (totalSent - sample.LastBytesSent) * 8.0 / (dt * 1_000_000.0));
            var rxMbps = Math.Max(0.0, (totalRecv - sample.LastBytesRecv) * 8.0 / (dt * 1_000_000.0));
            sample.LastBytesSent = totalSent;
            sample.LastBytesRecv = totalRecv;
            sample.LastTime = now;

            var nicTotal = txMbps + rxMbps;
            ch.LatestNicMbps = nicTotal;
            ch.EthernetSeries[2].Add(now, nicTotal, _window);
            RefreshEthSummary(ch);
        }
    }

    private List<NetworkInterface> FindStationNics(int stationIndex, Dictionary<string, NetworkInterface> nicByIp)
    {
        var result = new List<NetworkInterface>(2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddIp(string ip)
        {
            if (nicByIp.TryGetValue(ip, out var ni) && seen.Add(ni.Id))
                result.Add(ni);
        }

        // pc-134 / 161 标准多工位网卡拓扑：EthP7 = 172.20.20.231..236, EthP8 = 172.20.20.241..246
        TryAddIp($"172.20.20.{231 + stationIndex}");
        TryAddIp($"172.20.20.{241 + stationIndex}");

        if (result.Count == 0)
        {
            var targetIp = StationIpProvider?.Invoke(stationIndex);
            if (!string.IsNullOrWhiteSpace(targetIp))
            {
                var dot = targetIp.LastIndexOf('.');
                if (dot > 0)
                {
                    var prefix = targetIp[..(dot + 1)];
                    foreach (var (ip, ni) in nicByIp)
                    {
                        if (ip.StartsWith(prefix, StringComparison.Ordinal) && seen.Add(ni.Id))
                            result.Add(ni);
                    }
                }
            }
        }
        return result;
    }

    private async Task PollEcuAsync(DeviceHub hub, ChannelState ch, DateTime now)
    {
        var uds = hub.Uds;
        var profile = _profile!;
        if (uds is null) return;
        try
        {
            if (profile.Temperatures.Count > 0)
            {
                var temps = DidParsers.ParseTemperatures(await uds.ReadDidAsync(profile.TemperatureDid), profile.Temperatures, profile.Diag.FloatBigEndian);
                if (!ReferenceEquals(hub, _hub)) return;
                for (var i = 0; i < temps.Count && i < ch.TemperatureSeries.Count; i++)
                    if (temps[i].Numeric is double v) ch.TemperatureSeries[i].Add(now, v, _window);
                if (temps.Count > 0 && temps[0].Numeric is double s) ch.LatestSocTemp = s;
                RefreshTempSummary(ch);
            }

            if (profile.Voltages.Any(v => !v.Reserved))
            {
                var volts = DidParsers.ParseVoltages(await uds.ReadDidAsync(profile.VoltageDid), profile.Voltages.Where(r => !r.Reserved), profile.Diag.FloatBigEndian);
                if (!ReferenceEquals(hub, _hub)) return;
                foreach (var m in volts)
                {
                    var rangeText = m.Min is double lo && m.Max is double hi ? $"{lo:0.###} ~ {hi:0.###} V" : "Log Only";
                    var valText = m.Numeric is double d ? $"{d:0.000} V" : m.Value;
                    var alarm = m.Pass == false || (m.Numeric is double x && m.Min is double lo2 && m.Max is double hi2 && (x < lo2 || x > hi2));
                    UpsertRail(ch, m.Name, valText, rangeText, alarm);
                }
            }

            var load = await uds.ReadDidAsync(0x0326);
            if (ReferenceEquals(hub, _hub) && load.Length >= 20)
            {
                ch.CpuLoad = (load[0] + load[4] + load[8] + load[12]) / 4.0;
                ch.NpuLoad = load[16];
            }
        }
        catch (Exception)
        {
            // 测试流程中的上下电、会话切换可能导致单次读取失败，下一秒重试
        }
    }

    private async Task PollAgentAsync(DeviceHub hub, ChannelState ch, DateTime now)
    {
        try
        {
            var resp = await hub.Agent.SendAsync("mon_snapshot", null, 900);
            if (!ReferenceEquals(hub, _hub) || !resp.IsOk || resp.Result is not JsonObject r) return;
            if (r["can_load"] is JsonArray can)
            {
                for (var i = 0; i < can.Count && i < ch.CanLoads.Count; i++)
                {
                    var v = can[i]!.GetValue<double>();
                    ch.CanLoads[i].Value = v;
                    ch.CanLoads[i].ValueText = $"{v:0}%";
                }
            }
            var tx = r.GetDouble("eth_tx_mbps", double.NaN);
            var rx = r.GetDouble("eth_rx_mbps", double.NaN);
            if (!double.IsNaN(tx) && !double.IsNaN(rx))
            {
                ch.EthernetSeries[0].Add(now, tx, _window);
                ch.EthernetSeries[1].Add(now, rx, _window);
                ch.TxHistory.Add(tx);
                ch.RxHistory.Add(rx);
                if (ch.TxHistory.Count > 300) { ch.TxHistory.RemoveAt(0); ch.RxHistory.RemoveAt(0); }
                RefreshEthSummary(ch);
            }
            var ddr = r.GetDouble("ddr_bw_gbps", double.NaN);
            ch.DdrText = double.IsNaN(ddr) ? "—" : $"{ddr:0.00} GB/s";
            if (!hub.EcuConnected)
            {
                ch.CpuLoad = r.GetDouble("cpu_load", double.NaN);
                ch.NpuLoad = r.GetDouble("npu_load", double.NaN);
            }
        }
        catch (Exception)
        {
            // Agent 重启 / 断开期间忽略
        }
    }

    private static int TryParseStationIndex(string? name, int fallback)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var m = Regex.Match(name, @"\d+");
        if (m.Success && int.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= MaxChannels)
            return n - 1;
        return fallback;
    }
}
