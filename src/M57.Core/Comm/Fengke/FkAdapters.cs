using System.Buffers;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Channels;
using M57.Core.Comm.Can;
using M57.Core.Comm.DoIp;
using M57.Core.Comm.Uds;

namespace M57.Core.Comm.Fengke;

/// <summary>
/// 丰柯 FKVCI CAN 卡适配器（以太网设备，设备索引 0~15 对应 192.168.201.130~145）。
/// 通道名格式："FKVCI:设备索引或设备IP:通道索引[:本地网卡末位]"，例如 "FKVCI:0:0"、"FKVCI:192.168.201.131:7"。
/// 与 PcanAdapter 一样实现 ICanAdapter，上层的 ISO-TP / UDS 不需要改。
/// </summary>
public sealed class FkVciCanAdapter : ICanAdapter
{
    /// <summary>每台 CAN 卡的通道数（CAN1~CAN8，通道索引 0~7）。</summary>
    public const int ChannelCount = 8;

    /// <summary>厂商库支持的设备 IP，数组下标就是设备索引。</summary>
    public static readonly string[] DeviceIps = Enumerable.Range(0, 16).Select(i => $"192.168.201.{130 + i}").ToArray();

    private sealed class ChannelHub
    {
        public readonly int Device;
        public readonly int Channel;
        public readonly (bool Fd, int Bitrate, int DataBitrate) Config;
        public readonly List<FkVciCanAdapter> Subscribers = new();
        public readonly ManualResetEventSlim ReaderReady = new(false);
        public Thread? Reader;
        public volatile bool Running = true;
        public bool ReleaseOnReaderExit;
        public bool ReaderExited;

        public ChannelHub(int device, int channel, (bool Fd, int Bitrate, int DataBitrate) config)
        {
            Device = device;
            Channel = channel;
            Config = config;
        }
    }

    private static readonly Dictionary<int, int> DeviceUsers = new();
    private static readonly Dictionary<int, int> DeviceBindings = new();
    private static readonly Dictionary<(int Device, int Channel), ChannelHub> ChannelHubs = new();
    private static readonly object DeviceSync = new();
    private readonly object _txLock = new();
    private readonly HashSet<int> _ownedPeriodicIds = new();
    private readonly FkNative.VciCanData[] _txScratch = new FkNative.VciCanData[1];
    private ChannelHub? _hub;
    private int _openState;
    private int _device, _channel;

    private bool Opened => Volatile.Read(ref _openState) != 0;
    public string Name => "FigKey FKVCI";
    public bool IsOpen => Opened && _hub is { Running: true };
    public event Action<CanFrame>? FrameReceived;

    public static bool IsFkChannel(string channel) => channel.StartsWith("FKVCI", StringComparison.OrdinalIgnoreCase);

    /// <summary>生成通道名，<see cref="ParseChannel"/> 的逆操作。</summary>
    public static string FormatChannel(int device, int channel, int bindLocal = 0) =>
        bindLocal > 0 ? $"FKVCI:{device}:{channel}:{bindLocal}" : $"FKVCI:{device}:{channel}";

