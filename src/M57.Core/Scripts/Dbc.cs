using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace M57.Core.Scripts;

/// <summary>DBC 里的一个信号。起始位和字节序按 DBC 的约定：@1 为 Intel（小端），@0 为 Motorola（大端）。</summary>
public sealed record DbcSignal(string Name, int StartBit, int Length, bool LittleEndian, bool Signed, double Factor, double Offset, string Unit)
{
    /// <summary>是否为复用选择器信号（DBC 中的 M）。</summary>
    public bool IsMultiplexor { get; init; }
    /// <summary>所属复用分支值（DBC 中的 m&lt;N&gt;）；null 表示非复用信号（始终有效）。</summary>
    public long? MultiplexValue { get; init; }

    /// <summary>信号各位在报文里的位置（从最低有效位到最高有效位）。</summary>
    private IEnumerable<int> BitPositions()
    {
        if (LittleEndian)
        {
            for (var i = 0; i < Length; i++) yield return StartBit + i;
            yield break;
        }
        // Motorola：StartBit 是最高有效位，位号在字节内递减，跨字节时跳到下一个字节的第 7 位
        var positions = new int[Length];
        var p = StartBit;
        for (var i = 0; i < Length; i++)
        {
            positions[i] = p;
            p = p % 8 == 0 ? p + 15 : p - 1;
        }
        for (var i = Length - 1; i >= 0; i--) yield return positions[i];
    }

    public bool TryDecodeRaw(ReadOnlySpan<byte> data, out long rawSigned)
    {
        rawSigned = 0;
        if (StartBit < 0 || Length is < 1 or > 64) return false;
        ulong raw = 0;
        var i = 0;
        foreach (var p in BitPositions())
        {
            if (p < 0) return false;
            var index = p / 8;
            if (index >= data.Length) return false;
            if ((data[index] >> (p % 8) & 1) != 0) raw |= 1UL << i;
            i++;
        }
        if (Signed && Length < 64 && (raw & (1UL << (Length - 1))) != 0)
            rawSigned = (long)(raw | (ulong.MaxValue << Length));
        else
            rawSigned = unchecked((long)raw);
        return true;
    }

    public bool TryDecode(ReadOnlySpan<byte> data, out double value)
    {
        value = double.NaN;
        if (!TryDecodeRaw(data, out var rawSigned)) return false;
        double number = Signed ? rawSigned : unchecked((ulong)rawSigned);
        value = number * Factor + Offset;
        return double.IsFinite(value);
    }

    /// <summary>把物理值写进报文（仿真模式下生成被测件的报文）。</summary>
    public void Encode(byte[] data, double physical)
    {
        if (StartBit < 0 || Length is < 1 or > 64) return;
        var scaled = Factor == 0 ? 0 : Math.Round((physical - Offset) / Factor);
        var raw = Signed ? unchecked((ulong)(long)scaled) : (ulong)Math.Max(0, scaled);
        var i = 0;
        foreach (var p in BitPositions())
        {
            if (p < 0) { i++; continue; }
            var index = p / 8;
            if (index < data.Length)
            {
                if ((raw >> i & 1) != 0) data[index] |= (byte)(1 << (p % 8));
                else data[index] &= (byte)~(1 << (p % 8));
            }
            i++;
        }
    }
}

public sealed class DbcMessage
{
    public uint Id { get; init; }
    public bool Extended { get; init; }
    public string Name { get; init; } = "";
    public int Length { get; init; }
    public Dictionary<string, DbcSignal> Signals { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>报文内的复用选择器信号（标记为 M 的信号）；不存在时为 null。</summary>
    public DbcSignal? Multiplexor => Signals.Values.FirstOrDefault(s => s.IsMultiplexor);

    /// <summary>判断某个信号对当前数据帧是否生效（无复用或复用选择器值匹配）。</summary>
    public bool IsSignalActive(DbcSignal signal, ReadOnlySpan<byte> data)
    {
        if (signal.MultiplexValue is not { } expectedMux) return true;
        if (Multiplexor is not { } mux || !mux.TryDecodeRaw(data, out var rawMux)) return false;
        var activeMux = mux.Signed ? rawMux : unchecked((long)(ulong)rawMux);
        return activeMux == expectedMux;
    }

    /// <summary>按复用条件解码信号；若当前帧不属于该信号对应的复用分支或长度不足则返回 false。</summary>
    public bool TryDecodeSignal(string name, ReadOnlySpan<byte> data, out double value)
    {
        value = double.NaN;
        return Signals.TryGetValue(name, out var sig) && IsSignalActive(sig, data) && sig.TryDecode(data, out value);
    }

    /// <summary>解码当前帧中所有生效的信号值。</summary>
    public Dictionary<string, double> DecodeActive(ReadOnlySpan<byte> data)
    {
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var sig in Signals.Values)
        {
            if (IsSignalActive(sig, data) && sig.TryDecode(data, out var val))
                values[sig.Name] = val;
        }
        return values;
    }
}

