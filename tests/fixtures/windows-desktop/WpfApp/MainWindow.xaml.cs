using System.Windows;
namespace DesktopWpf;
public partial class MainWindow : Window
{
    private int count;
    public MainWindow() => InitializeComponent();
    private void Increment(object sender, RoutedEventArgs args) => Result.Text = DesktopLogic.Message.Text(++count);
}