    /// <summary>解析 "FKVCI:设备索引或设备IP:通道[:本地网卡]"；省略的部分取 0。</summary>
    public static (int Device, int Channel, int BindLocal) ParseChannel(string name)
    {
        var parts = name.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 4 || !parts[0].Equals("FKVCI", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Unrecognized FKVCI channel: {name}. Use FKVCI:device index or IP:channel index.");
        int Part(int i, int max, string what)
        {
            if (parts.Length <= i || parts[i].Length == 0) return 0;
            if (!int.TryParse(parts[i], out var v) || v < 0 || v > max) throw new ArgumentException($"Invalid FKVCI {what}: {parts[i]} (range 0–{max})");
            return v;
        }
        var device = parts.Length > 1 && parts[1].Contains('.') ? Array.IndexOf(DeviceIps, parts[1]) : Part(1, DeviceIps.Length - 1, "device index");
        if (device < 0) throw new ArgumentException($"Invalid FKVCI device IP: {parts[1]} (range {DeviceIps[0]}–{DeviceIps[^1]})");
        return (device, Part(2, ChannelCount - 1, "channel index"), Part(3, 254, "last octet of the local adapter IP"));
    }

    internal static void AcquireDevice(int device, int bind = 0)
    {
        lock (DeviceSync)
        {
            AcquireDeviceUnsafe(device, bind);
        }
    }

    internal static void ReleaseDevice(int device)
    {
        lock (DeviceSync)
        {
            ReleaseDeviceUnsafe(device);
        }
    }

    private static void AcquireDeviceUnsafe(int device, int bind)
    {
        DeviceUsers.TryGetValue(device, out var devUsers);
        if (devUsers == 0)
        {
            var opened = FkNative.VciOpenDev(0, device, bind);
            if (opened != 0)
                throw new InvalidOperationException($"Could not open FKVCI device {device} (192.168.201.{130 + device}), error {opened}");
            DeviceBindings[device] = bind;
        }
        else if (bind != 0 && DeviceBindings.GetValueOrDefault(device) != bind)
            throw new InvalidOperationException($"FKVCI device {device} is already connected with a different local interface binding.");
        DeviceUsers[device] = devUsers + 1;
    }

    public void Open(CanBusConfig config)
    {
        Close();
        FkNative.EnsureAvailable(FkNative.VciLib, "FigKey CAN Adapter");
        var (device, channel, bind) = ParseChannel(config.Channel);
        var requestedConfig = (config.Fd, config.Bitrate, DataBitrate: config.Fd ? config.DataBitrate : 0);
        ChannelHub hub;
        var created = false;
        lock (DeviceSync)
        {
            AcquireDeviceUnsafe(device, bind);

            var key = (device, channel);
            if (ChannelHubs.TryGetValue(key, out var existing))
            {
                if (!existing.Running)
                {
                    ReleaseDeviceUnsafe(device);
                    throw new InvalidOperationException($"FKVCI channel CAN{channel + 1} is still closing or its receiver stopped");
                }
                if (existing.Config != requestedConfig)
                {
                    ReleaseDeviceUnsafe(device);
                    throw new InvalidOperationException(
                        $"FKVCI channel CAN{channel + 1} is already open with a different configuration " +
                        $"(existing: fd={existing.Config.Fd}, bitrate={existing.Config.Bitrate}, data={existing.Config.DataBitrate}; " +
                        $"requested: fd={requestedConfig.Fd}, bitrate={requestedConfig.Bitrate}, data={requestedConfig.DataBitrate}).");
                }
                existing.Subscribers.Add(this);
                hub = existing;
            }
            else
            {
                var init = config.Fd
                    ? FkNative.VciInitCanFd(device, channel, (uint)config.Bitrate, (uint)config.DataBitrate)
                    : FkNative.VciInitCan(device, channel, (uint)config.Bitrate);
                if (init != 0)
                {
                    ReleaseDeviceUnsafe(device);
                    throw new InvalidOperationException($"Could not initialize FKVCI channel CAN{channel + 1}, error {init}");
                }
                FkNative.VciClearCan(device, channel);
                hub = new ChannelHub(device, channel, requestedConfig);
                hub.Subscribers.Add(this);
                ChannelHubs[key] = hub;
                hub.Reader = new Thread(() => ReadLoop(hub)) { IsBackground = true, Name = $"FKVCI-{device}-{channel}" };
                hub.Reader.Start();
                created = true;
            }
        }
        _device = device;
        _channel = channel;
        _hub = hub;
        Volatile.Write(ref _openState, 1);
        if (created)
        {
            // Give the Ethernet FKVCI controller and reader thread time to settle after VciInitCan/VciClearCan
            // so the very first TX/RX frame on a newly opened channel is not lost.
            hub.ReaderReady.Wait(200);
            Thread.Sleep(200);
        }
    }

    private static void ReleaseDeviceUnsafe(int device)
    {
        if (!DeviceUsers.TryGetValue(device, out var users)) return;
        if (users <= 1)
        {
            DeviceUsers.Remove(device);
            DeviceBindings.Remove(device);
            try { FkNative.VciCloseDev(device); } catch (DllNotFoundException) { }
        }
        else DeviceUsers[device] = users - 1;
    }

    private static void ResetAndReleaseChannelUnsafe(ChannelHub hub)
    {
        var key = (hub.Device, hub.Channel);
        if (!ChannelHubs.TryGetValue(key, out var current) || !ReferenceEquals(current, hub)) return;
        try { FkNative.VciResetCan(hub.Device, hub.Channel); }
        catch (Exception ex) { Trace.TraceError($"FKVCI reset failed on CAN{hub.Channel + 1}: {ex.Message}"); }
        finally
        {
            ChannelHubs.Remove(key);
            ReleaseDeviceUnsafe(hub.Device);
        }
    }

    private void DispatchFrame(CanFrame frame)
    {
        var handlers = FrameReceived;
        if (handlers is null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action<CanFrame>)d)(frame); }
            catch (Exception ex) { Trace.TraceError($"FKVCI FrameReceived handler error: {ex}"); }
        }
    }

    /// <summary>按厂商建议用非阻塞方式轮询读取，避免占用 CPU；有数据时连续读取降低延迟。</summary>
    private static void ReadLoop(ChannelHub hub)
    {
        var buffer = new FkNative.VciCanData[64];
        var errorCount = 0;
        try
        {
            while (hub.Running)
            {
                var count = (uint)buffer.Length;
                var status = FkNative.VciReceiveCan(hub.Device, hub.Channel, buffer, ref count, 0);
                hub.ReaderReady.Set();
                if (status == FkNative.VciErrorBufferEmpty || (status == 0 && count == 0))
                {
                    errorCount = 0;
                    Thread.Sleep(1);
                    continue;
                }
                if (status != 0)
                {
                    errorCount++;
                    Thread.Sleep(Math.Min(50, 2 * Math.Min(errorCount, 25)));
                    continue;
                }
                errorCount = 0;
                if (count == 0)
                {
                    Thread.Sleep(1);
                    continue;
                }
                for (var i = 0; i < count && i < buffer.Length; i++)
                {
                    ref var m = ref buffer[i];
                    if (m.Rev2 != FkNative.VciDirectionRx) continue;      // 跳过发送回显与错误帧
                    var length = Math.Min((int)m.Dlc, 64);
                    var data = ((ReadOnlySpan<byte>)m.Data)[..length].ToArray();
                    var fd = (m.Flag & FkNative.VciFlagFd) != 0;
                    var frame = new CanFrame(m.CanId, data, (m.Flag & FkNative.VciFlagExtended) != 0, fd, (m.Flag & FkNative.VciFlagBrs) != 0);
                    FkVciCanAdapter[] subscribers;
                    lock (DeviceSync) subscribers = hub.Subscribers.ToArray();
                    foreach (var sub in subscribers)
                        sub.DispatchFrame(frame);
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceError($"FKVCI receiver stopped on CAN{hub.Channel + 1}: {ex.Message}");
        }
        finally
        {
            hub.ReaderReady.Set();
            lock (DeviceSync)
            {
                hub.Running = false;
                hub.ReaderExited = true;
                if (hub.ReleaseOnReaderExit)
                    ResetAndReleaseChannelUnsafe(hub);
            }
        }
    }

    public static FkNative.VciCanData ToNative(CanFrame frame)
    {
        if (frame.Remote) throw new NotSupportedException("FKVCI SDK does not expose verified RTR support.");
        if (frame.Data.Length > 64) throw new ArgumentException("CAN FD payloads are limited to 64 bytes");
        var message = new FkNative.VciCanData { CanId = frame.Id, Dlc = (byte)frame.Data.Length };
        if (frame.Extended) message.Flag |= FkNative.VciFlagExtended;
        if (frame.Fd) message.Flag |= FkNative.VciFlagFd;
        if (frame.Fd && frame.Brs) message.Flag |= FkNative.VciFlagBrs;
        frame.Data.AsSpan().CopyTo(message.Data);
        return message;
    }

    public void Send(CanFrame frame)
    {
        if (frame.Remote) throw new NotSupportedException("FKVCI SDK does not expose verified RTR support.");
        if (!IsOpen) throw new InvalidOperationException("FKVCI channel is closed");
        if (frame.Data.Length > 64) throw new ArgumentException("CAN FD payloads are limited to 64 bytes");
        int status;
        lock (_txLock)
        {
            ref var message = ref _txScratch[0];
            message.CanId = frame.Id;
            message.Dlc = (byte)frame.Data.Length;
            byte flag = 0;
            if (frame.Extended) flag |= FkNative.VciFlagExtended;
            if (frame.Fd) flag |= FkNative.VciFlagFd;
            if (frame.Fd && frame.Brs) flag |= FkNative.VciFlagBrs;
            message.Flag = flag;
            message.Rev2 = 0;
            ((Span<byte>)message.Data).Clear();
            frame.Data.AsSpan().CopyTo(message.Data);
            status = FkNative.VciTransmitCan(_device, _channel, _txScratch, 1);
        }
        if (status != 0) throw new InvalidOperationException($"FKVCI transmission failed, error {status}");
    }

    public int DeviceIndex => _device;
    public int ChannelIndex => _channel;

    /// <summary>扫描当前在线的丰柯 VCI 设备索引列表（0..15）。</summary>
    public static int[] ScanDevices(uint timeoutMs = 500)
    {
        if (!FkNative.IsAvailable(FkNative.VciLib)) return Array.Empty<int>();
        var indices = new int[16];
        byte count = (byte)indices.Length;
        var ret = FkNative.VciScanDevice(indices, ref count, timeoutMs);
        if (ret != 0 || count == 0) return Array.Empty<int>();
        return indices.Take(Math.Min((int)count, 16)).ToArray();
    }

    /// <summary>启动硬件级周期发送 CAN/CANFD 报文，返回硬件周期消息 ID（>0）。</summary>
    public int StartHardwarePeriodic(CanFrame frame, uint periodMs, uint delayMs = 0)
    {
        if (!IsOpen) throw new InvalidOperationException("FKVCI channel is not open");
        var native = ToNative(frame);
        var id = delayMs > 0
            ? FkNative.VciStartPeriodCanWithDelay(_device, _channel, ref native, periodMs, delayMs)
            : FkNative.VciStartPeriodCan(_device, _channel, ref native, periodMs);
        if (id <= 0) throw new InvalidOperationException($"FKVCI hardware periodic start failed, error {id}");
        lock (_ownedPeriodicIds) _ownedPeriodicIds.Add(id);
        return id;
    }

    /// <summary>停止硬件级周期发送（periodId = -1 表示停止当前通道全部硬件周期消息）。</summary>
    public int StopHardwarePeriodic(int periodId = -1)
    {
        if (!Opened) return 0;
        lock (_ownedPeriodicIds)
        {
            if (periodId < 0) _ownedPeriodicIds.Clear();
            else _ownedPeriodicIds.Remove(periodId);
        }
        return FkNative.VciStopPeriodCan(_device, _channel, periodId);
    }

    /// <summary>
    /// 启动当前通道原生 ASC 原始报文录制。文件写在 <paramref name="ascFilePath"/> 所在目录，
    /// 以它的文件名（不含扩展名）作为 baseFileName，最终文件名由库决定（超过 maxSizeMB 时会分文件）。
    /// </summary>
    public void StartAscRecord(string ascFilePath)
    {
        if (!IsOpen) throw new InvalidOperationException("FKVCI channel is not open");
        var ret = FkNative.VciStartRecord(BuildStartRecordCommand(_device, _channel, ascFilePath));
        // 正错误码表示可接受的错误；-702 表示本通道已在录制
        if (ret < 0 && ret != FkNative.VciRecordAlreadyStarted)
            throw new InvalidOperationException($"FKVCI StartRecord failed, error {ret}");
    }

    /// <summary>停止当前通道原生 ASC 原始报文录制。</summary>
    public void StopAscRecord()
    {
        if (!Opened) return;
        FkNative.VciStopRecord(BuildStopRecordCommand(_device, _channel));
    }

    internal static string BuildStartRecordCommand(int device, int channel, string ascFilePath)
    {
        var full = Path.GetFullPath(ascFilePath);
        var dir = Path.GetDirectoryName(full) ?? ".";
        var name = Path.GetFileNameWithoutExtension(full);
        if (name.Length == 0) throw new ArgumentException($"ASC record path has no file name: {ascFilePath}", nameof(ascFilePath));
        return $"{BuildStopRecordCommand(device, channel)} --logDir {QuoteRecordArg(dir)} --baseFileName {QuoteRecordArg(name)}";
    }

    internal static string BuildStopRecordCommand(int device, int channel) =>
        $"--device {device} --protocol CAN --channel {channel}";

    // 头文件要求：路径包含空格时使用双引号
    private static string QuoteRecordArg(string value) =>
        value.Any(char.IsWhiteSpace) ? $"\"{value}\"" : value;

    /// <summary>控制当前 CAN 通道 120Ω 终端电阻使能状态。</summary>
    public void SetTerminalResistor(bool enable)
    {
        if (!IsOpen) throw new InvalidOperationException("FKVCI channel is not open");
        var ret = FkNative.VciSetTerminalResistorCan(_device, _channel, enable ? 1 : 0);
        if (ret != 0) throw new InvalidOperationException($"FKVCI SetTerminalResistor failed, error {ret}");
    }

    /// <summary>设置硬件 CAN ID 过滤白名单。</summary>
    public void SetFilter(uint[] canIds)
    {
        if (!IsOpen) throw new InvalidOperationException("FKVCI channel is not open");
        var ret = FkNative.VciStartFilterCan(_device, _channel, canIds, (uint)canIds.Length);
        if (ret < 0) throw new InvalidOperationException($"FKVCI StartFilterCAN failed, error {ret}");
    }

    /// <summary>清除硬件 CAN ID 过滤。</summary>
    public void ClearFilter()
    {
        if (!Opened) return;
        FkNative.VciStopFilterCan(_device, _channel);
    }

    /// <summary>读取当前设备各通道 CAN 总线负载率（0.0 ~ 100.0%）。</summary>
    public double[] GetBusLoad(int channelCount = 8)
    {
        if (!Opened) return new double[channelCount];
        var loads = new double[Math.Max(1, channelCount)];
        var ret = FkNative.VciGetBusLoadCan(_device, loads, loads.Length);
        return ret == 0 ? loads : new double[loads.Length];
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _openState, 0) == 0) return;

        int[] periodicIds;
        lock (_ownedPeriodicIds)
        {
            periodicIds = _ownedPeriodicIds.ToArray();
            _ownedPeriodicIds.Clear();
        }
        foreach (var id in periodicIds)
        {
            try { FkNative.VciStopPeriodCan(_device, _channel, id); } catch { }
        }

        ChannelHub? hub;
        bool isLastSubscriber = false;
        lock (DeviceSync)
        {
            hub = _hub;
            _hub = null;
            if (hub is not null)
            {
                hub.Subscribers.Remove(this);
                if (hub.Subscribers.Count == 0)
                {
                    isLastSubscriber = true;
                    hub.Running = false;
                    if (hub.ReaderExited)
                        ResetAndReleaseChannelUnsafe(hub);
                    else
                        hub.ReleaseOnReaderExit = true;
                }
            }
            if (!isLastSubscriber)
            {
                ReleaseDeviceUnsafe(_device);
            }
        }

        if (isLastSubscriber && hub is not null && Thread.CurrentThread != hub.Reader)
            hub.Reader?.Join(500);
    }

    public void Dispose() => Close();
}

