using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using M57.Core.Models;

namespace M57.App;

internal static class Palette
{
    public static readonly Brush Pass = Frozen(0x2E, 0x9E, 0x5B);
    public static readonly Brush Fail = Frozen(0xD6, 0x45, 0x45);
    public static readonly Brush Warn = Frozen(0xD9, 0x8E, 0x1F);
    public static readonly Brush Running = Frozen(0x2F, 0x7E, 0xD8);
    public static readonly Brush Idle = Frozen(0xB4, 0xBC, 0xC8);
    public static readonly Brush Text = Frozen(0x1F, 0x29, 0x37);
    public static readonly Brush Muted = Frozen(0x6B, 0x74, 0x80);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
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

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}
