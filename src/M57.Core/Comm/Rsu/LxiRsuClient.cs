using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using M57.Core.Comm.Fengke;

namespace M57.Core.Comm.Rsu;

/// <summary>
/// 5U/4U LXI RSU 机箱与 LXI DIO/DAQ 板卡类型编码（依据《（最新4U）LXI_RSU+通讯协议+20240715.pdf》与《LXI+通讯协议202409.pdf》）。
/// </summary>
public enum LxiCardType : byte
{
    /// <summary>32 通道 × 4 总线矩阵切换卡（支持 BUS A~D 串接 200Ω 电阻控制）。</summary>
    M32X4 = 0xC3,
    /// <summary>24 通道 2A 负载切换卡（支持 LOAD1/LOAD2 与 PWR_NC/PWR_NO 组合）。</summary>
    L2402 = 0xC5,
    /// <summary>16 通道 6A 负载切换卡。</summary>
    L1606 = 0xC6,
    /// <summary>8 通道 12A 负载切换卡。</summary>
    L0812 = 0xC7,
    /// <summary>4 通道 30A 大电流负载卡。</summary>
    L0430 = 0xC8,
    /// <summary>45 通道 5V 数字输入/输出卡（分 0xB1/0xB2/0xB3 三组，每组 15 路）。</summary>
    DIO45 = 0xD3,
    /// <summary>45 通道 5V PWM 采集卡（返回高低电平时间 ns）。</summary>
    PWMI45 = 0xD5,
    /// <summary>45 通道 5V PWM 输出卡（设置周期 ns、高电平 ns、相位 ns）。</summary>
    PWMO45 = 0xD6,
    /// <summary>45 通道 ±10V 模拟量采集卡。</summary>
    AI45 = 0xD7,
    /// <summary>15 通道 10V 模拟量输出卡。</summary>
    AO15 = 0xD8,
    /// <summary>广播查询所有在位板卡。</summary>
    Broadcast = 0xFF,
}

/// <summary>负载卡通道切换状态字。</summary>
public enum LxiLoadMode : byte
{
    LoadOff = 0x00,
    Load1OnPwrNc = 0x10,
    Load1OnPwrNo = 0x11,
    Load2OnPwrNc = 0x20,
    Load2OnPwrNo = 0x21,
}

/// <summary>PWMI45 板卡单通道测量结果。</summary>
public readonly record struct PwmMeasurement(
    byte Channel,
    uint HighTimeNs,
    uint LowTimeNs,
    double FrequencyHz,
    double DutyPercent);

/// <summary>在位板卡广播发现结果。</summary>
public readonly record struct LxiDiscoveredCard(
    LxiCardType CardType,
    byte Position,
    byte HardwareVersion,
    byte SoftwareVersion,
    string IpAddress);

/// <summary>Configure.ini 矩阵切换点位（例如 <c>1C1</c> 表示 Bus 1、Channel 1）。</summary>
public readonly record struct RsuMatrixPoint(string SignalName, int SlotIndex, byte Bus, byte Channel)
{
    public override string ToString() => $"{Bus}C{Channel}";
}

/// <summary>
/// 5U/4U LXI RSU 机箱与 LXI DIO/DAQ UDP 协议客户端（默认端口 8080，帧头 0xAA 0x55，应答 0x55 0xAA）。
/// 同时支持实机 UDP 通信与全状态内存仿真。
/// </summary>
public sealed class LxiRsuClient : IDisposable
{
    public const int DefaultPort = 8080;
    public const string DefaultSubnet = "192.168.201";
    /// <summary>长周期运行保护：最多保留最近 512 帧发送历史（防止数月运行 _txHistory 无限增长导致 OOM）。</summary>
    public const int MaxTxHistory = 512;

    private readonly object _sync = new();
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly SemaphoreSlim _dioWriteLock = new(1, 1);
    private readonly Dictionary<(byte Pos, byte Ch), byte> _matrixBus = new();
    private readonly Dictionary<byte, byte> _matrixBusResistorMask = new();
    private readonly Dictionary<(LxiCardType Card, byte Pos, byte Ch), byte> _loadStates = new();
    private readonly Dictionary<(byte Pos, byte Pin), bool> _doStates = new();
    private readonly Dictionary<(byte Pos, byte Pin), bool> _diStates = new();
    private readonly Dictionary<(byte Pos, byte Ch), (double FreqHz, double DutyPercent, bool Enabled)> _pwmoStates = new();
    private readonly Dictionary<(byte Pos, byte Ch), (double FreqHz, double DutyPercent)> _pwmiSimInputs = new();
    private readonly Dictionary<(byte Pos, byte Ch), double> _aiSimVolts = new();
    private readonly Dictionary<(byte Pos, byte Ch), double> _aoVolts = new();
    private readonly Dictionary<string, bool> _namedRelays = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<byte[]> _txHistory = new();

    public bool Simulated { get; set; } = true;
    public string SubnetPrefix { get; set; } = DefaultSubnet;
    public int Port { get; set; } = DefaultPort;
    public int TimeoutMs { get; set; } = 500;

    /// <summary>5U.ini 板卡槽位映射：如 L2402-1=0, L2402-2=1, M32X4-1=2。</summary>
    public Dictionary<string, byte> CardPositions { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["L2402-1"] = 0,
        ["L2402-2"] = 1,
        ["M32X4-1"] = 2,
        ["DIO45-1"] = 3,
        ["PWMI45-1"] = 4,
        ["PWMO45-1"] = 5,
        ["AI45-1"] = 6,
        ["AO15-1"] = 7,
    };

    /// <summary>Configure.ini 6 工位矩阵信号映射（Slot 1..6 -> Signal -> MatrixPoint）。</summary>
    public Dictionary<(int Slot, string Signal), RsuMatrixPoint> MatrixMap { get; } = new();

    /// <summary>34922A.ini 8 工位采集通道映射（DUT1..DUT8 -> Key -> ChannelSpec）。</summary>
    public Dictionary<(int Dut, string Key), string> DmmChannelMap { get; } = new();

    public LxiRsuClient(bool simulated = true)
    {
        Simulated = simulated;
        if (simulated) LoadDefaultMappings();
        else CardPositions.Clear();
    }

    /// <summary>已发送的原始协议帧历史（用于调试与单测核对）。</summary>
    public IReadOnlyList<byte[]> SentFrames
    {
        get { lock (_sync) return _txHistory.ToArray(); }
    }

    public void ClearHistory()
    {
        lock (_sync) _txHistory.Clear();
    }

    // ============================ 协议帧构造与校验 ============================

    /// <summary>计算 LXI 协议校验和：除校验位外所有字节累加取低 8 位。</summary>
    public static byte ComputeChecksum(ReadOnlySpan<byte> withoutChecksum)
    {
        var sum = 0;
        foreach (var b in withoutChecksum) sum += b;
        return (byte)(sum & 0xFF);
    }

    /// <summary>按槽位号生成板卡 IP（槽位 0 按协议映射为 .200，其余槽位 1..31 直接为 .position）。</summary>
    public string ResolveCardIp(byte position) =>
        $"{SubnetPrefix}.{(position == 0 ? 200 : position)}";

    /// <summary>构造 11 字节标准 RSU 控制/查询请求帧。</summary>
    public static byte[] BuildRsuFrame(LxiCardType cardType, byte position, byte cmdType, byte cmdVal, byte channel, byte data)
    {
        var frame = new byte[11];
        frame[0] = 0xAA;
        frame[1] = 0x55;
        frame[2] = (byte)cardType;
        frame[3] = position;
        frame[4] = cmdType;
        frame[5] = cmdVal;
        frame[6] = 0x00;
        frame[7] = 0x0B;
        frame[8] = channel;
        frame[9] = data;
        frame[10] = ComputeChecksum(frame.AsSpan(0, 10));
        return frame;
    }

    /// <summary>构造广播查询在位板卡帧（0xFF）。</summary>
    public static byte[] BuildBroadcastQueryFrame() =>
        BuildRsuFrame(LxiCardType.Broadcast, 0xFF, 0xFF, 0xFF, 0x00, 0x00);

