using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using System.Text.Json;
using M57.Core.Models;

namespace M57.Core.Diagnostics;

/// <summary>主动故障 / Fault Storage 例程结果（RID 0x0A10 / 0x0A42）。</summary>
public sealed class FaultRoutineResult
{
    public byte RoutineInfo { get; set; }
    /// <summary>0x00 = 超过上限（more data），0x01 = last data，0x02 = no data。</summary>
    public byte Indication { get; set; }
    public List<string> Faults { get; } = new();
    public string IndicationText => Indication switch
    {
        0x00 => "Fault count exceeds the limit (more data)",
        0x01 => "last data",
        0x02 => "no data",
        _ => $"Unknown 0x{Indication:X2}",
    };
}

/// <summary>诊断数据解析（依据诊断调查表 internal DID / DIDTable / internal RID）。</summary>
public static class DidParsers
{
    public static float ReadFloat(ReadOnlySpan<byte> data, int offset, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadSingleBigEndian(data.Slice(offset, 4))
                  : BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset, 4));

    /// <summary>DID 0x0367 电压：每路 Float32。</summary>
    public static List<Measurement> ParseVoltages(byte[] data, IEnumerable<RailSpec> rails, bool bigEndian)
    {
        var list = new List<Measurement>();
        foreach (var r in rails)
        {
            if (r.Offset + 4 > data.Length)
            {
                if (!r.Reserved) list.Add(Measurement.Text(r.Name, "<Missing data>", null, r.Judge ? false : null));
                continue;
            }
            var v = ReadFloat(data, r.Offset, bigEndian);
            var judge = r.Judge && !r.Reserved;
            var m = Measurement.Number(r.Name, v, "V", r.Min, r.Max, judge);
            if (!judge) { m.Min = r.Min; m.Max = r.Max; m.Pass = null; }
            list.Add(m);
        }
        return list;
    }

    /// <summary>DID 0x0366 温度：每路 Float32（℃）。</summary>
    public static List<Measurement> ParseTemperatures(byte[] data, IEnumerable<TempSpec> temps, bool bigEndian)
    {
        var list = new List<Measurement>();
        foreach (var t in temps)
        {
            if (t.Offset + 4 > data.Length)
            {
                list.Add(Measurement.Text(t.Name, "<Missing data>", null, t.Judge ? false : null));
                continue;
            }
            list.Add(Measurement.Number(t.Name, ReadFloat(data, t.Offset, bigEndian), "℃", t.Min, t.Max, t.Judge, "0.0"));
        }
        return list;
    }

    /// <summary>DID 0x0335 Boot Counter：首字段 8 字节，其余每字段 4 字节，大端。</summary>
    public static Dictionary<string, ulong> ParseBootCounters(byte[] data, IReadOnlyList<string> names)
    {
        var result = new Dictionary<string, ulong>();
        var offset = 0;
        for (var i = 0; i < names.Count; i++)
        {
            var size = i == 0 ? 8 : 4;
            if (offset + size > data.Length)
                throw new InvalidDataException($"Boot Counter data is too short: expected {8 + 4 * (names.Count - 1)} bytes, received {data.Length}");
            result[names[i]] = size == 8
                ? BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(offset, 8))
                : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
            offset += size;
        }
        return result;
    }

    public static string Ascii(ReadOnlySpan<byte> data) =>
        Encoding.ASCII.GetString(data).TrimEnd('\0', ' ', (char)0xFF, '?').Trim();

    /// <summary>F180 Primary Bootloader Version：5 字节 BCD + 3 字节 ASCII。</summary>
    public static string ParseBootloaderVersion(byte[] data)
    {
        if (data.Length < 8) return Ascii(data);
        return Convert.ToHexString(data, 0, 5) + Ascii(data.AsSpan(5, 3));
    }

    /// <summary>DID 0x0322 Internal Software Version：6 个 uint16，十进制 XYZZ（如 0x0836 → 2102 → V2.1 RC02）。</summary>
    public static List<(string Name, string Value)> ParseInternalVersion(byte[] data)
    {
        string[] names = { "Feat-R-MAGNA", "Feat-A-MAGNA", "BSW-R-MAGNA", "MW-A-MAGNA", "MX", "AX" };
        var list = new List<(string, string)>();
        for (var i = 0; i < names.Length && i * 2 + 2 <= data.Length; i++)
        {
            var raw = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i * 2, 2));
            list.Add((names[i], raw == 0xFFFF ? "N/A" : raw.ToString("D4")));
        }
        return list;
    }

    public static string InternalVersionSummary(byte[] data) =>
        string.Join(".", ParseInternalVersion(data).Select(v => v.Value));

    /// <summary>DID 0x0337 MIS number：9 字节 PCBA Panel number + 9 字节 Serial Number + 2 字节保留。</summary>
    public static (string Panel, string Serial) ParseMis(byte[] data)
    {
        if (data.Length < 18) return (Ascii(data), "");
        return (Ascii(data.AsSpan(0, 9)), Ascii(data.AsSpan(9, 9)));
    }

    /// <summary>例程结果：RoutineInfo(1) + Indication(1) + n × recordSize。</summary>
    public static FaultRoutineResult ParseFaultRoutine(byte[] data, int recordSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordSize);
        var r = new FaultRoutineResult();
        if (data.Length >= 1) r.RoutineInfo = data[0];
        if (data.Length >= 2) r.Indication = data[1];
        for (var i = 2; i + recordSize <= data.Length; i += recordSize)
            r.Faults.Add(Convert.ToHexString(data, i, recordSize));
        return r;
    }

    /// <summary>DID 0x0326 A 核负载：每 4 字节一组（平均 / 最小 / 最大 / 保留），依次为 CPU0-3、NPU。</summary>
    public static List<Measurement> ParseACoreLoad(byte[] data)
    {
        string[] names = { "ACore_CPU0", "ACore_CPU1", "ACore_CPU2", "ACore_CPU3", "ACore_NPU" };
        var list = new List<Measurement>();
        for (var i = 0; i < names.Length && i * 4 + 4 <= data.Length; i++)
        {
            list.Add(Measurement.Number(names[i] + " Average Load", data[i * 4], "%", null, null, false, "0"));
            list.Add(Measurement.Number(names[i] + " Peak Load", data[i * 4 + 2], "%", null, null, false, "0"));
        }
        return list;
    }

    /// <summary>DID 0x0327 R 核负载：每 4 字节一组（平均 / 当前 / 最大 / 最小）。</summary>
    public static List<Measurement> ParseRCoreLoad(byte[] data)
    {
        var list = new List<Measurement>();
        for (var i = 0; i < 2 && i * 4 + 4 <= data.Length; i++)
        {
            list.Add(Measurement.Number($"RCore_CPU{i} Average Load", data[i * 4], "%", null, null, false, "0"));
            list.Add(Measurement.Number($"RCore_CPU{i} Peak Load", data[i * 4 + 2], "%", null, null, false, "0"));
        }
        return list;
    }
}

