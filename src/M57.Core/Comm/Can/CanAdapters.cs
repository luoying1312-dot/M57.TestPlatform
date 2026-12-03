using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace M57.Core.Comm.Can;

/// <summary>CAN / CAN-FD 帧。</summary>
public readonly record struct CanFrame(uint Id, byte[] Data, bool Extended = false, bool Fd = true, bool Brs = true,
    bool Remote = false, int RemoteDlc = 0);

public sealed class CanBusConfig
{
    public string Channel { get; set; } = "PCAN_USBBUS1";
    public int Bitrate { get; set; } = 500_000;
    public int DataBitrate { get; set; } = 2_000_000;
    public bool Fd { get; set; } = true;
}

/// <summary>PC 侧 CAN-FD 适配器抽象（PEAK / KVASER / 虚拟总线）。新增厂商只需实现本接口。</summary>
public interface ICanAdapter : IDisposable
{
    string Name { get; }
    bool IsOpen { get; }
    void Open(CanBusConfig config);
    void Close();
    void Send(CanFrame frame);
    event Action<CanFrame>? FrameReceived;
}

/// <summary>CAN FD 有效数据长度工具。</summary>
public static class CanFd
{
    private static readonly int[] Lengths = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 12, 16, 20, 24, 32, 48, 64 };

    /// <summary>向上取整到合法的 CAN FD 数据长度。</summary>
    public static int RoundUp(int length) => Lengths.First(l => l >= length);

    public static byte LengthToDlc(int length) => (byte)Array.IndexOf(Lengths, RoundUp(length));

    public static int DlcToLength(byte dlc) => Lengths[Math.Min(dlc, (byte)15)];
}

/// <summary>进程内虚拟 CAN 总线，用于仿真与单元测试。</summary>
public sealed class VirtualCanAdapter : ICanAdapter
{
    /// <summary>一条虚拟总线：帧按发送顺序由单个后台任务依次投递，保证与真实总线一致的帧序。</summary>
    private sealed class Bus
    {
        public readonly List<VirtualCanAdapter> Nodes = new();
        private readonly System.Threading.Channels.Channel<(VirtualCanAdapter Sender, CanFrame Frame)> _queue =
            System.Threading.Channels.Channel.CreateUnbounded<(VirtualCanAdapter, CanFrame)>(
                new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true });

        public Bus() => _ = Task.Run(PumpAsync);

        public void Post(VirtualCanAdapter sender, CanFrame frame) => _queue.Writer.TryWrite((sender, frame));

        public void Complete() => _queue.Writer.TryComplete();

        private async Task PumpAsync()
        {
            await foreach (var (sender, frame) in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                VirtualCanAdapter[] peers;
                lock (BusRegistryLock) peers = Nodes.Where(n => !ReferenceEquals(n, sender)).ToArray();
                foreach (var peer in peers)
                {
                    try { peer.FrameReceived?.Invoke(frame); }
                    catch { /* 单个节点的回调异常不影响总线 */ }
                }
            }
        }
    }

    private static readonly object BusRegistryLock = new();
    private static readonly Dictionary<string, Bus> Buses = new(StringComparer.Ordinal);
    private Bus? _bus;
    private string? _channel;

    internal static int ActiveBusCount
    {
        get { lock (BusRegistryLock) return Buses.Count; }
    }

    public string Name => "Virtual CAN";
    public bool IsOpen => _bus is not null;
    public event Action<CanFrame>? FrameReceived;

    public void Open(CanBusConfig config)
    {
        Close();
        lock (BusRegistryLock)
        {
            if (!Buses.TryGetValue(config.Channel, out var bus))
            {
                bus = new Bus();
                Buses[config.Channel] = bus;
            }
            bus.Nodes.Add(this);
            _bus = bus;
            _channel = config.Channel;
        }
    }

    public void Close()
    {
        Bus? toComplete = null;
        lock (BusRegistryLock)
        {
            var bus = _bus;
            var channel = _channel;
            if (bus is null) return;
            _bus = null;
            _channel = null;
            bus.Nodes.Remove(this);
            if (bus.Nodes.Count == 0 && channel is not null &&
                Buses.TryGetValue(channel, out var current) && ReferenceEquals(current, bus))
            {
                Buses.Remove(channel);
                toComplete = bus;
            }
        }
        toComplete?.Complete();
    }

    public void Send(CanFrame frame)
    {
        var bus = _bus ?? throw new InvalidOperationException("Virtual CAN channel is closed");
        // 异步投递，模拟总线并避免回调重入
        bus.Post(this, frame with { Data = (byte[])frame.Data.Clone() });
    }

    public void Dispose() => Close();
}

