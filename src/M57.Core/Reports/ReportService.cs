using ClosedXML.Excel;
using M57.Core.Engine;
using M57.Core.Models;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace M57.Core.Reports;

/// <summary>
/// 测试报告生成：PDF + Excel 双格式。
/// 文件名：[产品型号]_[MIS编号]_[日期时间].pdf / .xlsx。
/// </summary>
public static class ReportService
{
    private static readonly (string Section, string Title)[] DvSections =
    {
        ("version", "Version Checks"), ("bootcounter", "Boot Counter Deltas"), ("dtc", "DTC List"),
        ("fault", "Active Faults"), ("current", "Current Consumption"), ("voltage", "Voltage Diagnostics"), ("temperature", "Temperature Diagnostics"),
    };

    private static readonly object ExportLock = new();

    public static string GetDirectoryPath(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        // 隔离测试（M57_DATA_DIR）与默认运行共用统一的报告/模板日志根目录，避免分叉到不同目录
        var customDataDir = Environment.GetEnvironmentVariable("M57_DATA_DIR");
        return !string.IsNullOrWhiteSpace(customDataDir)
            ? Path.Combine(customDataDir.Trim(), "Reports")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "M57TestPlatform", "Reports");
    }

    public static string ResolveDirectory(string? configured)
    {
        var dir = GetDirectoryPath(configured);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static readonly char[] WindowsInvalidFileNameChars =
    {
        '<', '>', ':', '"', '/', '\\', '|', '?', '*',
        '\0', '\x01', '\x02', '\x03', '\x04', '\x05', '\x06', '\x07',
        '\x08', '\x09', '\x0A', '\x0B', '\x0C', '\x0D', '\x0E', '\x0F',
        '\x10', '\x11', '\x12', '\x13', '\x14', '\x15', '\x16', '\x17',
        '\x18', '\x19', '\x1A', '\x1B', '\x1C', '\x1D', '\x1E', '\x1F',
    };

    public static string BuildFileName(RunRecord run)
    {
        static string Clean(string? s) =>
            string.IsNullOrEmpty(s) ? "" : string.Concat(s.Split(WindowsInvalidFileNameChars)).Replace(' ', '-');
        var mis = string.IsNullOrWhiteSpace(run.Mis) ? "NOMIS" : Clean(run.Mis);
        // 多工位并行时各工位同时开始，文件名追加工位以免重名
        var station = string.IsNullOrWhiteSpace(run.Station) ? "" : "_" + Clean(run.Station);
        var cycle = run.Cycle is { } c ? $"_{c.BatchId:N}_Round{c.Round}" : "";
        var item = run.Mode == RunMode.Selected && station.Length > 0
            ? $"_{(run.Results.Count == 1 ? "SingleItem" : "SelectedItems")}_{run.RunId}"
            : "";
        return $"{Clean(run.ProductName)}_{mis}_{run.StartTime:yyyyMMdd_HHmmss}{cycle}{item}{station}";
    }

    /// <summary>导出报告并返回生成的文件路径。</summary>
    public static List<string> Export(RunRecord run, string directory, bool pdf = true, bool excel = true) =>
        Export(run, directory, pdf, excel, provisional: false);

    /// <summary>
    /// 导出报告。暂定产物使用 <c>.xlsx.pending</c> / <c>.pdf.pending</c>，不能当作最终报告。
    /// 最终文件先写到旁边的临时名，写完再替换正式路径，避免半截内容覆盖旧的 PASS。
    /// </summary>
    public static List<string> Export(RunRecord run, string directory, bool pdf, bool excel, bool provisional)
    {
        var files = new List<string>();
        if (!pdf && !excel) return files;
        Directory.CreateDirectory(directory);
        var baseName = Path.Combine(directory, BuildFileName(run));
        // 多工位并行时可能同时出报告；PDF / Excel 库的全局字体缓存不保证线程安全，这里串行生成
        lock (ExportLock)
        {
            if (excel)
                files.Add(WritePublished(baseName + ".xlsx", provisional, path => WriteExcel(run, path, provisional)));
            if (pdf)
                files.Add(WritePublished(baseName + ".pdf", provisional, path => WritePdf(run, path, provisional)));
        }
        return files;
    }

    private static string WritePublished(string finalPath, bool provisional, Action<string> write)
    {
        if (provisional)
        {
            var pending = finalPath + ".pending";
            write(pending);
            return pending;
        }

        var publishing = finalPath + ".publishing";
        write(publishing);
        try
        {
            File.Move(publishing, finalPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(publishing)) File.Delete(publishing); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        return finalPath;
    }

    private static List<(string Key, string Value)> Header(RunRecord run, bool provisional = false)
    {
        var rows = new List<(string Key, string Value)>
        {
        ("Product Model", run.ProductName),
        ("Test Type", (string.IsNullOrEmpty(run.TestKind) ? "—" : run.TestKind) + (string.IsNullOrEmpty(run.Station) ? "" : $"    Station: {run.Station}")),
        ("Serial Number (MIS)", string.IsNullOrEmpty(run.Mis) ? "—" : run.Mis),
        ("Software Version", string.IsNullOrEmpty(run.SoftwareVersion) ? "—" : run.SoftwareVersion),
        ("M57 SDK Version", string.IsNullOrEmpty(run.SdkVersion) ? "—" : run.SdkVersion),
        ("MCM6C Software Version", string.IsNullOrEmpty(run.Mcm6cVersion) ? "—" : run.Mcm6cVersion),
        ("Agent Version", string.IsNullOrEmpty(run.AgentVersion) ? "—" : run.AgentVersion),
        ("Run Mode", TestEngine.ModeName(run.Mode, run.TestKind) + (run.Cycle is null ? "" : $" · {run.Cycle}") +
                     (run.Cycle?.DurationLimit is { } limit ? $" · Duration limit {limit.TotalMinutes:0.###} min" : "") +
                     (run.Simulated ? " (simulation data)" : "")),
        ("Operator", string.IsNullOrEmpty(run.Operator) ? "—" : run.Operator),
        ("Test Time", $"{run.StartTime:yyyy-MM-dd HH:mm:ss} ~ {run.EndTime:HH:mm:ss}"),
        ("Counts", $"PASS {run.PassCount} / FAIL {run.FailCount} / WARN {run.WarnCount} / SKIP {run.SkipCount} / Total {run.Results.Count}"),
        ("Overall Result", run.Overall + (run.Aborted ? " (aborted)" : "")),
        };
        if (provisional)
            rows.Add(("Report Standing", "Provisional. This file is not the final report."));
        if (!string.IsNullOrEmpty(run.PersistenceError))
            rows.Add(("Result Archive", "Not saved: " + run.PersistenceError));
        return rows;
    }

    // ============================ Excel ============================

    public static void WriteExcel(RunRecord run, string path, bool provisional = false)
    {
        using var wb = new XLWorkbook();
        var red = XLColor.FromHtml("#F8D0D0");
        var green = XLColor.FromHtml("#DDF2DD");
        var amber = XLColor.FromHtml("#FCEBC5");
        var headerFill = XLColor.FromHtml("#1F3A5F");

        void StyleHeader(IXLRange range)
        {
            range.Style.Font.Bold = true;
            range.Style.Font.FontColor = XLColor.White;
            range.Style.Fill.BackgroundColor = headerFill;
            range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        void ConditionalStatus(IXLRange rows, string statusColumn)
        {
            rows.AddConditionalFormat().WhenIsTrue($"OR(${statusColumn}2=\"FAIL\",${statusColumn}2=\"ERROR\")").Fill.SetBackgroundColor(red);
            rows.AddConditionalFormat().WhenIsTrue($"OR(${statusColumn}2=\"WARN\",${statusColumn}2=\"ABORT\")").Fill.SetBackgroundColor(amber);
        }

        // 汇总
        var ws = wb.AddWorksheet("Summary");
        ws.Cell(1, 1).Value = "M57 Hardware Test Platform — Test Report";
        ws.Range(1, 1, 1, 2).Merge().Style.Font.SetBold().Font.SetFontSize(15);
        var row = 3;
        foreach (var (k, v) in Header(run, provisional))
        {
            ws.Cell(row, 1).Value = k;
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 2).Value = v;
            if (k == "Overall Result") ws.Cell(row, 2).Style.Fill.BackgroundColor = run.Overall == "PASS" ? green : red;
            row++;
        }
        ws.Column(1).Width = 27;
        ws.Column(2).Width = 70;

        // 测试结果：每个测试项一行
        ws = wb.AddWorksheet("Test Results");
        string[] cols = { "No.", "Item ID", "Name", "Category", "Expected", "Actual", "Result", "Failure Reason / Details", "Time (ms)", "Start Time" };
        for (var c = 0; c < cols.Length; c++) ws.Cell(1, c + 1).Value = cols[c];
        StyleHeader(ws.Range(1, 1, 1, cols.Length));
        row = 2;
        foreach (var r in run.Results)
        {
            ws.Cell(row, 1).Value = row - 1;
            ws.Cell(row, 2).Value = r.ItemId;
            ws.Cell(row, 3).Value = r.Name;
            ws.Cell(row, 4).Value = $"{r.Category} / {r.Group}";
            ws.Cell(row, 5).Value = Truncate(string.Join("\n", r.Measurements.Where(m => m.ExpectedText.Length > 0).Select(m => $"{m.Name}: {m.ExpectedText}")));
            ws.Cell(row, 6).Value = Truncate(string.Join("\n", r.Measurements.Select(m => $"{m.Name}: {m.ValueText}")));
            ws.Cell(row, 7).Value = TestEngine.StatusText(r.Status);
            ws.Cell(row, 8).Value = Truncate(r.Message);
            ws.Cell(row, 9).Value = Math.Round(r.DurationMs);
            ws.Cell(row, 10).Value = r.StartTime.ToString("HH:mm:ss");
            row++;
        }
        if (row > 2)
        {
            var body = ws.Range(2, 1, row - 1, cols.Length);
            body.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
            body.Style.Alignment.WrapText = true;
            ConditionalStatus(body, "G");
        }
        double[] widths = { 6, 14, 34, 28, 46, 46, 9, 50, 10, 10 };
        for (var c = 0; c < widths.Length; c++) ws.Column(c + 1).Width = widths[c];
        ws.SheetView.FreezeRows(1);

        // 测量明细：每个测量值一行
        ws = wb.AddWorksheet("Measurements");
        string[] mcols = { "Item ID", "Test Item", "Measurement", "Expected", "Actual", "Unit", "Result" };
        for (var c = 0; c < mcols.Length; c++) ws.Cell(1, c + 1).Value = mcols[c];
        StyleHeader(ws.Range(1, 1, 1, mcols.Length));
        row = 2;
        foreach (var r in run.Results)
        foreach (var m in r.Measurements)
        {
            ws.Cell(row, 1).Value = r.ItemId;
            ws.Cell(row, 2).Value = r.Name;
            ws.Cell(row, 3).Value = m.Name;
            ws.Cell(row, 4).Value = m.ExpectedText;
            if (m.Numeric is double d && !double.IsNaN(d) && !double.IsInfinity(d)) ws.Cell(row, 5).Value = d; else ws.Cell(row, 5).Value = m.Value;
            ws.Cell(row, 6).Value = m.Unit ?? "";
            ws.Cell(row, 7).Value = m.PassText;
            row++;
        }
        if (row > 2) ConditionalStatus(ws.Range(2, 1, row - 1, mcols.Length), "G");
        double[] mwidths = { 14, 34, 36, 30, 44, 8, 8 };
        for (var c = 0; c < mwidths.Length; c++) ws.Column(c + 1).Width = mwidths[c];
        ws.SheetView.FreezeRows(1);

        // DV/PV 分区表
        foreach (var (section, title) in DvSections)
        {
            var rows = run.Results.Where(r => r.Section == section).ToList();
            if (rows.Count == 0) continue;
            ws = wb.AddWorksheet(title.Length > 28 ? title[..28] : title);
            string[] scols = { "Item ID", "Item", "Expected / Specification", "Actual", "Result" };
            for (var c = 0; c < scols.Length; c++) ws.Cell(1, c + 1).Value = scols[c];
            StyleHeader(ws.Range(1, 1, 1, scols.Length));
            row = 2;
            foreach (var r in rows)
            foreach (var m in r.Measurements)
            {
                ws.Cell(row, 1).Value = r.ItemId;
                ws.Cell(row, 2).Value = m.Name;
                ws.Cell(row, 3).Value = m.ExpectedText;
                ws.Cell(row, 4).Value = m.ValueText;
                ws.Cell(row, 5).Value = m.PassText;
                row++;
            }
            if (row > 2) ConditionalStatus(ws.Range(2, 1, row - 1, scols.Length), "E");
            double[] swidths = { 14, 40, 30, 60, 8 };
            for (var c = 0; c < swidths.Length; c++) ws.Column(c + 1).Width = swidths[c];
            ws.SheetView.FreezeRows(1);
        }

        // 原始通信数据（UDS 请求 / 响应、Agent 命令）
        ws = wb.AddWorksheet("Raw Data");
        string[] rcols = { "Item ID", "Time", "Channel", "Request", "Response", "Time (ms)" };
        for (var c = 0; c < rcols.Length; c++) ws.Cell(1, c + 1).Value = rcols[c];
        StyleHeader(ws.Range(1, 1, 1, rcols.Length));
        row = 2;
        foreach (var r in run.Results)
        foreach (var x in r.Raw)
        {
            ws.Cell(row, 1).Value = r.ItemId;
            ws.Cell(row, 2).Value = x.Time.ToString("HH:mm:ss.fff");
            ws.Cell(row, 3).Value = x.Channel;
            ws.Cell(row, 4).Value = Truncate(x.Request);
            ws.Cell(row, 5).Value = Truncate(x.Response);
            ws.Cell(row, 6).Value = Math.Round(x.ElapsedMs, 1);
            row++;
        }
        double[] rwidths = { 14, 14, 10, 50, 100, 10 };
        for (var c = 0; c < rwidths.Length; c++) ws.Column(c + 1).Width = rwidths[c];
        ws.SheetView.FreezeRows(1);

        // ClosedXML 只接受正式的 xlsx 扩展名。先写入内存，再落到调用方给出的路径，
        // 这样暂定文件可以用 .pending，最终文件也可以先落在旁边的临时名上。
        using var buffer = new MemoryStream();
        wb.SaveAs(buffer);
        File.WriteAllBytes(path, buffer.ToArray());
    }

    private static string Truncate(string text, int max = 30000) => text.Length <= max ? text : text[..max] + " …";

    // ============================ PDF ============================

    private static bool _fontConfigured;
    private const string FontName = "M57 CJK";

    /// <summary>
    /// 中文字体解析器：PDFsharp 无法直接读取 .ttc 字体集合（微软雅黑、宋体），
    /// 这里使用系统自带的 TrueType 中文字体（等线 → 黑体 → 楷体）。
    /// </summary>
    private sealed class CjkFontResolver : IFontResolver
    {
        private static readonly string FontDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]?> FontCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly string? Regular = FirstExisting(
            "Deng.ttf", "simhei.ttf", "simkai.ttf", "simfang.ttf",
            "NotoSansCJKsc-Regular.ttf", "NotoSansSC-Regular.ttf", "arialuni.ttf",
            "segoeui.ttf", "arial.ttf", "calibri.ttf", "tahoma.ttf");
        // 仅当常规体与对应粗体同属同一中文字体族时使用独立粗体文件；避免常规体用 simhei.ttf 时粗体误回退到无汉字的 arialbd.ttf
        private static readonly string? BoldFile = Regular is not null &&
            string.Equals(Path.GetFileName(Regular), "Deng.ttf", StringComparison.OrdinalIgnoreCase)
            ? FirstExisting("Dengb.ttf")
            : null;

        public static bool HasAnyFont => Regular is not null;

        private static string? FirstExisting(params string[] names) =>
            names.Select(n => Path.Combine(FontDir, n)).FirstOrDefault(File.Exists);

        public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic)
        {
            if (Regular is null) return null;
            if (bold && BoldFile is not null) return new FontResolverInfo(BoldFile, false, italic);
            return new FontResolverInfo(Regular, bold, italic);     // 无粗体文件时由 PDFsharp 模拟加粗
        }

        public byte[]? GetFont(string faceName) => FontCache.GetOrAdd(faceName, static path =>
        {
            try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        });
    }

    private static void EnsureFonts()
    {
        lock (ExportLock)
        {
            if (_fontConfigured) return;
            _fontConfigured = true;
            if (!CjkFontResolver.HasAnyFont) return;
            try { GlobalFontSettings.FontResolver ??= new CjkFontResolver(); }
            catch (InvalidOperationException) { /* 已被其他代码初始化 */ }
        }
    }

    public static void WritePdf(RunRecord run, string path, bool provisional = false)
    {
        EnsureFonts();
        var doc = new Document();
        doc.Info.Title = "M57 Hardware Test Platform Test Report";
        var normal = doc.Styles[StyleNames.Normal]!;
        if (CjkFontResolver.HasAnyFont) normal.Font.Name = FontName;
        normal.Font.Size = 9;
        var section = doc.AddSection();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.Orientation = Orientation.Landscape;
        section.PageSetup.LeftMargin = section.PageSetup.RightMargin = Unit.FromCentimeter(1.5);
        section.PageSetup.TopMargin = Unit.FromCentimeter(1.5);
        section.PageSetup.BottomMargin = Unit.FromCentimeter(2.0);
        section.PageSetup.FooterDistance = Unit.FromCentimeter(0.8);

        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Center;
        footer.Format.Font.Size = 8;
        footer.AddText($"{run.ProductName}  {run.Mis}  —  Page ");
        footer.AddPageField();
        footer.AddText(" / ");
        footer.AddNumPagesField();

        var title = section.AddParagraph("M57 Hardware Test Platform — Test Report");
        title.Format.Font.Size = 16;
        title.Format.Font.Bold = true;
        title.Format.SpaceAfter = 8;

        var okColor = new Color(0xDD, 0xF2, 0xDD);
        var failColor = new Color(0xF8, 0xD0, 0xD0);
        var warnColor = new Color(0xFC, 0xEB, 0xC5);
        var headColor = new Color(0x1F, 0x3A, 0x5F);

        Table NewTable(params double[] widthsCm)
        {
            var t = section.AddTable();
            t.Borders.Width = 0.4;
            t.Borders.Color = Colors.Gray;
            t.Format.Font.Size = 8;
            foreach (var w in widthsCm) t.AddColumn(Unit.FromCentimeter(w));
            return t;
        }

        void HeaderRow(Table t, params string[] names)
        {
            var hr = t.AddRow();
            hr.HeadingFormat = true;
            hr.Shading.Color = headColor;
            hr.Format.Font.Color = Colors.White;
            hr.Format.Font.Bold = true;
            for (var i = 0; i < names.Length; i++) hr.Cells[i].AddParagraph(names[i]);
        }

        void Heading(string text)
        {
            var p = section.AddParagraph(text);
            p.Format.Font.Size = 11;
            p.Format.Font.Bold = true;
            p.Format.SpaceBefore = 10;
            p.Format.SpaceAfter = 4;
            p.Format.KeepWithNext = true;
        }

        // 概要
        var info = NewTable(4.5, 21.5);
        foreach (var (k, v) in Header(run, provisional))
        {
            var r = info.AddRow();
            r.Cells[0].AddParagraph(k).Format.Font.Bold = true;
            r.Cells[1].AddParagraph(Wrap(v));
            if (k == "Overall Result") r.Cells[1].Shading.Color = run.Overall == "PASS" ? okColor : failColor;
        }

        // 逐项结果
        Heading("Detailed Test Results");
        var table = NewTable(1.0, 2.6, 6.6, 2.0, 12.0, 1.8);
        HeaderRow(table, "No.", "Item ID", "Name", "Result", "Actual / Failure Reason", "Time (ms)");
        var index = 1;
        foreach (var r in run.Results)
        {
            var tr = table.AddRow();
            tr.Cells[0].AddParagraph(index++.ToString());
            tr.Cells[1].AddParagraph(r.ItemId);
            tr.Cells[2].AddParagraph(Wrap(r.Name));
            tr.Cells[3].AddParagraph(TestEngine.StatusText(r.Status));
            var detail = r.Status is TestStatus.Pass
                ? string.Join("; ", r.Measurements.Take(6).Select(m => $"{m.Name}={m.ValueText}")) + (r.Measurements.Count > 6 ? " …" : "")
                : r.Message;
            if (string.IsNullOrEmpty(detail)) detail = r.Message;
            tr.Cells[4].AddParagraph(Wrap(Truncate(detail, 600)));
            tr.Cells[5].AddParagraph(r.DurationMs.ToString("0"));
            tr.Cells[3].Shading.Color = r.Status switch
            {
                TestStatus.Pass => okColor,
                TestStatus.Fail or TestStatus.Error => failColor,
                _ => warnColor,
            };
        }

        // DV/PV 分区
        foreach (var (key, name) in DvSections)
        {
            var rows = run.Results.Where(r => r.Section == key).ToList();
            if (rows.Count == 0) continue;
            Heading(name);
            var t = NewTable(2.6, 7.4, 5.5, 8.7, 1.8);
            HeaderRow(t, "Item ID", "Item", "Expected / Specification", "Actual", "Result");
            foreach (var r in rows)
            foreach (var m in r.Measurements)
            {
                var tr = t.AddRow();
                tr.Cells[0].AddParagraph(r.ItemId);
                tr.Cells[1].AddParagraph(Wrap(m.Name));
                tr.Cells[2].AddParagraph(Wrap(m.ExpectedText));
                tr.Cells[3].AddParagraph(Wrap(Truncate(m.ValueText, 300)));
                tr.Cells[4].AddParagraph(m.PassText);
                if (m.Pass == false) tr.Shading.Color = failColor;
            }
        }

        // UDS 原始数据
        var raws = run.Results.SelectMany(r => r.Raw.Where(x => x.Channel is "DoIP" or "DoCAN").Select(x => (r.ItemId, x))).ToList();
        if (raws.Count > 0)
        {
            Heading("Raw UDS Responses");
            var t = NewTable(2.6, 2.4, 6.0, 15.0);
            HeaderRow(t, "Item ID", "Time", "Request", "Response");
            foreach (var (id, x) in raws)
            {
                var tr = t.AddRow();
                tr.Cells[0].AddParagraph(id);
                tr.Cells[1].AddParagraph(x.Time.ToString("HH:mm:ss.fff"));
                tr.Cells[2].AddParagraph(Wrap(Truncate(x.Request, 200)));
                tr.Cells[3].AddParagraph(Wrap(Truncate(x.Response, 900)));
            }
        }

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        renderer.PdfDocument.Save(path);
    }

    /// <summary>在长串连接符或超长连续段处插入软换行点，既保证窄表格不溢出，也避免逐字切碎中文影响检索与复制。</summary>
    private static string Wrap(string text)
    {
        if (text.Length < 12) return text;
        var sb = new System.Text.StringBuilder(text.Length + text.Length / 8);
        var run = 0;
        var cjkRun = 0;
        foreach (var ch in text)
        {
            sb.Append(ch);
            if (char.IsWhiteSpace(ch)) { run = 0; cjkRun = 0; continue; }
            run++;
            if (ch > 0x2E80) cjkRun++;
            if ((ch is '_' or ';' or ',' or '/' or '=' or '-' && run >= 6) || cjkRun >= 8 || run >= 24)
            {
                sb.Append('​');
                run = 0;
                cjkRun = 0;
            }
        }
        return sb.ToString();
    }
}
