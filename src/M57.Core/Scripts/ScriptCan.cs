using System.Globalization;
using System.Text.RegularExpressions;
using M57.Core.Comm.Can;
using M57.Core.Comm.Fengke;

namespace M57.Core.Scripts;

/// <summary>指令字典里的 CAN 报文，写法沿用样板表格：“ID:DATA”，如 “0x638:E1 55 00 00”。ID 和数据都是十六进制。</summary>
public readonly record struct CanMessage(uint Id, bool Extended, byte[] Data)
{
    /// <summary>带冒号的是 CAN 报文，不带的是 UDS 请求。</summary>
    public static bool LooksLike(string text) => text.Contains(':');

    public static uint ParseId(string text)
    {
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (s.Length == 0 || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) || id > 0x1FFFFFFF)
            throw new FormatException($"CAN ID must be hex, such as 0x638. Found '{text.Trim()}'.");
        return id;
    }

    public static CanMessage Parse(string text)
    {
        var colon = text.IndexOf(':');
        if (colon < 0) throw new FormatException($"CAN frames must use ID:DATA, such as 0x638:E1 55 00. Found '{text.Trim()}'.");
        var id = ParseId(text[..colon]);
        var dataText = text[(colon + 1)..].Trim();
        var data = dataText.Length == 0 ? Array.Empty<byte>() : ScriptFormat.ParseHex(dataText);
        if (data.Length > 64) throw new FormatException($"CAN payloads are limited to 64 bytes. Received {data.Length} bytes.");
        return new CanMessage(id, id > 0x7FF, data);
    }

    public override string ToString() => Data.Length == 0 ? $"0x{Id:X}:" : $"0x{Id:X}:{ScriptFormat.Hex(Data)}";
}

/// <summary>带通配符的字节模板，如 “71 03 03 32 01 FD 01 XX”：XX（或 ??）处的字节不比较。按前缀匹配。</summary>
public sealed class BytePattern
{
    private readonly byte?[] _bytes;

    private BytePattern(byte?[] bytes) => _bytes = bytes;

    public int Length => _bytes.Length;

    public static BytePattern Parse(string text)
    {
        var list = new List<byte?>();
        foreach (var raw in text.Split(new[] { ' ', ',', ';', '\t', '-' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..] : raw;
            if (token.Length == 0 || token.Length % 2 != 0) throw new FormatException($"Invalid hex byte string: '{text.Trim()}'");
            for (var i = 0; i < token.Length; i += 2)
            {
                var pair = token.Substring(i, 2);
                if (pair.Equals("XX", StringComparison.OrdinalIgnoreCase) || pair == "??") list.Add(null);
                else if (byte.TryParse(pair, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b)) list.Add(b);
                else throw new FormatException($"Invalid hex byte string: '{text.Trim()}'. Use XX for wildcard bytes.");
            }
        }
        return new BytePattern(list.ToArray());
    }

    public bool Matches(ReadOnlySpan<byte> data)
    {
        if (data.Length < _bytes.Length) return false;
        for (var i = 0; i < _bytes.Length; i++)
            if (_bytes[i] is { } b && data[i] != b) return false;
        return true;
    }

    /// <summary>把通配符填成 0x00 并补到指定长度，仿真模式下用来生成回显报文。</summary>
    public byte[] Fill(int minLength)
    {
        var data = new byte[Math.Max(minLength, _bytes.Length)];
        for (var i = 0; i < _bytes.Length; i++) data[i] = _bytes[i] ?? 0;
        return data;
    }

    public override string ToString() => string.Join(" ", _bytes.Select(b => b?.ToString("X2") ?? "XX"));
}

/// <summary>CAN 步骤期望的响应：“ID” 或 “ID:DATA”（DATA 可带 XX 通配符）。</summary>
public sealed record CanRespond(uint Id, BytePattern Pattern)
{
    public static CanRespond Parse(string text)
    {
        var colon = text.IndexOf(':');
        var id = CanMessage.ParseId(colon < 0 ? text : text[..colon]);
        return new CanRespond(id, BytePattern.Parse(colon < 0 ? "" : text[(colon + 1)..]));
    }

    internal static CanRespond ForForwardedDiagnostic(CanMessage message)
    {
        // The forwarded diagnostics use ISO-TP single frames. The gateway can replace the bytes after the declared payload.
        var data = message.Data;
        if (data.Length < 2 || data[0] is < 1 or > 7 || data[0] >= data.Length)
            throw new FormatException("Forwarded CAN diagnostics need an ISO-TP single-frame request with a valid payload length.");
        return new CanRespond(message.Id, BytePattern.Parse(ScriptFormat.Hex(data.AsSpan(0, data[0] + 1))));
    }