/// <summary>
/// PEAK PCAN-USB (Pro) FD 适配器，通过 PCANBasic.dll P/Invoke 调用。
/// 需要安装 PEAK 驱动并将 PCANBasic.dll 放在程序目录或系统路径中。
/// </summary>
public sealed class PcanAdapter : ICanAdapter
{
    private const uint PcanErrorOk = 0x00000;
    private const uint PcanErrorQrcvEmpty = 0x00020;
    private const byte PcanReceiveEvent = 0x03;
    private const byte MsgTypeRemote = 0x01;
    private const byte MsgTypeExtended = 0x02;
    private const byte MsgTypeFd = 0x04;
    private const byte MsgTypeBrs = 0x08;
    private const byte MsgTypeStatus = 0x80;

    [StructLayout(LayoutKind.Sequential)]
    private struct TpcanMsgFd
    {
        public uint Id;
        public byte MsgType;
        public byte Dlc;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
        public byte[] Data;
    }

    [DllImport("PCANBasic.dll", EntryPoint = "CAN_InitializeFD", CharSet = CharSet.Ansi)]
    private static extern uint InitializeFd(ushort channel, string bitrateFd);

    [DllImport("PCANBasic.dll", EntryPoint = "CAN_Uninitialize")]
    private static extern uint Uninitialize(ushort channel);

    [DllImport("PCANBasic.dll", EntryPoint = "CAN_ReadFD")]
    private static extern uint ReadFd(ushort channel, out TpcanMsgFd message, out ulong timestamp);

    [DllImport("PCANBasic.dll", EntryPoint = "CAN_WriteFD")]
    private static extern uint WriteFd(ushort channel, ref TpcanMsgFd message);

    [DllImport("PCANBasic.dll", EntryPoint = "CAN_SetValue")]
    private static extern uint SetValue(ushort channel, byte parameter, ref IntPtr numericBuffer, uint bufferLength);

    private readonly object _txLock = new();
    private readonly object _lifecycleLock = new();
    private TpcanMsgFd _txScratch = new() { Data = new byte[64] };
    private ushort _channel;
    private Thread? _reader;
    private EventWaitHandle? _rxEvent;
    private volatile bool _open;

    public string Name => "PEAK PCAN-USB FD";
    public bool IsOpen => _open;
    public event Action<CanFrame>? FrameReceived;

