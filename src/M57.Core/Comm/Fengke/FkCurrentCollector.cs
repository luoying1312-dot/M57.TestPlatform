using System.Buffers.Binary;
using M57.Core.Comm.Can;
using M57.Core.Comm.Instruments;

namespace M57.Core.Comm.Fengke;

/// <summary>一次采集的结果：各路电流（mA）与电压（V），无效通道为 NaN。</summary>
public sealed record CollectorSnapshot(IReadOnlyList<double> CurrentsmA, IReadOnlyList<double> VoltagesV, int Frames);

/// <summary>
/// 丰柯静态电流采集模块。模块挂在丰柯 CAN 卡（FKVCI）的 CAN-FD 总线上，周期上报：
/// CAN ID = 基础 ID + 模块序号（默认 0x100、0x101…），64 字节数据，每 4 字节一路、小端有符号 int32：
/// 字节 0~31 为 8 路电流（µA），字节 32~63 为同序号的 8 路电压（µV）；0x80000001 表示该路无效。
/// 旧固件只发 32 字节（没有电压）时电压返回 NaN。
/// </summary>
public sealed class FkCurrentCollector : IChannelCurrentMeter, IDisposable
{
    public const int ChannelsPerModule = 8;
    private const int InvalidRaw = unchecked((int)0x80000001);

    private readonly ICanAdapter _can;
    private readonly CanBusConfig _bus;
    private readonly object _sync = new();
    // 帧缓冲和采集标志是整个采集器共用的，一次只能有一个取样窗口
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    // 保护 _disposed 和 _opening：排在闸门后的读取不能在 Dispose 之后重新打开通道
    private readonly object _lifecycle = new();
    private readonly List<(uint Id, byte[] Data)> _frames = new();
    private bool _collecting;
    private bool _disposed;
    // 正在打开通道（锁外进行）。这期间 Dispose 不关通道，由打开的那次读取在打开结束后关
    private bool _opening;

    public uint BaseCanId { get; init; } = 0x100;
    /// <summary>采集模块数量，每个模块 8 路。</summary>
    public int ModuleCount { get; init; } = 1;
    /// <summary>单 DUT 测量时使用的通道（从 0 开始）。</summary>
    public int DutChannel { get; init; }
    /// <summary>每次测量的取样窗口：窗口内收到的各帧取平均。</summary>
    public int WindowMs { get; init; } = 300;
    /// <summary>等待第一帧数据的超时。</summary>
    public int TimeoutMs { get; init; } = 1500;
    public int ChannelCount => ModuleCount * ChannelsPerModule;

    public FkCurrentCollector(ICanAdapter can, CanBusConfig bus)
    {
        _can = can;
        _bus = bus;
        _can.FrameReceived += OnFrame;
    }

    private void OnFrame(CanFrame frame)
    {
        if (frame.Id < BaseCanId || frame.Id >= BaseCanId + ModuleCount || frame.Data.Length < 32) return;
        lock (_sync)
        {
            if (_collecting) _frames.Add((frame.Id, frame.Data));
        }
    }

