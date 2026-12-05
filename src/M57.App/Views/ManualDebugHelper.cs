using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using M57.App.ViewModels;
using M57.Core.Models;
using M57.Core.Scripts;
using Microsoft.Win32;

namespace M57.App.Views;

internal sealed record QuickProtocolPreset(string Label, string Payload)
{
    public override string ToString() => Label;
}

internal readonly record struct DirectProtocolOutcome(bool Ok, string DisplaySummary, string MonitorLine);

/// <summary>Manual.vi 左侧 Step 列表项（对应 Function / Type / Step No. / Command / Response 五列并支持半自动勾选）。</summary>
public partial class ManualStepQueueItem : ObservableObject
{
    public TestItemDefinition Definition { get; }
    public int Order { get; }
    public string Id => Definition.Id;
    public string Function { get; }
    public string Type { get; }
    public string StepNo { get; }
    public string Command { get; }
    public string Response { get; }

    [ObservableProperty] private bool _include = true;
    [ObservableProperty] private bool _isCurrent;
    [ObservableProperty] private string _stateText = "Pending";

    public ManualStepQueueItem(int order, TestItemDefinition def, string? function = null)
    {
        Order = order;
        Definition = def;
        Function = function ?? def.Group;
        Type = ExtractParam(def, "src_type") ?? def.Executor;
        StepNo = TryGetParam(def, "src_command", out var srcCmd)
            ? srcCmd
            : (string.IsNullOrWhiteSpace(def.Name) ? def.Id : def.Name);
        Command = TryGetParam(def, "src_dict_command", out var dictCmd)
            ? dictCmd
            : (ExtractParam(def, "request", "message", "command", "send", "payload") ?? def.Command ?? "");
        Response = TryGetParam(def, "src_dict_response", out var dictResp)
            ? dictResp
            : (ExtractParam(def, "expect", "respond", "response", "expected") ?? "");
    }

    private static bool TryGetParam(TestItemDefinition def, string key, out string value)
    {
        if (def.Params.TryGetPropertyValue(key, out var node) && node is not null)
        {
            value = node.ToString().Trim();
            return true;
        }
        value = "";
        return false;
    }

    private static string? ExtractParam(TestItemDefinition def, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (def.Params.TryGetPropertyValue(k, out var node) && node is not null)
            {
                var s = node.ToString().Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        return null;
    }
}

/// <summary>Manual.vi 左侧 Function 分组行。</summary>
public partial class ManualFunctionGroupItem : ObservableObject
{
    public string Function { get; }
    public int StepCount { get; }

    [ObservableProperty] private bool _include = true;
    [ObservableProperty] private string _statusText = "Ready";

    public ManualFunctionGroupItem(string function, int stepCount, bool include)
    {
        Function = function;
        StepCount = stepCount;
        Include = include;
    }
}

/// <summary>1:1 复刻 LabVIEW Manual.vi 右侧 Data.Display 九列表格行。</summary>
public sealed class ManualDisplayRow
{
    public string CyclesNo { get; init; } = "1";
    public string Function { get; init; } = "";
    public string StepNo { get; init; } = "";
    public string Command { get; init; } = "";
    public string Response { get; init; } = "";
    public string Data { get; init; } = "";
    public string LimitMin { get; init; } = "";
    public string LimitMax { get; init; } = "";
    public string Unit { get; init; } = "";
    public string Result { get; init; } = "";
}

/// <summary>Manual.vi 与 Debug.vi 共享的快捷指令模板、总线格式化与日志/CSV 导出辅助类。</summary>
internal static class ManualDebugHelper
{
    public static readonly QuickProtocolPreset[] Presets =
    [
        new("22 F1 89 — Read SW Version", "22 F1 89"),
        new("22 F1 80 — Read Boot Version", "22 F1 80"),
        new("22 FE 01 — Read Diag Status DID", "22 FE 01"),
        new("10 03 — Enter Extended Session", "10 03"),
        new("10 01 — Return Default Session", "10 01"),
        new("19 02 0F — Read Active DTCs", "19 02 0F"),
        new("14 FF FF FF — Clear All DTCs", "14 FF FF FF"),
        new("11 01 — ECU Hard Reset", "11 01"),
        new("3E 00 — Single TesterPresent", "3E 00"),
        new("0x501:01 00.. — PEPS Wake Frame", "0x501:01 00 00 00 00 00 00 00"),
        new("0x638:E1 55 00 00 — CAN Test Frame", "0x638:E1 55 00 00"),
    ];

