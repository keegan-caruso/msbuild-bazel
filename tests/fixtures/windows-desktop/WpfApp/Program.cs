using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
namespace DesktopWpf;
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA) throw new Exception("STA required");
        var application = new Application();
        var window = new MainWindow();
        if ((string)window.Counter.Content != "compiled-xaml-v1") throw new Exception("Compiled XAML content differs");
        window.Counter.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Counter.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (window.Result.Text != DesktopLogic.Message.Text(2)) throw new Exception("XAML event binding failed");
        Console.WriteLine("WPF:STA:" + window.Counter.Content + ":" + window.Result.Text);
        window.Close();
        application.Shutdown();
    }
}
