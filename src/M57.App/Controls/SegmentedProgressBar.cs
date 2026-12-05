using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace M57.App.Controls;

/// <summary>
/// 已用时长进度条。原为复刻 LabVIEW Main.vi 的凹陷分段渐变样式，现改为扁平连续进度条：
/// 浅色圆角轨道 + 单色填充，颜色取自 App.xaml 的运行色。类名和属性保持不变，XAML 无需改动。
/// </summary>
public sealed class SegmentedProgressBar : Control
{
    private const double BarThickness = 8.0;

    /// <summary>扁平样式下绘制连续进度条。</summary>
    private void RenderFlat(DrawingContext dc, double w, double h)
    {
        var barH = Math.Min(BarThickness, h);
        var top = (h - barH) / 2;
        var radius = barH / 2;
        dc.DrawRoundedRectangle(FlatTrack, null, new Rect(0, top, w, barH), radius, radius);

        var max = Maximum > 0 ? Maximum : 100.0;
        var ratio = Math.Clamp(Value / max, 0.0, 1.0);
        if (ratio <= 0) return;
        var fillW = Math.Max(barH, w * ratio);
        dc.DrawRoundedRectangle(Palette.Running, null, new Rect(0, top, fillW, barH), radius, radius);
    }

    private static readonly Brush FlatTrack = Frozen(0xE1, 0xE8, 0xF0);

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(SegmentedProgressBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(SegmentedProgressBar),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SegmentCountProperty = DependencyProperty.Register(
        nameof(SegmentCount), typeof(int), typeof(SegmentedProgressBar),
        new FrameworkPropertyMetadata(26, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush TrackBg = Frozen(0xE8, 0xEC, 0xF1);
    private static readonly Brush BevelDark = Frozen(0x7A, 0x86, 0x9A);
    private static readonly Brush BevelLight = Frozen(0xFF, 0xFF, 0xFF);
    private static readonly Brush EmptyBlock = Frozen(0xD8, 0xDF, 0xEA);
    private static readonly LinearGradientBrush ActiveBlock;

    static SegmentedProgressBar()
    {
        ActiveBlock = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0x60, 0xA5, 0xFA), 0.0),
                new GradientStop(Color.FromRgb(0x1D, 0x4E, 0xD8), 0.55),
                new GradientStop(Color.FromRgb(0x1E, 0x3A, 0x8A), 1.0),
            }
        };
        ActiveBlock.Freeze();
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public int SegmentCount
    {
        get => (int)GetValue(SegmentCountProperty);
        set => SetValue(SegmentCountProperty, value);
    }

    private static readonly Pen BevelDarkPen = CreateFrozenPen(BevelDark, 1);
    private static readonly Pen BevelLightPen = CreateFrozenPen(BevelLight, 1);

    private static Pen CreateFrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 4 || h <= 4) return;

        RenderFlat(dc, w, h);
    }

    /// <summary>旧版 LabVIEW 分段渐变样式，保留供需要时切回（当前未使用）。</summary>
    private void RenderSegmented(DrawingContext dc, double w, double h)
    {
        // 外框凹陷斜角（上左深灰，下右亮白，内部浅灰底）
        dc.DrawRectangle(TrackBg, null, new Rect(0, 0, w, h));
        dc.DrawLine(BevelDarkPen, new Point(0.5, 0.5), new Point(w - 0.5, 0.5));
        dc.DrawLine(BevelDarkPen, new Point(0.5, 0.5), new Point(0.5, h - 0.5));
        dc.DrawLine(BevelLightPen, new Point(0.5, h - 0.5), new Point(w - 0.5, h - 0.5));
        dc.DrawLine(BevelLightPen, new Point(w - 0.5, 0.5), new Point(w - 0.5, h - 0.5));

        var segments = Math.Max(4, SegmentCount);
        var max = Maximum > 0 ? Maximum : 100.0;
        var ratio = Math.Clamp(Value / max, 0.0, 1.0);
        var active = ratio <= 0 ? 0 : Math.Max(1, (int)Math.Round(ratio * segments));

        const double pad = 3.0;
        const double gap = 2.0;
        var innerW = Math.Max(1.0, w - pad * 2);
        var innerH = Math.Max(2.0, h - pad * 2);
        var segW = (innerW - gap * (segments - 1)) / segments;
        if (segW < 2)
        {
            segW = 2;
            segments = Math.Max(1, (int)((innerW + gap) / (segW + gap)));
            active = ratio <= 0 ? 0 : (int)Math.Round(ratio * segments);
        }

        for (var i = 0; i < segments; i++)
        {
            var x = pad + i * (segW + gap);
            var rect = new Rect(x, pad, segW, innerH);
            dc.DrawRoundedRectangle(i < active ? ActiveBlock : EmptyBlock, null, rect, 1.0, 1.0);
        }
    }
}
