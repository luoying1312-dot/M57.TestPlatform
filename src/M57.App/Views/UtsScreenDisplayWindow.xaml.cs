using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using M57.App.Localization;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.App.Views;

/// <summary>
/// 屏幕采集显示（对应 UTS CCU Screendisplay.vi / Video_Display.vi）：
/// 显示每个工位 LVDS 比对时采集到的最新画面。通道列表按已有图片目录和脚本里 LvdsStartComp 的名称生成，
/// 窗口打开期间每 2 秒检查一次，有新图片就自动刷新。
/// </summary>
public partial class UtsScreenDisplayWindow : Window
{
    private const int StationCount = 6;
    private const int PreviewDecodeWidth = 640;

    private readonly Func<IReadOnlyList<TestItemDefinition>> _scriptItems;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly StationCell[] _cells = new StationCell[StationCount];
    private bool _refreshing;

    private sealed class StationCell
    {
        public required TextBlock Title { get; init; }
        public required TextBlock Footer { get; init; }
        public required Image Image { get; init; }
        public required TextBlock Placeholder { get; init; }
        public required Border Frame { get; init; }
        public string? ShownPath { get; set; }
    }

    public UtsScreenDisplayWindow() : this(() => []) { }

    public UtsScreenDisplayWindow(Func<IReadOnlyList<TestItemDefinition>> scriptItems)
    {
        _scriptItems = scriptItems;
        InitializeComponent();
        BuildCells();
        ReloadChannels();
        _timer.Tick += async (_, _) =>
        {
            if (ChannelCombo.Items.Count == 0) ReloadChannels();   // 打开时还没有图片：等测试生成后自动出现
            await RefreshImagesAsync(force: false);
        };
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private LvdsChannelInfo? SelectedChannel => ChannelCombo.SelectedItem as LvdsChannelInfo;

    private void BuildCells()
    {
        ScreenGrid.Children.Clear();
        for (var i = 0; i < StationCount; i++)
        {
            var title = new TextBlock
            {
                Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Microsoft YaHei UI"),
                Margin = new Thickness(0, 0, 0, 4), TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var image = new Image { Stretch = Stretch.Uniform, SnapsToDevicePixels = true };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            var placeholder = new TextBlock
            {
                Foreground = (Brush)FindResource("MutedBrush"), HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, FontSize = 12,
            };
            var footer = new TextBlock
            {
                Foreground = (Brush)FindResource("PassBrush"), FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                FontSize = 11, Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var body = new Grid();
            body.Children.Add(image);
            body.Children.Add(placeholder);

            var layout = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(title, Dock.Top);
            DockPanel.SetDock(footer, Dock.Bottom);
            layout.Children.Add(title);
            layout.Children.Add(footer);
            layout.Children.Add(body);

            var frame = new Border
            {
                Margin = new Thickness(4), Background = (Brush)FindResource("TextBrush"),
                BorderBrush = (Brush)FindResource("BorderBrush"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(8), Child = layout,
            };
            _cells[i] = new StationCell { Title = title, Footer = footer, Image = image, Placeholder = placeholder, Frame = frame };
            ScreenGrid.Children.Add(frame);
        }
    }

    /// <summary>按已有图片目录和脚本名称重建通道列表，尽量保留当前选择。</summary>
    private void ReloadChannels()
    {
        var previous = SelectedChannel;
        IReadOnlyDictionary<(int Card, int Channel), string> names;
        try { names = LvdsImageStore.NamesFromScript(_scriptItems()); }
        catch { names = new Dictionary<(int, int), string>(); }
        var channels = LvdsImageStore.DiscoverChannels(names);
        ChannelCombo.ItemsSource = channels;
        var keep = previous is null ? null
            : channels.FirstOrDefault(c => c.CardIndex == previous.CardIndex && c.Channel == previous.Channel);
        ChannelCombo.SelectedItem = keep ?? channels.FirstOrDefault();
        if (channels.Count == 0) _ = RefreshImagesAsync(force: true);
    }

    private async void OnChannelChanged(object sender, SelectionChangedEventArgs e) => await RefreshImagesAsync(force: true);

    private async void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        ReloadChannels();
        await RefreshImagesAsync(force: true);
    }

    private async Task RefreshImagesAsync(bool force)
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var channel = SelectedChannel;
            string? resolution = null;
            for (var i = 0; i < StationCount; i++)
            {
                var cell = _cells[i];
                cell.Title.Text = channel is null ? $"DUT_{i + 1}" : $"DUT_{i + 1} · {channel.DisplayName}";
                if (channel is null)
                {
                    ShowEmpty(cell, Loc.T("Screen.NoChannels"));
                    continue;
                }
                var latest = LvdsImageStore.Latest(i, channel.CardIndex, channel.Channel);
                if (latest is null)
                {
                    ShowEmpty(cell, Loc.T("Screen.NoImage"));
                    continue;
                }
                var stateText = latest.IsError ? Loc.T("Screen.CompareFail") : Loc.T("Screen.Captured");
                if (!force && string.Equals(cell.ShownPath, latest.Path, StringComparison.OrdinalIgnoreCase))
                {
                    resolution ??= cell.Footer.Tag as string;
                    continue;
                }
                var loaded = await Task.Run(() => LoadPreview(latest.Path));
                if (!ReferenceEquals(channel, SelectedChannel)) return;   // 加载期间切换了通道，丢弃
                if (loaded is null) continue;   // 文件可能还在写入，下次再试，保留上一张
                var (bitmap, width, height) = loaded.Value;
                cell.Image.Source = bitmap;
                cell.Placeholder.Text = "";
                cell.ShownPath = latest.Path;
                var res = $"{width} × {height}";
                cell.Footer.Tag = res;
                resolution ??= res;
                cell.Footer.Text = $"{stateText} · {latest.Time:HH:mm:ss} · {res} · {Path.GetFileName(latest.Path)}";
                cell.Footer.Foreground = (Brush)FindResource(latest.IsError ? "FailBrush" : "PassBrush");
                cell.Frame.BorderBrush = (Brush)FindResource(latest.IsError ? "FailBrush" : "BorderBrush");
            }
            ResolutionText.Text = resolution is null ? Loc.T("Screen.ResolutionUnknown") : Loc.F("Screen.ResolutionValue", resolution);
            UpdateTimestamp.Text = $"Updated: {DateTime.Now:HH:mm:ss}";
        }
        finally { _refreshing = false; }
    }

    private void ShowEmpty(StationCell cell, string text)
    {
        cell.Image.Source = null;
        cell.ShownPath = null;
        cell.Placeholder.Text = text;
        cell.Footer.Text = "";
        cell.Footer.Tag = null;
        cell.Frame.BorderBrush = (Brush)FindResource("BorderBrush");
    }

    /// <summary>后台线程解码缩略图（冻结后可跨线程），同时取原图分辨率；失败返回 null。</summary>
    private static (BitmapSource Bitmap, int Width, int Height)? LoadPreview(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            var (width, height) = (header.PixelWidth, header.PixelHeight);
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (width > PreviewDecodeWidth) bitmap.DecodePixelWidth = PreviewDecodeWidth;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return (bitmap, width, height);
        }
        catch { return null; }
    }
}
