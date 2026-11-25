using Avalonia;
using System;

namespace TqSdk.Desktop;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            AppLog.Error("Process", "unhandled exception", eventArgs.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            AppLog.Error("Process", "unobserved task exception", eventArgs.Exception);
            eventArgs.SetObserved();
        };
        AppLog.Info("Process", "TQSDK Native Desktop starting");
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        AppLog.Info("Process", "TQSDK Native Desktop stopped");
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
