using System.Globalization;
using ClosedXML.Excel;
using M57.Core.Scripts;

namespace M57.Core.Cycle;

/// <summary>循环表里的一个供电阶段（一行）。</summary>
public sealed class PowerCyclePhase
{
    /// <summary>行号（与 Excel 一致）。</summary>
    public int Row { get; init; }
    /// <summary>所属循环组（Cycle 列）。</summary>
    public string Cycle { get; init; } = "";
    /// <summary>阶段编号，按表格原文保留（“1.10” 不会变成 “1.1”）。</summary>
    public string Step { get; init; } = "";
    public double Voltage { get; init; }
    /// <summary>供电线路状态：ACC、IG1、VBAT1 ~ VBAT4。与 Work 无关，每一行都按这里执行。</summary>
    public Dictionary<string, bool> Lines { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Work 状态：ON 执行工作序列，OFF 执行休眠序列。不影响电压和继电器。</summary>
    public bool Work { get; init; }
    public TimeSpan Dwell { get; init; }
    /// <summary>Run Once=ON 时，首遍结束即离开阶段，Dwell 只作为最长驻留时间。</summary>
    public bool RunOnce { get; init; }
    public string CurrentQRelay { get; init; } = "";
    /// <summary>Interval Time(s)：重复执行之间的间隔；表内为空时为 null，用界面上的默认间隔。</summary>
    public double? IntervalSec { get; init; }
    /// <summary>Wait(s)：切换电压和继电器后先等待的时间，计入驻留时间。</summary>
    public double WaitSec { get; init; }
    /// <summary>是否在 Config Power Step 表中勾选执行。</summary>
    public bool Enabled { get; set; } = true;

    public string LinesText => string.Join(" ", Lines.Select(kv => $"{kv.Key}={(kv.Value ? "ON" : "OFF")}"));
    public string WorkText => Work ? "ON" : "OFF";
}

/// <summary>一个循环组：Cycle 列是组编号，Cycle No. 列是这一组阶段重复执行的次数。</summary>
public sealed class PowerCycleGroup
{
    public string Id { get; init; } = "";
    public int Repeat { get; init; } = 1;
    public List<PowerCyclePhase> Phases { get; } = new();
}

/// <summary>从循环表（如 5P-8397.xlsx）读到的循环计划。</summary>
public sealed class PowerCyclePlan
{
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string Sheet { get; init; } = "";
    public List<PowerCycleGroup> Groups { get; } = new();
    public List<string> Warnings { get; } = new();
    /// <summary>工作表实际声明的供电线路（例如 2 路 VBAT 台架只有 ACC、IG1、VBAT1、VBAT2）。</summary>
    public IReadOnlyList<string> DeclaredLines { get; init; } = Bench.BenchConfig.SupplyLines;

    public IEnumerable<PowerCyclePhase> AllPhases => Groups.SelectMany(g => g.Phases);

    /// <summary>
    /// 表内的轮数。只有一个循环组时就是它的 Cycle No.，界面上的测试轮数可以覆盖它；
    /// 有多个循环组时各组按自己的 Cycle No. 重复，整张表算一轮。
    /// </summary>
    public int TableRounds => Groups.Count == 1 ? Groups[0].Repeat : 1;

    /// <summary>一轮里依次执行的已勾选阶段。</summary>
    public List<PowerCyclePhase> PhasesPerRound() =>
        (Groups.Count == 1
            ? Groups[0].Phases
            : Groups.SelectMany(g => Enumerable.Repeat(g.Phases, g.Repeat).SelectMany(p => p)))
        .Where(p => p.Enabled)
        .ToList();

    public TimeSpan RoundDwell => TimeSpan.FromTicks(PhasesPerRound().Sum(p => p.Dwell.Ticks));
}

/// <summary>
/// 读取循环表。表头占两行（Time 下面分 Hour / Minute），Cycle 和 Cycle No. 是合并单元格。
/// 所有格式问题连同单元格位置一次列出。
/// </summary>
public static class PowerCycleLoader
{
    private static readonly string[] SupplyColumns = Bench.BenchConfig.SupplyLines;

    public static PowerCyclePlan Load(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var wb = new XLWorkbook(stream);
        var fileName = System.IO.Path.GetFileName(path);
        var errors = new List<string>();

        // 第一张带 Step 和 Voltage 表头的工作表
        IXLWorksheet? sheet = null;
        var headerRow = 0;
        var cols = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var ws in wb.Worksheets)
        {
            foreach (var row in ws.RowsUsed().Take(10))
            {
                var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var cell in row.CellsUsed())
                {
                    var name = ScriptDocument.CellText(cell);
                    if (name.Length > 0) map.TryAdd(name, cell.Address.ColumnNumber);
                }
                if (!map.ContainsKey("Step") || !map.ContainsKey("Voltage")) continue;
                sheet = ws;
                headerRow = row.RowNumber();
                cols = map;
                break;
            }
            if (sheet is not null) break;
        }
        if (sheet is null) throw new ScriptFormatException($"Cycle script {fileName} has no worksheet with Step and Voltage columns");