    /// <summary>"PCAN_USBBUS1".."PCAN_USBBUS16" → 0x51..0x50F 句柄。</summary>
    public static ushort ParseChannel(string name)
    {
        const string prefix = "PCAN_USBBUS";
        if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && int.TryParse(name[prefix.Length..], out var n) && n is >= 1 and <= 16)
            return n <= 8 ? (ushort)(0x50 + n) : (ushort)(0x500 + n);
        throw new ArgumentException($"Unrecognized PCAN channel: {name}");
    }

    /// <summary>生成 80 MHz 时钟下的 CAN FD 位时序字符串（采样点约 80%）。</summary>
    public static string BuildBitrateString(int nominal, int data)
    {
        static (int brp, int tseg1, int tseg2, int sjw) Timing(int bitrate)
        {
            // 80 MHz 时钟，取每位 20 或 40 个 TQ
            foreach (var tq in new[] { 40, 20, 16, 10, 8 })
            {
                var div = 80_000_000.0 / (bitrate * tq);
                if (Math.Abs(div - Math.Round(div)) < 1e-9 && div is >= 1 and <= 1024)
                {
                    var tseg2 = Math.Max(1, tq / 5);
                    return ((int)Math.Round(div), tq - 1 - tseg2, tseg2, Math.Min(tseg2, 16));
                }
            }
            throw new ArgumentException($"Unsupported bit rate: {bitrate}");
        }
        var n = Timing(nominal);
        var d = Timing(data);
        return $"f_clock_mhz=80, nom_brp={n.brp}, nom_tseg1={n.tseg1}, nom_tseg2={n.tseg2}, nom_sjw={n.sjw}, " +
               $"data_brp={d.brp}, data_tseg1={d.tseg1}, data_tseg2={d.tseg2}, data_sjw={d.sjw}";
    }

    public void Open(CanBusConfig config)
    {
        Close();
        _channel = ParseChannel(config.Channel);
        uint status;
        try { status = InitializeFd(_channel, BuildBitrateString(config.Bitrate, config.DataBitrate)); }
        catch (DllNotFoundException) { throw new InvalidOperationException("PCANBasic.dll was not found. Install the PEAK driver."); }
        if (status != PcanErrorOk) throw new InvalidOperationException($"PCAN initialization failed with status 0x{status:X}");
        var ev = new AutoResetEvent(false);
        try
        {
            var handle = ev.SafeWaitHandle.DangerousGetHandle();
            if (SetValue(_channel, PcanReceiveEvent, ref handle, (uint)IntPtr.Size) == PcanErrorOk) _rxEvent = ev;
            else ev.Dispose();
        }
        catch (EntryPointNotFoundException)
        {
            ev.Dispose();
        }
        _open = true;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "PCAN-Reader" };
        _reader.Start();
    }

    private void ReadLoop()
    {
        var errorCount = 0;
        while (_open)
        {
            var status = ReadFd(_channel, out var msg, out _);
            if (status == PcanErrorQrcvEmpty)
            {
                errorCount = 0;
                if (_rxEvent is { } ev) ev.WaitOne(20);
                else Thread.Sleep(1);
                continue;
            }
            if (status != PcanErrorOk)
            {
                errorCount++;
                Thread.Sleep(Math.Min(50, 2 * Math.Min(errorCount, 25)));
                continue;
            }
            errorCount = 0;
            if ((msg.MsgType & MsgTypeStatus) != 0) continue;
            var remote = (msg.MsgType & MsgTypeRemote) != 0;
            var len = remote ? 0 : CanFd.DlcToLength(msg.Dlc);
            var data = new byte[len];
            Array.Copy(msg.Data, data, len);
            var frame = new CanFrame(msg.Id, data, (msg.MsgType & MsgTypeExtended) != 0,
                (msg.MsgType & MsgTypeFd) != 0, (msg.MsgType & MsgTypeBrs) != 0, remote, remote ? msg.Dlc : 0);
            var handlers = FrameReceived;
            if (handlers is null) continue;
            foreach (var d in handlers.GetInvocationList())
            {
                try { ((Action<CanFrame>)d)(frame); }
                catch (Exception ex) { Trace.TraceError($"PCAN FrameReceived handler error: {ex}"); }
            }
        }
    }

    public void Send(CanFrame frame)
    {
        if (!_open) throw new InvalidOperationException("PCAN channel is closed");
        if (frame.Data.Length > 64) throw new ArgumentException("CAN FD payloads are limited to 64 bytes");
        if (frame.Remote && (frame.Fd || frame.Data.Length != 0 || frame.RemoteDlc is < 0 or > 8))
            throw new ArgumentException("A classic CAN remote frame requires DLC 0–8 and an empty payload.");
        uint status;
        lock (_txLock)
        {
            _txScratch.Id = frame.Id;
            _txScratch.Dlc = frame.Remote ? (byte)frame.RemoteDlc : CanFd.LengthToDlc(frame.Data.Length);
            _txScratch.MsgType = 0;
            if (frame.Extended) _txScratch.MsgType |= MsgTypeExtended;
            if (frame.Remote) _txScratch.MsgType |= MsgTypeRemote;
            if (frame.Fd) _txScratch.MsgType |= MsgTypeFd;
            if (frame.Fd && frame.Brs) _txScratch.MsgType |= MsgTypeBrs;
            Array.Clear(_txScratch.Data);
            Array.Copy(frame.Data, _txScratch.Data, frame.Data.Length);
            status = WriteFd(_channel, ref _txScratch);
        }
        if (status != PcanErrorOk) throw new InvalidOperationException($"PCAN transmission failed with status 0x{status:X}");
    }

    public void Close()
    {
        Thread? reader;
        EventWaitHandle? ev;
        ushort channel;
        lock (_lifecycleLock)
        {
            if (!_open) return;
            _open = false;
            reader = _reader;
            _reader = null;
            ev = _rxEvent;
            _rxEvent = null;
            channel = _channel;
        }

        ev?.Set();
        if (reader is not null && reader != Thread.CurrentThread)
            reader.Join(500);

        if (ev is not null)
        {
            var zero = IntPtr.Zero;
            try { SetValue(channel, PcanReceiveEvent, ref zero, (uint)IntPtr.Size); } catch { /* ignore */ }
            ev.Dispose();
        }
        Uninitialize(channel);
    }

    public void Dispose() => Close();
}
