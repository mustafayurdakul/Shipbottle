using Microsoft.UI.Xaml;
using Shipbottle.Services;

namespace Shipbottle;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        Log.Start();
        UnhandledException += (_, e) => Log.Error("Unhandled exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => Log.Error("Unobserved task exception", e.Exception);
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