    /// <summary>把一帧数据解码成 8 路电流（mA）和 8 路电压（V）。</summary>
    public static (double[] CurrentsmA, double[] VoltagesV) Decode(ReadOnlySpan<byte> data)
    {
        var currents = new double[ChannelsPerModule];
        var voltages = new double[ChannelsPerModule];
        for (var i = 0; i < ChannelsPerModule; i++)
        {
            var rawCurrent = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(i * 4, 4));
            currents[i] = rawCurrent == InvalidRaw ? double.NaN : rawCurrent / 1000.0;            // µA → mA
            var offset = 32 + i * 4;
            if (data.Length < offset + 4) { voltages[i] = double.NaN; continue; }
            var rawVoltage = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
            voltages[i] = rawVoltage == InvalidRaw ? double.NaN : rawVoltage / 1_000_000.0;        // µV → V
        }
        return (currents, voltages);
    }

    /// <summary>
    /// 在取样窗口内采集并对每一路取平均。并发调用（例如手动遥测和测试步骤同时读）依次执行：
    /// 交叠的话后一次会清掉前一次的帧，前一次结束时又会关掉后一次的采集，其中一个会报 "No current data"。
    /// 释放后（包括排队期间被释放）调用抛 <see cref="ObjectDisposedException"/>。
    /// </summary>
    public async Task<CollectorSnapshot> ReadSnapshotAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        List<(uint Id, byte[] Data)> frames;
        await _readGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var open = false;
            lock (_lifecycle)
            {
                // 排队等闸门期间采集器可能已被释放：这时再打开通道，就没有人关它了
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_can.IsOpen) _opening = open = true;
            }
            if (open)
            {
                // 原生打开可能要几秒，不能拿着锁打开：Dispose（可能在界面线程上）会跟着卡住
                try
                {
                    _can.Open(_bus);
                }
                finally
                {
                    bool disposedMeanwhile;
                    lock (_lifecycle)
                    {
                        _opening = false;
                        disposedMeanwhile = _disposed;
                    }
                    if (disposedMeanwhile) _can.Dispose();
                }
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
            }
            lock (_sync)
            {
                _frames.Clear();
                _collecting = true;
            }
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
                var waitToken = linked.Token;
                var deadline = Environment.TickCount64 + TimeoutMs;
                var allModulesSeen = false;
                // 先等到每个模块至少有一帧，再继续采满取样窗口；若超时仍缺模块则直接跳过取样窗口快速失败
                while (Environment.TickCount64 < deadline)
                {
                    await Task.Delay(10, waitToken).ConfigureAwait(false);
                    lock (_sync)
                    {
                        if (_frames.Select(f => f.Id).Distinct().Count() >= ModuleCount)
                        {
                            allModulesSeen = true;
                            break;
                        }
                    }
                }
                if (allModulesSeen && WindowMs > 0)
                    await Task.Delay(WindowMs, waitToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Volatile.Read(ref _disposed) && !ct.IsCancellationRequested)
            {
                throw new ObjectDisposedException(nameof(FkCurrentCollector));
            }
            finally
            {
                lock (_sync)
                {
                    _collecting = false;
                    frames = _frames.ToList();
                    _frames.Clear();
                }
            }
        }
        finally
        {
            _readGate.Release();
        }

        var missing = Enumerable.Range(0, ModuleCount).Where(m => frames.All(f => f.Id != BaseCanId + m)).ToList();
        if (missing.Count > 0)
            throw new TimeoutException($"No current data: timed out after {TimeoutMs} ms waiting for CAN ID " +
                                       string.Join(", ", missing.Select(m => $"0x{BaseCanId + m:X}")) + " (check the CAN channel, bit rate, and collector power supply)");

        var currents = new double[ChannelCount];
        var voltages = new double[ChannelCount];
        for (var module = 0; module < ModuleCount; module++)
        {
            var decoded = frames.Where(f => f.Id == BaseCanId + module).Select(f => Decode(f.Data)).ToList();
            for (var ch = 0; ch < ChannelsPerModule; ch++)
            {
                currents[module * ChannelsPerModule + ch] = Average(decoded.Select(d => d.CurrentsmA[ch]));
                voltages[module * ChannelsPerModule + ch] = Average(decoded.Select(d => d.VoltagesV[ch]));
            }
        }
        return new CollectorSnapshot(currents, voltages, frames.Count);
    }

    private static double Average(IEnumerable<double> values)
    {
        var valid = values.Where(v => !double.IsNaN(v)).ToList();
        return valid.Count == 0 ? double.NaN : valid.Average();
    }

    public async Task<IReadOnlyList<double>> MeasureChannelsmAAsync(CancellationToken ct = default) =>
        (await ReadSnapshotAsync(ct).ConfigureAwait(false)).CurrentsmA;

    public async Task<double> MeasureCurrentmAAsync(CancellationToken ct = default)
    {
        var all = await MeasureChannelsmAAsync(ct).ConfigureAwait(false);
        if (DutChannel < 0 || DutChannel >= all.Count) throw new InvalidOperationException($"Current input {DutChannel} is out of range ({all.Count} inputs available)");
        var value = all[DutChannel];
        if (double.IsNaN(value)) throw new InvalidDataException($"Current input {DutChannel + 1} returned an invalid marker. The sensor may be disconnected or the input disabled.");
        return value;
    }

    public void Dispose()
    {
        bool closeNow;
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
            _can.FrameReceived -= OnFrame;
            // 通道正在打开时不等它，也不能和打开同时关：打开结束后由那次读取关
            closeNow = !_opening;
        }
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _disposeCts.Dispose(); } catch (ObjectDisposedException) { }
        if (closeNow) _can.Dispose();
    }
}
