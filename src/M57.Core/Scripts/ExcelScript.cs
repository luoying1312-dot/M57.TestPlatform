using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using M57.Core.Comm.Uds;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

/// <summary>表格脚本格式错误（消息里列出全部问题，便于一次改完）。</summary>
public sealed class ScriptFormatException : Exception
{
    public ScriptFormatException(string message) : base(message) { }
}

/// <summary>从表格脚本加载得到的测试序列。</summary>
public sealed class TestScript
{
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string ProductId { get; init; } = "";
    public TestKind TestKind { get; init; }
    /// <summary>按执行顺序排列的测试项；Group 为所在分组工作表的名称。</summary>
    public List<TestItemDefinition> Items { get; init; } = new();
    /// <summary>启用的分组（工作表名），按执行顺序。</summary>
    public List<string> Groups { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    /// <summary>测试项 ID → 它在脚本里的位置（工作表、行号）。</summary>
    public Dictionary<string, (string Sheet, int Row)> Sources { get; init; } = new();
    /// <summary>直接读取的原有台架工作簿（没有 Config 表，列名和取数规则沿用原台架）。</summary>
    public bool IsOriginalWorkbook { get; init; }
    public bool IsFigKeySequence { get; init; }
    /// <summary>
    /// 原有工作簿里没有在 TestGroup 启用的步骤表（Initial、Sleep 等），按表名索引。
    /// 它们不会自动执行，由循环配置显式指定用途。
    /// </summary>
    public Dictionary<string, List<TestItemDefinition>> AuxSheets { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 返回 Manual.vi 使用的完整步骤列表：若附表里存在未自动启用的 <c>Initial</c> 工作表
    /// 且主序列尚未包含 <c>Initial</c> 分组，则将初始化步骤前置在主序列之前；
    /// 对主序列含 <c>CurrentQ</c> 的原有台架工作簿，在手动列表补充另行定义的 <c>Sleep</c> 步骤。
    /// </summary>
    public IReadOnlyList<TestItemDefinition> GetManualSteps()
    {
        if (IsFigKeySequence) return Items;

        var prependInitial = AuxSheets.TryGetValue("Initial", out var initial) && initial.Count > 0 &&
                             !Items.Any(i => i.Group.Equals("Initial", StringComparison.OrdinalIgnoreCase));
        var appendSleep = AuxSheets.TryGetValue("Sleep", out var sleep) && sleep.Count > 0 && IsOriginalWorkbook &&
                          Items.Any(i => i.Group.Equals("CurrentQ", StringComparison.OrdinalIgnoreCase)) &&
                          !Items.Any(i => i.Group.Equals("Sleep", StringComparison.OrdinalIgnoreCase));

        if (!prependInitial && !appendSleep) return Items;

        var merged = new List<TestItemDefinition>(
            (prependInitial ? initial!.Count : 0) + Items.Count + (appendSleep ? sleep!.Count : 0));
        if (prependInitial) merged.AddRange(initial!);
        merged.AddRange(Items);
        if (appendSleep) merged.AddRange(sleep!);
        return merged;
    }
}

/// <summary>
/// 表格脚本（Excel）的工作表与列名约定。组织方式沿用客户提供的样板表格：
/// TestGroup 列出分组，每个分组一张工作表、一行一步；指令字典和判定表单独成表。
/// </summary>
public static class ScriptFormat
{
    public const string ConfigSheet = "Config";
    public const string GroupSheet = "TestGroup";
    /// <summary>步骤参数：所属分组在 TestGroup Sequence 列的 P（多工位并行）/ S（多工位轮流）。</summary>
    public const string GroupSequenceParam = "group_seq";
    public const string DictSheet = "UDS-Diag";
    public const string JudgeFSheet = "UDS_Judge_F";
    public const string JudgeSSheet = "UDS_Judge_S";
    public const string InstructionSheet = "Instruction";
    public const string RevisionSheet = "Revision";

    public const string TypeItem = "Item";
    public const string TypeUds = "UDS";
    public const string TypeUdsF = "UDS_Judge_F";
    public const string TypeUdsS = "UDS_Judge_S";
    public const string TypeWait = "Wait";

    public const string UdsExecutor = "script.uds";
    public const string WaitExecutor = "script.wait";
    public const string CanExecutor = "script.can";
    public const string CanOffExecutor = "script.canoff";
    public const string DbcExecutor = "script.candbc";
    /// <summary>LabVIEW UTS 扩展步骤（RSU/ADO/Relay/PWM/Current/Voltage/DMM/LXI_AI/LVDS/Eth/TSN/SSH/LIN）。</summary>
    public const string LabViewExecutor = "script.labview";
    /// <summary>缺资料、不能执行的步骤：被选中执行时报错，不会判为通过。</summary>
    public const string UnavailableExecutor = "script.unavailable";

    // 样板表格的表名（CAN-Diag、CAN_Jugde_F …，Jugde 是样板的拼法）同样认，几张表的内容合并使用
    public static readonly string[] DictSheets = { DictSheet, "CAN-Diag" };
    public static readonly string[] JudgeFSheets = { JudgeFSheet, "UDS_Jugde_F", "CAN_Judge_F", "CAN_Jugde_F" };
    public static readonly string[] JudgeSSheets = { JudgeSSheet, "UDS_Jugde_S", "CAN_Judge_S", "CAN_Jugde_S" };
    public static readonly string[] AiJudgeFSheets = { "AI_Jugde_F", "AI_Judge_F" };

    public static readonly string[] ReservedSheets =
        new[] { ConfigSheet, GroupSheet, InstructionSheet, RevisionSheet }.Concat(DictSheets).Concat(JudgeFSheets).Concat(JudgeSSheets).Concat(AiJudgeFSheets).ToArray();

    /// <summary>“TEST?” 列：√ / Y / YES / 1 / TRUE 表示启用，其余（含空白）表示不启用。</summary>
    public static bool IsChecked(string text)
    {
        text = text.Trim();
        return text is "√" or "✓" or "✔" or "1" ||
               text.Equals("Y", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("YES", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析十六进制字节串：“22 F1 89”“22F189”“0x22,0xF1,0x89” 均可。</summary>
    public static byte[] ParseHex(string text)
    {
        var sb = new StringBuilder();
        foreach (var rawToken in text.Split(new[] { ' ', ',', ';', '\t', '-', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var token = rawToken.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? rawToken[2..] : rawToken;
            if (token.Length == 0 || token.Length % 2 != 0 || !token.All(Uri.IsHexDigit))
                throw new FormatException($"Invalid hex byte string: '{text}'");
            sb.Append(token);
        }
        var hex = sb.ToString();
        if (hex.Length == 0)
            throw new FormatException($"Invalid hex byte string: '{text}'");
        return Convert.FromHexString(hex);
    }

    public static string Hex(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder(data.Length * 3);
        foreach (var b in data) sb.Append(b.ToString("X2")).Append(' ');
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// script.uds 步骤的时限。UdsClient 收到 NRC 0x78 后按 P2* 续期，一次请求最长等 <see cref="UdsClient.MaxRequestDurationMs"/>；
    /// 步骤时限比它短时，ECU 还在挂起处理的请求会先被引擎判为超时。每次尝试按这个上限算，
    /// 31 01 + 31 03 两段式步骤算两次请求，再加上重试间隔和 5 s 收尾余量。没有响应时 UdsClient 在 P2 到期就报超时，不会等到这个上限。
    /// </summary>
    public static int UdsStepTimeoutMs(JsonObject p, int p2StarClientMs)
    {
        if (p2StarClientMs <= 0) p2StarClientMs = UdsClient.DefaultP2StarClientMs;
        var attempts = Math.Max(1, p.GetInt("retry_count", 1));
        var delayMs = Math.Max(0, p.GetInt("retry_delay_ms", 0));
        var requests = p.GetBool("uds_start_then_result", false) ? 2 : 1;
        var total = (long)attempts * requests * ((long)UdsClient.MaxRequestDurationMs(p2StarClientMs) + delayMs) + 5000;
        return (int)Math.Min(total, int.MaxValue);
    }
}

/// <summary>
/// 判定表里的取数规则，如 “Byte;4,2”：格式;起始字节,长度。
/// 起始字节从 1 开始数，响应的第 1 个字节是服务号（如 62），所以 22 服务的数据从第 4 字节开始。
/// 长度为 0 或省略表示取到响应末尾。
/// </summary>
public readonly record struct DataSpec(string Format, int Start, int Length)
{
    public static DataSpec Parse(string text)
    {
        var parts = text.Split(';', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2) throw new FormatException($"Data format must be Format;start byte,length. Found '{text}'.");
        var format = parts[0].ToLowerInvariant() switch
        {
            "byte" => "Byte", "float" => "Float", "ascii" => "Ascii", "hex" => "Hex",
            _ => throw new FormatException($"Supported formats are Byte, Float, Ascii, and Hex. Found '{parts[0]}'."),
        };
        var range = parts[1].Split(',', StringSplitOptions.TrimEntries);
        if (range.Length is < 1 or > 2 || !int.TryParse(range[0], out var start) || start < 1)
            throw new FormatException($"Start byte must be a positive integer. Found '{parts[1]}'.");
        var length = 0;
        if (range.Length == 2 && (!int.TryParse(range[1], out length) || length < 0))
            throw new FormatException($"Length must be a nonnegative integer. Found '{range[1]}'.");
        if (format == "Byte" && length is < 1 or > 8) throw new FormatException("Byte length must be between 1 and 8");
        if (format == "Float" && length is not (4 or 8)) throw new FormatException("Float length must be 4 or 8");
        return new DataSpec(format, start, length);
    }

    /// <summary>从响应中切出字节段；长度不足时返回 false。</summary>
    public bool TrySlice(byte[] response, out byte[] slice)
    {
        slice = Array.Empty<byte>();
        var from = Start - 1;
        var count = Length == 0 ? response.Length - from : Length;
        if (from < 0 || count < 1 || from + count > response.Length) return false;
        slice = response.AsSpan(from, count).ToArray();
        return true;
    }

    /// <summary>LabVIEW Array Subset 语义：起始位置合法且有至少 1 字节时，自动截断到响应末尾。</summary>
    public bool TrySliceClamped(byte[] response, out byte[] slice)
    {
        slice = Array.Empty<byte>();
        var from = Start - 1;
        if (from < 0 || from >= response.Length) return false;
        var avail = response.Length - from;
        var count = Length == 0 ? avail : Math.Min(Length, avail);
        if (count < 1) return false;
        slice = response.AsSpan(from, count).ToArray();
        return true;
    }

    /// <summary>数值：Byte 为大端无符号整数，Float 为大端 IEEE 754。</summary>
    public bool TryNumber(byte[] response, out double value)
    {
        value = double.NaN;
        if (!TrySlice(response, out var s)) return false;
        switch (Format)
        {
            case "Float" when s.Length == 4:
                value = System.Buffers.Binary.BinaryPrimitives.ReadSingleBigEndian(s);
                return true;
            case "Float" when s.Length == 8:
                value = System.Buffers.Binary.BinaryPrimitives.ReadDoubleBigEndian(s);
                return true;
            case "Byte" or "Hex" when s.Length <= 8:
                ulong n = 0;
                foreach (var b in s) n = (n << 8) | b;
                value = n;
                return true;
            default:
                return false;
        }
    }

    /// <summary>字符串：Ascii 去掉首尾空白和 0x00；其余格式为 “AA BB CC”。</summary>
    public bool TryText(byte[] response, out string text)
    {
        text = "";
        if (!TrySlice(response, out var s)) return false;
        text = Format == "Ascii" ? Encoding.ASCII.GetString(s).Trim('\0', ' ') : ScriptFormat.Hex(s);
        return true;
    }

    public override string ToString() => Length == 0 ? $"{Format};{Start}" : $"{Format};{Start},{Length}";
}

/// <summary>分组表里的一步。加载整份脚本和在编辑器里调试单步都用它。</summary>
public sealed record ScriptStep(string Function, string Type, string Command,
    string Min = "", string Max = "", string Unit = "", string Parameter = "",
    string RetrySpec = "", string RetryDelay = "");

/// <summary>读取表格脚本，生成测试项列表。</summary>
public static partial class ExcelScriptLoader
{
    private sealed record DictEntry(string Request, string Expect);
    private sealed record JudgeF(string Data, double Factor, double Offset, double? Min, double? Max, string Unit, string Name)
    {
        /// <summary>原有工作簿里这条判定的出处（工作表、行号、原始取数写法）。</summary>
        public string Source { get; init; } = "";
        public bool Signed { get; init; }
        public string Tag { get; init; } = "";
    }
    private sealed record JudgeS(string Data, string Expected, string Name)
    {
        public string Source { get; init; } = "";
        public string Tag { get; init; } = "";
    }
    private sealed record AiJudgeEntry(string Signal, int AiIndex, double Factor, double Offset, string MinText, string MaxText, string Unit);

    /// <summary>Config、指令字典和判定表的内容。</summary>
    private sealed class Tables
    {
        public Dictionary<string, string> Config { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool HasConfig { get; set; }
        public Dictionary<string, DictEntry> Dict { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<JudgeF>> JudgeF { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<JudgeS>> JudgeS { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<AiJudgeEntry> AiJudgeF { get; } = new();
        /// <summary>_Cyc1 ~ _Cyc5 的发送周期（ms），可在 Config 表里用 Cyc1 ~ Cyc5 修改。</summary>
        public int[] CycleMs { get; } = { 100, 200, 500, 1000, 2000 };
        /// <summary>CAN 步骤等待响应的时限（ms），Config 表的 CanTimeoutMs。</summary>
        public int CanTimeoutMs { get; set; } = 1000;
    }

    /// <param name="path">脚本文件（.xlsx）。</param>
    /// <param name="profiles">已加载的产品配置；脚本的 Config 表指定用哪一个。</param>
    /// <param name="bench">台架配置。只有直接读取原有台架工作簿时用到：UDS 节点、DBC 等资料来自这里。</param>
    public static TestScript Load(string path, IReadOnlyList<ProductProfile> profiles, Bench.BenchConfig? bench = null,
        ProductProfile? currentProfile = null, TestKind? currentKind = null)
    {
        if (string.Equals(System.IO.Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
            return FigKeySequenceLoader.LoadJson(path, profiles, currentProfile, currentKind);
        // 允许脚本同时在 Excel 里打开
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var wb = new XLWorkbook(stream);
        if (IsOriginalWorkbook(wb)) return LoadOriginal(path, wb, profiles, bench);
        if (FigKeyWorkbook.TryRead(wb) is { } figKey) return FigKeySequenceLoader.Load(path, figKey, profiles, currentProfile, currentKind);
        var errors = new List<string>();
        var warnings = new List<string>();
        var tables = ReadTables(wb, errors);
        var config = tables.Config;

        if (!tables.HasConfig) errors.Add($"Missing worksheet '{ScriptFormat.ConfigSheet}' for the product and test type");
        ProductProfile? profile = null;
        if (config.TryGetValue("Product", out var productText) && productText.Length > 0)
        {
            profile = FindProfile(profiles, productText);
            if (profile is null)
                errors.Add($"Unknown Product '{productText}' in Config. Available products: {string.Join(", ", profiles.Select(p => p.Id))}");
        }
        else if (tables.HasConfig) errors.Add("Config is missing Product");

        var kind = TestKind.EE;
        if (config.TryGetValue("TestKind", out var kindText) && kindText.Length > 0)
        {
            if (!Enum.TryParse(kindText, true, out kind)) errors.Add($"TestKind '{kindText}' in Config must be EE, EMC, or DV");
        }
        else if (tables.HasConfig) errors.Add("Config is missing TestKind (EE, EMC, or DV)");

        // ---- TestGroup ----
        var groups = new List<(string Name, double Order, int Row)>();
        if (wb.TryGetWorksheet(ScriptFormat.GroupSheet, out var groupSheet))
        {
            var cols = Header(groupSheet);
            foreach (var row in groupSheet.RowsUsed().Skip(1))
            {
                var name = Cell(row, cols, "Part Group", 1);
                if (name.Length == 0 || name.StartsWith('#')) continue;
                if (!ScriptFormat.IsChecked(Cell(row, cols, "TEST?", 3))) continue;
                // Sequence 为数字时按数字排序；不是数字（或留空）时按表格里的先后顺序
                var seq = Cell(row, cols, "Sequence", 2);
                var order = double.TryParse(seq, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.MaxValue;
                groups.Add((name, order, row.RowNumber()));
            }
            if (groups.Count == 0 && kind != TestKind.DV)
                errors.Add($"No enabled groups in {ScriptFormat.GroupSheet}. Mark TEST? with √ to enable a group.");
        }
        else errors.Add($"Missing group list worksheet '{ScriptFormat.GroupSheet}'");

        // ---- 各分组表 ----
        var items = new List<TestItemDefinition>();
        var sources = new Dictionary<string, (string Sheet, int Row)>(StringComparer.OrdinalIgnoreCase);
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var enabledGroups = new List<string>();
        foreach (var (groupName, _, _) in groups.OrderBy(g => g.Order).ThenBy(g => g.Row))
        {
            if (!wb.TryGetWorksheet(groupName, out var sheet))
            {
                errors.Add($"Group '{groupName}' in {ScriptFormat.GroupSheet} has no matching worksheet");
                continue;
            }
            enabledGroups.Add(groupName);
            var cols = Header(sheet);
            var step = 0;
            foreach (var row in sheet.RowsUsed().Skip(1))
            {
                var function = Cell(row, cols, "Function", 1);
                var type = Cell(row, cols, "Type", 2);
                var command = Cell(row, cols, "Command", 3);
                // 以 # 开头的行是注释，不执行
                if (type.Length == 0 || type.StartsWith('#') || function.StartsWith('#') || command.StartsWith('#')) continue;
                step++;
                var where = $"{groupName} row {row.RowNumber()}";
                try
                {
                    var definition = new ScriptStep(function, type, command, Cell(row, cols, "Limit(Min.)", 0), Cell(row, cols, "Limit(Max.)", 0),
                        Cell(row, cols, "Unit", 0), Cell(row, cols, "Parameter", 0));
                    var item = BuildItem(definition, where, profile, kind, tables, errors);
                    if (item is null) continue;
                    item.Group = groupName;
                    // 行里的 TEST? 列决定默认是否勾选；没有这一列时默认全部勾选
                    item.DefaultSelected = !cols.ContainsKey("TEST?") || ScriptFormat.IsChecked(Cell(row, cols, "TEST?", 0));
                    var id = Cell(row, cols, "ID", 0);
                    if (id.Length > 0) item.Id = id;
                    else if (item.Executor.StartsWith("script.", StringComparison.Ordinal)) item.Id = $"{groupName}-{step:00}";
                    var baseId = item.Id;
                    for (var n = 2; !usedIds.Add(item.Id); n++) item.Id = $"{baseId}#{n}";    // 同一测试项在序列里出现多次
                    sources[item.Id] = (groupName, row.RowNumber());
                    items.Add(item);
                }
                catch (FormatException e)
                {
                    errors.Add($"{where}: {e.Message}");
                }
            }
            if (step == 0) warnings.Add($"Group '{groupName}' has no executable steps");
        }

        if (errors.Count > 0)
            throw new ScriptFormatException($"Script {System.IO.Path.GetFileName(path)} has {errors.Count} issues:\n" + string.Join("\n", errors.Select(e => "  · " + e)));
        if (items.Count == 0)
        {
            if (kind != TestKind.DV) throw new ScriptFormatException($"Script {System.IO.Path.GetFileName(path)} has no executable steps");
            warnings.Add("The DV/PV sequence is empty. Test skipped.");
        }

        return new TestScript
        {
            Path = path, Name = System.IO.Path.GetFileName(path), ProductId = profile!.Id, TestKind = kind,
            Items = items, Groups = enabledGroups, Warnings = warnings, Sources = sources,
        };
    }

    /// <summary>
    /// 只把一步转成测试项（编辑器里“发送选中行”用）。用脚本里的指令字典和判定表，
    /// 但不要求整份脚本没有问题：别处的格式错误不影响调试这一步。
    /// </summary>
    /// <param name="fallbackProfile">脚本的 Config 表没写产品或写错时使用的产品。</param>
    public static TestItemDefinition BuildStep(string path, IReadOnlyList<ProductProfile> profiles, ProductProfile? fallbackProfile, ScriptStep step, Bench.BenchConfig? bench = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var wb = new XLWorkbook(stream);
        var original = IsOriginalWorkbook(wb);
        var labViewMode = bench?.EnableLabViewSteps == true;
        var tables = ReadTables(wb, new List<string>(), original, labViewMode);
        return BuildStepFromTables(tables, profiles, fallbackProfile, step, original, bench);
    }

    /// <summary>直接从内存中的 <see cref="ScriptDocument"/> 解析并构造单步（编辑器调试用，避免落盘重写临时工作簿）。</summary>
    public static TestItemDefinition BuildStep(ScriptDocument document, IReadOnlyList<ProductProfile> profiles, ProductProfile? fallbackProfile, ScriptStep step, Bench.BenchConfig? bench = null)
    {
        var original = document.Find(ScriptFormat.ConfigSheet) is null && document.Find(ScriptFormat.GroupSheet) is not null && document.Find("CAN-Diag") is not null;
        var labViewMode = bench?.EnableLabViewSteps == true;
        var tables = ReadTables(document, new List<string>(), original, labViewMode);
        return BuildStepFromTables(tables, profiles, fallbackProfile, step, original, bench);
    }

    private static TestItemDefinition BuildStepFromTables(Tables tables, IReadOnlyList<ProductProfile> profiles, ProductProfile? fallbackProfile, ScriptStep step,
        bool original = false, Bench.BenchConfig? bench = null)
    {
        if (original)
        {
            var labViewMode = bench?.EnableLabViewSteps == true;
            var built = BuildOriginalItem("Debug", 0, step, tables, bench, dbc: null, dbcProblem: "DBC file is not loaded in single-step debug", labViewMode);
            if (IsUnavailable(built))
                throw new ScriptFormatException(built.Params.GetString("reason", "This step cannot be executed"));
            built.Id = "DEBUG";
            return built;
        }
        var profile = (tables.Config.TryGetValue("Product", out var product) ? FindProfile(profiles, product) : null) ?? fallbackProfile;
        var kind = tables.Config.TryGetValue("TestKind", out var kindText) && Enum.TryParse<TestKind>(kindText, true, out var k) ? k : TestKind.EE;
        var errors = new List<string>();
        TestItemDefinition? item;
        try { item = BuildItem(step, "This Step", profile, kind, tables, errors); }
        catch (FormatException e) { throw new ScriptFormatException(e.Message); }
        if (errors.Count > 0) throw new ScriptFormatException(string.Join("\n", errors));
        if (item is null) throw new ScriptFormatException("Enter Product in Config to select a product");
        if (item.Id.Length == 0) item.Id = "DEBUG";
        item.Group = "Debug";
        return item;
    }

    private static ProductProfile? FindProfile(IReadOnlyList<ProductProfile> profiles, string text) =>
        profiles.FirstOrDefault(p => p.Id.Equals(text, StringComparison.OrdinalIgnoreCase))
        ?? profiles.FirstOrDefault(p => p.DisplayName.Equals(text, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<IXLWorksheet> Sheets(XLWorkbook wb, string[] names)
    {
        foreach (var name in names)
            if (wb.TryGetWorksheet(name, out var ws)) yield return ws;
    }

    /// <summary>判定表里 “指令名 for 标签” 的写法（样板表格的习惯）：同一条指令的多个判定项各占一行。</summary>
    private static (string Message, string Label) SplitJudgeName(string name)
    {
        var i = name.IndexOf(" for ", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? (name[..i].Trim(), name[(i + 5)..].Trim()) : (name, "");
    }

    /// <summary>
    /// 原有工作簿的取数规则从 0 开始数字节（如 Read_RTC 的 “Byte;4,1” 期望 01，对应响应 71 03 03 32 01），
    /// 程序内部从 1 开始数，读入时把起始字节加 1。指令名前的 “F@” 表示按浮点数解析；
    /// 在 LabVIEW 扩展模式下同时识别 “I8@ / I16@ / I32@ / U8@ / U16@ / U32@” 有/无符号整型前缀。
    /// </summary>
    private static (string Name, string Data, bool Signed, string Tag) NormalizeOriginalJudge(string name, string data, bool labViewMode)
    {
        var isFloat = name.StartsWith("F@", StringComparison.OrdinalIgnoreCase);
        var isSigned = false;
        var tag = "";
        if (isFloat) name = name[2..].Trim();
        else if (labViewMode)
        {
            var at = name.IndexOf('@');
            if (at > 0)
            {
                tag = name[..at].Trim();
                name = name[(at + 1)..].Trim();
                var upper = tag.ToUpperInvariant();
                isSigned = !upper.Equals("I16_F", StringComparison.Ordinal) &&
                           (upper.StartsWith("I8", StringComparison.Ordinal) ||
                            upper.StartsWith("I16", StringComparison.Ordinal) ||
                            upper.StartsWith("I32", StringComparison.Ordinal) ||
                            upper.StartsWith("S8", StringComparison.Ordinal) ||
                            upper.StartsWith("S16", StringComparison.Ordinal) ||
                            upper.StartsWith("S32", StringComparison.Ordinal) ||
                            upper == "S");
            }
            if (name.StartsWith("DCAN(U)::DCAN(U)::", StringComparison.OrdinalIgnoreCase))
                name = name["DCAN(U)::".Length..];
        }
        var parts = data.Split(';', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2) return (name, data, isSigned, tag);
        var range = parts[1].Split(',', StringSplitOptions.TrimEntries);
        if (range.Length is < 1 or > 2 || !int.TryParse(range[0], out var start) || start < 0) return (name, data, isSigned, tag);
        var format = isFloat && range.Length == 2 && range[1] is "4" or "8" ? "Float" : parts[0];
        if (labViewMode && tag.Length > 0 && format.Equals("Byte", StringComparison.OrdinalIgnoreCase))
        {
            var upperTag = tag.ToUpperInvariant();
            if (upperTag == "ASC" ||
                upperTag.StartsWith("ASC|", StringComparison.Ordinal) ||
                upperTag.StartsWith("CC|", StringComparison.Ordinal) ||
                upperTag.StartsWith("M|", StringComparison.Ordinal))
            {
                format = "Ascii";
            }
            else if (upperTag.StartsWith("CN|", StringComparison.Ordinal))
            {
                format = "Hex";
            }
        }
        return (name, range.Length == 2 ? $"{format};{start + 1},{range[1]}" : $"{format};{start + 1}", isSigned, tag);
    }

    /// <param name="original">原有台架工作簿：指令字典没有表头，取数规则从 0 开始数，表里的问题记为告警而不是加载失败。</param>
    private static Tables ReadTables(XLWorkbook wb, List<string> errors, bool original = false, bool labViewMode = false)
    {
        var t = new Tables();
        if (wb.TryGetWorksheet(ScriptFormat.ConfigSheet, out var configSheet))
        {
            t.HasConfig = true;
            foreach (var row in configSheet.RowsUsed())
            {
                var key = Text(row.Cell(1));
                if (key.Length > 0) t.Config[key] = Text(row.Cell(2));
            }
        }
        ValidateTimingConfig(t, errors);

        foreach (var sheet in Sheets(wb, ScriptFormat.DictSheets))
        {
            if (original)
            {
                foreach (var row in sheet.RowsUsed())
                    AddDictEntry(t, Text(row.Cell(1)), Text(row.Cell(2)), Text(row.Cell(3)), original: true);
                continue;
            }
            var cols = Header(sheet);
            foreach (var row in sheet.RowsUsed().Skip(1))
                AddDictEntry(t, Cell(row, cols, "UDS Message", 1), Cell(row, cols, "Command", 2), Cell(row, cols, "Respond", 3), original: false);
        }

        foreach (var sheet in Sheets(wb, ScriptFormat.JudgeFSheets))
        {
            var cols = Header(sheet);
            foreach (var row in sheet.RowsUsed().Skip(1))
                AddJudgeFEntry(t, sheet.Name, row.RowNumber(), Cell(row, cols, "UDS Message", 1), Cell(row, cols, "UDS DATA", 2),
                    Cell(row, cols, "Factor", 3), Cell(row, cols, "Offset", 4), Cell(row, cols, "Min.", 5), Cell(row, cols, "Max.", 6),
                    Cell(row, cols, "Unit", 7), Cell(row, cols, "Name", 0), errors, original, labViewMode);
        }

        foreach (var sheet in Sheets(wb, ScriptFormat.JudgeSSheets))
        {
            var cols = Header(sheet);
            foreach (var row in sheet.RowsUsed().Skip(1))
                AddJudgeSEntry(t, sheet.Name, row.RowNumber(), Cell(row, cols, "UDS Message", 1), Cell(row, cols, "UDS DATA", 2),
                    Cell(row, cols, "Expected Result", 3), Cell(row, cols, "Name", 0), errors, original, labViewMode,
                    original ? Cell(row, cols, "Unit", 5) : "");
        }

        foreach (var sheet in Sheets(wb, ScriptFormat.AiJudgeFSheets))
        {
            var cols = Header(sheet);
            foreach (var row in sheet.RowsUsed().Skip(1))
            {
                var signal = Cell(row, cols, "Signal", 1);
                if (signal.Length == 0 || signal.StartsWith('#')) continue;
                var idxText = Cell(row, cols, "AI Index", 2);
                int.TryParse(idxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aiIdx);
                var factorText = Cell(row, cols, "Factor", 3);
                var factor = double.TryParse(factorText, NumberStyles.Float, CultureInfo.InvariantCulture, out var fv) ? fv : 1;
                var offsetText = Cell(row, cols, "Offset", 4);
                var offset = double.TryParse(offsetText, NumberStyles.Float, CultureInfo.InvariantCulture, out var ov) ? ov : 0;
                t.AiJudgeF.Add(new AiJudgeEntry(
                    signal, aiIdx, factor, offset,
                    Cell(row, cols, "Min.", 5), Cell(row, cols, "Max.", 6), Cell(row, cols, "Unit", 7)));
            }
        }
        return t;
    }

    private static Tables ReadTables(ScriptDocument doc, List<string> errors, bool original = false, bool labViewMode = false)
    {
        var t = new Tables();
        if (doc.Find(ScriptFormat.ConfigSheet) is { } configSheet)
        {
            t.HasConfig = true;
            // ScriptDocument 把第 1 行放在 Columns，其余行放在 Rows
            if (configSheet.Columns.Count > 0)
            {
                var k = configSheet.Columns[0].Trim();
                var v = configSheet.Columns.Count > 1 ? configSheet.Columns[1].Trim() : "";
                if (k.Length > 0) t.Config[k] = v;
            }
            foreach (var row in configSheet.Rows)
            {
                if (row.Count == 0) continue;
                var k = row[0].Trim();
                var v = row.Count > 1 ? row[1].Trim() : "";
                if (k.Length > 0) t.Config[k] = v;
            }
        }
        ValidateTimingConfig(t, errors);

        foreach (var sheet in doc.Sheets.Where(s => ScriptFormat.DictSheets.Contains(s.Name, StringComparer.OrdinalIgnoreCase)))
        {
            if (original)
            {
                AddDictEntry(t, SheetCell(sheet.Columns, 0), SheetCell(sheet.Columns, 1), SheetCell(sheet.Columns, 2), original: true);
                foreach (var row in sheet.Rows)
                    AddDictEntry(t, SheetCell(row, 0), SheetCell(row, 1), SheetCell(row, 2), original: true);
                continue;
            }
            var cols = Header(sheet);
            foreach (var row in sheet.Rows)
                AddDictEntry(t, Cell(row, cols, "UDS Message", 1), Cell(row, cols, "Command", 2), Cell(row, cols, "Respond", 3), original: false);
        }

        foreach (var sheet in doc.Sheets.Where(s => ScriptFormat.JudgeFSheets.Contains(s.Name, StringComparer.OrdinalIgnoreCase)))
        {
            var cols = Header(sheet);
            for (var r = 0; r < sheet.Rows.Count; r++)
            {
                var row = sheet.Rows[r];
                AddJudgeFEntry(t, sheet.Name, r + 2, Cell(row, cols, "UDS Message", 1), Cell(row, cols, "UDS DATA", 2),
                    Cell(row, cols, "Factor", 3), Cell(row, cols, "Offset", 4), Cell(row, cols, "Min.", 5), Cell(row, cols, "Max.", 6),
                    Cell(row, cols, "Unit", 7), Cell(row, cols, "Name", 0), errors, original, labViewMode);
            }
        }

        foreach (var sheet in doc.Sheets.Where(s => ScriptFormat.JudgeSSheets.Contains(s.Name, StringComparer.OrdinalIgnoreCase)))
        {
            var cols = Header(sheet);
            for (var r = 0; r < sheet.Rows.Count; r++)
            {
                var row = sheet.Rows[r];
                AddJudgeSEntry(t, sheet.Name, r + 2, Cell(row, cols, "UDS Message", 1), Cell(row, cols, "UDS DATA", 2),
                    Cell(row, cols, "Expected Result", 3), Cell(row, cols, "Name", 0), errors, original, labViewMode,
                    original ? Cell(row, cols, "Unit", 5) : "");
            }
        }

        foreach (var sheet in doc.Sheets.Where(s => ScriptFormat.AiJudgeFSheets.Contains(s.Name, StringComparer.OrdinalIgnoreCase)))
        {
            var cols = Header(sheet);
            foreach (var row in sheet.Rows)
            {
                var signal = Cell(row, cols, "Signal", 1);
                if (signal.Length == 0 || signal.StartsWith('#')) continue;
                var idxText = Cell(row, cols, "AI Index", 2);
                int.TryParse(idxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aiIdx);
                var factorText = Cell(row, cols, "Factor", 3);
                var factor = double.TryParse(factorText, NumberStyles.Float, CultureInfo.InvariantCulture, out var fv) ? fv : 1;
                var offsetText = Cell(row, cols, "Offset", 4);
                var offset = double.TryParse(offsetText, NumberStyles.Float, CultureInfo.InvariantCulture, out var ov) ? ov : 0;
                t.AiJudgeF.Add(new AiJudgeEntry(
                    signal, aiIdx, factor, offset,
                    Cell(row, cols, "Min.", 5), Cell(row, cols, "Max.", 6), Cell(row, cols, "Unit", 7)));
            }
        }
        return t;
    }

    private static void ValidateTimingConfig(Tables t, List<string> errors)
    {
        for (var i = 0; i < t.CycleMs.Length; i++)
        {
            if (!t.Config.TryGetValue($"Cyc{i + 1}", out var text) || text.Length == 0) continue;
            if (int.TryParse(text, out var ms) && ms >= 1) t.CycleMs[i] = ms;
            else errors.Add($"Cyc{i + 1} in Config must be a positive integer in milliseconds. Found '{text}'.");
        }
        if (t.Config.TryGetValue("CanTimeoutMs", out var timeoutText) && timeoutText.Length > 0)
        {
            if (int.TryParse(timeoutText, out var ms) && ms >= 1) t.CanTimeoutMs = ms;
            else errors.Add($"CanTimeoutMs in Config must be a positive integer. Found '{timeoutText}'.");
        }
    }

    private static void AddDictEntry(Tables t, string name, string request, string respond, bool original)
    {
        if (name.Length == 0 || name.StartsWith('#')) return;
        if (original && (name.Equals("CAN Message", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("UDS Message", StringComparison.OrdinalIgnoreCase))) return;
        t.Dict[name] = new DictEntry(request, respond == "/" ? "" : respond);
    }

    private static void AddJudgeFEntry(Tables t, string sheetName, int rowNumber, string rawName, string data,
        string factorText, string offsetText, string minText, string maxText, string unit, string display,
        List<string> errors, bool original, bool labViewMode = false)
    {
        var (name, label) = SplitJudgeName(rawName);
        if (name.Length == 0 || name.StartsWith('#')) return;
        var where = $"{sheetName} row {rowNumber}";
        var written = data;
        var isSigned = false;
        var tag = "";
        if (original) (name, data, isSigned, tag) = NormalizeOriginalJudge(name, data, labViewMode);
        try { DataSpec.Parse(data); }
        catch (FormatException e) { errors.Add($"{where}: {e.Message}"); return; }
        if (!t.JudgeF.TryGetValue(name, out var list)) t.JudgeF[name] = list = new List<JudgeF>();
        list.Add(new JudgeF(data,
            ParseNumber(factorText, "Factor", where, errors) ?? 1,
            ParseNumber(offsetText, "Offset", where, errors) ?? 0,
            ParseNumber(minText, "Min.", where, errors),
            ParseNumber(maxText, "Max.", where, errors),
            unit, display.Length > 0 ? display : label.Length > 0 || !original ? label : name)
        { Source = original ? $"{where} {written}" : "", Signed = isSigned, Tag = tag });
    }

    private static void AddJudgeSEntry(Tables t, string sheetName, int rowNumber, string rawName, string data,
        string expected, string display, List<string> errors, bool original, bool labViewMode = false, string unit = "")
    {
        var (name, label) = SplitJudgeName(rawName);
        if (name.Length == 0 || name.StartsWith('#')) return;
        var where = $"{sheetName} row {rowNumber}";
        var written = data;
        var tag = "";
        if (original) (name, data, _, tag) = NormalizeOriginalJudge(name, data, labViewMode);
        if (original && labViewMode && expected.Length == 0 && unit.Equals("bool", StringComparison.OrdinalIgnoreCase))
            expected = "bool";
        try { DataSpec.Parse(data); }
        catch (FormatException e) { errors.Add($"{where}: {e.Message}"); return; }
        if (!t.JudgeS.TryGetValue(name, out var list)) t.JudgeS[name] = list = new List<JudgeS>();
        list.Add(new JudgeS(data, expected, display.Length > 0 ? display : label.Length > 0 || !original ? label : name)
        { Source = original ? $"{where} {written}" : "", Tag = tag });
    }

    private static Dictionary<string, int> Header(ScriptSheet sheet)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var c = 0; c < sheet.Columns.Count; c++)
        {
            var name = sheet.Columns[c].Trim();
            if (name.Length > 0) map.TryAdd(name, c + 1);
        }
        return map;
    }

    private static string SheetCell(IReadOnlyList<string> row, int zeroBasedIndex) =>
        zeroBasedIndex >= 0 && zeroBasedIndex < row.Count ? row[zeroBasedIndex].Trim() : "";

    private static string Cell(IReadOnlyList<string> row, Dictionary<string, int> cols, string name, int fallbackColumn)
    {
        var column = cols.TryGetValue(name, out var c) ? c : fallbackColumn;
        return column <= 0 ? "" : SheetCell(row, column - 1);
    }

    private static JsonObject ParseParameter(string parameter)
    {
        if (parameter.Length == 0) return new JsonObject();
        try { return JsonNode.Parse(parameter) as JsonObject ?? throw new FormatException(); }
        catch (Exception e) when (e is System.Text.Json.JsonException or FormatException)
        {
            throw new FormatException($"Parameter must be a JSON object such as {{\"count\": 3}}. Found '{parameter}'.");
        }
    }

    private static TestItemDefinition? BuildItem(ScriptStep step, string where, ProductProfile? profile, TestKind kind, Tables tables, List<string> errors)
    {
        var category = kind == TestKind.DV ? TestCategory.DV : TestCategory.EE;
        var (function, type, command) = (step.Function, step.Type, step.Command);

        // Wait：秒数写在 Command 里（5 或样板表格的 Wait_5），也可以直接写在 Type 里（Wait_5）
        if (type.Equals(ScriptFormat.TypeWait, StringComparison.OrdinalIgnoreCase) || type.StartsWith("Wait_", StringComparison.OrdinalIgnoreCase))
        {
            var secondsText = type.Contains('_') ? type[(type.IndexOf('_') + 1)..] : command;
            if (secondsText.StartsWith("Wait_", StringComparison.OrdinalIgnoreCase)) secondsText = secondsText[5..];
            if (!double.TryParse(secondsText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || !double.IsFinite(seconds) || seconds < 0)
                throw new FormatException($"Wait time must be a finite nonnegative number. Found '{secondsText}'.");
            return new TestItemDefinition
            {
                Name = function.Length > 0 ? function : $"Wait {seconds:0.###} s", Category = category, Executor = ScriptFormat.WaitExecutor,
                Description = "Script step: Wait", Acceptance = "Pass when the wait completes",
                Params = new JsonObject { ["seconds"] = seconds, ["src_type"] = type, ["src_command"] = command, ["src_dict_command"] = "", ["src_dict_response"] = "" }, TimeoutMs = (int)(seconds * 1000) + 5000,
            };
        }

        if (type.Equals(ScriptFormat.TypeItem, StringComparison.OrdinalIgnoreCase))
        {
            if (profile is null) return null;       // 产品不明，已在 Config 处报错
            var source = profile.FindItem(command) ?? throw new FormatException($"Product {profile.Id} has no test item '{command}'");
            var item = source.Clone();
            if (item.Executor == SequenceConnection.Executor) item.Category = category;
            if (function.Length > 0) item.Name = function;
            foreach (var kv in ParseParameter(step.Parameter)) item.Params[kv.Key] = kv.Value?.DeepClone();
            return item;
        }

        if (!ScriptStepType.TryParse(type, out var st))
            throw new FormatException($"Unsupported Type '{type}'. Use Item, Wait, UDS, CAN1, CANFD1, or CANFDB1 (channels 1–8). " +
                                      "Add _Cyc1 through _Cyc5 for cyclic CAN transmission or _Judge_F / _Judge_S for response evaluation. Use CAN_CycOff to stop cyclic messages.");

        if (st.Family == StepFamily.CanCycleOff)
        {
            return new TestItemDefinition
            {
                Name = function.Length > 0 ? function : st.Channel == 0 ? "Stop All Cyclic Messages" : $"Stop CAN{st.Channel} Cyclic Messages",
                Category = category, Executor = ScriptFormat.CanOffExecutor,
                Description = "Script step: Stop cyclic CAN messages", Acceptance = "Pass on execution",
                Params = new JsonObject { ["channel"] = st.Channel, ["src_type"] = type, ["src_command"] = command, ["src_dict_command"] = "", ["src_dict_response"] = "" },
            };
        }

        if (command.Length == 0) throw new FormatException("Command is blank. Enter a dictionary command name or the message itself.");
        // Command 可以是字典里的名字，也可以直接写报文
        var inDict = tables.Dict.TryGetValue(command, out var entry);
        var request = inDict ? entry!.Request : command;
        var expect = inDict ? entry!.Expect : "";
        var overrides = ParseParameter(step.Parameter);

        var judges = new JsonArray();
        if (st.Judge == 'F')
        {
            if (!tables.JudgeF.TryGetValue(command, out var list))
                throw new FormatException($"_Judge_F requires an evaluation row for '{command}' in the numeric table ({ScriptFormat.JudgeFSheet})");
            // 步骤行自己写了上下限 / 单位时，覆盖判定表里的值
            var min = ParseNumber(step.Min, "Limit(Min.)", where, errors);
            var max = ParseNumber(step.Max, "Limit(Max.)", where, errors);
            foreach (var j in list)
            {
                var o = new JsonObject
                {
                    ["kind"] = "F", ["data"] = j.Data, ["factor"] = j.Factor, ["offset"] = j.Offset,
                    ["unit"] = step.Unit.Length > 0 ? step.Unit : j.Unit, ["name"] = j.Name.Length > 0 ? j.Name : $"{command} {j.Data}",
                };
                if (j.Signed) o["signed"] = true;
                if ((min ?? j.Min) is double lo) o["min"] = lo;
                if ((max ?? j.Max) is double hi) o["max"] = hi;
                if (j.Source.Length > 0) o["src"] = j.Source;
                judges.Add(o);
            }
        }
        else if (st.Judge == 'S')
        {
            if (!tables.JudgeS.TryGetValue(command, out var list))
                throw new FormatException($"_Judge_S requires an evaluation row for '{command}' in the string table ({ScriptFormat.JudgeSSheet})");
            foreach (var j in list)
            {
                var o = new JsonObject
                {
                    ["kind"] = "S", ["data"] = j.Data, ["expected"] = j.Expected, ["name"] = j.Name.Length > 0 ? j.Name : $"{command} {j.Data}",
                };
                if (j.Source.Length > 0) o["src"] = j.Source;
                judges.Add(o);
            }
        }

        TestItemDefinition result;
        if (st.Family == StepFamily.Uds)
        {
            if (CanMessage.LooksLike(request))
                throw new FormatException($"'{command}' is a CAN frame (ID:DATA). Use a CAN Type such as CAN1, CANFD1, or CANFDB1.");
            byte[] requestBytes;
            try { requestBytes = ScriptFormat.ParseHex(request); }
            catch (FormatException)
            {
                throw new FormatException(inDict
                    ? $"The dictionary request '{request}' for command '{command}' is not valid hex"
                    : $"'{command}' is neither a dictionary command nor a valid hex request");
            }
            if (expect.Length > 0) expect = BytePattern.Parse(expect).ToString();

            result = new TestItemDefinition
            {
                Name = function.Length > 0 ? function : command, Category = category, Executor = ScriptFormat.UdsExecutor,
                Description = $"Script step: Send UDS request {ScriptFormat.Hex(requestBytes)}" + (judges.Count > 0 ? $" and evaluate {judges.Count} values" : ""),
                Acceptance = judges.Count > 0 ? "Positive response with all evaluated values in range or matching expectations" : "Received a positive response",
                Params = new JsonObject { ["request"] = ScriptFormat.Hex(requestBytes), ["expect"] = expect, ["judges"] = judges },
            };
            // UDS2 / UDS3 的数字是节点号。M57 只有一个诊断对象，节点号仅作记录；原有台架工作簿按节点走各自的 DoCAN 通道
            if (st.Node > 0) result.Params["node"] = st.Node;
        }
        else
        {
            CanMessage message;
            try { message = CanMessage.Parse(request); }
            catch (FormatException e)
            {
                throw new FormatException(inDict ? $"Invalid dictionary entry for '{command}': {e.Message}" : $"'{command}' is neither a dictionary command nor a CAN frame in ID:DATA format");
            }
            if (st.Kind == CanFrameKind.Can && message.Data.Length > 8)
                throw new FormatException($"Classical CAN supports up to 8 bytes. '{command}' has {message.Data.Length} bytes. Use CANFD or CANFDB.");
            var respond = "";
            if (expect.Length > 0)
            {
                try { respond = CanRespond.Parse(expect).ToString(); }
                catch (FormatException e) { throw new FormatException($"Respond for '{command}' must be ID or ID:DATA for the expected response: {e.Message}"); }
            }
            if (judges.Count > 0 && respond.Length == 0)
                throw new FormatException($"CAN evaluation requires a response ID. Set Respond for '{command}' in the dictionary (such as 0x7D6 or 0x7D6:62 XX).");
            var period = st.Cycle > 0 ? tables.CycleMs[st.Cycle - 1] : 0;
            var kindName = ScriptStepType.KindName(st.Kind);

            result = new TestItemDefinition
            {
                Name = function.Length > 0 ? function : command, Category = category, Executor = ScriptFormat.CanExecutor,
                Description = $"Script step: CAN{st.Channel} {(period > 0 ? $"Send cyclically every {period} ms" : "Send")} {kindName} frame {message}" +
                              (respond.Length > 0 ? $", wait for {respond}" : "") + (judges.Count > 0 ? $" and evaluate {judges.Count} values" : ""),
                Acceptance = respond.Length == 0 ? "Pass when transmission succeeds" : judges.Count > 0 ? "Pass when the expected response arrives and all checks pass" : "Received the expected response",
                Params = new JsonObject
                {
                    ["channel"] = st.Channel, ["kind"] = kindName, ["message"] = message.ToString(), ["period_ms"] = period,
                    ["respond"] = respond, ["timeout_ms"] = tables.CanTimeoutMs, ["judges"] = judges,
                },
            };
        }

        foreach (var kv in overrides) result.Params[kv.Key] = kv.Value?.DeepClone();
        result.Params.TryAdd("src_type", type);
        result.Params.TryAdd("src_command", command);
        result.Params.TryAdd("src_dict_command", result.Params.GetString("request").Length > 0 ? result.Params.GetString("request") : result.Params.GetString("message"));
        result.Params.TryAdd("src_dict_response", result.Params.GetString("expect").Length > 0 ? result.Params.GetString("expect") : result.Params.GetString("respond"));
        result.TimeoutMs = Math.Max(result.TimeoutMs, result.Params.GetInt("timeout_ms", 0) + 5000);
        // UDS 步骤没有 timeout_ms，按 UdsClient 自己的等待上限给时限（Parameter 里的 retry_count 等覆盖已在上面写入）
        if (result.Executor == ScriptFormat.UdsExecutor)
            result.TimeoutMs = Math.Max(result.TimeoutMs, ScriptFormat.UdsStepTimeoutMs(result.Params, profile?.Diag.P2StarClientMs ?? 0));
        return result;
    }

    // ---- 单元格读取 ----

    /// <summary>表头：列名 → 列号（忽略大小写）。</summary>
    private static Dictionary<string, int> Header(IXLWorksheet sheet)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var first = sheet.FirstRowUsed();
        if (first is null) return map;
        foreach (var cell in first.CellsUsed())
        {
            var name = Text(cell);
            if (name.Length > 0) map.TryAdd(name, cell.Address.ColumnNumber);
        }
        return map;
    }

    /// <summary>按列名取值；表头里没有这个列名时退回到约定的列位置（0 表示没有就返回空）。</summary>
    private static string Cell(IXLRow row, Dictionary<string, int> cols, string name, int fallbackColumn)
    {
        var column = cols.TryGetValue(name, out var c) ? c : fallbackColumn;
        return column <= 0 ? "" : Text(row.Cell(column));
    }

    private static double? Number(IXLRow row, Dictionary<string, int> cols, string name, int fallbackColumn, string where, List<string> errors) =>
        ParseNumber(Cell(row, cols, name, fallbackColumn), name, where, errors);

    private static double? ParseNumber(string text, string name, string where, List<string> errors)
    {
        if (text.Length == 0) return null;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)) return value;
        errors.Add($"{where}: {name} must be a finite number. Found '{text}'.");
        return null;
    }

    private static string Text(IXLCell cell) => ScriptDocument.CellText(cell);
}
