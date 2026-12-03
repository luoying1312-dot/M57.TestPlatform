using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using M57.Core.Comm.DoIp;
using M57.Core.Comm.Instruments;
using M57.Core.Comm.Uds;
using M57.Core.Models;

namespace M57.Core.Simulation;

/// <summary>仿真故障注入选项，用于演示与验证 FAIL 判定路径。</summary>
public sealed class FaultInjection
{
    /// <summary>注入超限的电源轨名称（为空则不注入）。</summary>
    public string? VoltageRail { get; set; }
    public bool OverTemperature { get; set; }
    /// <summary>注入一个非允许 DTC（例如 0x96E617 主电源过压）。</summary>
    public bool UnexpectedDtc { get; set; }
    /// <summary>在两次 Boot Counter 读取之间制造一次启动失败计数。</summary>
    public bool BootFailure { get; set; }
    public bool ActiveFault { get; set; }
}

/// <summary>
/// 仿真 ECU：按诊断调查表实现 0x10/0x11/0x14/0x19/0x22/0x27/0x31/0x3E 服务，
/// 让上位机在没有实物的情况下跑通 EE / DV-PV 流程。
/// </summary>
public sealed class SimulatedEcu
{
    private readonly Random _rng = new(57);
    private readonly object _sync = new();
    private byte _session = 0x01;
    private bool _unlocked;
    private uint _seed;
    private byte _seedLevel;
    private ulong _bootOkay = 128;
    private readonly uint[] _failCounters;
    private readonly List<(int Code, byte Status)> _dtcs = new();
    private DateTime _poweredAt = DateTime.MinValue;
    private bool _powered;
    private int _bootCounterReads;

    public ProductProfile Profile { get; }
    public FaultInjection Injection { get; } = new();
    public double SupplyVoltage { get; set; } = 14.0;
    public double BootDelaySeconds { get; set; } = 1.5;
    /// <summary>仿真 DUT 序号（多工位时每台不同），体现在 MIS 序列号里。</summary>
    public int UnitIndex { get; init; }
    public Dictionary<int, byte[]> ExtraDids { get; } = new();
    public event Action<bool>? PowerChanged;

    public const string SwVersion = "1.26.12";
    public const string BootloaderBcd = "0126120001";
    public const int CameraNotCalibratedDtc = 0x922E54;
    /// <summary>仅用于仿真的公开测试向量，不代表任何实机密钥。</summary>
    public static readonly uint[] SimulationLevel3TestKey = { 0x00112233U, 0x44556677U, 0x8899AABBU, 0xCCDDEEFFU };

    public SimulatedEcu(ProductProfile profile)
    {
        Profile = profile;
        _failCounters = new uint[Math.Max(0, profile.BootCounters.Count - 1)];
        SetPower(true, bootImmediately: true);
    }

    public bool Powered => _powered;
    public bool IsBooted => _powered && (DateTime.UtcNow - _poweredAt).TotalSeconds >= BootDelaySeconds;

    public void SetPower(bool on, bool bootImmediately = false)
    {
        lock (_sync)
        {
            if (on == _powered) return;
            _powered = on;
            if (on)
            {
                _poweredAt = bootImmediately ? DateTime.UtcNow.AddSeconds(-BootDelaySeconds - 1) : DateTime.UtcNow;
                _session = 0x01;
                _unlocked = false;
                _bootOkay++;
                _bootCounterReads = 0;
                ResetDtcs();
            }
        }
        PowerChanged?.Invoke(on);
    }

    private void ResetDtcs()
    {
        _dtcs.Clear();
        _dtcs.Add((CameraNotCalibratedDtc, 0x09));           // 允许的 DTC：摄像头未标定
        if (Injection.UnexpectedDtc) _dtcs.Add((0x96E617, 0x09));
    }

    private double Noise(double amplitude) => (_rng.NextDouble() * 2 - 1) * amplitude;

    private static byte[] Negative(byte sid, byte nrc) => new byte[] { 0x7F, sid, nrc };

    private static byte[] AsciiPadded(string text, int length)
    {
        var buf = new byte[length];
        Encoding.ASCII.GetBytes(text.AsSpan(0, Math.Min(text.Length, length)), buf);
        return buf;
    }