    /// <summary>构造板卡硬件复位帧（0xF0, 0x01）。</summary>
    public static byte[] BuildHardwareResetFrame(LxiCardType cardType, byte position) =>
        BuildRsuFrame(cardType, position, 0xF0, 0x01, 0x00, 0x00);

    /// <summary>构造板卡应答使能控制帧（0xF1, 0x00=关闭应答, 0x01=开启应答）。</summary>
    public static byte[] BuildReplyControlFrame(LxiCardType cardType, byte position, bool enableReply) =>
        BuildRsuFrame(cardType, position, 0xF1, enableReply ? (byte)0x01 : (byte)0x00, 0x00, 0x00);

    /// <summary>构造释放板卡全部继电器帧（0xA1, 0xCE）。</summary>
    public static byte[] BuildReleaseAllFrame(LxiCardType cardType, byte position) =>
        BuildRsuFrame(cardType, position, 0xA1, 0xCE, 0x00, 0x00);

    /// <summary>构造 M32X4 矩阵卡单通道切换帧（channel: 1..32, bus: 0=OFF, 1..4=BUS1..4）。</summary>
    public static byte[] BuildMatrixSwitchFrame(byte position, byte channel, byte bus)
    {
        if (channel is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(channel), "M32X4 channel must be 1..32");
        if (bus > 4) throw new ArgumentOutOfRangeException(nameof(bus), "M32X4 bus must be 0(OFF) or 1..4(BUS1..4)");
        return BuildRsuFrame(LxiCardType.M32X4, position, 0xA0, 0x01, channel, bus);
    }

    /// <summary>构造 M32X4 矩阵卡总线 200Ω 串接电阻控制帧（channel=0, busMask: 0x00..0x0F 对应 BUS A~D）。</summary>
    public static byte[] BuildMatrixBusResistorFrame(byte position, byte busMask) =>
        BuildRsuFrame(LxiCardType.M32X4, position, 0xA0, 0x01, 0x00, (byte)(busMask & 0x0F));

    /// <summary>构造负载卡（L2402/L1606/L0812/L0430）单通道切换帧。</summary>
    public static byte[] BuildLoadSwitchFrame(LxiCardType loadCard, byte position, byte channel, LxiLoadMode mode)
    {
        var maxCh = loadCard switch
        {
            LxiCardType.L2402 => 24,
            LxiCardType.L1606 => 16,
            LxiCardType.L0812 => 8,
            LxiCardType.L0430 => 4,
            _ => throw new ArgumentException($"Unsupported load card type: {loadCard}", nameof(loadCard)),
        };
        if (channel < 1 || channel > maxCh)
            throw new ArgumentOutOfRangeException(nameof(channel), $"{loadCard} channel must be 1..{maxCh}");
        return BuildRsuFrame(loadCard, position, 0xA0, 0x01, channel, (byte)mode);
    }

    /// <summary>构造 DIO45 数字输入读取帧（25 字节，group: 0xB1..0xB3）。</summary>
    public static byte[] BuildDioReadDiFrame(byte position, byte group)
    {
        if (group is < 0xB1 or > 0xB3) throw new ArgumentOutOfRangeException(nameof(group), "DIO45 group must be 0xB1..0xB3");
        var frame = new byte[25];
        frame[0] = 0xAA;
        frame[1] = 0x55;
        frame[2] = (byte)LxiCardType.DIO45;
        frame[3] = position;
        frame[4] = 0xA0;
        frame[5] = 0x01;
        frame[6] = 0x00;
        frame[7] = 0x19;
        frame[8] = group;
        frame[24] = ComputeChecksum(frame.AsSpan(0, 24));
        return frame;
    }

    /// <summary>构造 DIO45 数字输出设置帧（25 字节，group: 0xB1..0xB3，pinStates15 长度 15）。</summary>
    public static byte[] BuildDioWriteDoFrame(byte position, byte group, ReadOnlySpan<byte> pinStates15)
    {
        if (group is < 0xB1 or > 0xB3) throw new ArgumentOutOfRangeException(nameof(group), "DIO45 group must be 0xB1..0xB3");
        if (pinStates15.Length != 15) throw new ArgumentException("DIO45 group requires 15 pin states", nameof(pinStates15));
        var frame = new byte[25];
        frame[0] = 0xAA;
        frame[1] = 0x55;
        frame[2] = (byte)LxiCardType.DIO45;
        frame[3] = position;
        frame[4] = 0xA1;
        frame[5] = 0x01;
        frame[6] = 0x00;
        frame[7] = 0x19;
        frame[8] = group;
        for (var i = 0; i < 15; i++) frame[9 + i] = pinStates15[i] != 0 ? (byte)1 : (byte)0;
        frame[24] = ComputeChecksum(frame.AsSpan(0, 24));
        return frame;
    }

    /// <summary>构造 DIO45 数字输出状态回读帧（25 字节，0xA1 0x02）。</summary>
    public static byte[] BuildDioReadDoFrame(byte position, byte group)
    {
        if (group is < 0xB1 or > 0xB3) throw new ArgumentOutOfRangeException(nameof(group), "DIO45 group must be 0xB1..0xB3");
        var frame = new byte[25];
        frame[0] = 0xAA;
        frame[1] = 0x55;
        frame[2] = (byte)LxiCardType.DIO45;
        frame[3] = position;
        frame[4] = 0xA1;
        frame[5] = 0x02;
        frame[6] = 0x00;
        frame[7] = 0x19;
        frame[8] = group;
        frame[24] = ComputeChecksum(frame.AsSpan(0, 24));
        return frame;
    }

    /// <summary>构造 PWMI45 单通道 PWM 采集请求帧（18 字节，channel: 1..45）。</summary>
    public static byte[] BuildPwmiReadFrame(byte position, byte channel)
    {
        if (channel is < 1 or > 45) throw new ArgumentOutOfRangeException(nameof(channel), "PWMI45 channel must be 1..45");
        var frame = new byte[18];
        frame[0] = 0xAA;
        frame[1] = 0x55;
        frame[2] = (byte)LxiCardType.PWMI45;
        frame[3] = position;
        frame[4] = 0xA0;
        frame[5] = 0x01;
        frame[6] = 0x00;
        frame[7] = 0x12;
        frame[8] = channel;
        frame[17] = ComputeChecksum(frame.AsSpan(0, 17));
        return frame;
    }

    /// <summary>解析 PWMI45 18 字节应答帧，计算频率（Hz）与占空比（%）。</summary>
    public static PwmMeasurement ParsePwmiResponse(ReadOnlySpan<byte> response)
    {
        ValidateResponse(response, LxiCardType.PWMI45, expectedLength: 18);
        var ch = response[8];
        var highNs = BinaryPrimitives.ReadUInt32BigEndian(response.Slice(9, 4));
        var lowNs = BinaryPrimitives.ReadUInt32BigEndian(response.Slice(13, 4));
        var totalNs = (double)highNs + lowNs;
        var freqHz = totalNs > 0 ? 1_000_000_000.0 / totalNs : 0.0;
        var duty = totalNs > 0 ? 100.0 * highNs / totalNs : 0.0;
        return new PwmMeasurement(ch, highNs, lowNs, freqHz, duty);
    }

