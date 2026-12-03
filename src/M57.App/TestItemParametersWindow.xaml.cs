using System.Windows;

namespace M57.App;

public partial class TestItemParametersWindow : Window
{
    public TestItemParametersWindow() => InitializeComponent();

    private void Run_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