        // Core required columns (VBAT3/VBAT4 may be omitted on 2-VBAT test benches such as 5P-HT / VTC / dianceshi)
        foreach (var required in new[] { "Cycle", "Cycle No.", "Work", "Time", "ACC", "IG1", "VBAT1", "VBAT2" })
            if (!cols.ContainsKey(required)) errors.Add($"{sheet.Name}: missing column '{required}'");

        // Time 下面一行是 Hour / Minute
        int hourCol = 0, minuteCol = 0;
        var dataStart = headerRow + 1;
        foreach (var cell in sheet.Row(headerRow + 1).CellsUsed())
        {
            var text = ScriptDocument.CellText(cell);
            if (text.Equals("Hour", StringComparison.OrdinalIgnoreCase)) hourCol = cell.Address.ColumnNumber;
            else if (text.Equals("Minute", StringComparison.OrdinalIgnoreCase)) minuteCol = cell.Address.ColumnNumber;
        }
        if (hourCol > 0 || minuteCol > 0) dataStart = headerRow + 2;
        if (cols.ContainsKey("Time") && (hourCol == 0 || minuteCol == 0))
            errors.Add($"{sheet.Name}: the Time column needs Hour and Minute sub-columns in row {headerRow + 1}");
        if (errors.Count > 0) throw Fail(fileName, errors);

        var knownCols = new HashSet<int>(cols.Values) { hourCol, minuteCol };
        var declaredLines = SupplyColumns.Where(cols.ContainsKey).ToList();
        var plan = new PowerCyclePlan { Path = path, Name = fileName, Sheet = sheet.Name, DeclaredLines = declaredLines };
        string cycle = "", cycleNo = "";
        var steps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lastRow = sheet.LastRowUsed()?.RowNumber() ?? 0;
        for (var r = dataStart; r <= lastRow; r++)
        {
            var row = sheet.Row(r);
            string Raw(string column) => cols.TryGetValue(column, out var c) ? ScriptDocument.CellText(row.Cell(c)) : "";
            string At(string column) => cols.TryGetValue(column, out var c) ? row.Cell(c).Address.ToString() ?? column : column;

            // Step 列按单元格的显示文本读：文本单元格原样保留，数字单元格取显示出来的样子
            var stepCell = row.Cell(cols["Step"]);
            var step = stepCell.IsEmpty() ? "" : stepCell.DataType == XLDataType.Text ? stepCell.GetString().Trim() : stepCell.GetFormattedString().Trim();
            if (step.Length == 0)
            {
                if (row.CellsUsed().Any(c =>
                        c.Address.ColumnNumber != cols["Cycle"] &&
                        c.Address.ColumnNumber != cols["Cycle No."] &&
                        knownCols.Contains(c.Address.ColumnNumber) &&
                        ScriptDocument.CellText(c) is not ("·" or "•")))
                    errors.Add($"{sheet.Name}!{stepCell.Address}: Step is blank on a row that has other values");
                continue;
            }
            if (step.StartsWith('#')) continue;
            if (!steps.Add(step)) errors.Add($"{sheet.Name}!{stepCell.Address}: Step '{step}' appears more than once");

            // 合并单元格只有左上角有值：沿用上一行的 Cycle / Cycle No.；同一 Cycle 下若 Cycle No. 再次显式填写则视为子循环块
            var rawCycle = Raw("Cycle");
            var rawCycleNo = Raw("Cycle No.");
            var newCycleBlock = rawCycle.Length > 0;
            var newCycleNoBlock = !newCycleBlock && rawCycleNo.Length > 0;
            if (newCycleBlock) { cycle = rawCycle; cycleNo = rawCycleNo; }
            else if (newCycleNoBlock) cycleNo = rawCycleNo;
            if (cycle.Length == 0) errors.Add($"{sheet.Name}!{At("Cycle")}: Cycle is blank for step {step}");
            var repeat = 1;
            if (cycleNo.Length == 0 || !int.TryParse(cycleNo, NumberStyles.Integer, CultureInfo.InvariantCulture, out repeat) || repeat < 1)
            {
                errors.Add($"{sheet.Name}!{At("Cycle No.")}: Cycle No. must be a whole number of at least 1 for step {step}. Found '{cycleNo}'.");
                repeat = 1;
            }

            double Number(string column, int col, bool required, double fallback = 0)
            {
                var text = ScriptDocument.CellText(row.Cell(col));
                if (text.Length == 0)
                {
                    if (required) errors.Add($"{sheet.Name}!{row.Cell(col).Address}: {column} is blank for step {step}");
                    return fallback;
                }
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value >= 0) return value;
                errors.Add($"{sheet.Name}!{row.Cell(col).Address}: {column} must be a nonnegative number for step {step}. Found '{text}'.");
                return fallback;
            }
            bool? OnOff(string column)
            {
                var text = Raw(column);
                if (text.Equals("ON", StringComparison.OrdinalIgnoreCase)) return true;
                if (text.Equals("OFF", StringComparison.OrdinalIgnoreCase)) return false;
                errors.Add($"{sheet.Name}!{At(column)}: {column} must be ON or OFF for step {step}. Found '{text}'.");
                return null;
            }

