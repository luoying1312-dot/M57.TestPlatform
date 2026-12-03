using System.Buffers.Binary;
using System.Text;

namespace M57.Core.Cycle;

/// <summary>
/// NI TDMS v2.0 二进制环境日志写入器（纯 C# 实现，不依赖外部 NI DLL）。
/// 输出 <c>TDMS_Data\D1_TDMS_{stamp}_Data.tdms</c> 与 <c>.tdms_index</c>，通道结构与 UTS LabVIEW 模板一致：
/// 组 <c>/'Temp&amp;Flow'</c> 下包含 <c>Time</c> 与 14 个 <c>double</c> 通道（Temp/Humidity + 6 工位冷却温流量）。
/// </summary>
public sealed class TdmsLogWriter : IDisposable
{
    private const uint TdmsVersion20 = 4713;
    private const uint TocMetaData = 1u << 1;
    private const uint TocRawData = 1u << 3;
    private const uint TocNewObjList = 1u << 2;
    private const uint RawNoData = 0xFFFFFFFFu;
    private const uint TypeI32 = 0x03u;
    private const uint TypeF64 = 0x0Au;
    private const uint TypeString = 0x20u;
    private const uint TypeTimestamp = 0x44u;
    private const int DoubleChannelCount = 14;
    private const int SampleRawBytes = 16 + DoubleChannelCount * 8;

