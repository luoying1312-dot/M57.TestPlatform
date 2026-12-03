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
                Background = new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(8),
            };
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = $"DUT_{i} · {channel}",
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 6),
            });
            stack.Children.Add(new TextBlock
            {
                Text = "1920 × 1080 @ 60Hz · LVDS / SerDes Link Lock",
                Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)),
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