    /// <summary>构造 PWMO45 单通道 PWM 输出设置帧（22 字节，周期/高电平/相位单位为 ns 大端）。</summary>
    public static byte[] BuildPwmoWriteFrame(byte position, byte channel, double frequencyHz, double dutyPercent, double phaseDeg = 0, bool enable = true)
    {
        if (channel is < 1 or > 45) throw new ArgumentOutOfRangeException(nameof(channel), "PWMO45 channel must be 1..45");
        var periodNs = frequencyHz > 0 ? (uint)Math.Clamp(Math.Round(1_000_000_000.0 / frequencyHz), 0, uint.MaxValue) : 0u;
        var highNs = (uint)Math.Clamp(Math.Round(periodNs * Math.Clamp(dutyPercent, 0, 100) / 100.0), 0, periodNs);
        var phaseNs = (uint)Math.Clamp(Math.Round(periodNs * (phaseDeg % 360.0) / 360.0), 0, periodNs);

        var frame = new byte[22];
        frame[0] = 0xAA;
        frame[1] = 0x55;
        frame[2] = (byte)LxiCardType.PWMO45;
        frame[3] = position;
        frame[4] = 0xA0;
        frame[5] = enable ? (byte)0x01 : (byte)0x02;
        frame[6] = 0x00;
        frame[7] = 0x16;
        frame[8] = channel;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(9, 4), periodNs);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(13, 4), highNs);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(17, 4), phaseNs);
        frame[21] = ComputeChecksum(frame.AsSpan(0, 21));
        return frame;
    }

    /// <summary>构造 PWMO45 清除所有通道输出帧（10 字节，0xA1 0xCE）。</summary>
    public static byte[] BuildPwmoClearAllFrame(byte position)
    {
        var frame = new byte[10];
        frame[0] = 0xAA;
        frame[1] = 0x55;
        frame[2] = (byte)LxiCardType.PWMO45;
        frame[3] = position;
        frame[4] = 0xA1;
        frame[5] = 0xCE;
        frame[6] = 0x00;
        frame[7] = 0x0A;
        frame[8] = 0x00;
        frame[9] = ComputeChecksum(frame.AsSpan(0, 9));
        return frame;
    }

    /// <summary>构造 AI45 单通道电压读取帧（12 字节，channel: 1..45）。</summary>
    public static byte[] BuildAiReadSingleFrame(byte position, byte channel)
    {
        if (channel is < 1 or > 45) throw new ArgumentOutOfRangeException(nameof(channel), "AI45 channel must be 1..45");
        var frame = new byte[12];
        frame[0] = 0xAA;
        frame[1] = 0x55;
        frame[2] = (byte)LxiCardType.AI45;
        frame[3] = position;
        frame[4] = 0xA0;
        frame[5] = 0x01;
        frame[6] = 0x00;
        frame[7] = 0x0C;
        frame[8] = channel;
        frame[11] = ComputeChecksum(frame.AsSpan(0, 11));
        return frame;
    }

    /// <summary>解析 AI45 单通道应答帧（12 字节，mV 转 V）。</summary>
    public static double ParseAiSingleResponse(ReadOnlySpan<byte> response)
    {
        ValidateResponse(response, LxiCardType.AI45, expectedLength: 12);
        var mv = BinaryPrimitives.ReadInt16BigEndian(response.Slice(9, 2));
        return mv / 1000.0;
    }

    /// <summary>构造 AO15 单通道电压输出帧（12 字节，channel: 1..15，volts: 0..10V）。</summary>
    public static byte[] BuildAoWriteFrame(byte position, byte channel, double volts)
    {
        if (channel is < 1 or > 15) throw new ArgumentOutOfRangeException(nameof(channel), "AO15 channel must be 1..15");
        var mv = (short)Math.Clamp(Math.Round(volts * 1000.0), short.MinValue, short.MaxValue);
        var frame = new byte[12];
        frame[0] = 0xAA;
        frame[1] = 0x55;
        frame[2] = (byte)LxiCardType.AO15;
        frame[3] = position;
        frame[4] = 0xA0;
        frame[5] = 0x01;
        frame[6] = 0x00;
        frame[7] = 0x0C;
        frame[8] = channel;
        BinaryPrimitives.WriteInt16BigEndian(frame.AsSpan(9, 2), mv);
        frame[11] = ComputeChecksum(frame.AsSpan(0, 11));
        return frame;
    }

    /// <summary>板卡应答中的错误状态值。</summary>
    public const byte BoardErrorStatus = 0xEE;

    /// <summary>
    /// 是否为板卡错误应答（状态 0xEE）。本仓库里没有协议原文，原来两套实现一个看第 4 字节（命令类型位置）、
    /// 一个看第 5 字节（命令值位置），两边都按这里判断。已知命令的正常应答这两个字节都不会是 0xEE
    /// （命令类型 0xA0/0xA1/0xF0/0xF1，命令值 0x00/0x01/0x02/0xCE）。广播查询的应答不用这个判断。
    /// </summary>
    public static bool IsBoardErrorReply(ReadOnlySpan<byte> response) =>
        response.Length > 5 && (response[4] == BoardErrorStatus || response[5] == BoardErrorStatus);

    /// <summary>校验 LXI 应答帧（帧头 0x55 0xAA、板卡类型、槽位号、帧长、累加校验和与错误状态）。</summary>
    public static void ValidateResponse(ReadOnlySpan<byte> response, LxiCardType expectedCard, int expectedLength = 0, byte? expectedPosition = null)
    {
        if (response.Length < 10)
            throw new InvalidDataException($"LXI response too short ({response.Length} bytes)");
        if (response[0] != 0x55 || response[1] != 0xAA)
            throw new InvalidDataException($"Invalid LXI response header: 0x{response[0]:X2} 0x{response[1]:X2}");
        if (expectedCard != LxiCardType.Broadcast && response[2] != (byte)expectedCard)
            throw new InvalidDataException($"LXI card type mismatch: expected 0x{(byte)expectedCard:X2}, got 0x{response[2]:X2}");
        if (expectedPosition is byte pos && expectedCard != LxiCardType.Broadcast && response[3] != pos)
            throw new InvalidDataException($"LXI slot position mismatch: expected {pos}, got {response[3]}");
        var frameLen = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(6, 2));
        if (frameLen != response.Length)
            throw new InvalidDataException($"LXI frame length field {frameLen} does not match packet size {response.Length}");
        var expectedSum = ComputeChecksum(response[..^1]);
        if (response[^1] != expectedSum)
            throw new InvalidDataException($"LXI checksum mismatch: expected 0x{expectedSum:X2}, got 0x{response[^1]:X2}");
        // 错误应答的帧长可能与正常应答不同，先报板卡错误
        if (expectedCard != LxiCardType.Broadcast && IsBoardErrorReply(response))
            throw new InvalidOperationException($"LXI card 0x{response[2]:X2} at slot {response[3]} returned error status 0x{BoardErrorStatus:X2}");
        if (expectedLength > 0 && response.Length != expectedLength)
            throw new InvalidDataException($"LXI response length mismatch: expected {expectedLength}, got {response.Length}");
    }

    // ============================ 高层操作 API ============================

    /// <summary>切换 M32X4 矩阵卡通道（channel: 1..32, bus: 0=OFF, 1..4=BUS1..4）。</summary>
    public async Task SetMatrixChannelAsync(byte position, byte channel, byte bus, CancellationToken ct = default)
    {
        var req = BuildMatrixSwitchFrame(position, channel, bus);
        await TransceiveAsync(position, req, LxiCardType.M32X4, ct).ConfigureAwait(false);
        lock (_sync) _matrixBus[(position, channel)] = bus;
    }

    public byte GetMatrixChannelBus(byte position, byte channel)
    {
        lock (_sync) return _matrixBus.TryGetValue((position, channel), out var bus) ? bus : (byte)0;
    }

    /// <summary>控制 M32X4 总线串接 200Ω 电阻（busMask: 0x00=全关, 0x0F=全开）。</summary>
    public async Task SetMatrixBusResistorAsync(byte position, byte busMask, CancellationToken ct = default)
    {
        var req = BuildMatrixBusResistorFrame(position, busMask);
        await TransceiveAsync(position, req, LxiCardType.M32X4, ct).ConfigureAwait(false);
        lock (_sync) _matrixBusResistorMask[position] = (byte)(busMask & 0x0F);
    }

    /// <summary>切换负载卡（L2402 / L1606 / L0812 / L0430）通道。</summary>
    public async Task SetLoadChannelAsync(LxiCardType cardType, byte position, byte channel, LxiLoadMode mode, CancellationToken ct = default)
    {
        var req = BuildLoadSwitchFrame(cardType, position, channel, mode);
        await TransceiveAsync(position, req, cardType, ct).ConfigureAwait(false);
        lock (_sync) _loadStates[(cardType, position, channel)] = (byte)mode;
    }

    public LxiLoadMode GetLoadChannelMode(LxiCardType cardType, byte position, byte channel)
    {
        lock (_sync) return _loadStates.TryGetValue((cardType, position, channel), out var m) ? (LxiLoadMode)m : LxiLoadMode.LoadOff;
    }

    /// <summary>释放指定板卡上的全部继电器。</summary>
    public async Task ReleaseAllRelaysAsync(LxiCardType cardType, byte position, CancellationToken ct = default)
    {
        var req = BuildReleaseAllFrame(cardType, position);
        await TransceiveAsync(position, req, cardType, ct).ConfigureAwait(false);
        lock (_sync)
        {
            if (cardType == LxiCardType.M32X4)
            {
                foreach (var k in _matrixBus.Keys.Where(k => k.Pos == position).ToList())
                    _matrixBus.Remove(k);
            }
            else
            {
                foreach (var k in _loadStates.Keys.Where(k => k.Card == cardType && k.Pos == position).ToList())
                    _loadStates.Remove(k);
            }
        }
    }

    /// <summary>设置 DIO45 单路 DO 状态（pin: 1..45）；组写入串行合并并在收到成功应答后才更新缓存。</summary>
    public async Task SetDioOutputPinAsync(byte position, byte pin, bool high, CancellationToken ct = default)
    {
        if (pin is < 1 or > 45) throw new ArgumentOutOfRangeException(nameof(pin), "DIO45 pin must be 1..45");
        var groupIndex = (pin - 1) / 15;
        var pinInGroup = (pin - 1) % 15;
        var groupCode = (byte)(0xB1 + groupIndex);
        var states = new byte[15];

        await _dioWriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                for (var i = 0; i < 15; i++)
                {
                    var p = (byte)(groupIndex * 15 + i + 1);
                    states[i] = _doStates.TryGetValue((position, p), out var on) && on ? (byte)1 : (byte)0;
                }
                states[pinInGroup] = high ? (byte)1 : (byte)0;
            }
            var req = BuildDioWriteDoFrame(position, groupCode, states);
            await TransceiveAsync(position, req, LxiCardType.DIO45, ct).ConfigureAwait(false);
            lock (_sync) _doStates[(position, pin)] = high;
        }
        finally
        {
            _dioWriteLock.Release();
        }
    }

    public bool GetDioOutputPin(byte position, byte pin)
    {
        lock (_sync) return _doStates.TryGetValue((position, pin), out var on) && on;
    }

    /// <summary>读取 DIO45 一组（15 路）DI 状态。</summary>
    public async Task<bool[]> ReadDioInputGroupAsync(byte position, byte group, CancellationToken ct = default)
    {
        var req = BuildDioReadDiFrame(position, group);
        var resp = await TransceiveAsync(position, req, LxiCardType.DIO45, ct).ConfigureAwait(false);
        var result = new bool[15];
        for (var i = 0; i < 15; i++) result[i] = resp[9 + i] != 0;
        return result;
    }

    /// <summary>设置 PWMO45 通道 PWM 输出（同时在仿真模式下同步对应 PWMI45 通道输入供回读验证）。</summary>
    public async Task SetPwmOutputAsync(byte position, byte channel, double frequencyHz, double dutyPercent, bool enable = true, CancellationToken ct = default)
    {
        var req = BuildPwmoWriteFrame(position, channel, frequencyHz, dutyPercent, 0, enable);
        await TransceiveAsync(position, req, LxiCardType.PWMO45, ct).ConfigureAwait(false);
        lock (_sync)
        {
            _pwmoStates[(position, channel)] = (frequencyHz, dutyPercent, enable);
            var pwmiPos = CardPositions.GetValueOrDefault("PWMI45-1", (byte)4);
            _pwmiSimInputs[(pwmiPos, channel)] = enable ? (frequencyHz, dutyPercent) : (0, 0);
            _pwmiSimInputs[(position, channel)] = enable ? (frequencyHz, dutyPercent) : (0, 0);
        }
    }

    /// <summary>读取 PWMI45 单通道 PWM 频率与占空比。</summary>
    public async Task<PwmMeasurement> ReadPwmInputAsync(byte position, byte channel, CancellationToken ct = default)
    {
        var req = BuildPwmiReadFrame(position, channel);
        var resp = await TransceiveAsync(position, req, LxiCardType.PWMI45, ct).ConfigureAwait(false);
        return ParsePwmiResponse(resp);
    }

    /// <summary>读取 AI45 单通道电压（V）。</summary>
    public async Task<double> ReadAiVoltageAsync(byte position, byte channel, CancellationToken ct = default)
    {
        var req = BuildAiReadSingleFrame(position, channel);
        var resp = await TransceiveAsync(position, req, LxiCardType.AI45, ct).ConfigureAwait(false);
        return ParseAiSingleResponse(resp);
    }

    /// <summary>设置 AO15 单通道输出电压（V）。</summary>
    public async Task SetAoVoltageAsync(byte position, byte channel, double volts, CancellationToken ct = default)
    {
        var req = BuildAoWriteFrame(position, channel, volts);
        await TransceiveAsync(position, req, LxiCardType.AO15, ct).ConfigureAwait(false);
        lock (_sync) _aoVolts[(position, channel)] = volts;
    }

    /// <summary>
    /// 执行脚本中的逻辑继电器 / ADO / 矩阵切换命令（如 BT_T、BT_F、ActiveH_T、ActiveH_F、ETH0-T、ETH1-T、Current_N 等）。
    /// 实机模式下仅允许已明确导入的矩阵映射（Configure.ini + 5U.ini），缺失映射或工位越界时立即拒绝，不自动猜测板卡/通道。
    /// </summary>
    public async Task<string> ExecuteNamedSwitchAsync(string command, int slotIndex = 0, CancellationToken ct = default)
    {
        if (slotIndex is < 0 or >= 6)
            throw new ArgumentOutOfRangeException(nameof(slotIndex), $"Station slot index {slotIndex} must be between 0 and 5");

        var cmd = (command ?? "").Trim();
        if (cmd.Length == 0) throw new ArgumentException("RSU switch command is empty", nameof(command));

        var upper = cmd.ToUpperInvariant();
        var turnOn = !upper.EndsWith("_F", StringComparison.Ordinal) &&
                     !upper.EndsWith("-F", StringComparison.Ordinal) &&
                     !upper.EndsWith("OFF", StringComparison.Ordinal);

        var baseName = Regex.Replace(cmd, @"([_-][TF]|[_-]?(?:ON|OFF))$", "", RegexOptions.IgnoreCase).Trim();
        var slot = slotIndex + 1;

        // 1. 优先匹配已配置的 Configure.ini 矩阵点位（如 Current_N+、M1、A7_FL+ 等）
        if (MatrixMap.TryGetValue((slot, baseName), out var point))
        {
            if (!CardPositions.TryGetValue("M32X4-1", out var m32Pos))
            {
                if (!Simulated)
                    throw new InvalidOperationException($"RSU M32X4-1 card position is not configured for matrix signal '{baseName}' (slot {slot})");
                m32Pos = 2;
            }
            await SetMatrixChannelAsync(m32Pos, point.Channel, turnOn ? point.Bus : (byte)0, ct).ConfigureAwait(false);
            lock (_sync) _namedRelays[cmd] = turnOn;
            return $"RSU M32X4(slot={m32Pos}) CH{point.Channel} -> {(turnOn ? $"BUS{point.Bus}" : "OFF")} [{point}]";
        }

        // 2. 仿真模式下保留常用逻辑点位的闭环状态仿真；实机模式禁止未配置硬编码板卡/通道
        if (!Simulated)
            throw new InvalidOperationException($"No confirmed RSU/DIO mapping for switch command '{cmd}' on slot {slot}");

        var l24Pos = CardPositions.GetValueOrDefault("L2402-1", (byte)0);
        var dioPos = CardPositions.GetValueOrDefault("DIO45-1", (byte)3);

        if (upper.StartsWith("ACTIVEH", StringComparison.Ordinal))
        {
            var pin = (byte)(slotIndex * 2 + 1);
            await SetDioOutputPinAsync(dioPos, pin, turnOn, ct).ConfigureAwait(false);
            lock (_sync) _namedRelays["ActiveH"] = turnOn;
            return $"LXI DIO45(slot={dioPos}) DO{pin}(ActiveH) -> {(turnOn ? "HIGH" : "LOW")}";
        }
        if (upper.StartsWith("ACTIVEL", StringComparison.Ordinal))
        {
            var pin = (byte)(slotIndex * 2 + 2);
            await SetDioOutputPinAsync(dioPos, pin, turnOn, ct).ConfigureAwait(false);
            lock (_sync) _namedRelays["ActiveL"] = turnOn;
            return $"LXI DIO45(slot={dioPos}) DO{pin}(ActiveL) -> {(turnOn ? "HIGH" : "LOW")}";
        }
        if (upper.StartsWith("BT", StringComparison.Ordinal))
        {
            var ch = (byte)(slotIndex + 1);
            await SetLoadChannelAsync(LxiCardType.L2402, l24Pos, ch, turnOn ? LxiLoadMode.Load1OnPwrNo : LxiLoadMode.LoadOff, ct).ConfigureAwait(false);
            lock (_sync) _namedRelays["BT"] = turnOn;
            return $"RSU L2402(slot={l24Pos}) CH{ch}(BT) -> {(turnOn ? "ON" : "OFF")}";
        }
        if (upper.StartsWith("ETH0", StringComparison.Ordinal) || upper.StartsWith("ETH1", StringComparison.Ordinal))
        {
            var isEth1 = upper.StartsWith("ETH1", StringComparison.Ordinal);
            var ch = (byte)(isEth1 ? 14 : 13);
            await SetLoadChannelAsync(LxiCardType.L2402, l24Pos, ch, turnOn ? LxiLoadMode.Load1OnPwrNo : LxiLoadMode.LoadOff, ct).ConfigureAwait(false);
            lock (_sync) _namedRelays[isEth1 ? "ETH1" : "ETH0"] = turnOn;
            return $"RSU L2402(slot={l24Pos}) CH{ch}({(isEth1 ? "ETH1" : "ETH0")}) -> {(turnOn ? "ON" : "OFF")}";
        }

        // 仿真模式：脚本里的其余逻辑点位（RF-T、ICAN-T、AI1-T、Sleep-T 等）没有内置板卡映射，
        // 只记录逻辑继电器状态，便于离线演示整份工作簿；实机模式在上面已拒绝未配置的点位。
        lock (_sync) _namedRelays[baseName] = turnOn;
        return $"SIM named switch {baseName} (slot {slot}) -> {(turnOn ? "ON" : "OFF")}";
    }

    public IReadOnlyDictionary<string, bool> GetNamedRelayStates()
    {
        lock (_sync) return new Dictionary<string, bool>(_namedRelays, StringComparer.OrdinalIgnoreCase);
    }

    // ============================ 底层收发与仿真应答 ============================

    private void RecordTxFrame(byte[] request)
    {
        lock (_sync)
        {
            while (_txHistory.Count >= MaxTxHistory)
                _txHistory.Dequeue();
            _txHistory.Enqueue(request.ToArray());
        }
    }

    public async Task<byte[]> TransceiveAsync(byte position, byte[] request, LxiCardType expectedCard, CancellationToken ct = default)
    {
        if (Simulated)
        {
            RecordTxFrame(request);
            var simResp = BuildSimulatedResponse(request);
            ValidateResponse(simResp, expectedCard, request.Length);
            return simResp;
        }

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RecordTxFrame(request);
            using var udp = new UdpClient();
            if (position == 0xFF) udp.EnableBroadcast = true;
            if (OperatingSystem.IsWindows())
            {
                try { udp.Client.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } // SIO_UDP_CONNRESET = false
                catch { }
            }
            udp.Client.SendTimeout = TimeoutMs;
            udp.Client.ReceiveTimeout = TimeoutMs;
            var ip = position == 0xFF ? $"{SubnetPrefix}.255" : ResolveCardIp(position);
            var endpoint = new IPEndPoint(IPAddress.Parse(ip), Port);
            await udp.SendAsync(request, endpoint, ct).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeoutMs);
            while (true)
            {
                UdpReceiveResult received;
                try
                {
                    received = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"RSU UDP request to {endpoint} timed out after {TimeoutMs} ms");
                }
                if (position == 0xFF)
                {
                    if (received.RemoteEndPoint.Port != Port) continue;
                }
                else if (!received.RemoteEndPoint.Address.Equals(endpoint.Address) || received.RemoteEndPoint.Port != endpoint.Port)
                {
                    continue;
                }
                ValidateResponse(received.Buffer, expectedCard, expectedPosition: position == 0xFF ? null : position);
                return received.Buffer;
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private byte[] BuildSimulatedResponse(ReadOnlySpan<byte> request)
    {
        var resp = request.ToArray();
        resp[0] = 0x55;
        resp[1] = 0xAA;
        var card = (LxiCardType)request[2];
        var pos = request[3];

        if (card == LxiCardType.PWMI45 && resp.Length == 18)
        {
            var ch = request[8];
            double freq = 200.0, duty = 50.0;
            lock (_sync)
            {
                if (_pwmiSimInputs.TryGetValue((pos, ch), out var sim))
                    (freq, duty) = sim;
            }
            var periodNs = freq > 0 ? (uint)Math.Round(1_000_000_000.0 / freq) : 5_000_000u;
            var highNs = (uint)Math.Round(periodNs * (duty / 100.0));
            var lowNs = periodNs - highNs;
            BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(9, 4), highNs);
            BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(13, 4), lowNs);
        }
        else if (card == LxiCardType.AI45 && resp.Length == 12)
        {
            var ch = request[8];
            var volts = 5.0;
            lock (_sync)
            {
                if (_aiSimVolts.TryGetValue((pos, ch), out var v)) volts = v;
            }
            var mv = (short)Math.Clamp(Math.Round(volts * 1000.0), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16BigEndian(resp.AsSpan(9, 2), mv);
        }
        else if (card == LxiCardType.DIO45 && resp.Length == 25 && request[4] == 0xA0)
        {
            var groupIndex = Math.Clamp(request[8] - 0xB1, 0, 2);
            lock (_sync)
            {
                for (var i = 0; i < 15; i++)
                {
                    var pin = (byte)(groupIndex * 15 + i + 1);
                    var high = (_diStates.TryGetValue((pos, pin), out var d) && d) ||
                               (_doStates.TryGetValue((pos, pin), out var o) && o);
                    resp[9 + i] = high ? (byte)1 : (byte)0;
                }
            }
        }

        resp[^1] = ComputeChecksum(resp.AsSpan(0, resp.Length - 1));
        return resp;
    }

    // ============================ 默认 Configure.ini & 34922A.ini 映射加载 ============================

    private void LoadDefaultMappings()
    {
        // Configure.ini 默认点位（每 2 个工位共用一组 1C1..2C8 矩阵通道）
        (string Sig, byte Bus, byte BaseCh)[] signals =
        {
            ("Current_N+", 1, 1), ("Current_N-", 2, 1),
            ("Current_Q+", 1, 2), ("Current_Q-", 2, 2),
            ("Voltage_M-", 1, 3), ("M1", 2, 3),
            ("M2", 1, 4), ("A1_SW1+", 2, 4),
            ("A13_SW2+", 1, 5), ("A7_FL+", 2, 5),
            ("A12_FR+", 1, 6), ("A8_RL+", 2, 6),
            ("A2_RR+", 1, 7), ("A9_CENTER+", 2, 7),
            ("C5_AVAS+", 1, 8),
        };
        for (var slot = 1; slot <= 6; slot++)
        {
            var chOffset = (byte)(((slot - 1) / 2) * 8);
            foreach (var (sig, bus, baseCh) in signals)
            {
                var ch = (byte)(baseCh + chOffset);
                MatrixMap[(slot, sig)] = new RsuMatrixPoint(sig, slot, bus, ch);
            }
        }

        // 34922A.ini 默认 8 工位通道映射
        for (var dut = 1; dut <= 8; dut++)
        {
            DmmChannelMap[(dut, "Voltage")] = $"{1000 + dut}";
            DmmChannelMap[(dut, "Current_N")] = $"{1008 + dut}";
            DmmChannelMap[(dut, "Current_Q")] = $"{1016 + dut}";
            DmmChannelMap[(dut, "Current_N1")] = $"{1024 + dut}";
            DmmChannelMap[(dut, "Current_Q1")] = $"{1032 + dut}";
            DmmChannelMap[(dut, "Speed_PWM")] = "301";
            DmmChannelMap[(dut, "A2B")] = "1001,1911";
        }
    }

    /// <summary>按 5U.ini 格式导入板卡槽位映射（CardName = Position）。</summary>
    public void LoadCardPositionsFromIni(string path)
    {
        var parsed = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('[') || line.StartsWith(';') || line.StartsWith('#') || line.StartsWith('/')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            if (byte.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pos))
                parsed[key] = pos;
        }
        lock (_sync)
        {
            CardPositions.Clear();
            foreach (var kv in parsed) CardPositions[kv.Key] = kv.Value;
        }
    }

    /// <summary>按 Configure.ini 格式导入工位矩阵信号映射（Slot = N 与 Signal = BusCChannel）。</summary>
    public void LoadMatrixMapFromIni(string path)
    {
        var parsed = new Dictionary<(int Slot, string Signal), RsuMatrixPoint>();
        var currentSlot = 0;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#') || line.StartsWith('/')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            if (key.Equals("Slot", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot))
                    currentSlot = slot;
                continue;
            }
            if (currentSlot is < 1 or > 6) continue;
            var cIdx = val.IndexOf('C', StringComparison.OrdinalIgnoreCase);
            if (cIdx <= 0) continue;
            if (byte.TryParse(val[..cIdx], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bus) &&
                byte.TryParse(val[(cIdx + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ch))
            {
                if (bus is < 1 or > 4 || ch is < 1 or > 32)
                    throw new InvalidDataException($"Invalid RSU matrix point for slot {currentSlot}, '{key}': {val}");
                if (parsed.Keys.Any(k => k.Slot == currentSlot && k.Signal.Equals(key, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"Ambiguous RSU matrix mapping for slot {currentSlot}, '{key}'");
                parsed.Add((currentSlot, key), new RsuMatrixPoint(key, currentSlot, bus, ch));
            }
        }
        lock (_sync)
        {
            MatrixMap.Clear();
            foreach (var kv in parsed) MatrixMap[kv.Key] = kv.Value;
        }
    }

    /// <summary>按 34922A.ini 格式导入 DUT 采集通道映射（[DUTn] 下 Key = "ChannelSpec"）。</summary>
    public void LoadDmmChannelMapFromIni(string path)
    {
        var parsed = new Dictionary<(int Dut, string Key), string>();
        var currentDut = 0;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#') || line.StartsWith('/')) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var section = line[1..^1].Trim();
                currentDut = section.StartsWith("DUT", StringComparison.OrdinalIgnoreCase) &&
                             int.TryParse(section[3..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dut)
                    ? dut : 0;
                continue;
            }
            if (currentDut <= 0) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim().Trim('"');
            if (key.Length > 0 && val.Length > 0)
                parsed[(currentDut, key)] = val;
        }
        lock (_sync)
        {
            DmmChannelMap.Clear();
            foreach (var kv in parsed) DmmChannelMap[kv.Key] = kv.Value;
        }
    }

    /// <summary>按台架配置中的显式 INI 路径加载 RSU 映射（若未指定路径则保持空映射以阻断未确认发送）。</summary>
    public void ApplyBenchConfig(Bench.RsuBenchConfig cfg, string? benchFilePath = null)
    {
        SubnetPrefix = cfg.SubnetPrefix;
        Port = cfg.Port;
        TimeoutMs = cfg.TimeoutMs;

        lock (_sync)
        {
            CardPositions.Clear();
            MatrixMap.Clear();
            DmmChannelMap.Clear();
        }

        var cardIni = ResolveMapPath(cfg.CardMapIniPath, benchFilePath);
        var matrixIni = ResolveMapPath(cfg.MatrixIniPath, benchFilePath);
        var dmmIni = ResolveMapPath(cfg.DmmIniPath, benchFilePath);
        if (cardIni is not null) LoadCardPositionsFromIni(cardIni);
        if (matrixIni is not null) LoadMatrixMapFromIni(matrixIni);
        if (dmmIni is not null) LoadDmmChannelMapFromIni(dmmIni);
    }

    private static string? ResolveMapPath(string? configuredPath, string? benchFilePath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath)) return null;
        var path = configuredPath.Trim();
        if (!Path.IsPathRooted(path))
        {
            if (string.IsNullOrWhiteSpace(benchFilePath))
                throw new InvalidDataException($"Relative RSU map '{path}' requires a bench configuration path");
            path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(benchFilePath))!, path);
        }
        if (!File.Exists(path)) throw new FileNotFoundException("Configured RSU mapping was not found", path);
        return path;
    }

    public void Dispose()
    {
        _ioLock.Dispose();
        _dioWriteLock.Dispose();
    }
}