    /// <summary>处理一条 UDS 请求，返回响应；返回 null 表示不响应（抑制肯定响应）。</summary>
    public byte[]? Handle(byte[] req)
    {
        lock (_sync)
        {
            if (req.Length == 0) return null;
            var sid = req[0];
            try
            {
                return sid switch
                {
                    0x10 => SessionControl(req),
                    0x11 => req.Length == 2 ? new byte[] { 0x51, req[1] } : Negative(sid, 0x13),
                    0x14 => ClearDtc(req),
                    0x19 => ReadDtc(req),
                    0x22 => ReadDid(req),
                    0x27 => SecurityAccess(req),
                    0x31 => Routine(req),
                    0x3E => req.Length == 2 ? ((req[1] & 0x80) != 0 ? null : new byte[] { 0x7E, 0x00 }) : Negative(sid, 0x13),
                    _ => Negative(sid, 0x11),
                };
            }
            catch (IndexOutOfRangeException) { return Negative(sid, 0x13); }
        }
    }

    private byte[]? SessionControl(byte[] req)
    {
        if (req.Length != 2) return Negative(0x10, 0x13);
        var type = (byte)(req[1] & 0x7F);
        if (type is not (0x01 or 0x02 or 0x03)) return Negative(0x10, 0x12);
        _session = type;
        _unlocked = false;
        return (req[1] & 0x80) != 0 ? null : new byte[] { 0x50, type, 0x00, 0x32, 0x01, 0xF4 };
    }