    public bool Matches(CanFrame frame) => frame.Id == Id && Pattern.Matches(frame.Data);

    public override string ToString() => Pattern.Length == 0 ? $"0x{Id:X}" : $"0x{Id:X}:{Pattern}";
}

public enum CanFrameKind { Can, CanFd, CanFdBrs }

public enum StepFamily { Uds, Can, CanCycleOff }

/// <summary>
/// 分组表 Type 列的解析结果。写法沿用样板表格：
/// UDS / UDS2 / UDS_Judge_F；CAN1 / CANFD1 / CANFDB1（经典 CAN / CAN FD / CAN FD 加速）+ 可选的 _Cyc1~_Cyc5（周期发送）
/// 和 _Judge_F / _Judge_S（按判定表解析响应）；CAN_CycOff / CAN_CycOff1（停止周期报文）。样板里的 Jugde 拼法同样接受。
/// </summary>
public sealed partial record ScriptStepType(StepFamily Family, int Channel, CanFrameKind Kind, int Cycle, char Judge)
{
    public const int MaxChannel = 8;
    public const int MaxCycle = 5;

    /// <summary>UDS 类型里的节点号（UDS2 → 2，UDS → 0）。原有台架工作簿按它选择 DoCAN 节点。</summary>
    public int Node { get; init; }

    // 节点号是附加信息：M57 的脚本里 UDS 与 UDS2 是同一种步骤，相等比较不把它算进去
    public bool Equals(ScriptStepType? other) =>
        other is not null && Family == other.Family && Channel == other.Channel && Kind == other.Kind && Cycle == other.Cycle && Judge == other.Judge;

    public override int GetHashCode() => HashCode.Combine(Family, Channel, Kind, Cycle, Judge);

    [GeneratedRegex(@"^UDS(\d)?(?:_Ju(?:dg|gd)e_([FS]))?$", RegexOptions.IgnoreCase)]
    private static partial Regex UdsRegex();

    [GeneratedRegex(@"^CAN(FDB|FD)?(\d)?(?:_Cyc(\d))?(?:_Ju(?:dg|gd)e_([FS]))?$", RegexOptions.IgnoreCase)]
    private static partial Regex CanRegex();

    [GeneratedRegex(@"^CAN_CycOff(\d)?$", RegexOptions.IgnoreCase)]
    private static partial Regex CycOffRegex();

    public static bool TryParse(string type, out ScriptStepType result)
    {
        result = new ScriptStepType(StepFamily.Uds, 0, CanFrameKind.Can, 0, '\0');
        type = type.Trim();
        static char JudgeOf(Group g) => g.Success ? char.ToUpperInvariant(g.Value[0]) : '\0';

        var off = CycOffRegex().Match(type);
        if (off.Success)
        {
            var channel = off.Groups[1].Success ? off.Groups[1].Value[0] - '0' : 0;      // 0 = 全部通道
            if (channel > MaxChannel) return false;
            result = new ScriptStepType(StepFamily.CanCycleOff, channel, CanFrameKind.Can, 0, '\0');
            return true;
        }

        var uds = UdsRegex().Match(type);
        if (uds.Success)
        {
            result = new ScriptStepType(StepFamily.Uds, 0, CanFrameKind.Can, 0, JudgeOf(uds.Groups[2]))
            {
                Node = uds.Groups[1].Success ? uds.Groups[1].Value[0] - '0' : 0,
            };
            return true;
        }

        var can = CanRegex().Match(type);
        if (!can.Success) return false;
        var ch = can.Groups[2].Success ? can.Groups[2].Value[0] - '0' : 1;
        var cycle = can.Groups[3].Success ? can.Groups[3].Value[0] - '0' : 0;
        if (ch is < 1 or > MaxChannel || (can.Groups[3].Success && cycle is < 1 or > MaxCycle)) return false;
        var kind = can.Groups[1].Value.ToUpperInvariant() switch { "FDB" => CanFrameKind.CanFdBrs, "FD" => CanFrameKind.CanFd, _ => CanFrameKind.Can };
        result = new ScriptStepType(StepFamily.Can, ch, kind, cycle, JudgeOf(can.Groups[4]));
        return true;
    }

