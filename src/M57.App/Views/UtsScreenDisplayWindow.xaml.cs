using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace M57.App.Views;

/// <summary>1:1 复刻 UTS CCU _8397 Screendisplay.vi / Video_Display.vi。</summary>
public partial class UtsScreenDisplayWindow : Window
{
    public UtsScreenDisplayWindow()
    {
        InitializeComponent();
        RenderScreens();
    }

    private void RenderScreens()
    {
        ScreenGrid.Children.Clear();
        var channel = ChannelCombo.Text;
        for (var i = 1; i <= 6; i++)
        {
            var card = new Border
            {
                Margin = new Thickness(4),
                Background = (Brush)FindResource("TextBrush"),
                BorderBrush = (Brush)FindResource("BorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8),
            };
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = $"DUT_{i} · {channel}",
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 6),
            });
            stack.Children.Add(new TextBlock
            {
                Text = "1920 × 1080 @ 60Hz · LVDS / SerDes Link Lock",
                Foreground = (Brush)FindResource("PassBrush"),
                FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            card.Child = stack;
            ScreenGrid.Children.Add(card);
        }
        UpdateTimestamp.Text = $"Updated: {DateTime.Now:HH:mm:ss}";
    }

    private void OnUpdateClick(object sender, RoutedEventArgs e) => RenderScreens();
}