    private byte[] SecurityAccess(byte[] req)
    {
        if (req.Length < 2) return Negative(0x27, 0x13);
        var sub = req[1];
        var okSession = sub is 0x01 or 0x02 ? _session == 0x03 : _session == 0x02;
        if (sub is not (0x01 or 0x02 or 0x11 or 0x12)) return Negative(0x27, 0x12);
        if (!okSession) return Negative(0x27, 0x7F);
        if ((sub & 1) == 1)
        {
            _seedLevel = sub;
            _seed = _unlocked ? 0 : (uint)_rng.Next(1, int.MaxValue);
            var resp = new byte[6];
            resp[0] = 0x67;
            resp[1] = sub;
            BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(2), _seed);
            return resp;
        }
        if (_seedLevel != sub - 1) return Negative(0x27, 0x24);
        if (req.Length != 6) return Negative(0x27, 0x13);
        var key = BinaryPrimitives.ReadUInt32BigEndian(req.AsSpan(2));
        var expected = sub == 0x02 ? SeedKey.Level1(_seed) : SeedKey.Level3(_seed, SimulationLevel3TestKey);
        _seedLevel = 0;
        if (key != expected) return Negative(0x27, 0x35);
        _unlocked = true;
        return new byte[] { 0x67, sub };
    }

    private byte[] ClearDtc(byte[] req)
    {
        if (req.Length != 4) return Negative(0x14, 0x13);
        if (req[1] != 0xFF || req[2] != 0xFF || req[3] != 0xFF) return Negative(0x14, 0x31);
        ResetDtcs();    // 清除后仍然存在的故障会立即重新置位
        return new byte[] { 0x54 };
    }

    private byte[] ReadDtc(byte[] req)
    {
        if (req.Length < 2) return Negative(0x19, 0x13);
        if (req[1] != 0x02) return Negative(0x19, 0x12);
        if (req.Length != 3) return Negative(0x19, 0x13);
        var mask = req[2];
        var list = _dtcs.Where(d => (d.Status & mask) != 0).ToList();
        var resp = new byte[3 + list.Count * 4];
        resp[0] = 0x59;
        resp[1] = 0x02;
        resp[2] = 0x09;     // DTCStatusAvailabilityMask：bit0 + bit3
        for (var i = 0; i < list.Count; i++)
        {
            resp[3 + i * 4] = (byte)(list[i].Code >> 16);
            resp[4 + i * 4] = (byte)(list[i].Code >> 8);
            resp[5 + i * 4] = (byte)list[i].Code;
            resp[6 + i * 4] = list[i].Status;
        }
        return resp;
    }

    private byte[] Routine(byte[] req)
    {
        if (req.Length < 4) return Negative(0x31, 0x13);
        if (_session != 0x03) return Negative(0x31, 0x7F);
        if (!_unlocked) return Negative(0x31, 0x33);
        var sub = req[1];
        var rid = (req[2] << 8) | req[3];
        var head = new byte[] { 0x71, sub, req[2], req[3], 0x10 };
        switch (rid)
        {
            case 0x0A10 or 0x0A42 when sub == 0x01:
                return head;
            case 0x0A10 or 0x0A42 when sub == 0x03:
            {
                var size = rid == 0x0A10 ? 4 : 24;
                if (!Injection.ActiveFault) return head.Append((byte)0x02).ToArray();
                var record = new byte[size];
                record[0] = 0x00; record[1] = 0x01; record[2] = 0x96; record[3] = 0xE6;
                return head.Append((byte)0x01).Concat(record).ToArray();
            }
            case 0x0A18 when sub == 0x01:
                Array.Clear(_failCounters);
                return head;
            default:
                return Negative(0x31, 0x31);
        }
    }

    private byte[] ReadDid(byte[] req)
    {
        if (req.Length != 3) return Negative(0x22, 0x13);
        var did = (req[1] << 8) | req[2];
        var data = DidData(did);
        if (data is null) return Negative(0x22, 0x31);
        var resp = new byte[3 + data.Length];
        resp[0] = 0x62;
        resp[1] = req[1];
        resp[2] = req[2];
        data.CopyTo(resp, 3);
        return resp;
    }

    private byte[]? DidData(int did)
    {
        if (ExtraDids.TryGetValue(did, out var extra)) return extra;
        if (did == Profile.VoltageDid) return Voltages();
        if (did == Profile.TemperatureDid) return Temperatures();
        if (did == Profile.BootCounterDid) return BootCounters();
        switch (did)
        {
            case 0xF180: return Convert.FromHexString(BootloaderBcd).Concat(Encoding.ASCII.GetBytes("PBL")).ToArray();
            case 0xF186: return new[] { _session };
            case 0xF189 or 0xF195 or 0xF1F0: return AsciiPadded(SwVersion, 10);
            case 0xF150 or 0xF193: return AsciiPadded("B2.01.00", 10);
            case 0xF187: return AsciiPadded("8021020-TA01", 19);
            case 0xF18A: return AsciiPadded("6ADC", 6);
            case 0xF18B: return new byte[] { 0x20, 0x26, 0x10, 0x31 };
            case 0xF190: return new byte[17];
            case 0xF191 or 0x0330: return AsciiPadded("PCBA0057001", 11);
            case 0x0331: return AsciiPadded("TOPA0057001", 11);
            case 0xF197: return AsciiPadded("LP-FSC0F0-BA", 16);
            case 0x0322:
            {
                var buf = new byte[12];
                ushort[] versions = { 2612, 2612, 2612, 2612, 1100, 280 };
                for (var i = 0; i < versions.Length; i++) BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(i * 2), versions[i]);
                return buf;
            }
            case 0x0337: return AsciiPadded("PNL570001" + $"SN57{123 + UnitIndex:D5}", 20);
            case 0x0325: return new byte[] { 0x02, 0x03 };
            case 0x0372: return new byte[] { 0x01 };
            case 0x0328: return new byte[] { 0x00 };
            case 0x0326:
            {
                var buf = new byte[20];
                for (var i = 0; i < 5; i++)
                {
                    var avg = (byte)(i == 4 ? 35 + _rng.Next(20) : 20 + _rng.Next(30));
                    buf[i * 4] = avg;
                    buf[i * 4 + 1] = (byte)Math.Max(0, avg - 15);
                    buf[i * 4 + 2] = (byte)Math.Min(100, avg + 25);
                }
                return buf;
            }
            case 0x0327:
            {
                var buf = new byte[8];
                for (var i = 0; i < 2; i++)
                {
                    var avg = (byte)(10 + _rng.Next(15));
                    buf[i * 4] = avg;
                    buf[i * 4 + 1] = (byte)(avg + _rng.Next(5));
                    buf[i * 4 + 2] = (byte)(avg + 20);
                    buf[i * 4 + 3] = (byte)Math.Max(0, avg - 8);
                }
                return buf;
            }
            default: return null;
        }
    }

    private byte[] Voltages()
    {
        var size = Profile.Voltages.Count == 0 ? 0 : Profile.Voltages.Max(r => r.Offset) + 4;
        var buf = new byte[size];
        foreach (var rail in Profile.Voltages)
        {
            double value = rail.Name.StartsWith("Battery", StringComparison.OrdinalIgnoreCase)
                ? SupplyVoltage + Noise(0.03)
                : rail.Nominal * (1 + Noise(0.004));
            if (rail.Name == Injection.VoltageRail) value = rail.Nominal * 1.15;
            Write(buf.AsSpan(rail.Offset), (float)value);
        }
        return buf;
    }

    private byte[] Temperatures()
    {
        var size = Profile.Temperatures.Count == 0 ? 0 : Profile.Temperatures.Max(t => t.Offset) + 4;
        var buf = new byte[size];
        var phase = DateTime.UtcNow.TimeOfDay.TotalSeconds / 40.0;
        double[] baseline = { 56, 52, 41, 45 };
        for (var i = 0; i < Profile.Temperatures.Count; i++)
        {
            var value = baseline[i % baseline.Length] + 3 * Math.Sin(phase + i) + Noise(0.3);
            if (Injection.OverTemperature && i == 0) value = 126.5;
            Write(buf.AsSpan(Profile.Temperatures[i].Offset), (float)value);
        }
        return buf;
    }

    private void Write(Span<byte> target, float value)
    {
        if (Profile.Diag.FloatBigEndian) BinaryPrimitives.WriteSingleBigEndian(target, value);
        else BinaryPrimitives.WriteSingleLittleEndian(target, value);
    }

    private byte[] BootCounters()
    {
        _bootCounterReads++;
        if (Injection.BootFailure && _bootCounterReads == 2 && _failCounters.Length > 0)
            _failCounters[^1]++;    // 模拟流程中途发生一次 kernel 初始化失败
        var buf = new byte[8 + 4 * _failCounters.Length];
        BinaryPrimitives.WriteUInt64BigEndian(buf, _bootOkay);
        for (var i = 0; i < _failCounters.Length; i++)
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8 + i * 4), _failCounters[i]);
        return buf;
    }
}

