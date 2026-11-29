using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using DestinyManager.App;
using DestinyManager.Core.Config;
using DestinyManager.Login;

namespace DestinyManager.Desktop;

/// <summary>Windows desktop: sign in through the WebView2 window, open links and files with the shell.</summary>
sealed class DesktopPlatform : IPlatform
{
    public bool IsWeb => false;

    public Task<string?> SignInAsync(string authorizeUrl, string state) =>
        BungieLoginWindow.GetAuthorizationCodeAsync(authorizeUrl, state, Path.Combine(AppConfig.DataDir, "WebView2"));

    public void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    public void OpenFile(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
}
