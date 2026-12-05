using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using M57.Core.Models;

namespace M57.App;

/// <summary>
/// 状态色。优先取 App.xaml 中的同名画刷，保证 XAML 和转换器用同一组颜色；
/// 没有 Application（例如单元测试）时用相同数值的后备色。
/// </summary>
internal static class Palette
{
    public static readonly Brush Pass = Resolve("PassBrush", 0x16, 0x73, 0x4A);
    public static readonly Brush Fail = Resolve("FailBrush", 0xB5, 0x2C, 0x36);
    public static readonly Brush Warn = Resolve("WarnBrush", 0x8A, 0x51, 0x0B);
    public static readonly Brush Running = Resolve("RunBrush", 0x18, 0x5E, 0xAA);
    public static readonly Brush Idle = Resolve("IdleBrush", 0x7B, 0x85, 0x94);
    public static readonly Brush Text = Resolve("TextBrush", 0x17, 0x28, 0x3C);
    public static readonly Brush Muted = Resolve("MutedBrush", 0x51, 0x61, 0x74);

    private static Brush Resolve(string key, byte r, byte g, byte b)
    {
        var color = Application.Current?.TryFindResource(key) is SolidColorBrush resource
            ? resource.Color
            : Color.FromRgb(r, g, b);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public static Brush ForStatus(TestStatus status) => status switch
    {
        TestStatus.Pass => Pass,
        TestStatus.Fail or TestStatus.Error => Fail,
        TestStatus.Warn or TestStatus.Aborted or TestStatus.Skipped => Warn,
        TestStatus.Running => Running,
        _ => Idle,
    };
}

/// <summary>测试状态 → 颜色。</summary>
public sealed class StatusBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is TestStatus s ? Palette.ForStatus(s) : Palette.Idle;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>日志级别 / PASS-FAIL 文本 → 颜色。</summary>
public sealed class LevelBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => (value as string) switch
    {
        "PASS" => Palette.Pass,
        "FAIL" or "ERROR" => Palette.Fail,
        "WARN" or "ABORT" or "SKIP" or "PARTIAL" => Palette.Warn,
        "RUNNING" => Palette.Running,
        "—" => Palette.Muted,
        _ => Palette.Text,
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>连接状态 → 绿 / 红。</summary>
public sealed class BoolBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Palette.Pass : Palette.Fail;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class BoolVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        (value is true || value is int and > 0) != Invert ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Module 1..6 页签 LED 状态灯颜色（严格复刻 LabVIEW Main.vi：运行中亮黄，通过绿，失败红，未运行银灰）。</summary>
public sealed class ModuleLedBrushConverter : IValueConverter
{
    private static readonly Brush LedRunning = Create(0xFA, 0xCC, 0x15);
    private static readonly Brush LedPass = Create(0x22, 0xC5, 0x5E);
    private static readonly Brush LedFail = Create(0xEF, 0x44, 0x44);
    private static readonly Brush LedIdle = Create(0x9C, 0xA3, 0xAF);

    private static Brush Create(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is TestStatus s
        ? s switch
        {
            TestStatus.Running => LedRunning,
            TestStatus.Pass => LedPass,
            TestStatus.Fail or TestStatus.Error => LedFail,
            _ => LedIdle,
        }
        : LedIdle;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>测试状态 → Segoe MDL2 / Fluent 图标字符，让状态在颜色之外还有形状可辨。</summary>
public sealed class StatusGlyphConverter : IValueConverter
{
    public const string Pass = "";    // CheckMark
    public const string Fail = "";    // Cancel
    public const string Running = ""; // Play
    public const string Warn = "";    // Warning
    public const string Idle = "";    // CircleRing

    /// <summary>ConverterParameter="NoIdle" 时未执行状态不显示图标（LED 本身已表示空闲）。</summary>
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var idle = parameter as string == "NoIdle" ? string.Empty : Idle;
        return value is TestStatus s
            ? s switch
            {
                TestStatus.Pass => Pass,
                TestStatus.Fail or TestStatus.Error => Fail,
                TestStatus.Running => Running,
                TestStatus.Warn or TestStatus.Aborted or TestStatus.Skipped => Warn,
                _ => idle,
            }
            : idle;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>
/// 明细表“结果”列显示文字：底层值保持 Pass / Fail / Warn / Record 不变（样式触发器按它判断），
/// 界面上判定词统一大写，Record 按当前语言显示。
/// </summary>
public sealed class ResultTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => (value as string) switch
    {
        null => string.Empty,
        "Pass" => "PASS",
        "Fail" => "FAIL",
        "Warn" => "WARN",
        "Record" => M57.App.Localization.Loc.T("Result.Record"),
        // 循环表“状态”列：底层值供 DataTrigger 着色，界面只翻译显示
        "Run" => M57.App.Localization.Loc.T("Cycle.StepStatus.Run"),
        "Unchecked" => M57.App.Localization.Loc.T("Cycle.StepStatus.Unchecked"),
        "Missing Info" => M57.App.Localization.Loc.T("Cycle.StepStatus.MissingInfo"),
        // 仪器探测状态：默认值来自 M57.Core 并写入台架配置文件，只在显示时翻译
        "Not Probed" => M57.App.Localization.Loc.T("NiMax.Status.NotProbed"),
        "Ready" => M57.App.Localization.Loc.T("Common.Ready"),
        var s => s,
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}
