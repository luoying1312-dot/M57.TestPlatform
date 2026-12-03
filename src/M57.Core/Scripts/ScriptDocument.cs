using System.Globalization;
using ClosedXML.Excel;

namespace M57.Core.Scripts;

/// <summary>脚本表格里的一张工作表：第一行是表头，其余每行一条记录，单元格一律按文本处理。</summary>
public sealed class ScriptSheet
{
    public string Name { get; set; } = "";
    public List<string> Columns { get; } = new();
    public List<List<string>> Rows { get; } = new();

    public int ColumnIndex(params string[] names)
    {
        foreach (var name in names)
        {
            var i = Columns.FindIndex(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) return i;
        }
        return -1;
    }

    /// <summary>是不是分组表（一行一步）。</summary>
    public bool IsStepSheet => ColumnIndex("Function") == 0 && ColumnIndex("Type") == 1;
}

/// <summary>
/// 可编辑的脚本文档：把整份表格读成文本表，改完写回。写回时在原文件的基础上只替换单元格内容，
/// 原有的列宽、颜色和没有改动的工作表保持不变。
/// </summary>
public sealed class ScriptDocument
{
    public static readonly string[] StepColumns = { "Function", "Type", "Command", "Limit(Min.)", "Limit(Max.)", "Unit", "TEST?", "Parameter", "ID" };

    public string Path { get; private set; } = "";
    public List<ScriptSheet> Sheets { get; } = new();

    public ScriptSheet? Find(string name) => Sheets.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static ScriptDocument Load(string path)
    {
        var doc = new ScriptDocument { Path = path };
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var wb = new XLWorkbook(stream);
        foreach (var ws in wb.Worksheets)
        {
            var sheet = new ScriptSheet { Name = ws.Name };
            var lastColumn = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
            var lastRow = ws.LastRowUsed()?.RowNumber() ?? 0;
            for (var c = 1; c <= lastColumn; c++) sheet.Columns.Add(CellText(ws.Cell(1, c)));
            for (var r = 2; r <= lastRow; r++)
            {
                var row = new List<string>(lastColumn);
                for (var c = 1; c <= lastColumn; c++) row.Add(CellText(ws.Cell(r, c)));
                sheet.Rows.Add(row);
            }
            doc.Sheets.Add(sheet);
        }
        return doc;
    }

    /// <summary>保存，之后这份文档就对应新路径。</summary>
    public void Save(string path)
    {
        WriteTo(path);
        Path = path;
    }

    /// <summary>写出一份副本（检查脚本、调试单步时用的临时文件），文档仍对应原来的路径。</summary>
    public void WriteTo(string path)
    {
        var fullPath = System.IO.Path.GetFullPath(path);
        if (string.Equals(System.IO.Path.GetExtension(fullPath), ".xlsm", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Saving macro-enabled .xlsm workbooks is not supported because VBA macros cannot be preserved. Save as .xlsx instead.");

        var dir = System.IO.Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(dir);
        var tempPath = System.IO.Path.Combine(dir, $".{System.IO.Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp.xlsx");
        var backupPath = fullPath + ".bak";

        try
        {
            XLWorkbook wb;
            if (File.Exists(Path))
            {
                // 先整体读进内存，另存到同一路径时不会和自己抢文件
                var copy = new MemoryStream(File.ReadAllBytes(Path));
                wb = new XLWorkbook(copy);
            }
            else wb = new XLWorkbook();

            using (wb)
            {
                foreach (var ws in wb.Worksheets.Where(ws => Find(ws.Name) is null).ToList()) ws.Delete();
                foreach (var sheet in Sheets)
                {
                    if (!wb.TryGetWorksheet(sheet.Name, out var ws)) ws = wb.AddWorksheet(sheet.Name);
                    ws.Clear(XLClearOptions.Contents);
                    for (var c = 0; c < sheet.Columns.Count; c++) Write(ws.Cell(1, c + 1), sheet.Columns[c]);
                    for (var r = 0; r < sheet.Rows.Count; r++)
                    for (var c = 0; c < sheet.Rows[r].Count; c++)
                        Write(ws.Cell(r + 2, c + 1), sheet.Rows[r][c]);
                }
                wb.SaveAs(tempPath);
            }

            if (File.Exists(fullPath))
                File.Replace(tempPath, fullPath, backupPath, ignoreMetadataErrors: true);
            else
                File.Move(tempPath, fullPath);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch { /* best-effort temp cleanup */ }
        }
    }

    /// <summary>新建一个分组：加一张分组表，并在 TestGroup 里登记为启用。</summary>
    public ScriptSheet AddGroup(string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > 31 || name.IndexOfAny(new[] { '/', '\\', '?', '*', '[', ']', ':', '\'' }) >= 0)
            throw new ArgumentException("Group name is required and limited to 31 characters. These characters are invalid: / \\ ? * [ ] : '");
        if (name.StartsWith('#')) throw new ArgumentException("Group names cannot start with #");
        if (Find(name) is not null) throw new ArgumentException($"A worksheet named '{name}' already exists");
        var sheet = new ScriptSheet { Name = name };
        sheet.Columns.AddRange(StepColumns);
        // 放在最后一张分组表后面，字典和判定表之前
        var last = Sheets.FindLastIndex(s => s.IsStepSheet);
        Sheets.Insert(last < 0 ? Sheets.Count : last + 1, sheet);

        if (Find(ScriptFormat.GroupSheet) is { } groups)
        {
            var row = Enumerable.Repeat("", Math.Max(3, groups.Columns.Count)).ToList();
            row[0] = name;
            var seq = groups.ColumnIndex("Sequence");
            var test = groups.ColumnIndex("TEST?");
            if (seq >= 0 && groups.Rows.Count > 0 && groups.Rows.All(r => r[seq].Length == 0 || int.TryParse(r[seq], out _)))
                row[seq] = (groups.Rows.Select(r => int.TryParse(r[seq], out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1).ToString();
            row[test >= 0 ? test : 2] = "√";
            groups.Rows.Add(row);
        }
        return sheet;
    }

    /// <summary>删除分组表，同时去掉 TestGroup 里对应的行。</summary>
    public void RemoveGroup(string name)
    {
        var sheet = Find(name) ?? throw new ArgumentException($"No worksheet named '{name}' exists");
        if (!sheet.IsStepSheet) throw new ArgumentException($"'{name}' can only be deleted if it is a group worksheet");
        Sheets.Remove(sheet);
        Find(ScriptFormat.GroupSheet)?.Rows.RemoveAll(r => r.Count > 0 && r[0].Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    public static string CellText(IXLCell cell)
    {
        if (cell.IsEmpty()) return "";
        return cell.DataType == XLDataType.Number
            ? cell.GetDouble().ToString("R", CultureInfo.InvariantCulture)
            : cell.GetString().Trim();
    }

    /// <summary>
    /// 数字写成数字，其余写成文本。只有“读回来还是原样”的才算数字：
    /// “0951”“02”“10 01” 这类带前导零或空格的内容必须保持文本，否则会被 Excel 改写。
    /// </summary>
    private static void Write(IXLCell cell, string text)
    {
        if (text.Length == 0) return;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
            double.IsFinite(number) &&
            number.ToString("R", CultureInfo.InvariantCulture) == text)
            cell.Value = number;
        else
            cell.SetValue(text);
    }
}
