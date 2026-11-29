using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using DestinyManager.App.ViewModels;
using DestinyManager.App.Views;

namespace DestinyManager.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Desktop: the main view inside a window.
            var vm = new MainViewModel();
            var window = new Window
            {
                Title = "Destiny Manager",
                Width = 1280, Height = 860, MinWidth = 1100, MinHeight = 640,
                Icon = new WindowIcon(new Bitmap(AssetLoader.Open(new System.Uri("avares://DestinyManager.UI/Assets/avalonia-logo.ico")))),
                Content = new MainView(),
                DataContext = vm,
            };
            window.Opened += async (_, _) => await vm.InitializeAsync();
            desktop.MainWindow = window;
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            // Website: the main view fills the browser page.
            var vm = new MainViewModel();
            var view = new MainView { DataContext = vm };
            var started = false;
            view.AttachedToVisualTree += async (_, _) =>
            {
                if (started) return;
                started = true;
                await vm.InitializeAsync();
            };
            singleView.MainView = view;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