    public static string KindName(CanFrameKind kind) => kind switch { CanFrameKind.CanFdBrs => "CANFDB", CanFrameKind.CanFd => "CANFD", _ => "CAN" };
}

/// <summary>
/// 表格脚本使用的 CAN 通道：单帧发送、周期发送、等待响应。通道按需打开（CAN1~CAN8），
/// 一次执行结束时整体关闭，周期报文随之停止。
/// </summary>
public sealed class ScriptCanBus : IDisposable
{
    /// <summary>等待一帧符合条件的报文。要在发送之前创建，避免响应先于等待到达。</summary>
    public sealed class Listener : IDisposable
    {
        private readonly ChannelState _channel;
        private readonly Func<CanFrame, bool> _match;
        private readonly TaskCompletionSource<CanFrame> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Listener(ChannelState channel, Func<CanFrame, bool> match)
        {
            _channel = channel;
            _match = match;
        }

        internal bool Offer(CanFrame frame) =>
            !_tcs.Task.IsCompleted && _match(frame) && _tcs.TrySetResult(frame);

        /// <summary>超时返回 null。</summary>
        public async Task<CanFrame?> WaitAsync(int timeoutMs, CancellationToken ct)
        {
            try { return await _tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(1, timeoutMs)), ct).ConfigureAwait(false); }
            catch (TimeoutException) { return null; }
        }