/// <summary>
/// 丰柯 DoIP 库（doip_api.dll）的 UDS 传输层。库内部完成路由激活、ACK 处理和 NRC 0x78 等待，
/// 这里把“请求-最终响应”的同步接口适配成上层 UdsClient 使用的 发送 / 接收 两步。
/// </summary>
public sealed class FkDoIpTransport : IUdsTransport
{
    private readonly record struct RxItem(long Ticket, object Payload);

    private readonly Channel<RxItem> _rx = Channel.CreateUnbounded<RxItem>();
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly object _sessionSync = new();
    private CancellationTokenSource _sessionCts = new();
    private CancellationTokenSource? _activeReqCts;
    private long _activeReqTicket;
    private TaskCompletionSource _workersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _activeWorkers;
    private int _instance = -1;
    private volatile bool _connected;
    private volatile bool _disposed;
    private volatile bool _useWorker;
    private long _sendSeq;

    /// <summary>供测试注入假 DoIP 子进程代理；正式运行为 null（按 NativeWorkerProxy.IsSupported 自动选择）。</summary>
    internal M57.Core.Comm.Rsu.NativeWorkerProxy? WorkerProxyOverride { get; init; }

    private M57.Core.Comm.Rsu.NativeWorkerProxy WorkerProxy =>
        WorkerProxyOverride ?? M57.Core.Comm.Rsu.NativeWorkerProxy.DoIp;

    public string Name => "DoIP";
    public bool HandlesResponsePendingInternally => true;
    public bool IsConnected
    {
        get
        {
            var id = Volatile.Read(ref _instance);
            if (!_connected || id < 0) return false;
            if (_useWorker)
            {
                // 无锁、零 IPC 检查隔离子进程是否仍存活且句柄有效；子进程异常退出时立刻置断线并触发回调
                if (WorkerProxy.IsDoIpHandleAlive(id)) return true;
                MarkDisconnected(id);
                return false;
            }
            return FkNative.DoIpIsConnected(id) == 1;
        }
    }
    public event Action<bool>? ConnectionChanged;

    public ushort TesterAddress { get; set; } = 0x0E80;
    public ushort EcuAddress { get; set; } = 0x0756;
    public byte ProtocolVersion { get; set; } = 0x02;
    public byte ActivationType { get; set; }
    public string BindLocalIp { get; set; } = "";
    public int ConnectTimeoutMs { get; set; } = 3000;
    /// <summary>等待最终响应的时限（库内计时）。</summary>
    public int ResponseTimeoutMs { get; set; } = 2000;
    /// <summary>收到 NRC 0x78 后的请求总时限。</summary>
    public int PendingTimeoutMs { get; set; } = 6000;

    public string BuildCommands(string host, int port)
    {
        var sb = new StringBuilder();
        sb.Append($"--serverIp {host} --serverTcpPort {port} --sourceAddress 0x{TesterAddress:X4} --targetAddress 0x{EcuAddress:X4}");
        sb.Append($" --version 0x{ProtocolVersion:X2} --activationType {ActivationType} --routingActivation true");
        sb.Append($" --timeout {ConnectTimeoutMs} --routingActivationWaitTime {ConnectTimeoutMs}");
        sb.Append($" --diagnoseResponseWaitTime {ResponseTimeoutMs} --responsePendingWaitTime {PendingTimeoutMs}");
        sb.Append(" --reconnectFlag false --readUDS true");
        if (!string.IsNullOrWhiteSpace(BindLocalIp)) sb.Append($" --bindLocalIp {BindLocalIp.Trim()}");
        return sb.ToString();
    }

    public async Task ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var useWorker = WorkerProxyOverride is not null || M57.Core.Comm.Rsu.NativeWorkerProxy.IsSupported;
        if (WorkerProxyOverride is null)
            FkNative.EnsureAvailable(FkNative.DoIpLib, "FigKey DoIP");
        await DisconnectInternalAsync(notify: false).ConfigureAwait(false);
        var commands = BuildCommands(host, port);
        ct.ThrowIfCancellationRequested();
        // 库的连接调用无法中途取消（最长为连接超时 + 路由激活超时）。必须等它返回再处理取消：
        // 直接丢下不管的话，稍后建立成功的连接没人断开，还会和下一次重试抢同一个连接键。
        var (status, id, desc) = await Task.Run(() =>
        {
            if (useWorker)
            {
                var limit = TimeSpan.FromMilliseconds(Math.Max(15_000, ConnectTimeoutMs * 2 + 5000));
                return WorkerProxy.DoIpConnect(commands, limit, ct);
            }
            var s = FkNative.DoIpConnect(commands, out var instance);
            return (s, instance, s == FkNative.DoIpOk ? "" : FkNative.DoIpDescribe(s));
        }, CancellationToken.None).ConfigureAwait(false);
        if (ct.IsCancellationRequested || _disposed)
        {
            if (status == FkNative.DoIpOk)
            {
                try
                {
                    if (useWorker) WorkerProxy.DoIpDisconnect(id);
                    else FkNative.DoIpDisconnect(id);
                }
                catch { }
            }
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
        if (status != FkNative.DoIpOk)
            throw new DoIpException($"FigKey DoIP could not connect to {host}:{port} ({status}): {desc}");
        lock (_sessionSync)
        {
            if (_sessionCts.IsCancellationRequested)
            {
                _sessionCts.Dispose();
                _sessionCts = new CancellationTokenSource();
            }
            Interlocked.Exchange(ref _dropNotified, 0);
            _useWorker = useWorker;
            Volatile.Write(ref _instance, id);
            _connected = true;
        }
        ConnectionChanged?.Invoke(true);
    }