/// <summary>仿真 DoIP 节点：监听本机回环端口，实现路由激活与诊断报文应答。</summary>
public sealed class DoIpEcuServer : IAsyncDisposable
{
    private readonly SimulatedEcu _ecu;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<TcpClient> _clients = new();

    public int Port { get; }
    public ushort EcuAddress { get; set; } = 0x0756;
    public int ResponseDelayMs { get; set; } = 3;

    public DoIpEcuServer(SimulatedEcu ecu, int port = 0)
    {
        _ecu = ecu;
        EcuAddress = (ushort)ecu.Profile.Diag.EcuAddress;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ecu.PowerChanged += on => { if (!on) DropClients(); };
        _ = Task.Run(AcceptLoopAsync);
    }

    private void DropClients()
    {
        lock (_clients)
        {
            foreach (var c in _clients) { try { c.Dispose(); } catch { /* ignore */ } }
            _clients.Clear();
        }
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                if (!_ecu.IsBooted) { client.Dispose(); continue; }     // 未启动完成：拒绝连接
                client.NoDelay = true;
                lock (_clients) _clients.Add(client);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            ushort tester = 0;
            while (!_cts.IsCancellationRequested)
            {
                var (type, data) = await DoIpFrame.ReadAsync(stream, _cts.Token).ConfigureAwait(false);
                var version = (byte)_ecu.Profile.Diag.DoIpVersion;
                if (type == DoIpPayloadType.RoutingActivationRequest && data.Length >= 7)
                {
                    tester = BinaryPrimitives.ReadUInt16BigEndian(data);
                    var resp = new byte[9];
                    BinaryPrimitives.WriteUInt16BigEndian(resp, tester);
                    BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2), EcuAddress);
                    resp[4] = 0x10;     // Routing successfully activated
                    await stream.WriteAsync(DoIpFrame.Build(version, DoIpPayloadType.RoutingActivationResponse, resp)).ConfigureAwait(false);
                }
                else if (type == DoIpPayloadType.DiagnosticMessage && data.Length > 4)
                {
                    var source = BinaryPrimitives.ReadUInt16BigEndian(data);
                    var target = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2));
                    var header = new byte[5];
                    BinaryPrimitives.WriteUInt16BigEndian(header, EcuAddress);
                    BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), source);
                    if (target != EcuAddress && target != (ushort)_ecu.Profile.Diag.FunctionalAddress)
                    {
                        header[4] = 0x03;   // Unknown target address
                        await stream.WriteAsync(DoIpFrame.Build(version, DoIpPayloadType.DiagnosticNack, header)).ConfigureAwait(false);
                        continue;
                    }
                    await stream.WriteAsync(DoIpFrame.Build(version, DoIpPayloadType.DiagnosticAck, header)).ConfigureAwait(false);
                    var uds = _ecu.Handle(data.AsSpan(4).ToArray());
                    if (uds is null) continue;
                    if (ResponseDelayMs > 0) await Task.Delay(ResponseDelayMs).ConfigureAwait(false);
                    var payload = new byte[4 + uds.Length];
                    header.AsSpan(0, 4).CopyTo(payload);
                    uds.CopyTo(payload, 4);
                    await stream.WriteAsync(DoIpFrame.Build(version, DoIpPayloadType.DiagnosticMessage, payload)).ConfigureAwait(false);
                }
            }
        }
        catch { /* 客户端断开 */ }
        finally
        {
            lock (_clients) _clients.Remove(client);
            client.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        DropClients();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// 多工位共享的仿真电源 + 电流表：一台电源同时给多台仿真 DUT 供电，
/// 电压 / 开关对全部在位 DUT 同时生效，电流表读到的是总电流。
/// </summary>
public sealed class SharedSimulatedBench : IPowerSupply, ICurrentMeter
{
    private readonly Random _rng = new(11);
    private List<SimulatedEcu> _units = new();
    private double _voltage = 14.0;
    private bool _on = true;

    /// <summary>设置当前接在电源上的 DUT（即已启用的工位）。</summary>
    public void SetUnits(IEnumerable<SimulatedEcu> units)
    {
        _units = units.ToList();
        foreach (var u in _units) { u.SupplyVoltage = _voltage; u.SetPower(_on); }
    }

    public Task SetVoltageAsync(double volts, CancellationToken ct = default)
    {
        _voltage = volts;
        foreach (var u in _units) u.SupplyVoltage = volts;
        return Task.CompletedTask;
    }

    public Task SetOutputAsync(bool on, CancellationToken ct = default)
    {
        _on = on;
        foreach (var u in _units) u.SetPower(on);
        return Task.CompletedTask;
    }

    public Task<double> MeasureCurrentmAAsync(CancellationToken ct = default)
    {
        var total = _units.Sum(u => SimulatedBench.EstimateUnitCurrentmA(u, _rng));
        return Task.FromResult(total);
    }

    public async Task<double?> MeasureOutputCurrentAmpsAsync(CancellationToken ct = default) =>
        await MeasureCurrentmAAsync(ct).ConfigureAwait(false) / 1000.0;

    public Task<double?> MeasureOutputVoltageAsync(CancellationToken ct = default) =>
        Task.FromResult<double?>(_on ? _voltage : 0.0);
}

/// <summary>仿真电源 + 电流表：电源开关联动仿真 ECU 的上下电，电流按约 3.9 W 恒功率估算。</summary>
public sealed class SimulatedBench : IPowerSupply, ICurrentMeter
{
    private readonly SimulatedEcu _ecu;
    private readonly Random _rng = new(7);

    public SimulatedBench(SimulatedEcu ecu) => _ecu = ecu;

    internal static double EstimateUnitCurrentmA(SimulatedEcu unit, Random rng)
    {
        if (!unit.Powered || unit.SupplyVoltage <= 0.1) return 0.0;
        return Math.Max(0.0, 3900.0 / unit.SupplyVoltage + (rng.NextDouble() * 2 - 1) * 3);
    }

    public Task SetVoltageAsync(double volts, CancellationToken ct = default)
    {
        _ecu.SupplyVoltage = volts;
        return Task.CompletedTask;
    }

    public Task SetOutputAsync(bool on, CancellationToken ct = default)
    {
        _ecu.SetPower(on);
        return Task.CompletedTask;
    }

    public Task<double> MeasureCurrentmAAsync(CancellationToken ct = default) =>
        Task.FromResult(EstimateUnitCurrentmA(_ecu, _rng));

    public async Task<double?> MeasureOutputCurrentAmpsAsync(CancellationToken ct = default) =>
        await MeasureCurrentmAAsync(ct).ConfigureAwait(false) / 1000.0;

    public Task<double?> MeasureOutputVoltageAsync(CancellationToken ct = default) =>
        Task.FromResult<double?>(_ecu.Powered ? _ecu.SupplyVoltage : 0.0);
}