        public void Dispose()
        {
            lock (_channel.Listeners) _channel.Listeners.Remove(this);
        }
    }

    internal sealed class CyclicEntry(CancellationTokenSource? cts, int? hardwarePeriodId)
    {
        public CancellationTokenSource? Cts { get; } = cts;
        public int? HardwarePeriodId { get; } = hardwarePeriodId;
        public Task? LoopTask { get; set; }
    }

    internal sealed class ChannelState
    {
        public required int Channel { get; init; }
        public required ICanAdapter Adapter { get; init; }
        public volatile bool HasScriptTraffic;
        public long CyclicGeneration;
        public List<Listener> Listeners { get; } = new();
        public Dictionary<uint, CyclicEntry> Cyclic { get; } = new();
    }

    private readonly Func<int, (ICanAdapter Adapter, CanBusConfig Config)> _factory;
    private readonly Dictionary<int, ChannelState> _channels = new();
    private readonly object _sync = new();
    private bool _disposed;

    /// <param name="factory">通道号（从 1 开始）→ 适配器和总线参数。</param>
    public ScriptCanBus(Func<int, (ICanAdapter Adapter, CanBusConfig Config)> factory) => _factory = factory;

    /// <summary>周期发送出错时的说明（如通道被拔掉），供后续步骤提示。</summary>
    public string LastCyclicError { get; private set; } = "";
    /// <summary>后台周期发送中断时实时通知上层。</summary>
    public event Action<string>? CyclicError;
    /// <summary>脚本 CAN 通道发生报文收发时触发（channel, isTx, frame）。</summary>
    public event Action<int, bool, CanFrame>? FrameTransferred;
    /// <summary>脚本发出的单帧、周期首帧和脚本等待匹配的响应；周期参数只在周期首帧上提供。</summary>
    internal event Action<int, bool, CanFrame, int?>? ScriptFrameTransferred;

    public int CyclicCount
    {
        get { lock (_sync) return _channels.Values.Sum(c => c.Cyclic.Count); }
    }

    private ChannelState Get(int channel)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_channels.TryGetValue(channel, out var state)) return state;
            var (adapter, config) = _factory(channel);
            try { adapter.Open(config); }
            catch { adapter.Dispose(); throw; }
            state = new ChannelState { Channel = channel, Adapter = adapter };
            adapter.FrameReceived += frame => Dispatch(state, frame);
            _channels[channel] = state;
            return state;
        }
    }

    private void Dispatch(ChannelState state, CanFrame frame)
    {
        if (state.HasScriptTraffic) FrameTransferred?.Invoke(state.Channel, false, frame);
        Listener[] listeners;
        lock (state.Listeners) listeners = state.Listeners.ToArray();
        var matched = false;
        foreach (var listener in listeners) matched |= listener.Offer(frame);
        if (matched) ScriptFrameTransferred?.Invoke(state.Channel, false, frame, null);
    }

    public void Send(int channel, CanFrame frame)
    {
        var state = Get(channel);
        state.HasScriptTraffic = true;
        state.Adapter.Send(frame);
        FrameTransferred?.Invoke(channel, true, frame);
        ScriptFrameTransferred?.Invoke(channel, true, frame, null);
    }

    /// <summary>取得通道的适配器（按需打开）。同一通道上的 UDS 节点诊断与报文步骤共用它。</summary>
    public ICanAdapter Adapter(int channel) => Get(channel).Adapter;

    public Listener Listen(int channel, Func<CanFrame, bool> match)
    {
        var state = Get(channel);
        state.HasScriptTraffic = true;
        var listener = new Listener(state, match);
        lock (state.Listeners) state.Listeners.Add(listener);
        return listener;
    }

    /// <summary>把一帧当作从总线收到的报文处理（仿真模式下模拟被测件的应答）。</summary>
    public void Inject(int channel, CanFrame frame)
    {
        var state = Get(channel);
        state.HasScriptTraffic = true;
        Dispatch(state, frame);
    }

    /// <summary>开始周期发送；同一通道上同一 ID 已在周期发送时，用新的数据和周期替换。立即发出第一帧。</summary>
    public void StartCyclic(int channel, CanFrame frame, int periodMs)
    {
        if (periodMs < 1) throw new ArgumentOutOfRangeException(nameof(periodMs), "Cycle time must be at least 1 ms");
        var state = Get(channel);
        state.HasScriptTraffic = true;

        if (state.Adapter is FkVciCanAdapter fk)
        {
            long generation;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                generation = state.CyclicGeneration;
                if (state.Cyclic.Remove(frame.Id, out var old))
                    StopEntry(state.Adapter, old);
            }
            fk.Send(frame);              // 首帧同步发出，确保短等待窗口（如 Wait_100）内总线立即有报文
            var hwId = fk.StartHardwarePeriodic(frame, (uint)periodMs);
            lock (_sync)
            {
                if (_disposed || state.CyclicGeneration != generation)
                {
                    try { fk.StopHardwarePeriodic(hwId); } catch { }
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    return;
                }
                if (state.Cyclic.Remove(frame.Id, out var raced))
                    StopEntry(state.Adapter, raced);
                state.Cyclic[frame.Id] = new CyclicEntry(null, hwId);
            }
            FrameTransferred?.Invoke(channel, true, frame);
            ScriptFrameTransferred?.Invoke(channel, true, frame, periodMs);
            return;
        }

        state.Adapter.Send(frame);       // 第一帧同步发出，发送失败直接报给当前步骤
        FrameTransferred?.Invoke(channel, true, frame);
        CancellationTokenSource cts;
        CyclicEntry entry;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cts = new CancellationTokenSource();
            entry = new CyclicEntry(cts, null);
            if (state.Cyclic.Remove(frame.Id, out var old)) StopEntry(state.Adapter, old);
            state.Cyclic[frame.Id] = entry;
        }
        ScriptFrameTransferred?.Invoke(channel, true, frame, periodMs);
        entry.LoopTask = Task.Run(async () =>
        {
            using (cts)
            using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(periodMs)))
            {
                try
                {
                    while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                    {
                        state.Adapter.Send(frame);
                        FrameTransferred?.Invoke(channel, true, frame);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception e)
                {
                    if (_disposed || cts.IsCancellationRequested) return;
                    var message = $"CAN{channel} cyclic message 0x{frame.Id:X} stopped: {e.Message}";
                    LastCyclicError = message;
                    lock (_sync)
                        if (state.Cyclic.TryGetValue(frame.Id, out var current) && ReferenceEquals(current, entry)) state.Cyclic.Remove(frame.Id);
                    CyclicError?.Invoke(message);
                }
            }
        });
    }

    private static void StopEntry(ICanAdapter adapter, CyclicEntry entry)
    {
        if (entry.Cts is { } cts)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (entry.HardwarePeriodId is { } hwId && adapter is FkVciCanAdapter fk)
        {
            try { fk.StopHardwarePeriodic(hwId); } catch { }
        }
    }

    /// <summary>停止周期报文，返回停止的条数。channel 为 0 时停止全部通道。</summary>
    public int StopCyclic(int channel = 0)
    {
        lock (_sync)
        {
            var count = 0;
            foreach (var (number, state) in _channels)
            {
                if (channel != 0 && number != channel) continue;
                state.CyclicGeneration++;
                foreach (var entry in state.Cyclic.Values) StopEntry(state.Adapter, entry);
                count += state.Cyclic.Count;
                state.Cyclic.Clear();
            }
            return count;
        }
    }

    public void Dispose()
    {
        List<Task> tasks = new();
        List<ICanAdapter> adapters = new();
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var state in _channels.Values)
            {
                state.CyclicGeneration++;
                foreach (var entry in state.Cyclic.Values)
                {
                    StopEntry(state.Adapter, entry);
                    if (entry.LoopTask is not null) tasks.Add(entry.LoopTask);
                }
                state.Cyclic.Clear();
                adapters.Add(state.Adapter);
            }
            _channels.Clear();
        }
        if (tasks.Count > 0)
        {
            try { Task.WhenAll(tasks).Wait(500); } catch { }
        }
        foreach (var adapter in adapters)
        {
            try { adapter.Dispose(); } catch { /* 关闭失败不影响其余通道 */ }
        }
    }
}