/// <summary>DBC 文件里 CANDBC 步骤用得到的部分：报文和信号定义。</summary>
public sealed partial class DbcFile
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly Dictionary<(uint Id, bool Extended), DbcMessage> _byKey = new();

    public string Path { get; private init; } = "";
    /// <summary>按 29/11 位 CAN ID 索引（兼容旧调用）；若标准帧与扩展帧复用同 ID，优先用 <see cref="FindMessage(uint, bool)"/>。</summary>
    public Dictionary<uint, DbcMessage> Messages { get; } = new();

    public DbcMessage? FindMessage(uint id, bool extended) =>
        _byKey.TryGetValue((id, extended), out var exact) ? exact : Messages.GetValueOrDefault(id);

    [GeneratedRegex(@"^BO_\s+(\d+)\s+(\w+)\s*:\s*(\d+)")]
    private static partial Regex MessageRegex();

    [GeneratedRegex(@"^SG_\s+(\w+)\s*(?:(M|m\d+M?)\s*)?:\s*(\d+)\|(\d+)@([01])([+-])\s*\(\s*([^,]+),\s*([^)]+)\)\s*\[[^\]]*\]\s*""([^""]*)""")]
    private static partial Regex SignalRegex();

    public static DbcFile Load(string path)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = File.ReadAllBytes(path);
        string text;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        else
        {
            try { text = StrictUtf8.GetString(bytes); }
            catch (DecoderFallbackException) { text = Encoding.GetEncoding(936).GetString(bytes); }
        }
        return Parse(ReadLines(text), path);
    }

    private static IEnumerable<string> ReadLines(string text)
    {
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line) yield return line;
    }

    public static DbcFile Parse(IEnumerable<string> lines, string path = "")
    {
        var file = new DbcFile { Path = path };
        DbcMessage? current = null;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            var m = MessageRegex().Match(line);
            if (m.Success)
            {
                if (!uint.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var id) ||
                    !int.TryParse(m.Groups[3].Value, CultureInfo.InvariantCulture, out var dlc) ||
                    id == 0xC0000000u) // 忽略 Vector 独立信号占位报文 VECTOR__INDEPENDENT_SIG_MSG
                {
                    current = null;
                    continue;
                }
                current = new DbcMessage
                {
                    Id = id & 0x1FFFFFFF, Extended = (id & 0x80000000) != 0, Name = m.Groups[2].Value,
                    Length = dlc,
                };
                file._byKey[(current.Id, current.Extended)] = current;
                file.Messages.TryAdd(current.Id, current);
                continue;
            }
            var s = SignalRegex().Match(line);
            if (!s.Success || current is null) continue;
            if (!int.TryParse(s.Groups[3].Value, CultureInfo.InvariantCulture, out var startBit) ||
                !int.TryParse(s.Groups[4].Value, CultureInfo.InvariantCulture, out var sigLen) ||
                startBit < 0 || sigLen is < 1 or > 64) continue;
            if (!double.TryParse(s.Groups[7].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) ||
                !double.TryParse(s.Groups[8].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var offset) ||
                !double.IsFinite(factor) || !double.IsFinite(offset)) continue;

            var muxToken = s.Groups[2].Value;
            var isMux = muxToken == "M" || (muxToken.Length > 1 && muxToken.EndsWith('M'));
            long? muxValue = null;
            if (muxToken.StartsWith('m'))
            {
                var digits = isMux ? muxToken[1..^1] : muxToken[1..];
                if (long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMux))
                    muxValue = parsedMux;
            }

            var signal = new DbcSignal(
                s.Groups[1].Value,
                startBit,
                sigLen,
                s.Groups[5].Value == "1",
                s.Groups[6].Value == "-",
                factor,
                offset,
                s.Groups[9].Value)
            {
                IsMultiplexor = isMux,
                MultiplexValue = muxValue,
            };
            if (signal.Length is >= 1 and <= 64) current.Signals[signal.Name] = signal;
        }
        return file;
    }
}
