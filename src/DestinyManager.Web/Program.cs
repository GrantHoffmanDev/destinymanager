using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Browser;
using DestinyManager.App;
using DestinyManager.Core.Config;

[assembly: SupportedOSPlatform("browser")]

namespace DestinyManager.Web;

internal sealed partial class Program
{
    private static Task Main(string[] args)
    {
        UseEnglishFormats();
        var site = BrowserInterop.SiteBase(); // e.g. https://destinyoptimizermanager.pages.dev/
        // Cloudflare Pages runs the site's sign-in function (cloudflare/functions/api/token.js); other hosts don't.
        AppConfig.Preset = AppConfig.Web(site, tokenFunction: site.Contains(".pages.dev", StringComparison.OrdinalIgnoreCase));
        AppConfig.MirrorBaseUrl = site + "data/";

        // Settings, saved builds and the sign-in live in browser storage; copy them in before the app reads them.
        var platform = new WebPlatform();
        platform.RestoreFiles();
        AppConfig.FileSaved = platform.SaveFile;
        Platform.Current = platform;

        return BuildAvaloniaApp().WithInterFont().StartBrowserAppAsync("out");
    }

    /// <summary>
    /// The site is built English-only (InvariantGlobalization), which on its own would show times as "13:08".
    /// Use US-English formats instead: "1:08 PM", "11/30/2026".
    /// </summary>
    static void UseEnglishFormats()
    {
        var english = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        english.DateTimeFormat.ShortTimePattern = "h:mm tt";
        english.DateTimeFormat.LongTimePattern = "h:mm:ss tt";
        english.DateTimeFormat.ShortDatePattern = "M/d/yyyy";
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = english;
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = english;
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App.App>();
}
