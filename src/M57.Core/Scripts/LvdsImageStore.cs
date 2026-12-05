using System.Globalization;
using System.Text.RegularExpressions;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

/// <summary>LVDS 通道（卡号 + 通道号，通道号从 1 开始）及其在脚本中的名称（如 FID / HUD / ABT）。</summary>
public sealed record LvdsChannelInfo(int CardIndex, int Channel, string Name)
{
    public string Route => $"J{CardIndex + 1} CH{Channel}";
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Route : $"{Name} ({Route})";
}

/// <summary>某工位某 LVDS 通道最新一张采集图片。Kind = REF（采集画面）或 ERR（比对失败画面）。</summary>
public sealed record LvdsImageInfo(string Path, string Kind, DateTime Time)
{
    public bool IsError => Kind.Equals("ERR", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// LVDS 比对图片的存放位置与查找：lvds_api 在 LvdsStartComp 时把采集画面写到
/// %TEMP%\M57LvdsCompare\M{工位}_C{卡}_CH{通道}\（REF_时间.png / ERR_时间.png）。
/// 临时目录含空格时 lvds_api 不接受，改用 C:\Temp\M57LvdsCompare。
/// </summary>
public static partial class LvdsImageStore
{
    [GeneratedRegex(@"^M(?<m>\d+)_C(?<card>\d+)_CH(?<ch>\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ChannelDirRegex();

    [GeneratedRegex(@"^(?<kind>REF|ERR)_(?<ts>\d{14,17})\.(png|bmp|jpg)$", RegexOptions.IgnoreCase)]
    private static partial Regex ImageFileRegex();

    public static string Root
    {
        get
        {
            var temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "M57LvdsCompare");
            return temp.Contains(' ') ? @"C:\Temp\M57LvdsCompare" : temp;
        }
    }

    /// <summary>某工位（从 0 开始）某卡某通道（从 1 开始）的图片目录。</summary>
    public static string ChannelDirectory(int stationIndex, int cardIndex, int channel) =>
        System.IO.Path.Combine(Root, $"M{stationIndex + 1}_C{cardIndex}_CH{channel}");

    /// <summary>从脚本步骤里的 LvdsStartComp 取通道名称（如 "FID-LvdsComp[0_0_...]" → 卡 0 通道 1 = FID）。</summary>
    public static Dictionary<(int Card, int Channel), string> NamesFromScript(IEnumerable<TestItemDefinition> items)
    {
        var names = new Dictionary<(int, int), string>();
        foreach (var item in items)
        {
            if (!item.Params.GetString("lv_type").Trim().Equals("LvdsStartComp", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var spec = ScriptLabViewExecutor.ParseLegacyLvdsStartComp(item.Params.GetString("lv_command"));
                var label = spec.Label;
                var dash = label.IndexOf('-');
                if (dash > 0) label = label[..dash];
                if (label.EndsWith("LvdsComp", StringComparison.OrdinalIgnoreCase)) label = label[..^"LvdsComp".Length];
                label = label.Trim(' ', '_', '#');
                if (label.Length > 0) names.TryAdd((spec.CardIndex, spec.Channel), label);
            }
            catch (FormatException) { }
        }
        return names;
    }

    /// <summary>脚本里 LvdsStartComp 的完整标签（如 "ABT-LvdsComp"），按卡号 / 通道号索引；跳过以 # 注释的步骤。</summary>
    public static SortedDictionary<(int Card, int Channel), string> FullLabelsFromScript(IEnumerable<TestItemDefinition> items)
    {
        var labels = new SortedDictionary<(int, int), string>();
        foreach (var item in items)
        {
            if (!item.Params.GetString("lv_type").Trim().Equals("LvdsStartComp", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var spec = ScriptLabViewExecutor.ParseLegacyLvdsStartComp(item.Params.GetString("lv_command"));
                var label = spec.Label.Trim().TrimStart('#');
                if (label.Length > 0) labels.TryAdd((spec.CardIndex, spec.Channel), label);
            }
            catch (FormatException) { }
        }
        return labels;
    }

    /// <summary>某工位某通道在 <paramref name="since"/> 之后生成的全部图片（按时间排序）。</summary>
    public static List<string> ImagesSince(int stationIndex, int cardIndex, int channel, DateTime since)
    {
        var dir = ChannelDirectory(stationIndex, cardIndex, channel);
        var list = new List<(DateTime Time, string Path)>();
        try
        {
            if (!Directory.Exists(dir)) return [];
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var m = ImageFileRegex().Match(System.IO.Path.GetFileName(file));
                if (!m.Success) continue;
                var time = ParseTimestamp(m.Groups["ts"].Value) ?? File.GetLastWriteTime(file);
                if (time >= since) list.Add((time, file));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return list.OrderBy(x => x.Time).Select(x => x.Path).ToList();
    }

    /// <summary>列出已有图片的通道（按卡号、通道号排序），名称优先取脚本里的名称。</summary>
    public static List<LvdsChannelInfo> DiscoverChannels(IReadOnlyDictionary<(int Card, int Channel), string>? names = null)
    {
        var found = new SortedSet<(int Card, int Channel)>();
        if (names is not null) foreach (var key in names.Keys) found.Add(key);
        try
        {
            if (Directory.Exists(Root))
            {
                foreach (var dir in Directory.EnumerateDirectories(Root))
                {
                    var m = ChannelDirRegex().Match(System.IO.Path.GetFileName(dir));
                    if (m.Success)
                        found.Add((int.Parse(m.Groups["card"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["ch"].Value, CultureInfo.InvariantCulture)));
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return found.Select(k => new LvdsChannelInfo(k.Card, k.Channel, names is not null && names.TryGetValue(k, out var n) ? n : "")).ToList();
    }

    /// <summary>某工位某通道最新的一张图片；没有则返回 null。</summary>
    public static LvdsImageInfo? Latest(int stationIndex, int cardIndex, int channel)
    {
        var dir = ChannelDirectory(stationIndex, cardIndex, channel);
        try
        {
            if (!Directory.Exists(dir)) return null;
            LvdsImageInfo? best = null;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var m = ImageFileRegex().Match(System.IO.Path.GetFileName(file));
                if (!m.Success) continue;
                var time = ParseTimestamp(m.Groups["ts"].Value) ?? File.GetLastWriteTime(file);
                if (best is null || time > best.Time)
                    best = new LvdsImageInfo(file, m.Groups["kind"].Value.ToUpperInvariant(), time);
            }
            return best;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>文件名时间戳 yyyyMMddHHmmss + 毫秒（如 20261204163359351）。</summary>
    internal static DateTime? ParseTimestamp(string ts)
    {
        if (ts.Length < 14) return null;
        if (!DateTime.TryParseExact(ts[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return null;
        if (ts.Length > 14 && int.TryParse(ts[14..], NumberStyles.None, CultureInfo.InvariantCulture, out var ms))
            t = t.AddMilliseconds(Math.Min(ms, 999));
        return t;
    }
}