/// <summary>
/// LXI 高速模拟采集卡客户端（封装 <c>lxi_api.dll</c> 原生接口与仿真波形合成）。
/// 用于 <c>LXI_AI</c>、<c>A2B</c>、<c>SPK_MIC</c>、<c>SPK_AUDIO_*</c> 音频/模拟量测试步骤。
/// </summary>
public static class LxiAiNativeClient
{
    private const string LibName = FkNative.LxiAliasLib;

    static LxiAiNativeClient() => FkNative.EnsureResolverRegistered();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int LXIOpenLog(string logFile, int level, int maxSize, int maxFiles);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LXICloseLog();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int LXIConnect(string parameters);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LXIDisconnect(int instanceId);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LXIClearAll();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int LXIAIStartSampling(int instanceId, string parameters);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int LXIAIStopSampling(int instanceId, string? parameters);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LXIAIReadData(int instanceId, [Out] float[] dataBuffer, ref byte channelCount, ref uint sampleCount, int timeoutMs);

    public static bool IsNativeAvailable() =>
        FkNative.IsAvailable(LibName);

    /// <summary>计算采样序列的 RMS（有效值，Vrms）。</summary>
    public static double ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return 0;
        double sumSq = 0;
        foreach (var s in samples) sumSq += (double)s * s;
        return Math.Sqrt(sumSq / samples.Length);
    }

    /// <summary>生成指定目标有效值（Vrms）与频率（Hz）的标准正弦波采样序列。</summary>
    public static float[] GenerateSineWave(double targetRms, double frequencyHz = 1000.0, double sampleRateHz = 100_000.0, int sampleCount = 1000)
    {
        var amplitude = targetRms * Math.Sqrt(2.0);
        var data = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            data[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * frequencyHz * i / sampleRateHz));
        }
        return data;
    }

    public static float[][] AcquireChannels(Bench.LegacyLxiAiProfile profile) =>
        NativeWorkerProxy.IsSupported
            ? NativeWorkerProxy.Lxi.AcquireLxiChannels(profile)
            : AcquireChannelsDirect(profile);

    public static (double PeriodUs, double DutyPercent) AcquirePps(Bench.LegacyLxiAiProfile profile)
    {
        if (NativeWorkerProxy.IsSupported)
            return NativeWorkerProxy.Lxi.AcquireLxiPps(profile);
        var channels = AcquireChannelsDirect(profile);
        return AnalyzePps(channels.Length > 0 ? channels[0] : ReadOnlySpan<float>.Empty, profile.RateHz);
    }

    internal static float[][] AcquireChannelsDirect(Bench.LegacyLxiAiProfile profile)
    {
        EnsureAvailable();
        var connectParams = string.IsNullOrWhiteSpace(profile.LocalIp)
            ? $"--serverIp {profile.ServerIp}"
            : $"--serverIp {profile.ServerIp} --localIp {profile.LocalIp}";
        var id = LXIConnect(connectParams);
        if (id <= 0)
            throw new IOException($"LXIConnect('{connectParams}') failed ({id}).");
        try
        {
            var isHigh = profile.RateHz > 100_000;
            var isDiff = profile.Mode == 1;
            var rateMode = isHigh ? "high" : "low";
            var channelMode = isDiff ? "diff" : "single";
            var rateVal = isHigh
                ? Math.Clamp(profile.RateHz / 10_000, 1, 100)
                : Math.Clamp(profile.RateHz / 1_000, 1, 100);
            var rangeVal = !isHigh && isDiff ? Math.Max(3, Math.Clamp(profile.Range, 1, 3)) : Math.Clamp(profile.Range, 1, 3);
            var samplesPerPkt = isHigh ? 100 : 10;
            uint sampleCount = (uint)Math.Clamp(profile.Samples, 10, isHigh ? 2_000_000 : 100_000);
            var packets = Math.Max(1, (int)(sampleCount / samplesPerPkt) + 1);

            string startParams;
            if (isHigh && isDiff)
            {
                var (openCh, readCh) = BuildHighDiffChannels(profile.SampleChannels);
                startParams =
                    $"--rateMode high --channelMode diff --rate {rateVal} --packets {packets} --range {rangeVal} --timeout 200 --openChannels {openCh} --readChannels {readCh} --readMode single";
            }
            else
            {
                var readCh = isDiff ? MapSampleChannelsToDiff(profile.SampleChannels) : profile.SampleChannels;
                startParams =
                    $"--rateMode {rateMode} --channelMode {channelMode} --rate {rateVal} --packets {packets} --range {rangeVal} --timeout 200 --readChannels {readCh} --readMode single";
            }

            var rc = LXIAIStartSampling(id, startParams);
            if (rc != 0)
                throw new IOException($"LXIAIStartSampling('{startParams}') failed ({rc}).");

            byte chCount = (byte)Math.Clamp(profile.Aliases.Length, 1, 48);
            var buffer = new float[chCount * sampleCount];
            var timeoutMs = isHigh ? 10_000 : 5_000;
            rc = LXIAIReadData(id, buffer, ref chCount, ref sampleCount, timeoutMs);
            if (rc != 0)
                throw new IOException($"LXIAIReadData failed ({rc}).");
            if ((long)chCount * sampleCount > buffer.Length)
                throw new IOException($"LXIAIReadData returned {chCount} channels x {sampleCount} samples, exceeding buffer capacity {buffer.Length}.");

            var channels = new float[chCount][];
            for (var ch = 0; ch < chCount; ch++)
            {
                channels[ch] = new float[sampleCount];
                Array.Copy(buffer, ch * (int)sampleCount, channels[ch], 0, (int)sampleCount);
            }
            return channels;
        }
        finally
        {
            try { LXIAIStopSampling(id, "--timeout 100"); } catch { }
            try { LXIDisconnect(id); } catch { }
        }
    }

    internal static string MapSampleChannelsToDiff(string sampleChannels)
    {
        var spec = sampleChannels.Trim();
        if (spec.StartsWith("ai", StringComparison.OrdinalIgnoreCase))
            spec = spec[2..];
        var mapped = new List<string>();
        foreach (var token in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = token.IndexOf(':');
            if (colon > 0 &&
                int.TryParse(token[..colon], out var start) &&
                int.TryParse(token[(colon + 1)..], out var end))
            {
                var dStart = (start / 16) * 8 + (start % 8);
                var dEnd = (end / 16) * 8 + (end % 8);
                mapped.Add($"{dStart}:{dEnd}");
            }
            else if (int.TryParse(token, out var single))
            {
                var d = (single / 16) * 8 + (single % 8);
                mapped.Add(d.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                mapped.Add(token);
            }
        }
        return "ai" + string.Join(",", mapped);
    }

    internal static (string OpenChannels, string ReadChannels) BuildHighDiffChannels(string sampleChannels)
    {
        var spec = sampleChannels.Trim();
        if (spec.StartsWith("ai", StringComparison.OrdinalIgnoreCase))
            spec = spec[2..];
        var firstToken = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "0";
        var colon = firstToken.IndexOf(':');
        var ch = int.TryParse(colon > 0 ? firstToken[..colon] : firstToken, out var parsed) ? parsed : 0;
        var bank = Math.Clamp(ch / 16, 0, 2);
        var pos1 = ch + 1;
        var neg1 = pos1 + 8;
        int[] p = [1, 17, 33];
        int[] n = [9, 25, 41];
        p[bank] = pos1;
        n[bank] = neg1;
        return ($"{p[0]} {n[0]} {p[1]} {n[1]} {p[2]} {n[2]}", $"ai{bank}");
    }

    private static void EnsureAvailable() => FkNative.EnsureAvailable(LibName, "LXI_AI");

    public static double ComputeDc(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return 0;
        double sum = 0;
        foreach (var s in samples) sum += s;
        return sum / samples.Length;
    }

    public static (double PeriodUs, double DutyPercent) AnalyzePps(ReadOnlySpan<float> samples, double sampleRateHz)
    {
        if (samples.Length < 4 || sampleRateHz <= 0) return (0, 0);
        float min = samples[0], max = samples[0];
        foreach (var s in samples)
        {
            if (s < min) min = s;
            if (s > max) max = s;
        }
        var span = max - min;
        if (span < 0.2f) return (0, 0);

        var mid = min + span * 0.5f;
        var loThr = min + span * 0.3f;
        var hiThr = min + span * 0.7f;

        var rising = new List<double>();
        var falling = new List<double>();
        var state = samples[0] >= mid;
        for (var i = 1; i < samples.Length; i++)
        {
            var cur = samples[i];
            if (!state && cur >= hiThr)
            {
                state = true;
                var idx = i;
                while (idx > 0 && samples[idx - 1] >= mid) idx--;
                double edge = idx;
                if (idx > 0)
                {
                    var d = samples[idx] - samples[idx - 1];
                    if (Math.Abs(d) > 1e-6f)
                        edge = (idx - 1) + Math.Clamp((mid - samples[idx - 1]) / d, 0f, 1f);
                }
                rising.Add(edge);
            }
            else if (state && cur <= loThr)
            {
                state = false;
                var idx = i;
                while (idx > 0 && samples[idx - 1] < mid) idx--;
                double edge = idx;
                if (idx > 0)
                {
                    var d = samples[idx - 1] - samples[idx];
                    if (Math.Abs(d) > 1e-6f)
                        edge = (idx - 1) + Math.Clamp((samples[idx - 1] - mid) / d, 0f, 1f);
                }
                falling.Add(edge);
            }
        }

        List<double>? edges = rising.Count >= 2 ? rising : falling.Count >= 2 ? falling : null;
        if (edges is null)
        {
            var totalHigh = 0;
            foreach (var s in samples) if (s >= mid) totalHigh++;
            return (0, 100.0 * totalHigh / samples.Length);
        }

        var firstEdge = edges[0];
        var lastEdge = edges[^1];
        var avgSamplesPerPeriod = (lastEdge - firstEdge) / (edges.Count - 1);
        var periodUs = avgSamplesPerPeriod / sampleRateHz * 1_000_000.0;

        var startIdx = Math.Clamp((int)Math.Floor(firstEdge), 0, samples.Length - 1);
        var endIdx = Math.Clamp((int)Math.Ceiling(lastEdge), startIdx + 1, samples.Length);
        var highCount = 0;
        for (var i = startIdx; i < endIdx; i++)
        {
            if (samples[i] >= mid) highCount++;
        }
        var dutyPct = 100.0 * highCount / (endIdx - startIdx);
        return (periodUs, dutyPct);
    }

    public static (double FreqHz, double Rms, double SinadDb, double ThdPercent) AnalyzeAudio(ReadOnlySpan<float> samples, double sampleRateHz)
    {
        if (samples.Length < 32) return (0, 0, 0, 0);
        var mean = ComputeDc(samples);
        var n = 1;
        while (n * 2 <= samples.Length && n < 8192) n *= 2;
        var re = new double[n];
        var im = new double[n];
        double sumSq = 0;
        // 7-term Blackman-Harris window (matches NI LabVIEW SINAD Analyzer: -180 dB sidelobes,
        // enabling >120 dB SINAD on 24/32-bit digital A2B audio without coherent-sampling requirement).
        const double a0 = 0.27105140069342;
        const double a1 = 0.43329793923448;
        const double a2 = 0.21812299954311;
        const double a3 = 0.06592544638803;
        const double a4 = 0.01081174209837;
        const double a5 = 0.00077658482522;
        const double a6 = 0.00001388721735;
        var invN = 2.0 * Math.PI / n;
        for (var i = 0; i < n; i++)
        {
            var v = samples[i] - mean;
            sumSq += v * v;
            var x = invN * i;
            var w = a0
                    - a1 * Math.Cos(x)
                    + a2 * Math.Cos(2.0 * x)
                    - a3 * Math.Cos(3.0 * x)
                    + a4 * Math.Cos(4.0 * x)
                    - a5 * Math.Cos(5.0 * x)
                    + a6 * Math.Cos(6.0 * x);
            re[i] = v * w;
        }
        var rms = Math.Sqrt(sumSq / n);
        Fft(re, im);

        var half = n / 2;
        var magSq = new double[half];
        const int dcSkip = 7;
        var peakBin = dcSkip;
        for (var k = dcSkip; k < half; k++)
        {
            magSq[k] = re[k] * re[k] + im[k] * im[k];
            if (magSq[k] > magSq[peakBin]) peakBin = k;
        }
        double peakOffset = 0;
        if (peakBin > dcSkip && peakBin + 1 < half)
        {
            var a = Math.Log(Math.Max(1e-30, magSq[peakBin - 1]));
            var b = Math.Log(Math.Max(1e-30, magSq[peakBin]));
            var c = Math.Log(Math.Max(1e-30, magSq[peakBin + 1]));
            var denom = a - 2.0 * b + c;
            if (Math.Abs(denom) > 1e-12)
                peakOffset = Math.Clamp(0.5 * (a - c) / denom, -0.5, 0.5);
        }
        var freqHz = (peakBin + peakOffset) * sampleRateHz / n;

        double sigPow = 0, totalPow = 0, harmPow = 0;
        for (var k = dcSkip; k < half; k++)
        {
            totalPow += magSq[k];
            if (Math.Abs(k - peakBin) <= 7) sigPow += magSq[k];
        }
        for (var h = 2; h <= 5; h++)
        {
            var hk = (int)Math.Round((peakBin + peakOffset) * h);
            if (hk >= half) break;
            for (var d = -5; d <= 5; d++)
            {
                if (hk + d >= dcSkip && hk + d < half && Math.Abs(hk + d - peakBin) > 7)
                    harmPow += magSq[hk + d];
            }
        }
        var noiseDist = Math.Max(totalPow * 1e-14, totalPow - sigPow);
        var sinadDb = totalPow > 1e-30 ? 10.0 * Math.Log10(totalPow / noiseDist) : 0;
        var thdPct = sigPow > 1e-30 ? 100.0 * Math.Sqrt(harmPow / sigPow) : 0;
        return (freqHz, rms, sinadDb, thdPct);
    }

    private static void Fft(double[] re, double[] im)
    {
        var n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (var len = 2; len <= n; len <<= 1)
        {
            var ang = -2.0 * Math.PI / len;
            double wlenRe = Math.Cos(ang), wlenIm = Math.Sin(ang);
            for (var i = 0; i < n; i += len)
            {
                double wRe = 1, wIm = 0;
                for (var j = 0; j < len / 2; j++)
                {
                    var uRe = re[i + j];
                    var uIm = im[i + j];
                    var vRe = re[i + j + len / 2] * wRe - im[i + j + len / 2] * wIm;
                    var vIm = re[i + j + len / 2] * wIm + im[i + j + len / 2] * wRe;
                    re[i + j] = uRe + vRe;
                    im[i + j] = uIm + vIm;
                    re[i + j + len / 2] = uRe - vRe;
                    im[i + j + len / 2] = uIm - vIm;
                    var nextWRe = wRe * wlenRe - wIm * wlenIm;
                    wIm = wRe * wlenIm + wIm * wlenRe;
                    wRe = nextWRe;
                }
            }
        }
    }
}