    public static string FormatRawExchange(RawExchange raw)
    {
        var elapsed = raw.ElapsedMs > 0 ? $" ({raw.ElapsedMs:0.0} ms)" : "";
        return $"[{DateTime.Now:HH:mm:ss.fff}] TX: {raw.Request}  |  RX: {raw.Response}{elapsed}\r\n";
    }

    public static void SetBadgeState(Border badge, TextBlock textBlock, bool ok, string text)
    {
        // 颜色取 App.xaml 统一的通过/失败 token；文字前加 ✓ / ✕，状态不只靠颜色区分。
        badge.Background = Resource(badge, ok ? "Ui.Brush.PassSurface" : "Ui.Brush.FailSurface");
        badge.BorderBrush = Resource(badge, ok ? "Ui.Brush.PassBorder" : "Ui.Brush.FailBorder");
        textBlock.Foreground = ok ? M57.App.Palette.Pass : M57.App.Palette.Fail;
        textBlock.Text = (ok ? "✓ " : "✕ ") + text;
    }

    private static Brush Resource(FrameworkElement element, string key) =>
        element.TryFindResource(key) as Brush ?? Brushes.Transparent;

    public static async Task<DirectProtocolOutcome> SendDirectPayloadAsync(
        MainViewModel vm,
        int? stationIndex,
        string payloadText,
        int channel,
        CanFrameKind kind,
        int periodMs)
    {
        var text = (payloadText ?? "").Trim();
        if (string.IsNullOrWhiteSpace(text))
            return new(false, "Please enter UDS Hex (e.g. 22 F1 89) or CAN frame (e.g. 0x501:01 00 00 00).", "");

        if (CanMessage.LooksLike(text))
        {
            var colon = text.IndexOf(':');
            var idHex = text[..colon].Trim();
            var dataHex = text[(colon + 1)..].Trim();
            var msg = await vm.ManualSendCanAsync(channel, idHex, dataHex, kind, periodMs, stationIndex);
            var ok = !msg.StartsWith("CAN transmit failed") && !msg.StartsWith("Test is running") && !msg.StartsWith("Device connection is not ready");
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] CAN{channel} [{kind}] {(periodMs > 0 ? $"Cyclic {periodMs}ms " : "")}TX: {idHex} -> {dataHex} | {msg}\r\n";
            return new(ok, $"[{DateTime.Now:HH:mm:ss}] {msg}", line);
        }

        var uds = await vm.ManualSendUdsAsync(text, stationIndex);
        var sb = new StringBuilder();
        sb.AppendLine($"[{DateTime.Now:HH:mm:ss}] UDS {(uds.Success ? "PASS" : "FAIL")} ({uds.ElapsedMs:0.0} ms)");
        sb.AppendLine($"  TX: {uds.RequestHex}");
        if (!string.IsNullOrWhiteSpace(uds.ResponseHex))
            sb.AppendLine($"  RX: {uds.ResponseHex}");
        sb.Append($"  Info: {uds.Message}");
        return new(uds.Success, sb.ToString(), "");
    }

    public static string FormatStepResult(TestItemDefinition def, TestResult result, int? round = null, int? total = null)
    {
        var prefix = round.HasValue && total.HasValue && total.Value > 1 ? $"[{round}/{total}] " : "";
        var sb = new StringBuilder();
        sb.AppendLine($"[{DateTime.Now:HH:mm:ss}] {prefix}{def.Id} {def.Name} -> {result.Status} ({result.DurationMs:0} ms)");
        if (!string.IsNullOrWhiteSpace(result.Message))
            sb.AppendLine($"  Message: {result.Message}");
        foreach (var m in result.Measurements)
            sb.AppendLine($"  - {m.Name}: {m.Value} {m.Unit} (Pass={m.Pass})");
        return sb.ToString();
    }

