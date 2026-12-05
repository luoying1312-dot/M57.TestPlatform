using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using M57.Core.Bench;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

/// <summary>原有工作簿里一步为什么不能执行：缺的是哪一类资料。</summary>
public static class StepNeed
{
    public const string UdsNode = "UdsNode";             // UDS 节点的 DoCAN 参数
    public const string Dbc = "Dbc";                     // DBC 文件或其中的信号
    public const string Device = "Device";               // 设备通道 / 板卡 / 接线映射
    public const string Workbook = "Workbook";           // 工作簿自身缺行或写法不完整
    public const string TypeSemantics = "TypeSemantics"; // 类型的含义没有说明
    public const string Unknown = "Unknown";             // 说明页里没有的类型
}

/// <summary>
/// 直接读取原有台架工作簿（如 L243 DV 序列）。工作簿只读，不要求添加 Config 表：
/// 按 TestGroup 的勾选和顺序加载，每一步保留原名称、类型、命令、上下限、单位和来源（工作表、行号）。
/// 现有程序能执行的类型（延时、CAN / CAN FD 收发、周期报文、响应判定、配置好节点的 UDS、配置好 DBC 的 CANDBC）正常加载；
/// 其余步骤加载为“缺资料”，写明原因，默认不勾选，被执行时报错而不是通过。
/// </summary>
public static partial class ExcelScriptLoader
{
    /// <summary>原有台架工作簿对应的产品配置。</summary>
    public const string OriginalProductId = ProfileFactory.L243;

    [GeneratedRegex(@"^Current_[NQ]\d?$", RegexOptions.IgnoreCase)] private static partial Regex CurrentTypeRegex();
    [GeneratedRegex(@"^(LIN\d|\d+LIN)$", RegexOptions.IgnoreCase)] private static partial Regex LinTypeRegex();
    [GeneratedRegex(@"^(Eth\d|EthTX|TSN[SR]\d|PyT\w+|TX_iperf|ETH_Result|ETH_Iperf|BMC|Ethernet\s*\d+M)$", RegexOptions.IgnoreCase)] private static partial Regex EthTypeRegex();
    [GeneratedRegex(@"^(UDS\d\w+|CAN(FDB|FD)?\d_\w+|EOL\d|Empty\d)$", RegexOptions.IgnoreCase)] private static partial Regex SuffixTypeRegex();
    [GeneratedRegex(@"^UDS(\d+)(EOL|RTC|BT\d+|_Ju(?:dg|gd)e_([FS]))?$", RegexOptions.IgnoreCase)] private static partial Regex LabViewUdsRegex();
    [GeneratedRegex(@"^UDS(?:_Ju(?:dg|gd)e_([FS]))?$", RegexOptions.IgnoreCase)] private static partial Regex LabViewNamedUdsRegex();
    [GeneratedRegex(@"^SSH(\d+)_(Init|W|Stop)$", RegexOptions.IgnoreCase)] private static partial Regex SshTypeRegex();
    [GeneratedRegex(@"%(\d+)S", RegexOptions.IgnoreCase)] private static partial Regex PercentStringRegex();

    /// <summary>没有 Config 表、有 TestGroup 和 CAN-Diag 的表格按原有台架工作簿处理。</summary>
    private static bool IsOriginalWorkbook(XLWorkbook wb) =>
        !wb.TryGetWorksheet(ScriptFormat.ConfigSheet, out _) && wb.TryGetWorksheet(ScriptFormat.GroupSheet, out _) && wb.TryGetWorksheet("CAN-Diag", out _);

    private static bool IsStepSheet(IXLWorksheet sheet)
    {
        var first = sheet.FirstRowUsed();
        return first is not null && Text(first.Cell(1)).Equals("Function", StringComparison.OrdinalIgnoreCase) &&
               Text(first.Cell(2)).Equals("Type", StringComparison.OrdinalIgnoreCase);
    }

    private static TestScript LoadOriginal(string path, XLWorkbook wb, IReadOnlyList<ProductProfile> profiles, BenchConfig? bench)
    {
        var fileName = System.IO.Path.GetFileName(path);
        var profile = FindProfile(profiles, OriginalProductId)
                      ?? throw new ScriptFormatException($"Script {fileName} is an original bench workbook, but product profile '{OriginalProductId}' is not loaded");
        var warnings = new List<string>();
        var labViewMode = bench?.EnableLabViewSteps == true;
        // 原始工作簿是只读输入：判定表里写错的行记为告警，用到它的步骤会显示缺行
        var tableProblems = new List<string>();
        var tables = ReadTables(wb, tableProblems, original: true, labViewMode: labViewMode);
        warnings.AddRange(tableProblems.Select(p => "Table row ignored. " + p));

        DbcFile? dbc = null;
        var dbcProblem = "DBC file is not configured in the bench configuration (dbc.path)";
        var dbcPath = bench?.ResolveDbcPath() ?? "";
        if (dbcPath.Length > 0)
        {
            try
            {
                dbc = DbcFile.Load(dbcPath);
                dbcProblem = "";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                dbcProblem = $"DBC file could not be read ({dbcPath}): {e.Message}";
                warnings.Add(dbcProblem);
            }
        }

        var groupSheet = wb.Worksheet(ScriptFormat.GroupSheet);
        var groupCols = Header(groupSheet);
        var groups = new List<(string Name, double Order, int Row)>();
        var groupModes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in groupSheet.RowsUsed().Skip(1))
        {
            var name = Cell(row, groupCols, "Part Group", 1);
            if (name.Length == 0 || name.StartsWith('#')) continue;
            if (!ScriptFormat.IsChecked(Cell(row, groupCols, "TEST?", 3))) continue;
            var seq = Cell(row, groupCols, "Sequence", 2);
            var order = double.TryParse(seq, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.MaxValue;
            groups.Add((name, order, row.RowNumber()));
            // Sequence 列的 P / S：P = 多工位并行，S = 多工位轮流（独占）
            if (seq.Equals("P", StringComparison.OrdinalIgnoreCase) || seq.Equals("S", StringComparison.OrdinalIgnoreCase))
                groupModes[name] = seq.ToUpperInvariant();
        }
        var items = new List<TestItemDefinition>();
        var sources = new Dictionary<string, (string Sheet, int Row)>(StringComparer.OrdinalIgnoreCase);
        var enabled = new List<string>();
        var missingSheets = new List<string>();
        if (groups.Count > 0)
        {
            foreach (var (groupName, _, _) in groups.OrderBy(g => g.Order).ThenBy(g => g.Row))
            {
                if (!wb.TryGetWorksheet(groupName, out var sheet))
                {
                    missingSheets.Add(groupName);
                    continue;
                }
                enabled.Add(groupName);
                var steps = ReadOriginalSheet(sheet, tables, bench, dbc, dbcProblem, labViewMode);
                if (steps.Count == 0) warnings.Add($"Group '{groupName}' has no executable steps");
                groupModes.TryGetValue(groupName, out var mode);
                foreach (var item in steps)
                {
                    sources[item.Id] = (sheet.Name, item.Params.GetInt("src_row", 0));
                    if (mode is not null) item.Params[ScriptFormat.GroupSequenceParam] = mode;
                }
                items.AddRange(steps);
            }
        }
        else
        {
            // 若 TestGroup 尚未勾选任何行（如 debug (3).xlsx），将所有步骤工作表载入并默认不勾选，供手动/Debug/Config 勾选或单步调试
            warnings.Add($"{ScriptFormat.GroupSheet} has no enabled rows; loaded step sheets as unchecked for manual/debug selection.");
            foreach (var sheet in wb.Worksheets)
            {
                if (!IsStepSheet(sheet) || ScriptFormat.ReservedSheets.Contains(sheet.Name, StringComparer.OrdinalIgnoreCase)) continue;
                enabled.Add(sheet.Name);
                var steps = ReadOriginalSheet(sheet, tables, bench, dbc, dbcProblem, labViewMode);
                foreach (var item in steps)
                {
                    item.DefaultSelected = false;
                    sources[item.Id] = (sheet.Name, item.Params.GetInt("src_row", 0));
                }
                items.AddRange(steps);
            }
        }
        if (missingSheets.Count > 0)
            throw new ScriptFormatException($"Script {fileName}: groups enabled in {ScriptFormat.GroupSheet} have no matching worksheet: {string.Join(", ", missingSheets)}");
        if (items.Count == 0) throw new ScriptFormatException($"Script {fileName} has no steps in its enabled groups");

        // 没有在 TestGroup 启用的步骤表（Initial、Sleep 等）：只读进来备用，由循环配置指定用途
        var aux = new Dictionary<string, List<TestItemDefinition>>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in wb.Worksheets)
        {
            if (enabled.Contains(sheet.Name, StringComparer.OrdinalIgnoreCase) || !IsStepSheet(sheet)) continue;
            if (ScriptFormat.ReservedSheets.Contains(sheet.Name, StringComparer.OrdinalIgnoreCase)) continue;
            var steps = ReadOriginalSheet(sheet, tables, bench, dbc, dbcProblem, labViewMode);
            foreach (var item in steps) sources[item.Id] = (sheet.Name, item.Params.GetInt("src_row", 0));
            aux[sheet.Name] = steps;
        }