    private static readonly DateTime TdmsEpochUtc = new(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly byte[] DataSegmentTag = "TDSm"u8.ToArray();
    private static readonly byte[] IndexSegmentTag = "TDSh"u8.ToArray();

    /// <summary>组名与 14 个数值通道名，按 <c>NI_ArrayColumn</c> (0..13) 顺序与模板保持完全一致。</summary>
    public const string GroupPath = "/'Temp&Flow'";
    public static readonly IReadOnlyList<string> ValueChannelNames =
    [
        "Temp(℃）",
        "Humidity(%RH)",
        "Module1_CoolingTemp.(℃）",
        "Module2_CoolingTemp.(℃）",
        "Module3_CoolingTemp.(℃）",
        "Module4_CoolingTemp.(℃）",
        "Module5_CoolingTemp.(℃）",
        "Module6_CoolingTemp.(℃）",
        "Module1_CoolingFlow(L/min）",
        "Module2_CoolingFlow(L/min）",
        "Module3_CoolingFlow(L/min）",
        "Module4_CoolingFlow(L/min）",
        "Module5_CoolingFlow(L/min）",
        "Module6_CoolingFlow(L/min）",
    ];

    private readonly object _gate = new();
    private readonly FileStream _dataStream;
    private readonly FileStream _indexStream;
    private readonly string _rootName;
    private bool _headerWritten;
    private bool _disposed;

    public string DataPath { get; }
    public string IndexPath { get; }

    public TdmsLogWriter(string tdmsDirectory, string fileBaseName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tdmsDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileBaseName);
        Directory.CreateDirectory(tdmsDirectory);
        _rootName = fileBaseName;
        DataPath = Path.Combine(tdmsDirectory, fileBaseName + ".tdms");
        IndexPath = DataPath + "_index";
        _dataStream = new FileStream(DataPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        try
        {
            _indexStream = new FileStream(IndexPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        }
        catch (Exception openError)
        {
            try { _dataStream.Dispose(); }
            catch (Exception closeError)
            {
                throw new AggregateException("TDMS index creation and data file cleanup both failed.", openError, closeError);
            }
            throw;
        }
    }

    /// <summary>追加一条温湿度/冷却采样点；可传入全局温湿度及可选的各工位冷却温流量，缺省写入 NaN。</summary>
    public void AppendSample(DateTime time, EnvironmentReading env, IReadOnlyDictionary<int, EnvironmentReading>? stationEnvs = null)
    {
        Span<byte> raw = stackalloc byte[SampleRawBytes];
        WriteTimestamp(raw[..16], time);
        var values = raw[16..];
        BinaryPrimitives.WriteDoubleLittleEndian(values.Slice(0, 8), env.Temp);
        BinaryPrimitives.WriteDoubleLittleEndian(values.Slice(8, 8), env.Humidity);
        for (var stationIndex = 0; stationIndex < 6; stationIndex++)
        {
            var slotEnv = stationEnvs is not null && stationEnvs.TryGetValue(stationIndex, out var s) ? s : env;
            BinaryPrimitives.WriteDoubleLittleEndian(values.Slice((2 + stationIndex) * 8, 8), slotEnv.CoolingTemp);
            BinaryPrimitives.WriteDoubleLittleEndian(values.Slice((8 + stationIndex) * 8, 8), slotEnv.CoolingFlow);
        }

        lock (_gate)
        {
            if (_disposed) return;
            if (!_headerWritten)
            {
                var meta = BuildInitialMetadata();
                WriteSegment(TocMetaData | TocNewObjList | TocRawData, meta, raw);
                _headerWritten = true;
            }
            else
            {
                WriteSegment(TocRawData, ReadOnlySpan<byte>.Empty, raw);
            }
            _dataStream.Flush();
            _indexStream.Flush();
        }
    }

    private void WriteSegment(uint toc, ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> rawData)
    {
        Span<byte> lead = stackalloc byte[28];
        var rawOffset = (ulong)metadata.Length;
        var nextOffset = rawOffset + (ulong)rawData.Length;

        DataSegmentTag.CopyTo(lead[..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(lead.Slice(4, 4), toc);
        BinaryPrimitives.WriteUInt32LittleEndian(lead.Slice(8, 4), TdmsVersion20);
        BinaryPrimitives.WriteUInt64LittleEndian(lead.Slice(12, 8), nextOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(lead.Slice(20, 8), rawOffset);
        _dataStream.Write(lead);
        if (!metadata.IsEmpty) _dataStream.Write(metadata);
        if (!rawData.IsEmpty) _dataStream.Write(rawData);

        IndexSegmentTag.CopyTo(lead[..4]);
        _indexStream.Write(lead);
        if (!metadata.IsEmpty) _indexStream.Write(metadata);
    }

    private byte[] BuildInitialMetadata()
    {
        using var ms = new MemoryStream(1024);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // 17 个对象：根 "/", 组 "/'Temp&Flow'", Time 通道 + 14 个数值通道
        bw.Write((uint)(3 + ValueChannelNames.Count));

        // "/" -> 属性 name = D1_TDMS_<stamp>_Data
        WriteString(bw, "/");
        bw.Write(RawNoData);
        bw.Write(1u);
        WriteString(bw, "name");
        bw.Write(TypeString);
        WriteString(bw, _rootName);

        // "/'Temp&Flow'" -> 无属性无原始数据
        WriteString(bw, GroupPath);
        bw.Write(RawNoData);
        bw.Write(0u);

        // "/'Temp&Flow'/'Time'" -> Timestamp (0x44), dim=1, count=1
        WriteString(bw, $"{GroupPath}/'Time'");
        bw.Write(20u);
        bw.Write(TypeTimestamp);
        bw.Write(1u);
        bw.Write(1UL);
        bw.Write(0u);

        // 14 个 double (0x0A) 通道，带 NI_ArrayColumn=0..13 属性
        for (var i = 0; i < ValueChannelNames.Count; i++)
        {
            WriteString(bw, $"{GroupPath}/'{ValueChannelNames[i]}'");
            bw.Write(20u);
            bw.Write(TypeF64);
            bw.Write(1u);
            bw.Write(1UL);
            bw.Write(1u);
            WriteString(bw, "NI_ArrayColumn");
            bw.Write(TypeI32);
            bw.Write(i);
        }

        bw.Flush();
        return ms.ToArray();
    }

    private static void WriteString(BinaryWriter bw, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        bw.Write((uint)bytes.Length);
        bw.Write(bytes);
    }

    /// <summary>NI TDMS Timestamp：UTC 自 1904-01-01 00:00:00 的 uint64 小数秒 + int64 整秒。</summary>
    private static void WriteTimestamp(Span<byte> dest, DateTime time)
    {
        var utc = time.Kind == DateTimeKind.Utc ? time : time.ToUniversalTime();
        var delta = utc - TdmsEpochUtc;
        var wholeSecs = delta.Ticks / TimeSpan.TicksPerSecond;
        var remTicks = delta.Ticks % TimeSpan.TicksPerSecond;
        if (remTicks < 0)
        {
            wholeSecs--;
            remTicks += TimeSpan.TicksPerSecond;
        }
        var frac = (ulong)(((UInt128)remTicks << 64) / (UInt128)TimeSpan.TicksPerSecond);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[..8], frac);
        BinaryPrimitives.WriteInt64LittleEndian(dest.Slice(8, 8), wholeSecs);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _dataStream.Dispose(); }
            catch (Exception dataError)
            {
                try { _indexStream.Dispose(); }
                catch (Exception indexError)
                {
                    throw new AggregateException("Both TDMS files failed to close.", dataError, indexError);
                }
                throw;
            }
            _indexStream.Dispose();
        }
    }
}
