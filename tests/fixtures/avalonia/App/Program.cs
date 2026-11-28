using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Probe;

public partial class MainWindow : Window
{
    public int Clicks { get; private set; }
    public MainWindow() => InitializeComponent();
    private void CountClick(object? sender, RoutedEventArgs args) => Clicks++;
}

internal sealed class App : Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            var window = new MainWindow();
            lifetime.MainWindow = window;
            window.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                var button = window.FindControl<Button>("Counter")!;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var handle = window.TryGetPlatformHandle();
                Console.WriteLine($"platform={handle?.HandleDescriptor} content={button.Content} clicks={window.Clicks}");
                lifetime.Shutdown(handle?.Handle != IntPtr.Zero && handle is not null && window.Clicks == 2 ? 0 : 1);
            });
        }
        base.OnFrameworkInitializationCompleted();
    }

    [STAThread]
    public static int Main(string[] args) =>
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}
