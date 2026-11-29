using System;
using Avalonia;
using DestinyManager.App;

namespace DestinyManager.Desktop;

sealed class Program
{
    // Don't use Avalonia or anything SynchronizationContext-dependent before AppMain is called.
    [STAThread]
    public static void Main(string[] args)
    {
        Platform.Current = new DesktopPlatform();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App.App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