    public Task SendAsync(byte[] uds, bool functional, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_connected) throw new DoIpException("DoIP is disconnected");
        ct.ThrowIfCancellationRequested();
        var request = (byte[])uds.Clone();
        var instance = Volatile.Read(ref _instance);
        var ticket = Interlocked.Increment(ref _sendSeq);
        while (_rx.Reader.TryRead(out var stale))
        {
            if (stale.Ticket >= ticket) { _rx.Writer.TryWrite(stale); break; }
        }
        CancellationToken sessionToken;
        var reqCts = new CancellationTokenSource();
        CancellationTokenSource? previousReqCts;
        lock (_sessionSync)
        {
            sessionToken = _sessionCts.Token;
            previousReqCts = _activeReqCts;
            _activeReqCts = reqCts;
            _activeReqTicket = ticket;
            if (Interlocked.Increment(ref _activeWorkers) == 1 && _workersDrained.Task.IsCompleted)
                _workersDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try { previousReqCts?.Cancel(); } catch (ObjectDisposedException) { }

        // 库的同步请求会阻塞到最终响应，放到线程池执行；同一连接的请求串行，并绑定 ticket 避免旧响应污染新请求
        _ = Task.Run(async () =>
        {
            CancellationTokenSource? linked = null;
            try
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionToken, reqCts.Token);
                await _requestLock.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    if (!_connected || _disposed || linked.IsCancellationRequested || Volatile.Read(ref _instance) != instance)
                        return;

                    if (_useWorker)
                    {
                        var limit = TimeSpan.FromMilliseconds(Math.Max(100, Math.Max(ResponseTimeoutMs, PendingTimeoutMs)));
                        var (status, length, data, desc) = WorkerProxy.DoIpRequestSync(instance, request, limit, linked.Token);
                        if (status == FkNative.DoIpBufferTooSmall)
                        {
                            EnqueueForTicket(ticket, new DoIpException($"DoIP response length {length} exceeds the worker buffer size"));
                        }
                        else if (status is FkNative.DoIpOk or FkNative.DoIpUdsNegativeResponse)
                        {
                            if (data.Length > 0) EnqueueForTicket(ticket, data);
                        }
                        else if (status == FkNative.DoIpResponseTimeout)
                        {
                            EnqueueForTicket(ticket, new TimeoutException("Timed out waiting for a DoIP diagnostic response"));
                            NotifyIfDropped(instance);
                        }
                        else
                        {
                            EnqueueForTicket(ticket, new DoIpException($"FigKey DoIP request failed ({status}): {desc}"));
                            NotifyIfDropped(instance);
                        }
                    }
                    else
                    {
                        // DoIPClientRequestSync 在 BUFFER_TOO_SMALL 时已向 ECU 完成本次诊断请求（见 doip_api.h:192），
                        // 禁止再次调用 DoIpRequestSync 以免重复执行非幂等服务（0x27/0x2E/0x31/0x11）；因此首轮直接分配 256 KB 缓冲。
                        var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
                        try
                        {
                            var length = (uint)buffer.Length;
                            var status = FkNative.DoIpRequestSync(instance, request, (uint)request.Length, buffer, ref length);

                            if (status == FkNative.DoIpBufferTooSmall)
                            {
                                EnqueueForTicket(ticket, new DoIpException($"DoIP response length {length} exceeds the buffer size ({buffer.Length} bytes)"));
                            }
                            else if (status is FkNative.DoIpOk or FkNative.DoIpUdsNegativeResponse)
                            {
                                if (length > 0) EnqueueForTicket(ticket, buffer.AsSpan(0, (int)length).ToArray());      // 抑制肯定响应时长度为 0
                            }
                            else if (status == FkNative.DoIpResponseTimeout)
                            {
                                EnqueueForTicket(ticket, new TimeoutException("Timed out waiting for a DoIP diagnostic response"));
                                NotifyIfDropped(instance);
                            }
                            else
                            {
                                EnqueueForTicket(ticket, new DoIpException($"FigKey DoIP request failed ({status}): {FkNative.DoIpDescribe(status)}"));
                                NotifyIfDropped(instance);
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }
                }
                finally
                {
                    _requestLock.Release();
                }
            }
            catch (OperationCanceledException) when (ticket == Volatile.Read(ref _sendSeq) && !sessionToken.IsCancellationRequested && !reqCts.IsCancellationRequested && !_disposed)
            {
                EnqueueForTicket(ticket, new OperationCanceledException(ct));
            }
            catch (OperationCanceledException) { }
            catch (TimeoutException te)
            {
                EnqueueForTicket(ticket, te);
                NotifyIfDropped(instance);
            }
            catch (Exception e)
            {
                EnqueueForTicket(ticket, new DoIpException("FigKey DoIP call failed: " + e.Message, e));
                NotifyIfDropped(instance);
            }
            finally
            {
                linked?.Dispose();
                lock (_sessionSync)
                {
                    if (ReferenceEquals(_activeReqCts, reqCts))
                        _activeReqCts = null;
                }
                reqCts.Dispose();
                if (Interlocked.Decrement(ref _activeWorkers) == 0)
                    _workersDrained.TrySetResult();
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    private void EnqueueForTicket(long ticket, object payload)
    {
        if (ticket == Volatile.Read(ref _sendSeq) && !_disposed)
            _rx.Writer.TryWrite(new RxItem(ticket, payload));
    }

    private int _dropNotified;

    private void MarkDisconnected(int instance)
    {
        if (Volatile.Read(ref _instance) != instance) return;
        _connected = false;
        if (Interlocked.Exchange(ref _dropNotified, 1) == 0) ConnectionChanged?.Invoke(false);
    }

    /// <summary>请求失败后检查链路：库没有断线回调，产品掉电或网线断开时在这里通知上层刷新连接状态。</summary>
    private void NotifyIfDropped(int instance)
    {
        if (!_connected || Volatile.Read(ref _instance) != instance) return;
        if (_useWorker && !WorkerProxy.IsDoIpHandleAlive(instance))
        {
            MarkDisconnected(instance);
            return;
        }
        int alive;
        try
        {
            alive = _useWorker
                ? WorkerProxy.DoIpIsConnected(instance)
                : FkNative.DoIpIsConnected(instance);
        }
        catch
        {
            alive = 0;
        }
        if (alive == 1) return;
        MarkDisconnected(instance);
    }

    private void CancelActiveRequest(long? onlyTicket = null)
    {
        CancellationTokenSource? reqCts;
        lock (_sessionSync)
        {
            if (onlyTicket is long target && _activeReqTicket != target) return;
            reqCts = _activeReqCts;
        }
        try { reqCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async Task<byte[]> ReceiveAsync(int timeoutMs, CancellationToken ct)
    {
        var expectedTicket = Volatile.Read(ref _sendSeq);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        while (true)
        {
            RxItem item;
            try { item = await _rx.Reader.ReadAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 超时后立即取消仍在子进程锁上排队的该笔请求，避免过期请求在超时后被下发到 DUT
                CancelActiveRequest(expectedTicket);
                throw new TimeoutException("Timed out waiting for a DoIP diagnostic response");
            }
            catch (OperationCanceledException)
            {
                CancelActiveRequest(expectedTicket);
                throw;
            }
            if (item.Ticket != expectedTicket) continue;
            if (item.Payload is byte[] data) return data;
            if (item.Payload is Exception e) ExceptionDispatchInfo.Capture(e).Throw();
            throw new DoIpException("Invalid data in the DoIP receive queue");
        }
    }

    public void DiscardPending()
    {
        Interlocked.Increment(ref _sendSeq);
        CancelActiveRequest();
        while (_rx.Reader.TryRead(out _)) { }
    }

    private async Task DisconnectInternalAsync(bool notify)
    {
        _connected = false;
        CancellationTokenSource oldCts;
        CancellationTokenSource? activeReqCts;
        lock (_sessionSync)
        {
            oldCts = _sessionCts;
            activeReqCts = _activeReqCts;
        }
        try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
        try { activeReqCts?.Cancel(); } catch (ObjectDisposedException) { }

        await _requestLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var id = Interlocked.Exchange(ref _instance, -1);
            if (id >= 0)
            {
                try
                {
                    if (_useWorker) WorkerProxy.DoIpDisconnect(id);
                    else FkNative.DoIpDisconnect(id);
                }
                catch { }
                if (notify && Interlocked.Exchange(ref _dropNotified, 1) == 0)
                    ConnectionChanged?.Invoke(false);
            }
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _rx.Writer.TryComplete();
        await DisconnectInternalAsync(notify: true).ConfigureAwait(false);
        if (Volatile.Read(ref _activeWorkers) > 0)
            await _workersDrained.Task.ConfigureAwait(false);
        _requestLock.Dispose();
        _sessionCts.Dispose();
    }
}

/// <summary>
/// 按交换机地址（"IP/DUT索引"）复用 NWSwitch 实例：同一地址只开一个，断线时关掉旧实例再重连。
/// native-worker 子进程和进程内调用（测试宿主下 <c>NativeWorkerProxy.IsSupported</c> 为 false）都用它，
/// TSNS 发出的 iperf3 在后台跑，TSNR 用同一个实例下载日志，所以不能每次用完就关。
/// 所有操作在同一把锁里串行执行，与 worker 逐条处理请求的方式一致。
/// </summary>
internal sealed class FkSwitchInstanceCache
{
    public static FkSwitchInstanceCache Shared { get; } = new(FkNative.SwitchConnect, FkNative.SwitchIsConnected, FkNative.SwitchClose);

    private readonly Func<string, int> _connect;
    private readonly Func<int, int> _isConnected;
    private readonly Func<int, int> _close;
    private readonly object _sync = new();
    private readonly Dictionary<string, int> _instances = new(StringComparer.OrdinalIgnoreCase);

    internal FkSwitchInstanceCache(Func<string, int> connect, Func<int, int> isConnected, Func<int, int> close)
    {
        _connect = connect;
        _isConnected = isConnected;
        _close = close;
    }

    /// <summary>取得 <paramref name="endpoint"/> 的实例（必要时连接）并执行 <paramref name="action"/>。</summary>
    public T Use<T>(string endpoint, Func<int, T> action)
    {
        lock (_sync) return action(EnsureConnected(endpoint));
    }

    public void Close(string endpoint)
    {
        lock (_sync)
        {
            if (_instances.Remove(endpoint, out var id) && id > 0)
                _close(id);
        }
    }

    private int EnsureConnected(string endpoint)
    {
        if (_instances.TryGetValue(endpoint, out var existing))
        {
            if (existing > 0 && _isConnected(existing) == 1) return existing;
            _instances.Remove(endpoint);
            if (existing > 0) _close(existing);
        }
        var id = _connect(endpoint);
        if (id <= 0)
            throw new IOException($"NWSwitchConnect('{endpoint}') failed: {FkNative.SwitchDescribe(id)} ({id}).");
        _instances[endpoint] = id;
        return id;
    }
}

/// <summary>
/// 丰柯网络交换机（打流交换机）客户端：通过 SSH 在交换机的某个 DUT 口上执行命令（iperf3 / ping / ethtool）。
/// 地址格式 "交换机IP/DUT索引"，例如 "192.168.1.120/1"。
/// </summary>
public sealed class FkSwitchClient : IDisposable
{
    private int _instance = -1;

    public string Address { get; private set; } = "";
    public bool IsConnected => _instance > 0 && FkNative.SwitchIsConnected(_instance) == 1;

    public void Connect(string address)
    {
        Close();
        FkNative.EnsureAvailable(FkNative.SwitchLib, "FigKey Network Switch");
        if (!address.Contains('/')) throw new ArgumentException($"Use IP/DUT index for the switch address, such as 192.168.1.120/1. Current value: {address}");
        var instance = FkNative.SwitchConnect(address.Trim());
        if (instance <= 0) throw new IOException($"Could not connect to switch {address}: {FkNative.SwitchDescribe(instance)}");
        _instance = instance;
        Address = address.Trim();
    }

    public void Send(string command)
    {
        if (_instance <= 0) throw new InvalidOperationException("Switch is disconnected");
        var status = FkNative.SwitchSendCmd(_instance, command);
        if (status != FkNative.SwitchSuccess) throw new IOException($"Switch command transmission failed: {FkNative.SwitchDescribe(status)} ({command})");
    }

    /// <summary>读取一段命令输出；没有新输出时返回空串。</summary>
    public string Receive(int timeoutMs)
    {
        if (_instance <= 0) throw new InvalidOperationException("Switch is disconnected");
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var (_, count) = ReceiveChunk(buffer, 64 * 1024, timeoutMs);
            return Encoding.UTF8.GetString(buffer, 0, count);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal (int Status, int Count) ReceiveChunk(byte[] buffer, int length, int timeoutMs)
    {
        if (_instance <= 0) throw new InvalidOperationException("Switch is disconnected");
        Array.Clear(buffer, 0, length);
        var status = FkNative.SwitchReceiveCmdResult(_instance, buffer, (uint)length, (uint)timeoutMs);
        if (status is FkNative.SwitchReadEmpty or FkNative.SwitchTimeout) return (status, 0);
        if (status != FkNative.SwitchSuccess) throw new IOException($"Could not read switch output: {FkNative.SwitchDescribe(status)}");
        var end = Array.IndexOf(buffer, (byte)0, 0, length);
        return (status, end < 0 ? length : end);
    }

    /// <summary>
    /// 在已连接的交换机实例上执行一次 <c>ping -c 1 -W 1</c>，按输出判断目标是否在线。
    /// NWSwitchReceiveCmdResult 成功时返回状态码 0（不是字节数），输出是以 0 结尾的字符串，可能分几次才读完。
    /// 和 FigKeySwitchSession 一样读到命令结束标记 [exit] 为止；读不到就停止命令并清空缓存，
    /// 免得剩下的输出被同一实例上的下一次探测当成自己的结果。
    /// </summary>
    internal static bool PingOnline(int instance, string targetIp, int timeoutMs = 3000) =>
        PingOnline(command => FkNative.SwitchSendCmd(instance, command),
            (buffer, waitMs) => FkNative.SwitchReceiveCmdResult(instance, buffer, (uint)buffer.Length, (uint)waitMs),
            () => FkNative.SwitchStopAndClear(instance),
            targetIp, timeoutMs);

    internal static bool PingOnline(Func<string, int> send, Func<byte[], int, int> receive, Func<int> stopAndClear, string targetIp, int timeoutMs)
    {
        var cleanIp = targetIp?.Trim() ?? "";
        if (!System.Net.IPAddress.TryParse(cleanIp, out _)) return false;
        // nwswitch_api.dll / 交换机服务端会对直接以 "ping " 开头的命令注入 "-O" 参数，
        // 导致实机交换机报 "ping: invalid argument: '-O'" 使 T1 在线状态恒为离线；用 sh -c 包裹规避改写。
        if (send($"sh -c 'ping -c 1 -W 1 {cleanIp}'") != FkNative.SwitchSuccess) return false;
        var buffer = new byte[4096];
        var output = new StringBuilder();
        var deadline = Environment.TickCount64 + Math.Max(1, timeoutMs);
        var exited = false;
        while (!exited)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) break;
            Array.Clear(buffer);
            var status = receive(buffer, (int)Math.Min(remaining, 500));
            if (status == FkNative.SwitchSuccess)
            {
                var end = Array.IndexOf(buffer, (byte)0);
                output.Append(Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end));
                var text = output.ToString();
                exited = text.Contains("[exit]", StringComparison.Ordinal);
                // 统计行（"... packet loss"）到了结果就定了，只再等一会儿命令结束标记
                if (!exited && text.Contains("packet loss", StringComparison.OrdinalIgnoreCase))
                    deadline = Math.Min(deadline, Environment.TickCount64 + 500);
            }
            else if (status is not (FkNative.SwitchReadEmpty or FkNative.SwitchTimeout))
            {
                break;      // 连接断开等错误，按已读到的输出判断
            }
        }
        if (!exited)
        {
            try { stopAndClear(); }
            catch (Exception) { /* 停不下来就留给下一次连接检查 */ }
        }
        return IsPingReplyOnline(output.ToString());
    }

    internal static bool IsPingReplyOnline(string output) =>
        output.Contains("ttl=", StringComparison.OrdinalIgnoreCase)
        || output.Contains("1 received", StringComparison.OrdinalIgnoreCase)
        || output.Contains("1 packets received", StringComparison.OrdinalIgnoreCase);

    internal void StopChecked(bool clear)
    {
        if (_instance <= 0) return;
        var status = clear ? FkNative.SwitchStopAndClear(_instance) : FkNative.SwitchStopCommand(_instance);
        if (status != FkNative.SwitchSuccess)
            throw new IOException($"Could not stop switch command: {FkNative.SwitchDescribe(status)}");
    }

    /// <summary>发送命令并持续读取输出，直到 <paramref name="done"/> 返回 true 或超时。</summary>
    public async Task<string> RunAsync(string command, Func<string, bool> done, int timeoutMs, CancellationToken ct)
    {
        Send(command);
        var output = new StringBuilder();
        var deadline = Environment.TickCount64 + timeoutMs;
        try
        {
            while (Environment.TickCount64 < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = await Task.Run(() => Receive(500), ct).ConfigureAwait(false);
                if (chunk.Length > 0)
                {
                    output.Append(chunk);
                    if (done(output.ToString())) return output.ToString();
                }
            }
        }
        catch (OperationCanceledException)
        {
            StopCommand();
            throw;
        }
        StopCommand();
        throw new TimeoutException($"Switch command timed out after {timeoutMs / 1000} s: {command}");
    }

    public void StopCommand()
    {
        if (_instance > 0) FkNative.SwitchStopAndClear(_instance);
    }

    private string SwitchHostIp
    {
        get
        {
            int slash = Address.IndexOf('/');
            return slash > 0 ? Address[..slash].Trim() : Address.Trim();
        }
    }

    /// <summary>仅中断正在执行的交换机命令，不清空输出缓冲区 (NWSwitchStopCommand)。</summary>
    public void StopCommandOnly()
    {
        if (_instance > 0) FkNative.SwitchStopCommand(_instance);
    }

    /// <summary>关闭全部交换机连接并清理客户端资源 (NWSwitchClearAll)。</summary>
    public static bool ClearAll()
    {
        try { return FkNative.SwitchClearAll() == FkNative.SwitchSuccess; }
        catch (DllNotFoundException) { return false; }
    }

    /// <summary>通过交换机 API 下载远端文件到本地路径 (NWSwitchDownloadFile)。</summary>
    public bool DownloadFile(string remoteFilePath, string localFilePath, bool deleteRemote = false)
    {
        if (_instance <= 0) return false;
        try { return FkNative.SwitchDownloadFile(_instance, remoteFilePath, localFilePath, deleteRemote ? 1 : 0) == FkNative.SwitchSuccess; }
        catch (DllNotFoundException) { return false; }
    }

    /// <summary>使用 JSON 配置文件部署交换机网络拓扑与虚拟 IP 映射 (NWSwitchConfigureNetwork)。</summary>
    public bool ConfigureNetwork(string configFilePath, string? ipAddress = null)
    {
        string ip = string.IsNullOrWhiteSpace(ipAddress) ? SwitchHostIp : ipAddress.Trim();
        if (string.IsNullOrEmpty(ip)) return false;
        try { return FkNative.SwitchConfigureNetwork(ip, configFilePath) == FkNative.SwitchSuccess; }
        catch (DllNotFoundException) { return false; }
    }

    /// <summary>同步交换机网络配置到指定文件 (NWSwitchSyncNetwork)。</summary>
    public bool SyncNetwork(string saveFilePath, string? ipAddress = null)
    {
        string ip = string.IsNullOrWhiteSpace(ipAddress) ? SwitchHostIp : ipAddress.Trim();
        if (string.IsNullOrEmpty(ip)) return false;
        try { return FkNative.SwitchSyncNetwork(ip, saveFilePath) == FkNative.SwitchSuccess; }
        catch (DllNotFoundException) { return false; }
    }

    /// <summary>设置交换机网络配置开机自启动 (NWSwitchSetupAutostart)。</summary>
    public bool SetupAutostart(string? ipAddress = null)
    {
        string ip = string.IsNullOrWhiteSpace(ipAddress) ? SwitchHostIp : ipAddress.Trim();
        if (string.IsNullOrEmpty(ip)) return false;
        try { return FkNative.SwitchSetupAutostart(ip) == FkNative.SwitchSuccess; }
        catch (DllNotFoundException) { return false; }
    }

    /// <summary>设置交换机系统参数（如 "--iperf3cpu 1"）(NWSwitchConfigureSystem)。</summary>
    public bool ConfigureSystem(string command = "--iperf3cpu 1", string? ipAddress = null)
    {
        string ip = string.IsNullOrWhiteSpace(ipAddress) ? SwitchHostIp : ipAddress.Trim();
        if (string.IsNullOrEmpty(ip)) return false;
        try { return FkNative.SwitchConfigureSystem(ip, command) == FkNative.SwitchSuccess; }
        catch (DllNotFoundException) { return false; }
    }

    public static bool OpenLog(string logFile, int level = -1, int maxSizeMb = 20, int maxFiles = 5)
    {
        try { return FkNative.SwitchOpenLog(logFile, level, maxSizeMb, maxFiles) == 0; }
        catch (DllNotFoundException) { return false; }
    }

    public static void CloseLog()
    {
        try { FkNative.SwitchCloseLog(); }
        catch (DllNotFoundException) { }
    }

    public void Close()
    {
        if (_instance <= 0) return;
        try { FkNative.SwitchClose(_instance); } catch (DllNotFoundException) { }
        _instance = -1;
    }

    public void Dispose() => Close();
}

/// <summary>LIN 2.x 帧结构（适配丰柯 FkVciInitLIN / FkVciTransmitLIN / FkVciReceiveLIN）。</summary>
public readonly record struct LinFrame(
    byte LinId,
    byte[] Data,
    bool EnhancedChecksum = true,
    byte MsgType = FkNative.LinMsgTypeMasterWrite)
{
    public byte Dlc => (byte)Math.Clamp(Data?.Length ?? 0, 0, 8);
    public byte Pid => FkVciLinAdapter.ComputePid(LinId);
    public byte Checksum => FkVciLinAdapter.ComputeChecksum(LinId, Data ?? [], EnhancedChecksum);
}

/// <summary>
/// 丰柯 VCI 原生 LIN 总线适配器（fkvci.dll: FkVciInitLIN / FkVciTransmitLIN / FkVciReceiveLIN / FkVciStartScheduleLIN）。
/// 支持硬件真实收发与离线仿真闭环。
/// </summary>
public sealed class FkVciLinAdapter : IDisposable
{
    private bool _open;
    private bool _ownsDevice;

    public int DeviceIndex { get; private set; }
    public int ChannelIndex { get; private set; }
    public uint BaudRate { get; private set; } = 19200;
    public bool IsMaster { get; private set; } = true;
    public bool Simulated { get; set; }
    public bool IsConnected => _open;

    public static byte ComputePid(byte linId)
    {
        byte id = (byte)(linId & 0x3F);
        int b0 = (id >> 0) & 1;
        int b1 = (id >> 1) & 1;
        int b2 = (id >> 2) & 1;
        int b3 = (id >> 3) & 1;
        int b4 = (id >> 4) & 1;
        int b5 = (id >> 5) & 1;
        int p0 = b0 ^ b1 ^ b2 ^ b4;
        int p1 = ~(b1 ^ b3 ^ b4 ^ b5) & 1;
        return (byte)(id | (p0 << 6) | (p1 << 7));
    }

    public static byte ComputeChecksum(byte linId, ReadOnlySpan<byte> data, bool enhanced = true)
    {
        // Classic checksum is always used for diagnostic frames 0x3C / 0x3D per LIN 2.x spec.
        bool useEnhanced = enhanced && (linId & 0x3F) != 0x3C && (linId & 0x3F) != 0x3D;
        uint sum = useEnhanced ? ComputePid(linId) : 0u;
        foreach (var b in data)
        {
            sum += b;
            if (sum >= 256) sum -= 255;
        }
        return (byte)(~sum & 0xFF);
    }

    public static FkNative.VciLinData ToNative(LinFrame frame)
    {
        var raw = new FkNative.VciLinData
        {
            LinId = (byte)(frame.LinId & 0x3F),
            Dlc = frame.Dlc,
            CheckType = frame.EnhancedChecksum ? FkNative.LinCheckTypeEnhanced : FkNative.LinCheckTypeStandard,
            MsgType = frame.MsgType,
            Pid = frame.Pid,
            CheckSum = frame.Checksum,
            Data = new byte[8]
        };
        var payload = frame.Data ?? [];
        Array.Copy(payload, raw.Data, Math.Min(raw.Dlc, (byte)8));
        return raw;
    }

    public static LinFrame FromNative(in FkNative.VciLinData raw)
    {
        var len = Math.Clamp((int)raw.Dlc, 0, 8);
        var data = new byte[len];
        if (raw.Data is not null)
            Array.Copy(raw.Data, data, Math.Min(len, raw.Data.Length));
        return new LinFrame(
            (byte)(raw.LinId & 0x3F),
            data,
            raw.CheckType == FkNative.LinCheckTypeEnhanced,
            raw.MsgType);
    }

    public void Open(int deviceIndex = 0, int channelIndex = 0, uint baudRate = 19200, bool master = true, IntPtr sharedDeviceHandle = default, int bindLocal = 0)
    {
        Close();
        DeviceIndex = deviceIndex;
        ChannelIndex = channelIndex;
        BaudRate = baudRate;
        IsMaster = master;

        if (Simulated)
        {
            _open = true;
            return;
        }

        FkNative.EnsureAvailable(FkNative.VciLib, "FigKey LIN Adapter");

        if (sharedDeviceHandle != IntPtr.Zero)
        {
            _ownsDevice = false;
        }
        else
        {
            FkVciCanAdapter.AcquireDevice(deviceIndex, bindLocal);
            _ownsDevice = true;
        }

        uint mode = master ? FkNative.LinModeMaster : FkNative.LinModeSlave;
        int rc = FkNative.VciInitLin(deviceIndex, channelIndex, mode, baudRate);
        if (rc != 0)
        {
            if (_ownsDevice) FkVciCanAdapter.ReleaseDevice(deviceIndex);
            _ownsDevice = false;
            throw new InvalidOperationException($"FkVciInitLIN(dev={deviceIndex}, ch={channelIndex}, baud={baudRate}) failed: error {rc}");
        }
        _open = true;
    }

    public LinFrame Transmit(LinFrame frame)
    {
        if (!_open)
            throw new InvalidOperationException("FKVCI LIN channel is closed");
        if (Simulated)
        {
            return new LinFrame(frame.LinId, frame.Data, frame.EnhancedChecksum, FkNative.LinMsgTypeData);
        }

        var raw = ToNative(frame);
        int rc = FkNative.VciTransmitLin(DeviceIndex, ChannelIndex, ref raw, 1);
        if (rc != 0)
            throw new InvalidOperationException($"FkVciTransmitLIN failed: error {rc}");
        return FromNative(in raw);
    }

    public IReadOnlyList<LinFrame> Receive(int maxCount = 32, int timeoutMs = 50)
    {
        if (!_open)
            throw new InvalidOperationException("FKVCI LIN channel is closed");
        if (Simulated) return [];
        var buf = new FkNative.VciLinData[Math.Clamp(maxCount, 1, 256)];
        uint count = (uint)buf.Length;
        int rc = FkNative.VciReceiveLin(DeviceIndex, ChannelIndex, buf, ref count, (uint)Math.Max(0, timeoutMs));
        if (rc != 0 || count == 0) return [];
        var list = new List<LinFrame>((int)count);
        for (int i = 0; i < count && i < buf.Length; i++)
            list.Add(FromNative(in buf[i]));
        return list;
    }

    public bool StartSchedule(IReadOnlyList<(LinFrame Frame, uint DelayMs)> schedule)
    {
        if (!_open)
            throw new InvalidOperationException("FKVCI LIN channel is closed");
        if (schedule.Count == 0) return false;
        if (Simulated) return true;
        var raw = new FkNative.VciLinData[schedule.Count];
        for (int i = 0; i < schedule.Count; i++)
        {
            var item = ToNative(schedule[i].Frame);
            item.TimestampLow = schedule[i].DelayMs;
            raw[i] = item;
        }
        return FkNative.VciStartScheduleLin(DeviceIndex, ChannelIndex, raw, (uint)raw.Length) == 0;
    }

    public bool StopSchedule()
    {
        if (!_open) return false;
        if (Simulated) return true;
        return FkNative.VciStopScheduleLin(DeviceIndex, ChannelIndex) == 0;
    }

    public void Close()
    {
        if (!_open) return;
        _open = false;
        if (!Simulated)
        {
            try { FkNative.VciStopScheduleLin(DeviceIndex, ChannelIndex); } catch (DllNotFoundException) { }
            try { FkNative.VciResetLin(DeviceIndex, ChannelIndex); } catch (DllNotFoundException) { }
            if (_ownsDevice)
            {
                FkVciCanAdapter.ReleaseDevice(DeviceIndex);
            }
        }
        _ownsDevice = false;
    }

    public void Dispose() => Close();
}

/// <summary>
/// 丰柯原生 UDS 协议栈传输层（fkvci.dll: FkVciCreateUdsService / FkVciUdsRequestSync / FkVciUdsPeriodSend）。
/// </summary>
public sealed class FkVciUdsTransport : IUdsTransport, IDisposable
{
    private readonly record struct RxItem(long Ticket, object Payload);

    private readonly int _deviceIndex;
    private readonly int _channelIndex;
    private readonly uint _txId;
    private readonly uint _rxId;
    private readonly uint _funcId;
    private readonly bool _canFd;
    private readonly Channel<RxItem> _rx = Channel.CreateUnbounded<RxItem>();
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly object _lifecycleSync = new();
    private TaskCompletionSource _workersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _activeWorkers;
    private uint _udsId;
    private bool _ownsDeviceRef;
    private long _sendSeq;
    private volatile bool _disposed;

    public FkVciUdsTransport(int deviceIndex, int channelIndex, uint txId, uint rxId, uint funcId = 0x7DF, bool canFd = true)
    {
        _deviceIndex = deviceIndex;
        _channelIndex = channelIndex;
        _txId = txId;
        _rxId = rxId;
        _funcId = funcId;
        _canFd = canFd;
    }

    public string Name => "FKVCI-UDS";
    public bool HandlesResponsePendingInternally => true;
    public bool Simulated { get; set; }
    public bool IsConnected => !_disposed && (Simulated || Volatile.Read(ref _udsId) != 0);
    public uint UdsServiceId => Volatile.Read(ref _udsId);
    public event Action<bool>? ConnectionChanged;

    public bool EnsureServiceCreated()
    {
        if (_disposed) return false;
        if (Simulated) return true;
        if (Volatile.Read(ref _udsId) != 0) return true;
        if (!FkNative.IsAvailable(FkNative.VciLib)) return false;

        _requestLock.Wait();
        try
        {
            return EnsureServiceCreatedLocked();
        }
        finally
        {
            _requestLock.Release();
        }
    }

    private bool EnsureServiceCreatedLocked()
    {
        if (_disposed) return false;
        if (Simulated) return true;
        if (_udsId != 0) return true;
        if (!FkNative.IsAvailable(FkNative.VciLib)) return false;

        bool acquired = false;
        uint createdId = 0;
        try
        {
            FkVciCanAdapter.AcquireDevice(_deviceIndex);
            acquired = true;
            if (FkNative.VciCreateUdsService(_deviceIndex, _channelIndex, _txId, _rxId, out createdId) != 0 || createdId == 0)
            {
                FkVciCanAdapter.ReleaseDevice(_deviceIndex);
                return false;
            }
            var canType = _canFd ? 2 : 0; // 2 = CANFD BRS, 0 = Classical CAN
            int cfgRc = FkNative.VciSetUdsConfig(createdId, $"--canType {canType} --funcId {_funcId:X} --timeoutAs 2000 --timeoutAr 5000");
            if (cfgRc != FkNative.VciUdsResultOk)
            {
                try { FkNative.VciDestroyUdsService(createdId); } catch (DllNotFoundException) { }
                FkVciCanAdapter.ReleaseDevice(_deviceIndex);
                throw new InvalidOperationException($"FkVciSetUdsConfig failed: {FkNative.VciUdsDescribe(cfgRc)} (rc={cfgRc})");
            }
            lock (_lifecycleSync)
            {
                _udsId = createdId;
                _ownsDeviceRef = acquired;
            }
            ConnectionChanged?.Invoke(true);
            return true;
        }
        catch (DllNotFoundException)
        {
            if (createdId != 0)
            {
                try { FkNative.VciDestroyUdsService(createdId); } catch (DllNotFoundException) { }
            }
            if (acquired) FkVciCanAdapter.ReleaseDevice(_deviceIndex);
            return false;
        }
    }

    public async Task<byte[]> RequestAsync(byte[] request, int timeoutMs, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        if (Simulated)
        {
            if (request.Length == 0) return Array.Empty<byte>();
            var rsp = (byte[])request.Clone();
            rsp[0] = (byte)(request[0] + 0x40);
            return rsp;
        }

        await _requestLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return RequestCoreLocked(request, ct);
        }
        finally
        {
            _requestLock.Release();
        }
    }

    private byte[] RequestCoreLocked(byte[] request, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        if (!EnsureServiceCreatedLocked())
            throw new InvalidOperationException("FkVciCreateUdsService failed or fkvci.dll is unavailable.");

        var respBuf = new byte[4096];
        uint respLen = (uint)respBuf.Length;
        using var cancelReg = ct.CanBeCanceled
            ? ct.Register(() =>
            {
                var id = Volatile.Read(ref _udsId);
                if (id != 0)
                {
                    try { FkNative.VciAbortUdsService(id); } catch { }
                }
            })
            : default;
        int rc = FkNative.VciUdsRequestSync(_udsId, request, (uint)request.Length, respBuf, ref respLen);
        if (rc == FkNative.VciUdsResultOk || rc == FkNative.VciUdsResultNegativeResponse)
            return respBuf.AsSpan(0, (int)Math.Min(respLen, (uint)respBuf.Length)).ToArray();
        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        string extra = FkNative.VciGetUdsRequestStatus(_udsId, out var status) == 0
            ? $", state={status.State}, nrc78={status.Nrc78Count}, lastNrc=0x{status.LastNrc:X2}"
            : "";
        if (rc == FkNative.VciUdsResultBufferTooSmall)
            throw new IOException($"FkVciUdsRequestSync buffer too small ({respLen} bytes needed): {FkNative.VciUdsDescribe(rc)} (rc={rc}{extra})");
        throw new TimeoutException($"FkVciUdsRequestSync failed: {FkNative.VciUdsDescribe(rc)} (rc={rc}{extra})");
    }

    public Task SendAsync(byte[] uds, bool functional, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        var request = (byte[])uds.Clone();
        var ticket = Interlocked.Increment(ref _sendSeq);
        while (_rx.Reader.TryRead(out var stale))
        {
            if (stale.Ticket >= ticket) { _rx.Writer.TryWrite(stale); break; }
        }
        lock (_lifecycleSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeWorkers++ == 0)
                _workersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = Task.Run(async () =>
        {
            var lockHeld = false;
            try
            {
                await _requestLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                lockHeld = true;
                if (_disposed || ct.IsCancellationRequested)
                {
                    if (ct.IsCancellationRequested && !_disposed && ticket == Volatile.Read(ref _sendSeq))
                        _rx.Writer.TryWrite(new RxItem(ticket, new OperationCanceledException(ct)));
                    return;
                }
                byte[] response;
                if (Simulated)
                {
                    if (request.Length == 0) response = Array.Empty<byte>();
                    else
                    {
                        response = (byte[])request.Clone();
                        response[0] = (byte)(request[0] + 0x40);
                    }
                }
                else
                {
                    response = RequestCoreLocked(request, ct);
                }
                // 抑制肯定响应时返回长度为 0，不应写入接收队列干扰后续请求
                if (response.Length > 0 && ticket == Volatile.Read(ref _sendSeq) && !_disposed)
                    _rx.Writer.TryWrite(new RxItem(ticket, response));
            }
            catch (Exception ex)
            {
                if (ticket == Volatile.Read(ref _sendSeq) && !_disposed)
                    _rx.Writer.TryWrite(new RxItem(ticket, ex));
            }
            finally
            {
                if (lockHeld) _requestLock.Release();
                lock (_lifecycleSync)
                {
                    if (--_activeWorkers == 0)
                        _workersDrained.TrySetResult();
                }
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task<byte[]> ReceiveAsync(int timeoutMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var expectedTicket = Volatile.Read(ref _sendSeq);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Math.Max(1, timeoutMs));
        while (true)
        {
            RxItem item;
            try
            {
                item = await _rx.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"FKVCI UDS timed out after {timeoutMs} ms.");
            }
            if (item.Ticket != expectedTicket) continue;
            if (item.Payload is byte[] data) return data;
            if (item.Payload is Exception ex) ExceptionDispatchInfo.Capture(ex).Throw();
            throw new InvalidOperationException("Invalid FKVCI UDS receive item.");
        }
    }

    public void DiscardPending()
    {
        Interlocked.Increment(ref _sendSeq);
        while (_rx.Reader.TryRead(out _)) { }
        var id = Volatile.Read(ref _udsId);
        if (!Simulated && id != 0)
        {
            try { FkNative.VciUdsClearAsyncQueues(id); } catch (DllNotFoundException) { }
        }
    }

    public bool StartTesterPresent(uint intervalMs = 2000, bool suppressPosRsp = true)
    {
        if (_disposed) return false;
        if (Simulated) return true;
        _requestLock.Wait();
        try
        {
            if (!EnsureServiceCreatedLocked()) return false;
            byte[] buf = [0x3E, suppressPosRsp ? (byte)0x80 : (byte)0x00];
            return FkNative.VciUdsPeriodSend(_udsId, buf, (uint)buf.Length, intervalMs, out _) == 0;
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public bool StopTesterPresent(int periodId = -1)
    {
        if (Simulated) return true;
        var id = Volatile.Read(ref _udsId);
        if (id == 0) return true;
        return FkNative.VciUdsPeriodStop(id, periodId) == 0;
    }

    public void Dispose()
    {
        Task? drainTask = null;
        lock (_lifecycleSync)
        {
            if (_disposed) return;
            _disposed = true;
            if (_activeWorkers > 0) drainTask = _workersDrained.Task;
        }
        _rx.Writer.TryComplete();
        var currentId = Volatile.Read(ref _udsId);
        if (currentId != 0)
        {
            try { FkNative.VciAbortUdsService(currentId); } catch (DllNotFoundException) { }
        }
        var drained = drainTask is null || drainTask.Wait(TimeSpan.FromSeconds(5));
        _requestLock.Wait();
        uint id;
        bool ownsRef;
        try
        {
            lock (_lifecycleSync)
            {
                id = _udsId;
                _udsId = 0;
                ownsRef = _ownsDeviceRef;
                _ownsDeviceRef = false;
            }
            if (id != 0)
            {
                try { FkNative.VciDestroyUdsService(id); } catch (DllNotFoundException) { }
            }
            if (ownsRef)
            {
                FkVciCanAdapter.ReleaseDevice(_deviceIndex);
            }
        }
        finally
        {
            _requestLock.Release();
            if (drained) _requestLock.Dispose();
        }
        if (id != 0) ConnectionChanged?.Invoke(false);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// 丰柯 SSH 客户端适配器（simple_ssh.dll: SimpleSSHConnect / SimpleSSHExecuteCmd / SimpleSSHStartCmdAsync）。
/// 支持 LabVIEW 脚本中 SSH1_Init..SSH7_Init、SSH1_W..SSH7_W、SSH1_Stop..SSH7_Stop、iperf、PyT1 等指令。
/// </summary>
public sealed class FkSshClient : IDisposable
{
    private const int SimpleSshErrorTimeout = -4;
    private const int SimpleSshStatusReadEmpty = -100;

    private int _handle = -1;
    private bool _simConnected;
    public string Host { get; private set; } = string.Empty;
    public int Port { get; private set; } = 22;
    public string User { get; private set; } = "root";
    public int LastExitCode { get; private set; }
    public bool Simulated { get; set; }
    public bool IsConnected => Simulated ? _simConnected : (_handle > 0 && CheckNativeConnected());

    private bool CheckNativeConnected()
    {
        try { return FkNative.SimpleSshIsConnected(_handle) == 1; }
        catch (DllNotFoundException) { return false; }
    }

    private static void ValidateCliToken(string value, string paramName, bool allowEmpty)
    {
        if (string.IsNullOrEmpty(value))
        {
            if (allowEmpty) return;
            throw new ArgumentException($"SSH {paramName} must not be empty.", paramName);
        }
        if (value[0] == '-')
            throw new ArgumentException($"SSH {paramName} must not start with '-'.", paramName);
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch) || ch is '"' or '\'' or '\\')
                throw new ArgumentException($"SSH {paramName} contains unsupported characters.", paramName);
        }
    }

    internal static string BuildConnectCommand(string host, int port, string user, string password, int timeoutSec)
    {
        ValidateCliToken(host, "host", allowEmpty: false);
        ValidateCliToken(user, "user", allowEmpty: false);
        ValidateCliToken(password, "password", allowEmpty: true);
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "SSH port must be between 1 and 65535.");

        var timeoutMs = Math.Max(1000, timeoutSec * 1000);
        return string.IsNullOrEmpty(password)
            ? $"--host {host} --port {port} --user {user} --timeout {timeoutMs}"
            : $"--host {host} --port {port} --user {user} --pass {password} --timeout {timeoutMs}";
    }

    public bool Connect(string host, int port = 22, string user = "root", string password = "", int timeoutSec = 5)
    {
        Close();
        string cmd = BuildConnectCommand(host, port, user, password, timeoutSec);
        Host = host;
        Port = port;
        User = user;
        if (Simulated)
        {
            _simConnected = true;
            return true;
        }
        try
        {
            FkNative.EnsureAvailable(FkNative.SimpleSshLib, "FigKey SSH");
            _handle = FkNative.SimpleSshConnect(cmd);
            return _handle > 0;
        }
        catch (Exception e) when (e is DllNotFoundException or FileNotFoundException)
        {
            _handle = -1;
            return false;
        }
    }

    public string ExecuteCommand(string command, int timeoutMs = 5000)
    {
        if (Simulated)
        {
            if (!_simConnected) throw new InvalidOperationException("Simulated SSH session is not connected");
            LastExitCode = 0;
            return $"[SSH {Host}:{Port}] $ {command}\nOK";
        }
        if (_handle <= 0)
            throw new InvalidOperationException("SSH session is not connected");
        try
        {
            var buf = new byte[16384];
            int rc = FkNative.SimpleSshExecuteCmd(_handle, command, buf, buf.Length, out int exitCode, timeoutMs);
            if (rc < 0)
            {
                LastExitCode = exitCode != 0 ? exitCode : rc;
                if (rc == SimpleSshErrorTimeout)
                    throw new TimeoutException($"SimpleSSHExecuteCmd timed out (rc={rc}, exitCode={LastExitCode})");
                throw new IOException($"SimpleSSHExecuteCmd failed (rc={rc}, exitCode={LastExitCode})");
            }
            LastExitCode = exitCode;
            var end = Array.IndexOf(buf, (byte)0);
            if (end < 0) end = buf.Length;
            return Encoding.UTF8.GetString(buf, 0, end);
        }
        catch (DllNotFoundException e)
        {
            LastExitCode = -1;
            throw new InvalidOperationException("simple_ssh.dll was not found.", e);
        }
    }

    public bool StartAsyncCommand(string command)
    {
        if (Simulated) return _simConnected;
        if (_handle <= 0) return false;
        try { return FkNative.SimpleSshStartCmdAsync(_handle, command) == 0; }
        catch (DllNotFoundException) { return false; }
    }

    public string ReadAsyncOutput(int timeoutMs = 0)
    {
        if (Simulated)
        {
            if (!_simConnected) throw new InvalidOperationException("Simulated SSH session is not connected");
            return string.Empty;
        }
        if (_handle <= 0)
            throw new InvalidOperationException("SSH session is not connected");
        try
        {
            var buf = new byte[16384];
            int rc = FkNative.SimpleSshReadCmdOutputAsync(_handle, buf, buf.Length, out int bytesRead, timeoutMs);
            if (rc == SimpleSshStatusReadEmpty) return string.Empty;
            if (rc < 0) throw new IOException($"SimpleSSHReadCmdOutputAsync failed (rc={rc})");
            return bytesRead > 0 ? Encoding.UTF8.GetString(buf, 0, Math.Min(bytesRead, buf.Length)) : string.Empty;
        }
        catch (DllNotFoundException e)
        {
            throw new InvalidOperationException("simple_ssh.dll was not found.", e);
        }
    }

    public void StopAsyncCommand()
    {
        if (Simulated || _handle <= 0) return;
        try { FkNative.SimpleSshStopCmdAsync(_handle); }
        catch (DllNotFoundException) { }
    }

    public void Close()
    {
        _simConnected = false;
        if (_handle <= 0) return;
        try { FkNative.SimpleSshClose(_handle); } catch (DllNotFoundException) { }
        _handle = -1;
    }

    public void Dispose() => Close();
}