            var voltage = Number("Voltage", cols["Voltage"], required: true);
            if (voltage > 60) errors.Add($"{sheet.Name}!{At("Voltage")}: Voltage {voltage} V is above 60 V for step {step}");
            var lines = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in SupplyColumns)
                lines[line] = cols.ContainsKey(line) ? (OnOff(line) ?? false) : false;
            var work = OnOff("Work") ?? false;
            var hasHour = ScriptDocument.CellText(row.Cell(hourCol)).Length > 0;
            var hasMinute = ScriptDocument.CellText(row.Cell(minuteCol)).Length > 0;
            var hoursVal = Number("Hour", hourCol, required: !hasHour && !hasMinute, fallback: 0);
            var minutesVal = Number("Minute", minuteCol, required: false, fallback: 0);
            var totalMinutes = hoursVal * 60 + minutesVal;
            const double maxDwellMinutes = 365.0 * 24.0 * 60.0; // 单阶段驻留上限 1 年，防止 TimeSpan.FromMinutes 溢出
            TimeSpan dwell;
            if (!double.IsFinite(totalMinutes) || totalMinutes <= 0 || totalMinutes > maxDwellMinutes)
            {
                dwell = TimeSpan.Zero;
                errors.Add($"{sheet.Name}!{row.Cell(hourCol).Address}: the dwell time of step {step} must be longer than zero and within 365 days");
            }
            else
            {
                dwell = TimeSpan.FromMinutes(totalMinutes);
            }
            double? interval = cols.TryGetValue("Interval Time(s)", out var ic) && ScriptDocument.CellText(row.Cell(ic)).Length > 0 ? Number("Interval Time(s)", ic, false) : null;
            var wait = cols.TryGetValue("Wait(s)", out var wc) ? Number("Wait(s)", wc, false) : 0;
            if (wait > 0 && dwell > TimeSpan.Zero && wait >= dwell.TotalSeconds)
                errors.Add($"{sheet.Name}!{At("Wait(s)")}: Wait(s) {wait} is not shorter than the dwell time of step {step}; the wait counts toward the dwell time");
            var runOnce = Raw("Run Once").Length > 0 && OnOff("Run Once") == true;
            var relay = Raw("CurrentQ_Relay");
            if (relay.Length > 0) plan.Warnings.Add($"{sheet.Name}!{At("CurrentQ_Relay")}: CurrentQ_Relay '{relay}' is recorded but not acted on; its wiring is not defined");

            var group = plan.Groups.LastOrDefault();
            if (group is null || newCycleBlock || newCycleNoBlock)
            {
                if (newCycleBlock && plan.Groups.Any(g => g.Id == cycle))
                    errors.Add($"{sheet.Name}!{At("Cycle")}: Cycle '{cycle}' appears in two separate blocks");
                group = new PowerCycleGroup { Id = cycle, Repeat = repeat };
                plan.Groups.Add(group);
            }
            group.Phases.Add(new PowerCyclePhase
            {
                Row = r, Cycle = cycle, Step = step, Voltage = voltage, Lines = lines, Work = work, Dwell = dwell,
                CurrentQRelay = relay, IntervalSec = interval, WaitSec = wait, RunOnce = runOnce,
            });
        }
        if (plan.Groups.Count == 0) errors.Add($"{sheet.Name}: no phase rows found below the header");
        if (errors.Count > 0) throw Fail(fileName, errors);
        return plan;
    }

    private static ScriptFormatException Fail(string fileName, List<string> errors) =>
        new($"Cycle script {fileName} has {errors.Count} issues:\n" + string.Join("\n", errors.Select(e => "  · " + e)));
}