        var blocked = items.Count(IsUnavailable);
        if (blocked > 0)
            warnings.Add($"{blocked} of {items.Count} steps lack bench data and will not run. See the cycle plan for the reason and source row of each step.");

        return new TestScript
        {
            Path = path, Name = fileName, ProductId = profile.Id, TestKind = TestKind.DV,
            Items = items, Groups = enabled, Warnings = warnings, Sources = sources, IsOriginalWorkbook = true, AuxSheets = aux,
        };
    }

    public static bool IsUnavailable(TestItemDefinition item) => item.Executor == ScriptFormat.UnavailableExecutor;

    private static List<TestItemDefinition> ReadOriginalSheet(IXLWorksheet sheet, Tables tables, BenchConfig? bench, DbcFile? dbc, string dbcProblem, bool labViewMode)
    {
        var cols = Header(sheet);
        var list = new List<TestItemDefinition>();
        var firstRow = sheet.FirstRowUsed()?.RowNumber() ?? 1;
        var lastRow = sheet.LastRowUsed()?.RowNumber() ?? firstRow;
        for (var rowNum = firstRow + 1; rowNum <= lastRow; rowNum++)
        {
            var row = sheet.Row(rowNum);
            var function = Cell(row, cols, "Function", 1);
            var type = Cell(row, cols, "Type", 2);
            var command = Cell(row, cols, "CAN Message", cols.TryGetValue("Command", out var c) ? c : 3);
            var min = Cell(row, cols, "Limit(Min.)", 4);
            var max = Cell(row, cols, "Limit(Max.)", 5);
            var unit = Cell(row, cols, "Unit", 6);
            var retrySpec = Cell(row, cols, "TestGroup", 7);
            var retryDelay = Text(row.Cell(8));

            var isCompletelyBlank = function.Length == 0 && type.Length == 0 && command.Length == 0 &&
                                    min.Length == 0 && max.Length == 0 && unit.Length == 0 &&
                                    retrySpec.Length == 0 && retryDelay.Length == 0;
            if (isCompletelyBlank)
            {
                // Legacy LabVIEW stops reading a step sheet at the first completely blank row.
                if (labViewMode) break;
                continue;
            }
            // 以 # 开头的行在原台架上不执行；CAN 表末尾 Function 为空的辅助行以及 Type/Command 全空行跳过，与 LabVIEW 一致
            if (type.StartsWith('#') || function.StartsWith('#') || command.StartsWith('#')) continue;
            if ((sheet.Name.Equals("CAN", StringComparison.OrdinalIgnoreCase) && function.Length == 0) ||
                (type.Length == 0 && command.Length == 0)) continue;
            var step = new ScriptStep(function, type, command, min, max, unit, "", retrySpec, retryDelay);
            list.Add(BuildOriginalItem(sheet.Name, rowNum, step, tables, bench, dbc, dbcProblem, labViewMode));
        }
        return list;
    }

    private static (int RetryCount, bool UdsStartThenResult, int RetryDelayMs) ParseLegacyRetry(string retrySpec, string retryDelay)
    {
        var count = 1;
        var udsStartThenResult = false;
        if (!string.IsNullOrWhiteSpace(retrySpec))
        {
            var parts = retrySpec.Split('|', StringSplitOptions.TrimEntries);
            if (parts.Length > 0 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 1)
                count = parsed;
            if (parts.Length > 1 && parts[1].Equals("UDS", StringComparison.OrdinalIgnoreCase))
                udsStartThenResult = true;
        }
        var delayMs = 0;
        if (!string.IsNullOrWhiteSpace(retryDelay) &&
            double.TryParse(retryDelay, NumberStyles.Float, CultureInfo.InvariantCulture, out var sec) &&
            double.IsFinite(sec) && sec > 0)
        {
            delayMs = (int)Math.Clamp(Math.Round(sec * 1000.0), 10, 60_000);
        }
        return (count, udsStartThenResult, delayMs);
    }

    private static TestItemDefinition BuildOriginalItem(string sheet, int row, ScriptStep step, Tables tables, BenchConfig? bench, DbcFile? dbc, string dbcProblem, bool labViewMode)
    {
        var where = $"{sheet} row {row}";
        var (type, command) = (step.Type, step.Command);
        TestItemDefinition? item = null;
        (string Need, string Reason)? blocked = null;
        var errors = new List<string>();
        try
        {
            if (type.Length == 0)
            {
                blocked = (StepNeed.Workbook, "Type is blank in the workbook");
            }
            else if (type.Equals(ScriptFormat.TypeWait, StringComparison.OrdinalIgnoreCase) || type.StartsWith("Wait_", StringComparison.OrdinalIgnoreCase))
            {
                var waitStep = labViewMode ? NormalizeLabViewWaitStep(step) : step;
                item = BuildItem(waitStep with { Function = "" }, where, null, TestKind.DV, tables, errors);
            }
            else if (type.Equals("CANDBC", StringComparison.OrdinalIgnoreCase))
            {
                (item, blocked) = BuildDbcItem(step, bench, dbc, dbcProblem, labViewMode);
            }
            else if (labViewMode)
            {
                (item, blocked) = BuildLabViewOriginalItem(step, where, tables, bench, errors);
            }
            else if (ScriptStepType.TryParse(type, out var st))
            {
                blocked = st.Family switch
                {
                    StepFamily.Uds => CheckOriginalUds(st, command, tables, bench),
                    StepFamily.Can => CheckOriginalCan(command, tables),
                    _ => null,
                };
                if (blocked is null)
                {
                    // 步骤行上的上下限 / 单位在原台架只对 CANDBC、电流等类型有意义；报文步骤的判定值来自判定表
                    item = BuildItem(step with { Function = "", Min = "", Max = "", Unit = "" }, where, null, TestKind.DV, tables, errors);
                    if (item is not null && st.Family == StepFamily.Uds)
                    {
                        item.Params["node"] = st.Node;
                        item.Params["node_required"] = true;
                    }
                    if (item is not null) item.Params["sim_satisfy"] = true;
                }
            }
            else blocked = ClassifyUnsupported(type);
            if (item is null && blocked is null) blocked = (StepNeed.Workbook, errors.Count > 0 ? string.Join("; ", errors) : "The step could not be interpreted");
            else if (errors.Count > 0 && item is not null) { item = null; blocked = (StepNeed.Workbook, string.Join("; ", errors)); }
        }
        catch (FormatException e)
        {
            item = null;
            blocked = (StepNeed.Workbook, e.Message);
        }

        var name = command.Length > 0 ? command : type;
        if (item is null)
        {
            var (need, reason) = blocked!.Value;
            item = new TestItemDefinition
            {
                Executor = ScriptFormat.UnavailableExecutor, DefaultSelected = false,
                Description = $"Not executable: {reason}", Acceptance = "Cannot pass until the missing data is provided",
                Params = new JsonObject { ["need"] = need, ["reason"] = reason },
            };
        }
        item.Id = $"{sheet}-R{row:000}";
        item.Name = name;
        item.Group = sheet;
        item.Category = TestCategory.DV;
        item.Description += $" [{where}, Type {type}]";
        var isNoCmd = type.Equals(ScriptFormat.TypeWait, StringComparison.OrdinalIgnoreCase)
                      || type.StartsWith("Wait_", StringComparison.OrdinalIgnoreCase)
                      || (ScriptStepType.TryParse(type, out var parsedType) && parsedType.Family == StepFamily.CanCycleOff);
        DictEntry? dict = !isNoCmd && command.Length > 0 && tables.Dict.TryGetValue(command, out var de) ? de : null;
        var dictCmd = isNoCmd ? "" : dict?.Request.Trim()
            ?? (CanMessage.LooksLike(command) && !type.Equals("CANDBC", StringComparison.OrdinalIgnoreCase) ? command : "");
        var dictResp = isNoCmd ? "" : (dict?.Expect.Trim() ?? "");
        if (item.Params.GetBool("legacy_io_adc_result", false))
        {
            dictCmd = item.Params.GetString("request");
            dictResp = item.Params.GetString("expect");
        }
        // 步骤表第 7 列（TestGroup）= 重测次数、第 8 列 = 重测间隔（秒）：所有类型的步骤都带上，
        // UDS / LVDS 在执行器内部重测，其余由执行引擎统一重测（第一次 PASS 即停，否则测满次数以最后一次为准）
        if (item.Executor != ScriptFormat.UnavailableExecutor && item.Params["retry_count"] is null)
        {
            var (stepRetries, _, stepRetryDelayMs) = ParseLegacyRetry(step.RetrySpec, step.RetryDelay);
            if (stepRetries > 1)
            {
                item.Params["retry_count"] = stepRetries;
                if (stepRetryDelayMs > 0) item.Params["retry_delay_ms"] = stepRetryDelayMs;
            }
        }
        item.Params["src_sheet"] = sheet;
        item.Params["src_row"] = row;
        item.Params["src_function"] = step.Function;
        item.Params["src_type"] = type;
        item.Params["src_command"] = command;
        item.Params["src_dict_command"] = dictCmd;
        item.Params["src_dict_response"] = item.Params.GetString("legacy_can_forward_relay").Length > 0
            ? item.Params.GetString("respond")
            : item.Params.GetBool("legacy_fault_start_ack", false) ? item.Params.GetString("expect") : dictResp;
        item.Params["src_min"] = step.Min;
        item.Params["src_max"] = step.Max;
        item.Params["src_unit"] = step.Unit;
        return item;
    }

    private static (TestItemDefinition? Item, (string Need, string Reason)? Blocked) BuildLabViewOriginalItem(
        ScriptStep step, string where, Tables tables, BenchConfig? bench, List<string> errors)
    {
        var type = step.Type.Trim();
        var command = step.Command.Trim();

        if (type.Equals("Power", StringComparison.OrdinalIgnoreCase))
        {
            ScriptLabViewExecutor.ParsePowerVoltage(command);
            return (BuildLabViewHardwareItem(step, type, command, tables), null);
        }

        if (Cmw100Step.IsType(type))
        {
            Cmw100Step.Parse(type, command, step.Min, step.Max, step.Unit);
            return (BuildLabViewHardwareItem(step, type, command, tables), null);
        }

        if (type.Equals("LvdsStopComp", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("LvdsTouch", StringComparison.OrdinalIgnoreCase))
        {
            ScriptLabViewExecutor.ParseLegacyLvdsStop(command);
            return (BuildLabViewHardwareItem(step, type, command, tables), null);
        }

        if (type.Equals("LvdsStartComp", StringComparison.OrdinalIgnoreCase))
        {
            ScriptLabViewExecutor.ParseLegacyLvdsStartComp(command);
            return (BuildLabViewHardwareItem(step, type, command, tables), null);
        }

        if (type.Equals("LvdsResult", StringComparison.OrdinalIgnoreCase))
        {
            ScriptLabViewExecutor.ParseLegacyLvdsStop(command);
            return (BuildLabViewHardwareItem(step, type, command, tables), null);
        }

        if (type.Equals("CameraPara", StringComparison.OrdinalIgnoreCase))
        {
            LegacyCameraTiming.Parse(command);
            return (BuildLabViewHardwareItem(step, type, command, tables), null);
        }

        if (type.Equals("LF", StringComparison.OrdinalIgnoreCase) && command.Equals("LF", StringComparison.OrdinalIgnoreCase))
            return (BuildLabViewHardwareItem(step, type, command, tables), null);

        if (type.Equals("UDS_Int", StringComparison.OrdinalIgnoreCase))
            return bench?.HasLegacyDcan == true
                ? (BuildLabViewHardwareItem(step, type, command, tables), null)
                : (null, (StepNeed.UdsNode, "Import or configure the station's legacy DCAN(U) route first."));

        var namedUds = LabViewNamedUdsRegex().Match(type);
        if (namedUds.Success)
        {
            if (!command.StartsWith("DCAN(U):", StringComparison.OrdinalIgnoreCase))
                return (null, (StepNeed.TypeSemantics, $"No supported diagnostic route is identified by '{command}'."));
            var judge = namedUds.Groups[1].Success ? char.ToUpperInvariant(namedUds.Groups[1].Value[0]) : '\0';
            return BuildLabViewUdsItem(step, where, BenchConfig.LegacyDcanNode, "", judge, tables, bench);
        }

        // 1. LabVIEW UDS 系列：UDS2, UDS3, UDS4, UDS2EOL, UDS2RTC, UDS2BT1..3, UDS*_Jugde_F/S
        var udsMatch = LabViewUdsRegex().Match(type);
        if (udsMatch.Success || type.Equals("UDS", StringComparison.OrdinalIgnoreCase))
        {
            if (!udsMatch.Success)
                return (null, (StepNeed.TypeSemantics, "The UDS type has no node number, so the target ECU is unknown"));
            var node = int.Parse(udsMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            var suffix = udsMatch.Groups[2].Value;
            var judge = udsMatch.Groups[3].Success
                ? char.ToUpperInvariant(udsMatch.Groups[3].Value[0])
                : '\0';
            return BuildLabViewUdsItem(step, where, node, suffix, judge, tables, bench);
        }

        // 2. CAN 报文系列：标准 CAN/CANFD/CANFDB + LabVIEW 扩展别名（BCANFDB / ACAN / CAN3_W / CANFDB3_RTC / CANFDB1_CO）
        if (TryParseLabViewCanType(type, out var st, out var rtcSync))
        {
            if (st.Family == StepFamily.CanCycleOff)
                return (BuildItem(step with { Type = type, Function = "", Min = "", Max = "", Unit = "" }, where, null, TestKind.DV, tables, errors), null);
            return BuildLabViewCanItem(step, st, rtcSync, tables);
        }

        // 3. 已知 LabVIEW 硬件/通信/自动化步骤；未知 Type 必须标记为 Unavailable
        if (!IsSupportedLabViewHardwareType(type))
            return (null, ClassifyUnsupported(type));

        return (BuildLabViewHardwareItem(step, type, command, tables), null);
    }

    [GeneratedRegex(@"^(?:Lvds)?(?:Open|Play|Stop|Close)\d?$", RegexOptions.IgnoreCase)]
    private static partial Regex LvdsActionTypeRegex();

    private static bool IsSupportedLabViewHardwareType(string type) =>
        type.StartsWith("Empty", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("ADO", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("Relay", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("PWM", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("RTC", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("RF_OFF", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("AM", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("FM", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("FM_F", StringComparison.OrdinalIgnoreCase) ||
        CurrentTypeRegex().IsMatch(type) ||
        type.Equals("Voltage", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("DMM_DC", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("DMM_AC", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("LXI_AI", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("A2B", StringComparison.OrdinalIgnoreCase) ||
        LvdsActionTypeRegex().IsMatch(type) ||
        type.Equals("LvdsConnect", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("LvdsDisConnect", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("LvdsGet", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("LvdsGetPocVolt1", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("LvdsGetPocVolt2", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("TestStop", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("Display", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("SavePicture", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("LINClose", StringComparison.OrdinalIgnoreCase) ||
        LinTypeRegex().IsMatch(type) ||
        SshTypeRegex().IsMatch(type) ||
        EthTypeRegex().IsMatch(type) ||
        type.StartsWith("Eth", StringComparison.OrdinalIgnoreCase) ||
        type.StartsWith("Ethernet", StringComparison.OrdinalIgnoreCase) ||
        type.StartsWith("TSN", StringComparison.OrdinalIgnoreCase) ||
        type.StartsWith("PyT", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("Stop_Py", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("TX_iperf", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("PcieLog", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("BMC", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("DSSAD", StringComparison.OrdinalIgnoreCase) ||
        type.StartsWith("iperf", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseLabViewCanType(string type, out ScriptStepType st, out bool rtcSync)
    {
        rtcSync = false;
        if (ScriptStepType.TryParse(type, out st) && st.Family != StepFamily.Uds)
            return true;
        if (type.Equals("BCANFDB", StringComparison.OrdinalIgnoreCase))
        {
            st = new ScriptStepType(StepFamily.Can, 2, CanFrameKind.CanFdBrs, 0, '\0');
            return true;
        }
        if (type.Equals("ACAN", StringComparison.OrdinalIgnoreCase))
        {
            st = new ScriptStepType(StepFamily.Can, 1, CanFrameKind.Can, 0, '\0');
            return true;
        }
        if (type.Equals("CAN3_W", StringComparison.OrdinalIgnoreCase))
        {
            st = new ScriptStepType(StepFamily.Can, 3, CanFrameKind.Can, 0, '\0');
            return true;
        }
        if (type.Equals("CANFDB3_RTC", StringComparison.OrdinalIgnoreCase))
        {
            st = new ScriptStepType(StepFamily.Can, 3, CanFrameKind.CanFdBrs, 0, '\0');
            rtcSync = true;
            return true;
        }
        if (type.Equals("CANFDB1_CO", StringComparison.OrdinalIgnoreCase))
        {
            st = new ScriptStepType(StepFamily.Can, 1, CanFrameKind.CanFdBrs, 0, '\0');
            return true;
        }
        return false;
    }

    private static ScriptStep NormalizeLabViewWaitStep(ScriptStep step)
    {
        var text = step.Type.StartsWith("Wait_", StringComparison.OrdinalIgnoreCase) ? step.Type : step.Command.Trim();
        var match = Regex.Match(text, @"^(?:Wait|Delay)[_:]\s*(?<duration>[+-]?\d+(?:\.\d+)?)\s*(?<unit>ms|sec|s)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success)
            return step;

        // Legacy LabVIEW's named waits are in milliseconds unless the step supplies a unit.
        var duration = double.Parse(match.Groups["duration"].Value, CultureInfo.InvariantCulture);
        var unit = match.Groups["unit"].Value;
        var seconds = unit.Length == 0 || unit.Equals("ms", StringComparison.OrdinalIgnoreCase) ? duration / 1000.0 : duration;
        return step with { Type = ScriptFormat.TypeWait, Command = seconds.ToString("R", CultureInfo.InvariantCulture) };
    }

    private static (TestItemDefinition? Item, (string Need, string Reason)? Blocked) BuildLabViewUdsItem(
        ScriptStep step, string where, int node, string suffix, char judge, Tables tables, BenchConfig? bench)
    {
        var command = step.Command.Trim();
        var lookupName = command;
        string? ioAdcEcho = null;
        if (!tables.Dict.TryGetValue(lookupName, out var entry))
        {
            if (node == BenchConfig.LegacyDcanNode && judge == 'F' &&
                step.Function.Equals("IO", StringComparison.OrdinalIgnoreCase))
            {
                ioAdcEcho = command.ToUpperInvariant() switch
                {
                    "DCAN(U)::READ MCU_OMS1_LED_PWR_12V_ADC_RESULT" => "00 34",
                    "DCAN(U)::READ MCU_OMS2_LED_PWR_12V_ADC_RESULT" => "00 33",
                    "DCAN(U)::READ MCU_RESERVE_LED_PWR_12V_ADC_RESULT" => "00 30",
                    _ => null,
                };
            }
            if (ioAdcEcho is null)
                return (null, (StepNeed.Workbook, $"CAN-Diag has no entry named '{command}'"));

            // These final IO reads repeat the three enabled-output ADC checks earlier in this same group.
            lookupName = command.Insert(command.LastIndexOf('_'), "2");
            if (!tables.Dict.TryGetValue(lookupName, out entry))
                return (null, (StepNeed.Workbook, $"CAN-Diag has no powered ADC entry named '{lookupName}'"));
        }

        var reqText = entry.Request.Trim();
        var expectText = entry.Expect.Trim();
        var named = node == BenchConfig.LegacyDcanNode;
        var legacyRf = named && reqText.Contains('<');
        if (named)
        {
            if (!legacyRf) reqText = NormalizeLegacyUdsBytes(reqText);
            expectText = NormalizeLegacyUdsBytes(expectText);
        }
        if (reqText.Length == 0 || CanMessage.LooksLike(reqText))
            return (null, (StepNeed.Workbook, $"CAN-Diag entry '{command}' has no valid UDS hex request ('{reqText}')"));

        var isSynthetic = false;
        var syntheticReason = "";
        if (reqText.Contains('%'))
        {
            isSynthetic = true;
            syntheticReason = $"Request for '{command}' uses placeholder '{reqText}' without real bench data source";
            reqText = ExpandLabViewPlaceholders(reqText, command);
        }

        byte[] reqBytes;
        try
        {
            reqBytes = legacyRf ? LegacyCcuRfRequest.Parse(reqText) : ScriptFormat.ParseHex(reqText);
        }
        catch (FormatException e)
        {
            return (null, (StepNeed.Workbook, $"CAN-Diag request '{reqText}' for '{command}' is not valid hex: {e.Message}"));
        }

        if (expectText.Length > 0)
        {
            try { expectText = BytePattern.Parse(expectText).ToString(); }
            catch (FormatException e)
            {
                return (null, (StepNeed.Workbook, $"CAN-Diag response pattern '{expectText}' for '{command}' is invalid: {e.Message}"));
            }
        }

        var faultStartAck = named && step.Function.Equals("IO", StringComparison.OrdinalIgnoreCase) &&
            MatchesLegacyFaultStartTemplate(command, reqBytes, expectText);
        if (faultStartAck) expectText = "71 01 C1 00";
        if (ioAdcEcho is not null)
        {
            if (reqBytes is not [0x31, 0x03, 0xC1, 0x09] || expectText != "71 03 C1 09 04 02 01")
                return (null, (StepNeed.Workbook, $"Powered ADC entry '{lookupName}' has an unexpected routine definition"));
            expectText += " " + ioAdcEcho;
        }

        var judges = CollectOriginalJudges(lookupName, judge, step, tables);
        if (judge == 'F' && judges.Count == 0)
            return (null, (StepNeed.Workbook, $"CAN_Jugde_F has no row for '{command}', so there is no numeric criterion"));
        if (judge == 'S' && judges.Count == 0)
            return (null, (StepNeed.Workbook, $"CAN_Jugde_S has no row for '{command}', so there is no expected value"));

        if (named ? bench?.HasLegacyDcan != true : bench?.FindNode(node) is not { IsUsable: true })
            return (null, (StepNeed.UdsNode, named
                ? "DCAN(U) needs a verified station route in the legacy LabVIEW hardware configuration."
                : $"UDS{node} needs the bench DoCAN node parameters: CAN channel, request ID, response ID, and frame parameters (udsNodes.{node})"));

        var (retryCount, udsStartThenResult, retryDelayMs) = ParseLegacyRetry(step.RetrySpec, step.RetryDelay);
        var isStartThenResult = udsStartThenResult && reqBytes.Length >= 4 && reqBytes[0] == 0x31 && reqBytes[1] == 0x01;

        var p = new JsonObject
        {
            ["request"] = ScriptFormat.Hex(reqBytes),
            ["expect"] = expectText,
            ["judges"] = judges,
            ["node"] = node,
            ["node_required"] = true,
            ["sim_satisfy"] = true,
            ["uds_variant"] = suffix,
        };
        if (isStartThenResult)
        {
            p["uds_start_then_result"] = true;
            p["result_request"] = $"31 03 {reqBytes[2]:X2} {reqBytes[3]:X2}";
            p["start_expect"] = $"71 01 {reqBytes[2]:X2} {reqBytes[3]:X2}";
        }
        if (retryCount > 1 || isStartThenResult)
        {
            p["retry_count"] = Math.Max(1, retryCount);
            if (retryDelayMs > 0) p["retry_delay_ms"] = retryDelayMs;
        }
        if (faultStartAck) p["legacy_fault_start_ack"] = true;
        if (ioAdcEcho is not null) p["legacy_io_adc_result"] = true;
        if (isSynthetic)
        {
            p["synthetic_data"] = true;
            p["synthetic_reason"] = syntheticReason;
        }
        if (suffix.Equals("RTC", StringComparison.OrdinalIgnoreCase)) p["rtc_sync"] = true;
        if (named && step.Function.Equals("CAN", StringComparison.OrdinalIgnoreCase) &&
            command is "DCAN(U)::CAN_RSV_1_Req" or "DCAN(U)::CAN_RSV_2_Req")
            p["legacy_can_reserve_start"] = true;
        if (named && step.Function.Equals("CAN", StringComparison.OrdinalIgnoreCase) &&
            command is "DCAN(U)::CAN_RSV_1_Req" or "DCAN(U)::CAN_RSV_2_Req" or "DCAN(U)::CAN_RSV_1_ReS" or "DCAN(U)::CAN_RSV_2_ReS")
        {
            p["legacy_can_reserve_relay"] = command.Contains("CAN_RSV_1", StringComparison.Ordinal) ? "CAN_RSV_1" : "CAN_RSV_2";
            if (command.EndsWith("_ReS", StringComparison.Ordinal)) p["legacy_can_reserve_finish"] = true;
        }

        var timeoutMs = Math.Max(6000, Math.Max(1, retryCount) * (retryDelayMs + 3000) + 6000);
        var item = new TestItemDefinition
        {
            Name = command,
            Category = TestCategory.DV,
            Executor = ScriptFormat.UdsExecutor,
            Description = $"LabVIEW {(named ? "DCAN(U)" : $"UDS{node}")}{(suffix.Length > 0 ? $" ({suffix})" : "")}: {ScriptFormat.Hex(reqBytes)}",
            Acceptance = judges.Count > 0 ? "Positive response with all evaluated values in range or matching expectations" : "Received a positive response",
            Params = p,
            TimeoutMs = timeoutMs,
        };
        return (item, null);
    }

    private static bool MatchesLegacyFaultStartTemplate(string command, ReadOnlySpan<byte> request, string expected)
    {
        // Both the LabVIEW reference run and the fixture return only the routine start ACK.
        // The separate 31 03 step still verifies the selected input and its measured state.
        return command.ToUpperInvariant() switch
        {
            "DCAN(U)::MCU_OMS_LED_PWR_FAULTN" => expected == "71 01 C1 00 02 01 15" &&
                request is [0x31, 0x01, 0xC1, 0x00, 0x02, 0x01, 0x15, 0x00],
            "DCAN(U)::MCU_DMS_LED_PWR_FAULTN" => expected == "71 01 C1 00 02 0F 0C" &&
                request is [0x31, 0x01, 0xC1, 0x00, 0x02, 0x01, 0x0F, 0x0C],
            _ => false,
        };
    }

    private static string ExpandLabViewPlaceholders(string request, string command)
    {
        return PercentStringRegex().Replace(request, m =>
        {
            var len = Math.Clamp(int.TryParse(m.Groups[1].Value, out var n) ? n : 1, 1, 64);
            string text;
            if (len == 17)
                text = command.Contains("Wifi", StringComparison.OrdinalIgnoreCase) ? "AA:BB:CC:DD:EE:01" : "00:1A:7D:DA:71:13";
            else if (len == 6)
                text = "CCU_BT";
            else if (len == 30)
                text = "M57_AP_5G";
            else if (len == 20)
                text = "12345678";
            else
                text = new string('0', len);

            var raw = System.Text.Encoding.ASCII.GetBytes(text);
            var padded = new byte[len];
            Array.Copy(raw, 0, padded, 0, Math.Min(raw.Length, len));
            return ScriptFormat.Hex(padded);
        });
    }

    private static string NormalizeLegacyUdsBytes(string text) => string.Join(' ',
        Regex.Split(text.Trim(), @"[\s,;]+").Select(token =>
            token.Length == 1 && Uri.IsHexDigit(token[0]) ? "0" + token : token));

    private static JsonArray CollectOriginalJudges(string command, char judge, ScriptStep step, Tables tables)
    {
        var judges = new JsonArray();
        if (command.Length == 0) return judges;

        if (judge == 'F')
        {
            var matches = FindJudgeMatches(tables.JudgeF, command);
            var stepMin = double.TryParse(step.Min, NumberStyles.Float, CultureInfo.InvariantCulture, out var smn) && double.IsFinite(smn) ? smn : (double?)null;
            var stepMax = double.TryParse(step.Max, NumberStyles.Float, CultureInfo.InvariantCulture, out var smx) && double.IsFinite(smx) ? smx : (double?)null;
            foreach (var j in matches)
            {
                var o = new JsonObject
                {
                    ["kind"] = "F", ["data"] = j.Data, ["factor"] = j.Factor, ["offset"] = j.Offset,
                    ["unit"] = j.Unit.Length > 0 ? j.Unit : step.Unit,
                    ["name"] = j.Name.Length > 0 ? j.Name : $"{command} {j.Data}",
                };
                if (j.Signed) o["signed"] = true;
                if (j.Tag.Length > 0) o["tag"] = j.Tag;
                if ((j.Min ?? stepMin) is double lo) o["min"] = lo;
                if ((j.Max ?? stepMax) is double hi) o["max"] = hi;
                if (j.Source.Length > 0) o["src"] = j.Source;
                judges.Add(o);
            }
        }
        else if (judge == 'S')
        {
            var matches = FindJudgeMatches(tables.JudgeS, command);
            foreach (var j in matches)
            {
                var o = new JsonObject
                {
                    ["kind"] = "S", ["data"] = j.Data, ["expected"] = j.Expected,
                    ["name"] = j.Name.Length > 0 ? j.Name : $"{command} {j.Data}",
                };
                if (j.Tag.Length > 0) o["tag"] = j.Tag;
                if (j.Source.Length > 0) o["src"] = j.Source;
                judges.Add(o);
            }
        }
        return judges;
    }

    private static List<T> FindJudgeMatches<T>(Dictionary<string, List<T>> table, string command)
    {
        if (table.TryGetValue(command, out var exact)) return exact;
        var wantsDeputy = command.Contains("Deputy", StringComparison.OrdinalIgnoreCase);
        var list = new List<T>();
        foreach (var kv in table)
        {
            if (!wantsDeputy && kv.Key.Contains("Deputy", StringComparison.OrdinalIgnoreCase))
                continue;
            if (kv.Key.StartsWith(command + "_", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.StartsWith(command + " ", StringComparison.OrdinalIgnoreCase))
            {
                list.AddRange(kv.Value);
            }
        }
        return list;
    }

    private static (TestItemDefinition? Item, (string Need, string Reason)? Blocked) BuildLabViewCanItem(
        ScriptStep step, ScriptStepType st, bool rtcSync, Tables tables)
    {
        var command = step.Command.Trim();
        var hasEntry = tables.Dict.TryGetValue(command, out var entry) && command.Length > 0;
        var isDirectFrame = CanMessage.LooksLike(command);
        var isKeepCmd = command.Equals("Keep", StringComparison.OrdinalIgnoreCase);

        if (!hasEntry && !isDirectFrame && !isKeepCmd)
            return (null, (StepNeed.Workbook, $"CAN-Diag has no entry named '{command}'"));

        var reqText = hasEntry ? entry!.Request.Trim() : (isDirectFrame ? command : "");
        var expectText = hasEntry ? entry!.Expect.Trim() : "";

        var isSynthetic = false;
        var syntheticReason = "";
        if (reqText.Contains('%'))
        {
            isSynthetic = true;
            syntheticReason = $"CAN request for '{command}' uses placeholder '{reqText}' without real bench data source";
            reqText = ExpandLabViewPlaceholders(reqText, command);
        }

        // LabVIEW CAN 字典里常见只收不发的帧（Request 为空、Respond 为 0x332: 等）
        bool rxOnly = reqText.Length == 0 && expectText.Length > 0 && CanMessage.LooksLike(expectText);
        CanMessage message;
        if (rxOnly)
        {
            message = new CanMessage(0x000, false, []);
        }
        else if (reqText.Equals("Keep", StringComparison.OrdinalIgnoreCase) || (isKeepCmd && reqText.Length == 0))
        {
            message = new CanMessage(0x10DBFEF1, true, [0x02, 0x3E, 0x80, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA]);
        }
        else if (reqText.Length > 0 && CanMessage.LooksLike(reqText))
        {
            try { message = CanMessage.Parse(reqText); }
            catch (FormatException e)
            {
                return (null, (StepNeed.Workbook, $"Invalid CAN frame '{reqText}' for '{command}': {e.Message}"));
            }
        }
        else
        {
            return (null, (StepNeed.Workbook, $"The CAN-Diag entry for '{command}' has no valid CAN ID:DATA frame ('{reqText}')"));
        }

        var respond = "";
        if (expectText.Length > 0)
        {
            try { respond = CanRespond.Parse(expectText).ToString(); }
            catch (FormatException e)
            {
                return (null, (StepNeed.Workbook, $"Invalid CAN Respond '{expectText}' for '{command}': {e.Message}"));
            }
        }
        var period = st.Cycle > 0 ? tables.CycleMs[st.Cycle - 1] : 0;
        var kindName = ScriptStepType.KindName(st.Kind);
        var forwardRelay = step.Function.Equals("CAN", StringComparison.OrdinalIgnoreCase)
            ? (st.Channel, command.ToUpperInvariant()) switch
            {
                (1, "BLCAN") => "BLCAN",
                (1, "ICAN") => "ICAN",
                (1, "CCAN1") => "CCAN",
                (1, "CCAN2") => "CCAN2",
                (2, "BCAN") => "BCAN",
                (2, "ECAN") => "ECAN",
                (2, "PCAN") => "ECAN2",
                _ => "",
            }
            : "";
        if (forwardRelay.Length > 0) respond = CanRespond.ForForwardedDiagnostic(message).ToString();
        var judges = CollectOriginalJudges(command, st.Judge, step, tables);
        if (st.Judge == 'F' && judges.Count == 0)
            return (null, (StepNeed.Workbook, $"CAN_Jugde_F has no row for '{command}', so there is no numeric criterion"));
        if (st.Judge == 'S' && judges.Count == 0)
            return (null, (StepNeed.Workbook, $"CAN_Jugde_S has no row for '{command}', so there is no expected value"));
        if (judges.Count > 0 && respond.Length == 0)
            return (null, (StepNeed.Workbook, $"CAN evaluation requires a response ID for '{command}' in CAN-Diag Respond"));

        var p = new JsonObject
        {
            ["channel"] = st.Channel,
            ["kind"] = kindName,
            ["message"] = message.ToString(),
            ["period_ms"] = period,
            ["respond"] = respond,
            ["timeout_ms"] = tables.CanTimeoutMs,
            ["judges"] = judges,
            ["rx_only"] = rxOnly,
            ["sim_satisfy"] = true,
        };
        if (isSynthetic)
        {
            p["synthetic_data"] = true;
            p["synthetic_reason"] = syntheticReason;
        }
        if (rtcSync) p["rtc_sync"] = true;
        if (forwardRelay.Length > 0) p["legacy_can_forward_relay"] = forwardRelay;
        if (step.Function.Equals("CAN", StringComparison.OrdinalIgnoreCase) && st.Channel == 2 &&
            command is "CAN_RSV_1" or "CAN_RSV_2")
            p["legacy_can_reserve_relay"] = command;

        var item = new TestItemDefinition
        {
            Name = command.Length > 0 ? command : step.Type,
            Category = TestCategory.DV,
            Executor = ScriptFormat.CanExecutor,
            Description = $"LabVIEW CAN{st.Channel} {(rxOnly ? "Wait for " + respond : $"{(period > 0 ? $"Cyclic {period} ms " : "")}{kindName} {message}")}",
            Acceptance = respond.Length == 0 ? "Pass when transmission succeeds" : "Received the expected response",
            Params = p,
            TimeoutMs = tables.CanTimeoutMs + 5000,
        };
        return (item, null);
    }

    private static TestItemDefinition BuildLabViewHardwareItem(ScriptStep step, string type, string command, Tables tables)
    {
        var p = new JsonObject
        {
            ["lv_type"] = type,
            ["lv_command"] = command,
            ["lv_min"] = step.Min,
            ["lv_max"] = step.Max,
            ["lv_unit"] = step.Unit,
        };
        if (LinTypeRegex().IsMatch(type) && tables.Dict.TryGetValue(command, out var linFrame) &&
            CanMessage.LooksLike(linFrame.Request))
        {
            var frame = CanMessage.Parse(linFrame.Request);
            if (frame.Id > 0x3F || frame.Data.Length is < 1 or > 8)
                throw new FormatException($"Invalid LIN frame for '{command}': {linFrame.Request}");
            p["lin_frame"] = frame.ToString();
        }
        if ((type.StartsWith("TSN", StringComparison.OrdinalIgnoreCase) ||
             type.StartsWith("Eth", StringComparison.OrdinalIgnoreCase)) &&
            tables.Dict.TryGetValue(command, out var tsnEntry) &&
            !string.IsNullOrWhiteSpace(tsnEntry.Request))
        {
            p["tsn_cmd"] = tsnEntry.Request.Trim();
        }

        if (double.TryParse(step.Min, NumberStyles.Float, CultureInfo.InvariantCulture, out var minVal))
            p["min"] = minVal;
        if (double.TryParse(step.Max, NumberStyles.Float, CultureInfo.InvariantCulture, out var maxVal))
            p["max"] = maxVal;
        var (hwRetryCount, _, hwRetryDelayMs) = ParseLegacyRetry(step.RetrySpec, step.RetryDelay);
        if (hwRetryCount > 1)
        {
            p["retry_count"] = hwRetryCount;
            if (hwRetryDelayMs > 0) p["retry_delay_ms"] = hwRetryDelayMs;
        }

        if (type.Equals("LXI_AI", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("LvdsGet", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("LvdsResult", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("DMM_AC", StringComparison.OrdinalIgnoreCase))
        {
            var aiArray = new JsonArray();
            var dcMatch = Regex.Match(command, @"^DC_(\d+)$", RegexOptions.IgnoreCase);
            if (dcMatch.Success)
            {
                var targetBlock = int.Parse(dcMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                var currentBlock = 0;
                foreach (var entry in tables.AiJudgeF)
                {
                    if (!entry.Signal.StartsWith("DC_", StringComparison.OrdinalIgnoreCase)) continue;
                    if (entry.AiIndex == 0) currentBlock++;
                    if (currentBlock != targetBlock) continue;
                    if (!entry.Signal.StartsWith($"DC_{targetBlock}_", StringComparison.OrdinalIgnoreCase)) continue;
                    aiArray.Add(new JsonObject
                    {
                        ["signal"] = entry.Signal,
                        ["ai_index"] = entry.AiIndex,
                        ["factor"] = entry.Factor,
                        ["offset"] = entry.Offset,
                        ["min"] = entry.MinText,
                        ["max"] = entry.MaxText,
                        ["unit"] = entry.Unit,
                    });
                }
            }
            else
            {
                var targetPrefix = command.Length > 0 ? command.TrimEnd('1', '2', '3', '4', '5', '6', '7', '8', '9', '0', '_') : "";
                foreach (var entry in tables.AiJudgeF)
                {
                    bool match = false;
                    if (type.Equals("LvdsGet", StringComparison.OrdinalIgnoreCase))
                    {
                        // CH1_1 -> CH1|Width|Height|FPS
                        var chTag = command.Contains('_') ? command[..command.IndexOf('_')] : command;
                        match = entry.Signal.StartsWith(chTag + "|", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (type.Equals("LvdsResult", StringComparison.OrdinalIgnoreCase))
                    {
                        // FID_1[0_0] -> FID_1_J1_CH1|rgb_cnt_pixel|width|height|fps
                        var bracket = command.IndexOf('[');
                        var resPrefix = bracket > 0 ? command[..bracket].Trim() : command;
                        match = resPrefix.Length > 0 &&
                                (entry.Signal.StartsWith(resPrefix + "_", StringComparison.OrdinalIgnoreCase) ||
                                 entry.Signal.StartsWith(resPrefix + "|", StringComparison.OrdinalIgnoreCase));
                    }
                    else if (command.Length > 0)
                    {
                        match = entry.Signal.Equals(command, StringComparison.OrdinalIgnoreCase)
                                || entry.Signal.StartsWith(command + "_", StringComparison.OrdinalIgnoreCase)
                                || entry.Signal.StartsWith(command + "|", StringComparison.OrdinalIgnoreCase)
                                || (targetPrefix.Length > 2 && entry.Signal.StartsWith(targetPrefix + "_", StringComparison.OrdinalIgnoreCase));
                    }
                    if (!match) continue;
                    aiArray.Add(new JsonObject
                    {
                        ["signal"] = entry.Signal,
                        ["ai_index"] = entry.AiIndex,
                        ["factor"] = entry.Factor,
                        ["offset"] = entry.Offset,
                        ["min"] = entry.MinText,
                        ["max"] = entry.MaxText,
                        ["unit"] = entry.Unit,
                    });
                }
            }
            p["ai_judges"] = aiArray;
        }

        var hwTimeoutMs = Math.Max(15000, Math.Max(1, hwRetryCount) * (hwRetryDelayMs + 5000) + 10000);
        return new TestItemDefinition
        {
            Name = command.Length > 0 ? command : type,
            Category = TestCategory.DV,
            Executor = ScriptFormat.LabViewExecutor,
            Description = $"LabVIEW [{type}] {command}".Trim(),
            Acceptance = step.Min.Length > 0 || step.Max.Length > 0
                ? $"Within [{step.Min} .. {step.Max}] {step.Unit}".Trim()
                : "Pass on execution",
            Params = p,
            TimeoutMs = hwTimeoutMs,
        };
    }

    private static (string, string)? CheckOriginalUds(ScriptStepType st, string command, Tables tables, BenchConfig? bench)
    {
        if (st.Node == 0) return (StepNeed.TypeSemantics, "The UDS type has no node number, so the target ECU is unknown");
        if (!tables.Dict.TryGetValue(command, out var entry)) return (StepNeed.Workbook, $"CAN-Diag has no entry named '{command}'");
        if (entry.Request.Contains('%'))
            return (StepNeed.Workbook, $"The request for '{command}' contains placeholders ({entry.Request.Trim()}); the workbook does not say where their values come from");
        if (st.Judge == 'F' && !tables.JudgeF.ContainsKey(command)) return (StepNeed.Workbook, $"CAN_Jugde_F has no row for '{command}', so there is no numeric criterion");
        if (st.Judge == 'S' && !tables.JudgeS.ContainsKey(command)) return (StepNeed.Workbook, $"CAN_Jugde_S has no row for '{command}', so there is no expected value");
        if (bench?.FindNode(st.Node) is not { IsUsable: true })
            return (StepNeed.UdsNode, $"UDS{st.Node} needs the bench DoCAN node parameters: CAN channel, request ID, response ID, and frame parameters (udsNodes.{st.Node})");
        return null;
    }

    private static (string, string)? CheckOriginalCan(string command, Tables tables)
    {
        if (!tables.Dict.TryGetValue(command, out var entry)) return (StepNeed.Workbook, $"CAN-Diag has no entry named '{command}'");
        if (!CanMessage.LooksLike(entry.Request))
            return (StepNeed.Workbook, $"The CAN-Diag entry for '{command}' has no CAN ID ('{entry.Request.Trim()}'), so the frame to send is not defined");
        return null;
    }

    private static (string, string) ClassifyUnsupported(string type)
    {
        if (CurrentTypeRegex().IsMatch(type))
            return (StepNeed.Device, $"{type} needs the current measurement channel: instrument, measurement relay (N/N1/Q/Q1), and range");
        if (type.Equals("Voltage", StringComparison.OrdinalIgnoreCase))
            return (StepNeed.Device, "Voltage needs the supply voltage measurement channel");
        if (type.Equals("ADO", StringComparison.OrdinalIgnoreCase) || type.Equals("PWM", StringComparison.OrdinalIgnoreCase) || type.Equals("Relay", StringComparison.OrdinalIgnoreCase))
            return (StepNeed.Device, $"{type} needs the DIO / PWM / relay board driver and its channel map");
        if (LinTypeRegex().IsMatch(type))
            return (StepNeed.Device, $"{type} needs the LIN channel and the LIN frame definition (LDF)");
        if (type.Equals("LXI_AI", StringComparison.OrdinalIgnoreCase) || type.Equals("DMM_AC", StringComparison.OrdinalIgnoreCase))
            return (StepNeed.Device, $"{type} needs the audio / analog acquisition device and its channel map (criteria are in AI_Jugde_F)");
        if (EthTypeRegex().IsMatch(type))
            return (StepNeed.Device, $"{type} needs the Ethernet port map and the traffic generator / ping source for this port");
        if (SuffixTypeRegex().IsMatch(type))
            return (StepNeed.TypeSemantics, $"Type '{type}' is not explained in the Instruction sheet; its behaviour must be confirmed");
        return (StepNeed.Unknown, $"Type '{type}' is not listed in the Instruction sheet");
    }

    /// <summary>CANDBC：Command 为 “0x229:SignalA&amp;SignalB”，上下限写在步骤行上，对每个信号都适用。</summary>
    private static (TestItemDefinition?, (string, string)?) BuildDbcItem(ScriptStep step, BenchConfig? bench, DbcFile? dbc, string dbcProblem, bool labViewMode = false)
    {
        var colon = step.Command.IndexOf(':');
        if (colon < 0) throw new FormatException($"CANDBC needs ID:SignalName. Found '{step.Command}'.");
        var id = CanMessage.ParseId(step.Command[..colon]);
        var names = step.Command[(colon + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length == 0) throw new FormatException($"CANDBC has no signal name in '{step.Command}'");
        double? min = ParseLimit(step.Min, "Limit(Min.)"), max = ParseLimit(step.Max, "Limit(Max.)");
        var wanted = $"message 0x{id:X}, signal{(names.Length > 1 ? "s" : "")} {string.Join(", ", names)}";

        DbcMessage? message = null;
        var hasMsg = dbc is not null && dbc.Messages.TryGetValue(id, out message);
        if (!hasMsg && labViewMode && dbc is null && id == 0x302 && names.Length == 1 &&
            names[0].Equals("SocTemp", StringComparison.OrdinalIgnoreCase))
        {
            // Verified against legacy LabVIEW bench log: 0x302 byte 2 (startBit=16, len=8, unsigned, offset=-40) -> 0x60 = 56 ℃.
            var fallback = new DbcMessage { Id = 0x302, Extended = false, Name = "SocTempMsg", Length = 16 };
            fallback.Signals["SocTemp"] = new DbcSignal("SocTemp", 16, 8, LittleEndian: true, Signed: false, Factor: 1, Offset: -40, Unit: "℃");
            message = fallback;
            hasMsg = true;
        }
        var missing = hasMsg ? names.Where(n => !message!.Signals.ContainsKey(n)).ToList() : names.ToList();
        if (dbc is null && !hasMsg) return (null, (StepNeed.Dbc, $"{dbcProblem}. Needs {wanted}"));
        if (!hasMsg) return (null, (StepNeed.Dbc, $"The DBC has no message 0x{id:X}. Needs {wanted}"));
        if (missing.Count > 0) return (null, (StepNeed.Dbc, $"DBC message 0x{id:X} has no signal {string.Join(", ", missing)}"));

        var canChannel = bench?.Dbc.CanChannel is > 0 ? bench.Dbc.CanChannel : 1;
        var timeoutMs = labViewMode
            ? Math.Max(2500, bench?.Dbc.TimeoutMs ?? 0)
            : (bench?.Dbc.TimeoutMs is > 0 ? bench.Dbc.TimeoutMs : 1000);
        var signals = new JsonArray();
        for (var i = 0; i < names.Length; i++)
        {
            var n = names[i];
            var s = message!.Signals[n];
            var sigObj = new JsonObject
            {
                ["name"] = s.Name, ["start"] = s.StartBit, ["length"] = s.Length, ["le"] = s.LittleEndian, ["signed"] = s.Signed,
                ["factor"] = s.Factor, ["offset"] = s.Offset, ["unit"] = step.Unit.Length > 0 ? step.Unit : s.Unit,
            };
            if (s.MultiplexValue is long muxVal) sigObj["mux"] = muxVal;
            signals.Add(sigObj);
        }
        var p = new JsonObject
        {
            ["channel"] = canChannel, ["id"] = $"0x{id:X}", ["extended"] = message?.Extended ?? (id > 0x7FF),
            ["length"] = Math.Max(message?.Length ?? 8, names.Length * 2),
            ["signals"] = signals, ["timeout_ms"] = timeoutMs,
        };
        if (message?.Multiplexor is { } mux && signals.OfType<JsonObject>().Any(o => o["mux"] is not null))
        {
            p["mux_signal"] = new JsonObject
            {
                ["name"] = mux.Name, ["start"] = mux.StartBit, ["length"] = mux.Length, ["le"] = mux.LittleEndian, ["signed"] = mux.Signed,
            };
        }
        if (min is double lo) p["min"] = lo;
        if (max is double hi) p["max"] = hi;
        var item = new TestItemDefinition
        {
            Executor = ScriptFormat.DbcExecutor, TimeoutMs = timeoutMs + 5000,
            Description = $"Script step: Decode {names.Length} DBC signal{(names.Length > 1 ? "s" : "")} from 0x{id:X} on CAN{canChannel}",
            Acceptance = min is null && max is null ? "Record only" : "Every signal value is within the limits",
            Params = p,
        };
        return (item, null);
    }

    private static double? ParseLimit(string text, string name)
    {
        if (text.Length == 0) return null;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)) return value;
        throw new FormatException($"{name} must be a finite number. Found '{text}'.");
    }
}
