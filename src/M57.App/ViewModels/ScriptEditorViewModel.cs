using System.Collections.ObjectModel;
using System.Data;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using M57.Core.Models;
using M57.Core.Scripts;
using Microsoft.Win32;

namespace M57.App.ViewModels;

/// <summary>编辑器左侧列表里的一张工作表。单元格放在 DataTable 里，表格控件直接编辑它。</summary>
public sealed class SheetTab
{
    public required ScriptSheet Sheet { get; init; }
    public required DataTable Table { get; init; }
    public string Name => Sheet.Name;
    public string Kind { get; init; } = "";
    public string KindLabel => Kind switch
    {
        "Group" => "Group",
        "Command Dictionary" => "Command Dictionary",
        "Numeric Checks" => "Numeric Checks",
        "String Checks" => "String Checks",
        "Group List" => "Group List",
        "Configuration" => "Configuration",
        _ => "Other",
    };
    public DataView View => Table.DefaultView;
}

/// <summary>
/// 脚本编辑器：直接在程序里改表格脚本（单元格、增删行、调整顺序、新建分组），
/// 并能把选中的一步单独发出去，看原始收发报文和按判定表解析的结果。
/// </summary>
public partial class ScriptEditorViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly StringBuilder _output = new();

    public ScriptDocument Document { get; }
    public ObservableCollection<SheetTab> Sheets { get; } = new();

    [ObservableProperty] private SheetTab? _selectedSheet;
    [ObservableProperty] private object? _selectedItem;
    [ObservableProperty] private string _outputText = "";
    [ObservableProperty] private string _newGroupName = "";
    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private bool _isBusy;

    public string Title => $"Script Editor — {Path.GetFileName(Document.Path)}{(IsDirty ? " *" : "")}";
    public string FilePath => Document.Path;
    public bool IsIdle => !IsBusy;

    public string SheetHint => SelectedSheet?.Kind switch
    {
        "Group" => "One step per row, executed top-to-bottom. Type: Item / Wait / UDS / CAN1, CANFD1, CANFDB1 (digit = channel), optionally + _Cyc1..5 (cyclic) and _Judge_F / _Judge_S (decode); CAN_CycOff stops cyclic frames. Rows starting with # are skipped.",
        "Command Dictionary" => "Name -> Frame. Enter hex directly for UDS requests (22 F1 89); write ID:DATA for CAN frames (0x638:E1 40). Respond is the expected reply (XX = wildcard).",
        "Numeric Checks" => "Actual = Raw * Factor + Offset, compared against Min. / Max. Extraction rule: Format;StartByte,Length (e.g., Byte;4,2 or Float;4,4; StartByte is 1-based).",
        "String Checks" => "Extracts value per rule and compares to Expected Result; if Expected Result is blank, logs only without pass/fail judgment.",
        "Group List" => "Only groups checked with √ in TEST? are loaded. Sequence sorts numerically when numeric, otherwise by row order.",
        "Configuration" => "Product: product id; TestKind: EE / EMC / DV; Cyc1..Cyc5: cyclic frame periods (ms); CanTimeoutMs: timeout waiting for CAN step response.",
        _ => "",
    };

    public ScriptEditorViewModel(MainViewModel main, string path)
    {
        _main = main;
        Document = ScriptDocument.Load(path);
        RebuildTabs(null);
        Log($"Opened {path} ({Document.Sheets.Count} worksheets)");
    }

    partial void OnIsDirtyChanged(bool value) => OnPropertyChanged(nameof(Title));
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(IsIdle));
    partial void OnSelectedSheetChanged(SheetTab? value) => OnPropertyChanged(nameof(SheetHint));

    private const int MaxOutputChars = 64 * 1024;

    private void Log(string text)
    {
        _output.Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append("  ").AppendLine(text);
        if (_output.Length > MaxOutputChars)
        {
            var drop = _output.Length - MaxOutputChars / 2;
            while (drop < _output.Length && _output[drop] != '\n') drop++;
            if (drop < _output.Length) drop++;
            _output.Remove(0, drop);
        }
        OutputText = _output.ToString();
    }

    private static string KindOf(ScriptSheet sheet)
    {
        bool In(string[] names) => names.Contains(sheet.Name, StringComparer.OrdinalIgnoreCase);
        if (sheet.Name.Equals(ScriptFormat.ConfigSheet, StringComparison.OrdinalIgnoreCase)) return "Configuration";
        if (sheet.Name.Equals(ScriptFormat.GroupSheet, StringComparison.OrdinalIgnoreCase)) return "Group List";
        if (In(ScriptFormat.DictSheets)) return "Command Dictionary";
        if (In(ScriptFormat.JudgeFSheets)) return "Numeric Checks";
        if (In(ScriptFormat.JudgeSSheets)) return "String Checks";
        return sheet.IsStepSheet ? "Group" : "Other";
    }

    private void RebuildTabs(string? select)
    {
        Sheets.Clear();
        foreach (var sheet in Document.Sheets)
        {
            // 列名可能带 . ( ? 等字符，表格控件的绑定路径不认，所以内部列名用 C0、C1…，表头文字放在 Caption 里
            var table = new DataTable(sheet.Name);
            for (var c = 0; c < sheet.Columns.Count; c++)
                table.Columns.Add(new DataColumn($"C{c}", typeof(string)) { Caption = sheet.Columns[c].Length > 0 ? sheet.Columns[c] : $"(Col {c + 1})", DefaultValue = "" });
            foreach (var row in sheet.Rows) table.Rows.Add(row.Cast<object>().ToArray());
            table.AcceptChanges();
            table.RowChanged += (_, _) => IsDirty = true;
            table.RowDeleted += (_, _) => IsDirty = true;
            Sheets.Add(new SheetTab { Sheet = sheet, Table = table, Kind = KindOf(sheet) });
        }
        SelectedSheet = Sheets.FirstOrDefault(s => s.Name == select)
                        ?? Sheets.FirstOrDefault(s => s.Kind == "Group") ?? Sheets.FirstOrDefault();
    }

    /// <summary>把表格控件里的内容写回文档。</summary>
    private void Sync()
    {
        foreach (var tab in Sheets)
        {
            tab.Sheet.Rows.Clear();
            foreach (DataRow row in tab.Table.Rows)
            {
                if (row.RowState == DataRowState.Deleted) continue;
                tab.Sheet.Rows.Add(row.ItemArray.Select(v => v as string ?? "").Select(s => s.Trim()).ToList());
            }
            // 末尾的空行不保存
            while (tab.Sheet.Rows.Count > 0 && tab.Sheet.Rows[^1].All(c => c.Length == 0)) tab.Sheet.Rows.RemoveAt(tab.Sheet.Rows.Count - 1);
        }
    }

    private async Task<bool> WriteAsync(string path, bool keep)
    {
        Sync();
        try
        {
            await Task.Run(() => { if (keep) Document.Save(path); else Document.WriteTo(path); });
            return true;
        }
        catch (Exception e)
        {
            Log("Could not save: " + e.Message + (e is IOException ? " (Close the workbook in Excel if it is open.)" : ""));
            return false;
        }
    }

    private static string TempPath() => Path.Combine(Path.GetTempPath(), "m57-script-edit", Guid.NewGuid().ToString("N") + ".xlsx");

    private static void DeleteTemp(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ============================ 文件 ============================

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            if (!await WriteAsync(Document.Path, keep: true)) return;
            IsDirty = false;
            Log("Saved " + Document.Path);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task SaveAsAsync()
    {
        if (IsBusy) return;
        var dialog = new SaveFileDialog
        {
            Title = "Save Script As", Filter = "Test Script Workbook (*.xlsx)|*.xlsx",
            InitialDirectory = Path.GetDirectoryName(Document.Path), FileName = Path.GetFileName(Document.Path),
        };
        if (dialog.ShowDialog() != true) return;
        IsBusy = true;
        try
        {
            if (!await WriteAsync(dialog.FileName, keep: true)) return;
            IsDirty = false;
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(FilePath));
            Log("Saved as " + Document.Path);
        }
        finally { IsBusy = false; }
    }

    /// <summary>按加载脚本时的规则检查一遍，把全部问题连同工作表和行号列出来。</summary>
    [RelayCommand]
    private async Task ValidateAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        var temp = TempPath();
        try
        {
            if (!await WriteAsync(temp, keep: false)) return;
            var profiles = _main.Profiles.ToList();
            try
            {
                var script = await Task.Run(() => ExcelScriptLoader.Load(temp, profiles));
                Log($"Validation passed. Product {script.ProductId}, type {script.TestKind}, {script.Groups.Count} enabled groups, {script.Items.Count} steps.");
                foreach (var w in script.Warnings) Log("  Note: " + w);
            }
            catch (ScriptFormatException e)
            {
                Log(e.Message.Replace(Path.GetFileName(temp), Path.GetFileName(Document.Path)));
            }
            catch (Exception e) { Log("Validation failed: " + e.Message); }
        }
        finally
        {
            DeleteTemp(temp);
            IsBusy = false;
        }
    }

    /// <summary>保存并让主界面加载这份脚本。</summary>
    [RelayCommand]
    private async Task SaveAndLoadAsync()
    {
        if (IsBusy) return;
        if (_main.IsRunning) { Log("Wait for the active test to finish before loading the script."); return; }
        await SaveAsync();
        if (IsDirty) return;
        IsBusy = true;
        try
        {
            var ok = await _main.LoadScriptAsync(Document.Path);
            Log(ok ? "The script is loaded in the main window." : "Could not load the script. See the Execution Log in the main window or select Validate Script for details.");
        }
        catch (Exception e) { Log("Could not load the script: " + e.Message); }
        finally { IsBusy = false; }
    }

    // ============================ 分组与行 ============================

    [RelayCommand]
    private void AddGroup()
    {
        Sync();
        try
        {
            var sheet = Document.AddGroup(NewGroupName);
            RebuildTabs(sheet.Name);
            IsDirty = true;
            Log($"Created group '{sheet.Name}' and enabled it in {ScriptFormat.GroupSheet}");
            NewGroupName = "";
        }
        catch (ArgumentException e) { Log("Could not create group: " + e.Message); }
    }

    /// <summary>删除当前选中的分组表（界面先确认）。</summary>
    public void RemoveSelectedGroup()
    {
        if (SelectedSheet is not { Kind: "Group" } tab) return;
        Sync();
        Document.RemoveGroup(tab.Name);
        RebuildTabs(null);
        IsDirty = true;
        Log($"Deleted group '{tab.Name}'");
    }

    private (DataTable Table, int Index)? Current()
    {
        if (SelectedSheet is null || SelectedItem is not DataRowView view) return null;
        var index = SelectedSheet.Table.Rows.IndexOf(view.Row);
        return index < 0 ? null : (SelectedSheet.Table, index);
    }

    private void Select(DataTable table, int index)
    {
        if (index >= 0 && index < table.DefaultView.Count) SelectedItem = table.DefaultView[index];
    }

    private void Swap(int offset)
    {
        if (Current() is not (var table, var index)) return;
        var other = index + offset;
        if (other < 0 || other >= table.Rows.Count) return;
        (table.Rows[index].ItemArray, table.Rows[other].ItemArray) = (table.Rows[other].ItemArray, table.Rows[index].ItemArray);
        Select(table, other);
    }

    [RelayCommand] private void MoveUp() => Swap(-1);
    [RelayCommand] private void MoveDown() => Swap(1);

    [RelayCommand]
    private void InsertRow()
    {
        if (SelectedSheet is null) return;
        var table = SelectedSheet.Table;
        var index = Current()?.Index ?? table.Rows.Count - 1;
        var row = table.NewRow();
        // 分组表里新行沿用上一行的 Function，省得重复填
        if (SelectedSheet.Kind == "Group" && index >= 0 && table.Columns.Count > 0) row[0] = table.Rows[index][0];
        table.Rows.InsertAt(row, index + 1);
        IsDirty = true;
        Select(table, index + 1);
    }

    [RelayCommand]
    private void DuplicateRow()
    {
        if (Current() is not (var table, var index)) return;
        var row = table.NewRow();
        row.ItemArray = (object?[])table.Rows[index].ItemArray.Clone();
        table.Rows.InsertAt(row, index + 1);
        IsDirty = true;
        Select(table, index + 1);
    }

    [RelayCommand]
    private void DeleteRow()
    {
        if (Current() is not (var table, var index)) return;
        table.Rows.RemoveAt(index);
        IsDirty = true;
        Select(table, Math.Min(index, table.Rows.Count - 1));
    }

    // ============================ 发送与解析 ============================

    private static string CellOf(DataRow row, int column) => column >= 0 && column < row.Table.Columns.Count ? (row[column] as string ?? "").Trim() : "";

    /// <summary>调试时允许直接试被 # 注释掉的行。</summary>
    private static string Uncomment(string text) => text.TrimStart('#').Trim();

    private bool HasJudge(string[] sheetNames, string command) =>
        Document.Sheets.Where(s => sheetNames.Contains(s.Name, StringComparer.OrdinalIgnoreCase))
            .SelectMany(s => s.Rows).Select(r => r.Count > 0 ? r[0] : "")
            .Any(name => name.Equals(command, StringComparison.OrdinalIgnoreCase) || name.StartsWith(command + " for ", StringComparison.OrdinalIgnoreCase));

    private ScriptStep? StepFromSelection(out string problem)
    {
        problem = "";
        if (SelectedSheet is not { } tab || SelectedItem is not DataRowView view)
        {
            problem = "Select a row in a group sheet or command dictionary first.";
            return null;
        }
        var row = view.Row;
        var sheet = tab.Sheet;
        if (tab.Kind == "Group")
        {
            var type = Uncomment(CellOf(row, 1));
            if (type.Length == 0) { problem = "The Type cell is blank."; return null; }
            return new ScriptStep(Uncomment(CellOf(row, 0)), type, Uncomment(CellOf(row, 2)),
                CellOf(row, sheet.ColumnIndex("Limit(Min.)")), CellOf(row, sheet.ColumnIndex("Limit(Max.)")),
                CellOf(row, sheet.ColumnIndex("Unit")), CellOf(row, sheet.ColumnIndex("Parameter")));
        }
        if (tab.Kind == "Command Dictionary")
        {
            var name = Uncomment(CellOf(row, 0));
            var command = CellOf(row, 1);
            if (name.Length == 0 || command.Length == 0) { problem = "The command name or message is missing."; return null; }
            // 字典里的一行没有 Type：带冒号的按 CAN FD 加速帧从 CAN1 发，其余按 UDS 发；判定表里有同名的行就一并解析
            var type = CanMessage.LooksLike(command) ? "CANFDB1" : "UDS";
            if (HasJudge(ScriptFormat.JudgeFSheets, name)) type += "_Judge_F";
            else if (HasJudge(ScriptFormat.JudgeSSheets, name)) type += "_Judge_S";
            return new ScriptStep(name, type, name);
        }
        problem = "Select a row in a group sheet or command dictionary to send a message.";
        return null;
    }

    /// <summary>把选中的一步单独发出去：显示原始收发报文和判定表的解析结果。</summary>
    [RelayCommand]
    private async Task SendRowAsync()
    {
        if (IsBusy) return;
        Sync();
        var step = StepFromSelection(out var problem);
        if (step is null) { Log(problem); return; }
        IsBusy = true;
        try
        {
            var profiles = _main.Profiles.ToList();
            var fallback = _main.SelectedProfile;
            TestItemDefinition item;
            try { item = await Task.Run(() => ExcelScriptLoader.BuildStep(Document, profiles, fallback, step)); }
            catch (ScriptFormatException e) { Log($"▶ {step.Type}  {step.Command}\n    Invalid step: {e.Message}"); return; }
            catch (Exception e) { Log("Could not read the script: " + e.Message); return; }

            Log($"▶ [{_main.DebugTarget}] {step.Type}  {step.Command}    {item.Description}");
            var result = await _main.DebugStepAsync(item);
            var sb = new StringBuilder();
            foreach (var raw in result.Raw)
            {
                sb.AppendLine($"    TX [{raw.Channel}]  {raw.Request}");
                sb.AppendLine($"    RX [{raw.Channel}]  {raw.Response}    ({raw.ElapsedMs:0} ms)");
            }
            foreach (var m in result.Measurements)
            {
                var limit = m.Expected is { Length: > 0 } expected ? $"  Expected {expected}"
                    : m.Min is not null || m.Max is not null ? $"  Range {m.Min?.ToString("0.###") ?? "-∞"} to {m.Max?.ToString("0.###") ?? "+∞"}" : "";
                var mark = m.Pass switch { true => "√", false => "×", _ => "·" };
                sb.AppendLine($"    {mark} {m.Name} = {m.Value}{(m.Unit is { Length: > 0 } u ? " " + u : "")}{limit}");
            }
            sb.Append($"    ⇒ {M57.Core.Engine.TestEngine.StatusText(result.Status)}  {result.Message}  ({result.DurationMs:0} ms)");
            Log(sb.ToString());
        }
        catch (Exception e)
        {
            Log("Step execution failed: " + e.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ConnectEcuAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try { Log($"[{_main.DebugTarget}] " + await _main.DebugConnectEcuAsync()); }
        catch (Exception e) { Log("ECU connection failed: " + e.Message); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task StopCyclicAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var count = await _main.DebugCloseCanAsync();
            Log(count > 0 ? $"Stopped {count} cyclic messages and closed the CAN channel" : "No cyclic messages are active");
        }
        catch (Exception e) { Log("Could not close CAN channel: " + e.Message); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void ClearOutput()
    {
        _output.Clear();
        OutputText = "";
    }

    /// <summary>窗口关闭时停止调试中开始的周期报文。</summary>
    public void OnClosed() => _ = CloseCanSafeAsync();

    private async Task CloseCanSafeAsync()
    {
        try { await _main.DebugCloseCanAsync(); }
        catch (Exception e) { Log("Could not close CAN on exit: " + e.Message); }
    }
}