    public static IEnumerable<ManualDisplayRow> BuildDisplayRows(TestItemDefinition def, TestResult result, int cycleNo)
    {
        if (result.Measurements.Count == 0)
        {
            var raw = result.Raw.FirstOrDefault();
            yield return new ManualDisplayRow
            {
                CyclesNo = cycleNo.ToString(CultureInfo.InvariantCulture),
                Function = def.Group,
                StepNo = $"{def.Id} {def.Name}",
                Command = M57.App.ViewModels.MeasurementTraceRow.StripCanChannelPrefix(raw?.Request ?? def.Command ?? ""),
                Response = M57.App.ViewModels.MeasurementTraceRow.TrimCanResponse(raw?.Response),
                Data = M57.App.ViewModels.MeasurementTraceRow.StripCanChannelPrefix(result.Message),
                Unit = "ms",
                LimitMax = result.DurationMs.ToString("0", CultureInfo.InvariantCulture),
                Result = result.Status.ToString(),
            };
            yield break;
        }

        for (var i = 0; i < result.Measurements.Count; i++)
        {
            var m = result.Measurements[i];
            var raw = i < result.Raw.Count ? result.Raw[i] : result.Raw.LastOrDefault();
            yield return new ManualDisplayRow
            {
                CyclesNo = cycleNo.ToString(CultureInfo.InvariantCulture),
                Function = def.Group,
                StepNo = $"{def.Id} · {m.Name}",
                Command = M57.App.ViewModels.MeasurementTraceRow.StripCanChannelPrefix(raw?.Request ?? def.Command ?? ""),
                Response = M57.App.ViewModels.MeasurementTraceRow.TrimCanResponse(raw?.Response),
                Data = M57.App.ViewModels.MeasurementTraceRow.StripCanChannelPrefix(m.Value),
                LimitMin = m.Min is double mn ? mn.ToString("0.###", CultureInfo.InvariantCulture) : "",
                LimitMax = m.Max is double mx ? mx.ToString("0.###", CultureInfo.InvariantCulture) : (m.Expected ?? ""),
                Unit = m.Unit ?? "",
                Result = m.Pass switch { true => "Pass", false => "Fail", null => "Record" },
            };
        }
    }

    public static bool TryParsePositiveInt(string text, int fallback, int min, int max, out int value)
    {
        if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            value = Math.Clamp(value, min, max);
            return true;
        }
        value = fallback;
        return false;
    }

    public static string? SaveLogToFile(Window owner, string defaultName, string content)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Save Debug Monitor Log",
            Filter = "Text Log (*.log;*.txt)|*.log;*.txt|All Files (*.*)|*.*",
            FileName = $"{defaultName}_{DateTime.Now:yyyyMMdd_HHmmss}.log"
        };
        if (dlg.ShowDialog(owner) != true) return null;
        File.WriteAllText(dlg.FileName, content, new UTF8Encoding(true));
        return dlg.FileName;
    }

    public static string? SaveDisplayCsv(Window owner, IEnumerable<ManualDisplayRow> rows, string filePrefix = "Manual_DataDisplay")
    {
        var path = SelectDisplayCsvPath(owner, filePrefix);
        if (path is null) return null;

        using var writer = new StreamWriter(path, append: false, new UTF8Encoding(true));
        writer.WriteLine(DisplayCsvHeader);
        foreach (var row in rows)
            WriteDisplayCsvRow(writer, row);
        return path;
    }

    internal const string DisplayCsvHeader = "Function,Step No.,Command,Response,Data,Limit(Min),Limit(Max),Unit,Result";

    internal static string? SelectDisplayCsvPath(Window owner, string filePrefix)
    {
        var dlg = new SaveFileDialog
        {
            Title = $"Save {filePrefix} Results (.csv)",
            Filter = "CSV File (*.csv)|*.csv|All Files (*.*)|*.*",
            FileName = $"{filePrefix}_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };
        return dlg.ShowDialog(owner) == true ? dlg.FileName : null;
    }

    internal static void WriteDisplayCsvRow(TextWriter writer, ManualDisplayRow row) =>
        writer.WriteLine(string.Join(",",
            Csv(row.Function), Csv(row.StepNo), Csv(row.Command), Csv(row.Response),
            Csv(row.Data), Csv(row.LimitMin), Csv(row.LimitMax), Csv(row.Unit), Csv(row.Result)));

    private static string Csv(string? v)
    {
        v ??= "";
        return v.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? $"\"{v.Replace("\"", "\"\"")}\"" : v;
    }
}