/// <summary>
/// LVDS 图像采集与比对卡客户端（封装 <c>lvds_api.dll</c> 原生接口与仿真状态机）。
/// 支持 <c>LvdsOpen1/2</c>、<c>LvdsPlay1/2</c>、<c>LvdsSave</c>、<c>LvdsGet</c>、<c>LvdsStop1/2</c>、<c>LvdsClose1/2</c>、<c>Display</c>、<c>SavePicture</c>。
/// </summary>
public static class LvdsNativeClient
{
    private const string LibName = FkNative.LvdsAliasLib;

    static LvdsNativeClient() => FkNative.EnsureResolverRegistered();

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct LvdsImageStatus
    {
        public uint Channel;
        public uint StatusCode;
        public uint Width;
        public uint Height;
        public uint Fps;
        public uint TotalFrames;
        public uint ErrPixel;
        public uint InputPixel;
        public uint Threshold;
        public uint ErrorColumn;
        public uint ErrorLine;
        public uint StatisticsPixel;
        public uint StatisticsPixelCount;
        public uint IgnoredPixel;
        public uint CompareStartX;
        public uint CompareEndX;
        public uint CompareStartY;
        public uint CompareEndY;
        public uint PointX;
        public uint PointY;
        public uint PointPixel;
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int LvdsOpenLog(string logFile, int level, int maxSize, int maxFiles);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LvdsCloseLog();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int LvdsConnect(string parameters);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LvdsDisconnect(int instanceId);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LvdsIsConnected(int instanceId);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LvdsSetPatternMove(int instanceId, int enable);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LvdsSetStatisticsPixel(int instanceId, int channel, uint rgb);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LvdsSetIgnoredPixel(int instanceId, int channel, uint rgb);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LvdsSetCompareArea(int instanceId, int channel, uint startX, uint endX, uint startY, uint endY);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LvdsSetInputPoint(int instanceId, int channel, uint x, uint y);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int LvdsStartComparison(int instanceId, string parameters);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LvdsStopComparison(int instanceId);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LvdsStopChannelComparison(int instanceId, int channel);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LvdsGetChannelErrorRecordCount(int instanceId, int channel);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int LvdsCaptureImage(int instanceId, string parameters);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int LvdsGetImageCompareStatus(int instanceId, int channel, out LvdsImageStatus status);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetErrorPixelCountThresholdDelegate(int instanceId, int channel, uint threshold);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetPocVoltagesDelegate(int instanceId, [Out] ushort[] outVoltages, int count);

    private static readonly Lazy<IntPtr> CachedLvdsHandle = new(() =>
    {
        var path = FkNative.LibraryPath(LibName);
        return NativeLibrary.TryLoad(path, out var handle) ? handle : IntPtr.Zero;
    });

    private static readonly Lazy<SetErrorPixelCountThresholdDelegate?> CachedSetThreshold = new(() =>
        CachedLvdsHandle.Value != IntPtr.Zero &&
        NativeLibrary.TryGetExport(CachedLvdsHandle.Value, "LvdsSetErrorPixelCountThreshold", out var ptr)
            ? Marshal.GetDelegateForFunctionPointer<SetErrorPixelCountThresholdDelegate>(ptr)
            : null);

    private static readonly Lazy<GetPocVoltagesDelegate?> CachedGetPocVoltages = new(() =>
        CachedLvdsHandle.Value != IntPtr.Zero &&
        NativeLibrary.TryGetExport(CachedLvdsHandle.Value, "LvdsGetPocVoltages", out var ptr)
            ? Marshal.GetDelegateForFunctionPointer<GetPocVoltagesDelegate>(ptr)
            : null);

    public static bool TrySetErrorPixelCountThreshold(int instanceId, int channel, uint threshold, out int rc)
    {
        rc = 0;
        var fn = CachedSetThreshold.Value;
        if (fn is null) return false;
        rc = fn(instanceId, channel, threshold);
        return true;
    }

    public static bool TryGetPocVoltages(int instanceId, int count, out ushort[] voltages, out int rc)
    {
        voltages = new ushort[count];
        rc = 0;
        var fn = CachedGetPocVoltages.Value;
        if (fn is null) return false;
        rc = fn(instanceId, voltages, count);
        return true;
    }
}
