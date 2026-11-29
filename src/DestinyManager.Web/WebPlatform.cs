using System.Runtime.InteropServices.JavaScript;
using DestinyManager.App;
using DestinyManager.Core.Config;

namespace DestinyManager.Web;

/// <summary>Calls into wwwroot/main.js (globalThis.dmInterop).</summary>
internal static partial class BrowserInterop
{
    [JSImport("globalThis.dmInterop.siteBase")] public static partial string SiteBase();
    [JSImport("globalThis.dmInterop.storageGet")] public static partial string? StorageGet(string key);
    [JSImport("globalThis.dmInterop.storageSet")] public static partial void StorageSet(string key, string value);
    [JSImport("globalThis.dmInterop.storageRemove")] public static partial void StorageRemove(string key);
    [JSImport("globalThis.dmInterop.storageKeys")] public static partial string[] StorageKeys();
    [JSImport("globalThis.dmInterop.signIn")] public static partial Task<string> SignIn(string url);
    [JSImport("globalThis.dmInterop.openUrl")] public static partial void OpenUrl(string url);
    [JSImport("globalThis.dmInterop.takePendingCode")] public static partial string? TakePendingCode();
}

/// <summary>
/// The website: Bungie sign-in in a pop-up window, links open in new tabs, and the app's small files
/// (settings, saved builds, sign-in) are kept in this site's browser storage.
/// </summary>
internal sealed class WebPlatform : IPlatform
{
    const string FilePrefix = "dm:file:";

    public bool IsWeb => true;

    public async Task<string?> SignInAsync(string authorizeUrl, string state)
    {
        var code = await BrowserInterop.SignIn(authorizeUrl);
        return string.IsNullOrEmpty(code) ? null : code;
    }

    public void OpenUrl(string url) => BrowserInterop.OpenUrl(url);

    public void OpenFile(string path) { } // no local files on the website

    public string? TakePendingSignInCode() => BrowserInterop.TakePendingCode() is { Length: > 0 } code ? code : null;

    /// <summary>Browser storage → the app's in-memory data folder.</summary>
    public void RestoreFiles()
    {
        Directory.CreateDirectory(AppConfig.DataDir);
        foreach (var key in BrowserInterop.StorageKeys().Where(k => k.StartsWith(FilePrefix)))
        {
            var name = Path.GetFileName(key[FilePrefix.Length..]);
            if (name.Length > 0 && BrowserInterop.StorageGet(key) is { } text)
                File.WriteAllText(Path.Combine(AppConfig.DataDir, name), text);
        }
    }

    /// <summary>The app saved (or deleted) one of its files: mirror that into browser storage.</summary>
    public void SaveFile(string path)
    {
        var key = FilePrefix + Path.GetFileName(path);
        try
        {
            if (File.Exists(path)) BrowserInterop.StorageSet(key, File.ReadAllText(path));
            else BrowserInterop.StorageRemove(key);
        }
        catch (JSException)
        {
            // Storage full or blocked (e.g. private browsing): the app still works, it just won't remember.
        }
    }
}
