using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace M57.App.Controls;

/// <summary>时序曲线的一条数据序列。</summary>
public sealed class ChartSeries
{
    public string Name { get; init; } = "";
    public Color Color { get; init; } = Colors.SteelBlue;
    public List<(DateTime Time, double Value)> Points { get; } = new();

    public void Add(DateTime time, double value, TimeSpan window)
    {
        Points.Add((time, value));
        var cutoff = time - window;
        var remove = 0;
        while (remove < Points.Count && Points[remove].Time < cutoff) remove++;
        if (remove > 0) Points.RemoveRange(0, remove);
    }

    public double Latest => Points.Count > 0 ? Points[^1].Value : double.NaN;
}

/// <summary>轻量实时折线图：多序列、自动量程、时间窗口滚动。通过 Version 递增触发重绘。</summary>
public sealed class LineChart : FrameworkElement
{
    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(
        nameof(Series), typeof(IReadOnlyList<ChartSeries>), typeof(LineChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty VersionProperty = DependencyProperty.Register(
        nameof(Version), typeof(int), typeof(LineChart), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty WindowSecondsProperty = DependencyProperty.Register(
        nameof(WindowSeconds), typeof(double), typeof(LineChart), new FrameworkPropertyMetadata(300.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit), typeof(string), typeof(LineChart), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MinSpanProperty = DependencyProperty.Register(
        nameof(MinSpan), typeof(double), typeof(LineChart), new FrameworkPropertyMetadata(10.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<ChartSeries>? Series { get => (IReadOnlyList<ChartSeries>?)GetValue(SeriesProperty); set => SetValue(SeriesProperty, value); }
    public int Version { get => (int)GetValue(VersionProperty); set => SetValue(VersionProperty, value); }
    public double WindowSeconds { get => (double)GetValue(WindowSecondsProperty); set => SetValue(WindowSecondsProperty, value); }
    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    /// <summary>Y 轴最小量程跨度，避免噪声被放大。</summary>
    public double MinSpan { get => (double)GetValue(MinSpanProperty); set => SetValue(MinSpanProperty, value); }

    private static readonly Typeface Face = new("Microsoft YaHei UI");
    private static readonly Brush AxisText = FreezeBrush(Color.FromRgb(0x6B, 0x74, 0x80));
    private static readonly Pen GridPen = FreezePen(Color.FromRgb(0xE3, 0xE7, 0xEC), 1);
    private static readonly Pen BorderPen = FreezePen(Color.FromRgb(0xC5, 0xCC, 0xD6), 1);
    private static readonly Dictionary<Color, (Brush Brush, Pen Pen)> SeriesPaintCache = new();

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen FreezePen(Color c, double thickness)
    {
        var p = new Pen(FreezeBrush(c), thickness) { LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }

    private static (Brush Brush, Pen Pen) GetSeriesPaint(Color color)
    {
        if (SeriesPaintCache.TryGetValue(color, out var paint)) return paint;
        paint = (FreezeBrush(color), FreezePen(color, 1.8));
        SeriesPaintCache[color] = paint;
        return paint;
    }

    private FormattedText Text(string s, double size, Brush brush) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 80 || h < 60) return;
        const double left = 46, right = 12, top = 26, bottom = 22;
        var plot = new Rect(left, top, w - left - right, h - top - bottom);
        dc.DrawRectangle(Brushes.White, BorderPen, plot);

        var series = Series;
        var now = DateTime.Now;
        var start = now.AddSeconds(-WindowSeconds);
        double min = double.MaxValue, max = double.MinValue;
        if (series is not null)
            foreach (var s in series)
            foreach (var (_, v) in s.Points)
            {
                if (double.IsNaN(v)) continue;
                min = Math.Min(min, v);
                max = Math.Max(max, v);
            }
        if (min > max) { min = 0; max = MinSpan; }
        var nonNegative = min >= 0;
        var span = Math.Max(max - min, MinSpan);
        var mid = (max + min) / 2;
        min = Math.Floor((mid - span * 0.6) / 5) * 5;
        max = Math.Ceiling((mid + span * 0.6) / 5) * 5;
        if (nonNegative && min < 0) { max -= min; min = 0; }     // 数据全为非负时坐标轴不显示负值
        if (max - min < 1e-9) max = min + 1;

        // 网格与 Y 轴刻度
        for (var i = 0; i <= 4; i++)
        {
            var y = plot.Bottom - plot.Height * i / 4;
            if (i is > 0 and < 4) dc.DrawLine(GridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = Text((min + (max - min) * i / 4).ToString("0.#"), 10.5, AxisText);
            dc.DrawText(label, new Point(plot.Left - label.Width - 5, y - label.Height / 2));
        }
        // X 轴刻度（相对当前时间）
        for (var i = 0; i <= 5; i++)
        {
            var x = plot.Left + plot.Width * i / 5;
            if (i is > 0 and < 5) dc.DrawLine(GridPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
            var seconds = WindowSeconds * (5 - i) / 5;
            var label = Text(i == 5 ? "Now" : seconds >= 60 ? $"-{seconds / 60:0.#} min" : $"-{seconds:0} s", 10.5, AxisText);
            dc.DrawText(label, new Point(Math.Min(x - label.Width / 2, w - label.Width - 2), plot.Bottom + 4));
        }

        if (series is null) return;
        dc.PushClip(new RectangleGeometry(plot));
        foreach (var s in series)
        {
            if (s.Points.Count == 0) continue;
            var (brush, pen) = GetSeriesPaint(s.Color);
            var geometry = new StreamGeometry();
            var visibleCount = 0;
            Point lastPoint = default;
            using (var g = geometry.Open())
            {
                var first = true;
                foreach (var (t, v) in s.Points)
                {
                    if (t < start || double.IsNaN(v)) continue;
                    var p = new Point(plot.Left + plot.Width * (t - start).TotalSeconds / WindowSeconds,
                        plot.Bottom - plot.Height * (v - min) / (max - min));
                    lastPoint = p;
                    visibleCount++;
                    if (first) { g.BeginFigure(p, false, false); first = false; }
                    else g.LineTo(p, true, true);
                }
            }
            if (visibleCount == 1) dc.DrawEllipse(brush, null, lastPoint, 2.5, 2.5);
            else if (visibleCount >= 2)
            {
                geometry.Freeze();
                dc.DrawGeometry(null, pen, geometry);
            }
        }
        dc.Pop();

        // 图例（含最新值）
        var lx = plot.Left;
        foreach (var s in series)
        {
            var (brush, _) = GetSeriesPaint(s.Color);
            dc.DrawRectangle(brush, null, new Rect(lx, 9, 12, 4));
            var latest = double.IsNaN(s.Latest) ? "—" : s.Latest.ToString("0.0");
            var label = Text($"{s.Name} {latest}{Unit}", 11, Brushes.Black);
            dc.DrawText(label, new Point(lx + 15, 3));
            lx += label.Width + 26;
        }
    }
}

/// <summary>圆弧仪表盘：显示 0~Maximum 的数值。</summary>
public sealed class ArcGauge : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(ArcGauge), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(ArcGauge), new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(ArcGauge), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit), typeof(string), typeof(ArcGauge), new FrameworkPropertyMetadata("%", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty WarnAtProperty = DependencyProperty.Register(
        nameof(WarnAt), typeof(double), typeof(ArcGauge), new FrameworkPropertyMetadata(90.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    public double WarnAt { get => (double)GetValue(WarnAtProperty); set => SetValue(WarnAtProperty, value); }

    private static readonly Typeface Face = new("Microsoft YaHei UI");
    private static readonly Typeface Bold = new(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Brush TitleBrush = FreezeSolidBrush(Color.FromRgb(0x4A, 0x55, 0x65));
    private static readonly Pen TrackPen = FreezeRoundPen(Color.FromRgb(0xE3, 0xE7, 0xEC));
    private static readonly Pen NormalPen = FreezeRoundPen(Color.FromRgb(0x2F, 0x7E, 0xD8));
    private static readonly Pen WarnPen = FreezeRoundPen(Color.FromRgb(0xD6, 0x45, 0x45));

    private static SolidColorBrush FreezeSolidBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen FreezeRoundPen(Color c)
    {
        var p = new Pen(FreezeSolidBrush(c), 9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        p.Freeze();
        return p;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 40 || h < 40) return;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var radius = Math.Min(w, h - 18) / 2 - 8;
        var center = new Point(w / 2, radius + 10);
        const double startAngle = 135, sweep = 270;
        var value = double.IsNaN(Value) ? 0 : Math.Clamp(Value, 0, Maximum);

        Geometry Arc(double fromDeg, double sweepDeg)
        {
            static Point At(Point c, double r, double deg) =>
                new(c.X + r * Math.Cos(deg * Math.PI / 180), c.Y + r * Math.Sin(deg * Math.PI / 180));
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(At(center, radius, fromDeg), false, false);
                ctx.ArcTo(At(center, radius, fromDeg + sweepDeg), new Size(radius, radius), 0, sweepDeg > 180, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            return g;
        }

        dc.DrawGeometry(null, TrackPen, Arc(startAngle, sweep));
        if (value > 0.01)
            dc.DrawGeometry(null, value >= WarnAt ? WarnPen : NormalPen,
                Arc(startAngle, Math.Max(1, sweep * value / Maximum)));

        var text = new FormattedText(double.IsNaN(Value) ? "—" : $"{Value:0.#}{Unit}", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Bold, Math.Max(12, radius * 0.42), Brushes.Black, dpi);
        dc.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
        var title = new FormattedText(Title, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, 12, TitleBrush, dpi);
        dc.DrawText(title, new Point(center.X - title.Width / 2, h - title.Height - 1));
    }
}
