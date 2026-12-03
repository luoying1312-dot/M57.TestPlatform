using ClosedXML.Excel;
using M57.Core.Models;

namespace M57.Core.Scripts;

/// <summary>
/// 生成表格脚本：把产品配置里的测试集写成一份可直接加载、可在 Excel 里修改的脚本，
/// 同时带上指令字典 / 判定表的示例和 Instruction 说明页，兼作模板。
/// </summary>
public static class ScriptTemplateWriter
{
    public const string ExampleSheet = "Example";
    public const string DvSheet = "DV_Flow";
    private static readonly string[] StepColumns = { "Function", "Type", "Command", "Limit(Min.)", "Limit(Max.)", "Unit", "TEST?", "Parameter", "ID" };

    /// <summary>新模板用独立文件名，保留已存在的脚本。</summary>
    public static string DefaultFileName(ProductProfile profile, TestKind kind) =>
        $"{string.Join("-", profile.DisplayName.Split(Path.GetInvalidFileNameChars().Append(' ').ToArray(), StringSplitOptions.RemoveEmptyEntries))}_{kind}_v{(kind == TestKind.DV ? 4 : 3)}_en.xlsx";

    public static void Write(ProductProfile profile, TestKind kind, string path)
    {
        using var wb = new XLWorkbook();

        // ---- Config ----
        var config = wb.AddWorksheet(ScriptFormat.ConfigSheet);
        WriteHeader(config, "Key", "Value", "Description");
        WriteRow(config, 2, "Product", profile.Id, "Product ID from the *.profile.json file in the profiles folder");
        WriteRow(config, 3, "TestKind", kind.ToString(), "EE or EMC for one DUT using the same test items, or DV for six parallel stations sharing a programmable power supply");
        WriteRow(config, 4, "Description", $"{profile.DisplayName} {kind} default test sequence", "Reference only");
        WriteRow(config, 5, "Cyc1", "100", "Transmission interval in ms for CAN steps with _Cyc1 in Type");
        WriteRow(config, 6, "Cyc2", "200", "_Cyc2 transmission interval in ms");
        WriteRow(config, 7, "Cyc3", "500", "_Cyc3 transmission interval in ms");
        WriteRow(config, 8, "Cyc4", "1000", "_Cyc4 transmission interval in ms");
        WriteRow(config, 9, "Cyc5", "2000", "_Cyc5 transmission interval in ms");
        WriteRow(config, 10, "CanTimeoutMs", "1000", "CAN response timeout in ms");
        Fit(config, 16, 54, 90);

        // ---- 分组 ----
        var groups = new List<(string Sheet, bool Enabled, List<TestItemDefinition> Items)>();
        if (kind == TestKind.DV)
        {
            var flow = profile.DvSequence.Select(profile.FindItem).OfType<TestItemDefinition>()
                .Where(i => i.Id is not (SequenceConnection.Agent or "DV-SIG-01")).ToList();
            groups.Add((DvSheet, true, flow));
        }
        else
        {
            // EE / EMC：板级电气接口各分组默认启用；性能测试各分组默认不启用，需要时在 TestGroup 里打 √
            var used = new HashSet<string>(ScriptFormat.ReservedSheets.Append(ExampleSheet), StringComparer.OrdinalIgnoreCase);
            var connections = new List<TestItemDefinition> { SequenceConnection.Create(SequenceConnection.Agent)!, SequenceConnection.Create(SequenceConnection.Ecu)! };
            groups.Add((SheetName("Device Connections", used), true, connections));
            foreach (var category in new[] { TestCategory.EE, TestCategory.PT })
            foreach (var group in profile.Items.Where(i => i.Category == category).GroupBy(i => i.Group))
                groups.Add((SheetName(group.Key, used), category == TestCategory.EE, group.ToList()));
        }

        var groupSheet = wb.AddWorksheet(ScriptFormat.GroupSheet);
        WriteHeader(groupSheet, "Part Group", "Sequence", "TEST?", "Description");
        var r = 2;
        foreach (var (sheet, enabled, items) in groups)
            WriteRow(groupSheet, r, sheet, (r++ - 1).ToString(), enabled ? "√" : "", $"{items.Count} steps");
        WriteRow(groupSheet, r, ExampleSheet, (r - 1).ToString(), "", "Disabled examples of UDS, evaluation, and wait steps");
        Fit(groupSheet, 34, 12, 10, 70);

        foreach (var (sheet, _, items) in groups)
        {
            var ws = wb.AddWorksheet(sheet);
            WriteHeader(ws, StepColumns);
            var row = 2;
            foreach (var item in items)
            {
                ws.Cell(row, 1).Value = item.Name;
                ws.Cell(row, 2).Value = ScriptFormat.TypeItem;
                ws.Cell(row, 3).Value = item.Id;
                ws.Cell(row, 7).Value = item.DefaultSelected ? "√" : "";
                row++;
            }
            Fit(ws, 44, 14, 22, 12, 12, 8, 8, 30, 16);
        }

        // ---- Example：通用步骤 ----
        var temperature = $"22 {profile.TemperatureDid >> 8:X2} {profile.TemperatureDid & 0xFF:X2}";
        var voltage = $"22 {profile.VoltageDid >> 8:X2} {profile.VoltageDid & 0xFF:X2}";
        var example = wb.AddWorksheet(ExampleSheet);
        WriteHeader(example, StepColumns);
        WriteRow(example, 2, "Wait 0.5 s", ScriptFormat.TypeWait, "0.5", "", "", "", "√");
        WriteRow(example, 3, "Read software version (record only)", ScriptFormat.TypeUdsS, "Read_SW_Version", "", "", "", "√");
        WriteRow(example, 4, "Read and evaluate temperature channel 1", ScriptFormat.TypeUdsF, "Read_Temperature", "", "", "", "√");
        WriteRow(example, 5, "Read the voltage DID (hex request)", ScriptFormat.TypeUds, voltage, "", "", "", "√");
        WriteRow(example, 6, "Send one wake-up frame on CAN1 without waiting for a response", "CAN1", "Wakeup", "", "", "", "√");
        WriteRow(example, 7, "Send cyclic keep-alive on CAN1 (CAN FD with BRS)", "CANFDB1_Cyc1", "Keep_Alive", "", "", "", "√");
        WriteRow(example, 8, "Send a request on CAN1 and evaluate its response", "CANFDB1_Judge_F", "Read_Board_Volt", "", "", "", "√");
        WriteRow(example, 9, "Stop all cyclic messages", "CAN_CycOff", "", "", "", "", "√");
        WriteRow(example, 10, "# Comment rows starting with # are skipped", ScriptFormat.TypeWait, "10");
        Fit(example, 44, 18, 22, 12, 12, 8, 8, 30, 16);

        var dict = wb.AddWorksheet(ScriptFormat.DictSheet);
        WriteHeader(dict, "UDS Message", "Command", "Respond", "Description");
        WriteRow(dict, 2, "Read_SW_Version", "22 F1 89", "62 F1 89", "ECU Software Version");
        WriteRow(dict, 3, "Read_Temperature", temperature, "62" + temperature[2..], "Temperature DID, one 4-byte Float32 per channel");
        WriteRow(dict, 4, "Read_Voltage", voltage, "62" + voltage[2..], "Voltage DID, one 4-byte Float32 per channel");
        WriteRow(dict, 5, "Default_Session", "10 01", "50 01", "Return to the default session");
        WriteRow(dict, 6, "Wakeup", "0x638:E1 40 FF FF FF FF FF FF", "", "CAN frame example (ID:DATA). Replace the sample ID and data with values from the product communication matrix.");
        WriteRow(dict, 7, "Keep_Alive", "0x111:00 00 00 00 00 00 02 00", "", "CAN frame example for cyclic transmission with _Cyc1");
        WriteRow(dict, 8, "Read_Board_Volt", "0x700:01 00", "0x701:01 XX XX", "CAN frame example. Respond defines the response ID and data pattern. XX matches any byte.");
        Fit(dict, 24, 32, 20, 60);

        var judgeF = wb.AddWorksheet(ScriptFormat.JudgeFSheet);
        WriteHeader(judgeF, "UDS Message", "UDS DATA", "Factor", "Offset", "Min.", "Max.", "Unit", "Name");
        WriteRow(judgeF, 2, "Read_Temperature", "Float;4,4", "1", "0", "-48", "120", "℃", "Temperature Channel 1");
        WriteRow(judgeF, 3, "Read_Board_Volt", "Byte;2,2", "0.001", "0", "0", "20", "V", "Board Voltage (CAN response bytes 2–3)");
        Fit(judgeF, 24, 14, 9, 9, 9, 9, 8, 32);

        var judgeS = wb.AddWorksheet(ScriptFormat.JudgeSSheet);
        WriteHeader(judgeS, "UDS Message", "UDS DATA", "Expected Result", "Name");
        WriteRow(judgeS, 2, "Read_SW_Version", "Ascii;4,0", "", "ECU Software Version");
        Fit(judgeS, 24, 14, 26, 26);

        // ---- Instruction ----
        var ins = wb.AddWorksheet(ScriptFormat.InstructionSheet);
        WriteHeader(ins, "Item", "Syntax", "Description");
        string[][] lines =
        {
            new[] { "Script Structure", "Config / TestGroup / Group worksheets", "Config specifies the product and test type. TestGroup lists the groups and their matching worksheets. Each group worksheet has one step per row and runs from top to bottom." },
            new[] { "TestGroup · TEST?", "√", "Mark TEST? with √ to load a group. Numeric Sequence values sort in ascending order. Other values and blanks follow worksheet order." },
            new[] { "Group Worksheet · TEST?", "√", "Selects the step by default. Change the selection in the test tree after loading. If the sheet has no TEST? column, all steps are selected by default." },
            new[] { "Comments", "#", "Rows with Function, Type, or Command starting with # are skipped. Rows with an empty Type are also skipped." },
            new[] { "Type = Item", "Enter the test item ID in Command", "Run a test item from the product profile (such as EE-I2C-01 or DV-BOOT-01) using its defined criteria. Function supplies the display name when present. Parameter accepts a JSON object to override parameters, such as {\"count\": 3}." },
            new[] { "Device Connections", "Item / CONNECT-AGENT or CONNECT-ECU", "EE/EMC can connect the Agent and ECU within the sequence. DV-BOOT-01 powers on the ECU and establishes DoIP. DV/PV skips Agent steps." },
            new[] { "Type = UDS", "Enter a command name or hex in Command", "Send a UDS request and pass on a positive response. Command can be a name from UDS-Diag or a hex request such as 22 F1 89. A response must start with the Respond pattern if one is provided." },
            new[] { "Type = UDS_Judge_F", "Enter the command name in Command", "Extract numeric values using UDS_Judge_F. Actual value = raw value × Factor + Offset. Compare it with Min. and Max. One command can have multiple checks. Limit(Min.), Limit(Max.), and Unit on the step override the table values." },
            new[] { "Type = UDS_Judge_S", "Enter the command name in Command", "Extract a string using UDS_Judge_S and compare it with Expected Result. Leave Expected Result blank to record the value only." },
            new[] { "Type = Wait", "Enter seconds in Command", "Wait for the specified duration. Enter 5 or Wait_5 in Command, or enter Wait_5 in Type." },
            new[] { "Type = CAN1 / CANFD1 / CANFDB1", "Enter a command name or ID:DATA in Command", "Send one frame from the CAN adapter. CAN is Classical CAN, CANFD is CAN FD, and CANFDB is CAN FD with BRS. The suffix selects channel 1–8 and defaults to 1. Write the hex ID and payload as ID:DATA, such as 0x638:E1 40 FF. IDs above 0x7FF use extended frames." },
            new[] { "CAN Response", "Respond column in the command dictionary", "Leave blank or enter / to send without waiting. Enter 0x701 to wait for any frame with that ID. Enter 0x701:01 XX XX to also require a data prefix of 01. XX matches any byte. A timeout under CanTimeoutMs in Config results in FAIL." },
            new[] { "Add _Cyc1 through _Cyc5 to Type", "For example, CANFDB1_Cyc1", "Transmit cyclically using the Cyc1–Cyc5 interval in Config (ms). Sending a new cyclic message with the same ID and channel replaces its data. All cyclic messages stop when the script ends." },
            new[] { "Type = CAN_CycOff", "Leave Command blank", "Stop cyclic messages on all channels. CAN_CycOff1 stops only CAN1." },
            new[] { "Add _Judge_F or _Judge_S to Type", "For example, CANFDB1_Judge_F", "Use evaluation tables for CAN responses with the same syntax as UDS. Byte positions start at 1, the first byte of the CAN payload." },
            new[] { "Command Names in Evaluation Tables", "Command name or CommandName for Label", "Use one row per value to evaluate for a command. A name such as Read_Temp for CPU uses the text after for as the display label." },
            new[] { "CAN Adapter", "Project Settings → Test Tools", "Select the DoCAN Adapter. For FigKey FKVCI, the FKVCI Channel setting selects the device and CAN1–CAN8 address its channels 1–8. Set canBitrate and canDataBitrate in the product profile. Six-station DV hardware runs do not support CAN message steps." },
            new[] { "Editing and Debugging", "Edit Script on the toolbar", "Edit cells, manage rows, and create groups in the editor. Select a row and choose Send Selected Row to send that step and view the response and evaluation results." },
            new[] { "UDS DATA", "Format;start byte,length", "Byte positions start at 1. The first UDS response byte is the service ID (for example, 62). Data returned by service 22 starts at byte 4. Enter 0 or leave length blank to read to the end." },
            new[] { "UDS DATA Formats", "Byte / Float / Ascii / Hex", "Byte is an unsigned big-endian integer (1–8 bytes). Float is big-endian IEEE 754 (4 or 8 bytes). Ascii is text. Hex preserves the raw bytes (for example, 01 A2)." },
            new[] { "ID", "Optional", "The test item ID appears in the UI and reports. If blank, Item steps use their profile ID and other steps use GroupName-Index." },
            new[] { "Six-Station DV", "TestKind = DV", "Each enabled station runs the checked steps. The application coordinates the shared power supply for power-on (DV-BOOT-01) and current logging (DV-PC-01)." },
        };
        for (var i = 0; i < lines.Length; i++) WriteRow(ins, i + 2, lines[i]);
        Fit(ins, 22, 30, 120);
        ins.Column(3).Style.Alignment.WrapText = true;

        var rev = wb.AddWorksheet(ScriptFormat.RevisionSheet);
        WriteHeader(rev, "Version", "Date", "Author", "Changes");
        WriteRow(rev, 2, kind == TestKind.DV ? "4.0" : "3.0", DateTime.Now.ToString("yyyy-MM-dd"), "M57 Test Platform",
            "Added CAN steps for single-frame transmission, cyclic transmission, waiting for responses, and response evaluation, with examples");
        Fit(rev, 10, 14, 16, 60);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        wb.SaveAs(path);
    }