/// <summary>DTC 字典（来自诊断调查表 “$19 DTC list”），用于把 3 字节故障码转成显示码与中文描述。</summary>
public static class DtcCatalog
{
    private sealed record Entry(string Code, string Display, string Description);

    private static readonly Lazy<Dictionary<int, Entry>> Map = new(Load);

    private static Dictionary<int, Entry> Load()
    {
        var map = new Dictionary<int, Entry>();
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("M57.Core.Resources.dtc_catalog.json");
        if (stream is null) return map;
        var entries = JsonSerializer.Deserialize<List<Entry>>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        foreach (var e in entries ?? new())
            if (int.TryParse(e.Code, System.Globalization.NumberStyles.HexNumber, null, out var code))
                map[code] = e;
        return map;
    }

    public static int Count => Map.Value.Count;

    /// <summary>标准 DTC 显示码：最高两位 → P/C/B/U。</summary>
    public static string ToDisplay(int code)
    {
        var letter = "PCBU"[(code >> 22) & 0x3];
        return $"{letter}{(code >> 20) & 0x3:X1}{(code >> 16) & 0xF:X1}{(code >> 8) & 0xFF:X2}{code & 0xFF:X2}";
    }

    public static string Describe(int code)
    {
        if (Map.Value.TryGetValue(code, out var e)) return $"{e.Display} {e.Description}";
        return ToDisplay(code) + " (not in DTC list)";
    }

    public static int ParseCode(string text)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        return int.Parse(text, System.Globalization.NumberStyles.HexNumber);
    }
}
