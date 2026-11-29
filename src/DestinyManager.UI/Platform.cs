using System.Threading.Tasks;

namespace DestinyManager.App;

/// <summary>What the desktop app and the website do differently. Set once at startup.</summary>
public interface IPlatform
{
    /// <summary>True for the GitHub Pages website.</summary>
    bool IsWeb { get; }

    /// <summary>Shows Bungie's sign-in page and returns the authorization code (null if the user closed it).</summary>
    Task<string?> SignInAsync(string authorizeUrl, string state);

    /// <summary>Opens a web page in the user's browser (a new tab on the website).</summary>
    void OpenUrl(string url);

    /// <summary>Opens a local file in its default program (desktop only).</summary>
    void OpenFile(string path);

    /// <summary>
    /// Website only: a sign-in code Bungie sent back by reloading the page (used when the browser blocked
    /// the sign-in pop-up). Returned once.
    /// </summary>
    string? TakePendingSignInCode() => null;
}

public static class Platform
{
    public static IPlatform Current { get; set; } = null!;
}