    /// <summary>Excel 工作表名最长 31 个字符，且不能含 / \ ? * [ ] :。</summary>
    private static string SheetName(string group, HashSet<string> used)
    {
        var chars = group.Select(c => "/\\?*[]:'".Contains(c) ? '_' : c).ToArray();
        var name = string.Join("_", new string(chars).Split(new[] { ' ', '_' }, StringSplitOptions.RemoveEmptyEntries));
        if (name.Length == 0) name = "Group";
        if (name.Length > 28) name = name[..28];
        var result = name;
        for (var n = 2; !used.Add(result); n++) result = $"{name}_{n}";
        return result;
    }

    private static void WriteHeader(IXLWorksheet ws, params string[] names)
    {
        for (var i = 0; i < names.Length; i++) ws.Cell(1, i + 1).Value = names[i];
        var header = ws.Range(1, 1, 1, names.Length);
        header.Style.Font.Bold = true;
        header.Style.Font.FontColor = XLColor.White;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#1F3A5F");
        ws.SheetView.FreezeRows(1);
    }

    private static void WriteRow(IXLWorksheet ws, int row, params string[] values)
    {
        for (var i = 0; i < values.Length; i++)
            ws.Cell(row, i + 1).SetValue(values[i]);        // 一律按文本写入，避免 “0.5”“10 01” 被 Excel 改写
    }

    private static void Fit(IXLWorksheet ws, params double[] widths)
    {
        for (var i = 0; i < widths.Length; i++) ws.Column(i + 1).Width = widths[i];
    }
}
