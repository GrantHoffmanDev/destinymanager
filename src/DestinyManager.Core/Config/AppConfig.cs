namespace DestinyManager.Core.Config;

/// <summary>Bungie application credentials, read from a .env file.</summary>
public sealed record AppConfig(
    string ApiKey,
    string ClientId,
    string ClientSecret,
    string AuthUrl,
    string TokenUrl,
    string RedirectUri)
{
    /// <summary>
    /// Folder for tokens, the manifest cache, the wishlist and settings. In the portable package
    /// (a "portable.txt" file next to the exe) that's a "Data" folder beside the exe, so everything
    /// travels with the folder; otherwise it's %LOCALAPPDATA%\DestinyManager.
    /// </summary>
    public static string DataDir { get; } = ResolveDataDir();

    public static bool IsPortable { get; private set; }

    /// <summary>
    /// Called after the app saves one of its small files (settings, builds, sign-in). The web version
    /// uses this to copy the file into browser storage; the desktop version doesn't need it.
    /// </summary>
    public static Action<string>? FileSaved { get; set; }

    public static void NotifySaved(string path) => FileSaved?.Invoke(path);

    /// <summary>
    /// Web version only: where the GitHub Action publishes copies of data the browser isn't allowed to
    /// fetch directly (popular builds) or that's too big to process in a browser (the game data).
    /// Null on desktop, which reads the original sources.
    /// </summary>
    public static string? MirrorBaseUrl { get; set; }

    static string ResolveDataDir()
    {
        // Lets the GitHub Action (and tests) collect data into a folder of their choosing.
        if (Environment.GetEnvironmentVariable("DESTINY_MANAGER_DATA") is { Length: > 0 } custom) return custom;
        // In a browser this is an in-memory folder; the web version saves what matters to browser storage.
        if (OperatingSystem.IsBrowser()) return "/data";

        var exeDir = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(exeDir, "portable.txt")))
        {
            var dir = Path.Combine(exeDir, "Data");
            try
            {
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, ".write-test");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                IsPortable = true;
                return dir;
            }
            catch
            {
                // Folder isn't writable (e.g. a read-only drive): fall back to the user profile.
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DestinyManager");
    }

    // The app's built-in Bungie registration. It's a "Public" client: there is no secret, and the
    // API key is meant to ship inside the app (DIM does the same), so it's safe to publish.
    // A .env file overrides it (e.g. a developer's own Confidential registration with a secret).
    public const string BuiltInApiKey = "e04320f5cd544aa1bad768fc85a1f171";
    public const string BuiltInClientId = "57185";
    const string DefaultAuthUrl = "https://www.bungie.net/en/OAuth/Authorize";
    const string DefaultTokenUrl = "https://www.bungie.net/platform/app/oauth/token/";
    const string DefaultRedirectUri = "https://localhost:55555/auth/callback";

    /// <summary>A Public client has no secret: no refresh tokens, so sign-ins last about an hour.</summary>
    public bool IsPublic => string.IsNullOrEmpty(ClientSecret);

    public static AppConfig BuiltIn { get; } =
        new(BuiltInApiKey, BuiltInClientId, "", DefaultAuthUrl, DefaultTokenUrl, DefaultRedirectUri);

    /// <summary>
    /// The website's Bungie registration (redirect = the website's address). Bungie allows one redirect
    /// address per registration, so the website and the desktop app each have their own.
    /// On Cloudflare Pages, sign-in tokens come through the site's own /api/token function, which holds the
    /// registration's client secret (when it's set): that makes Bungie hand out 90-day refresh tokens instead
    /// of hour-long sign-ins, without the secret ever reaching the browser.
    /// </summary>
    public static AppConfig Web(string siteUrl, bool tokenFunction = false) =>
        new("ea7bdbc513c64d8dbbd178e5910c246c", "57186", "", DefaultAuthUrl, tokenFunction ? siteUrl + "api/token" : DefaultTokenUrl, siteUrl);

    /// <summary>Set by the web version before the app starts, so Load() doesn't look for a .env file.</summary>
    public static AppConfig? Preset { get; set; }

    public static AppConfig Load()
    {
        if (Preset is not null) return Preset;
        var path = FindEnvFile();
        if (path is null) return BuiltIn;

        var values = ParseEnv(File.ReadAllLines(path));

        string Get(string key, string? fallback = null)
        {
            if (values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)) return v;
            return fallback ?? throw new InvalidOperationException($"{key} is missing from {path}");
        }

        // A .env without its own key/client falls back to the built-in Public registration.
        if (!values.ContainsKey("BUNGIE_API_KEY") || !values.ContainsKey("BUNGIE_CLIENT_ID")) return BuiltIn;

        return new AppConfig(
            Get("BUNGIE_API_KEY"),
            Get("BUNGIE_CLIENT_ID"),
            Get("BUNGIE_CLIENT_SECRET", ""),
            Get("BUNGIE_AUTH_URL", DefaultAuthUrl),
            Get("BUNGIE_TOKEN_URL", DefaultTokenUrl),
            Get("BUNGIE_REDIRECT_URI", DefaultRedirectUri));
    }

    static string? FindEnvFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; dir is not null && i < 8; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, ".env");
            if (File.Exists(candidate)) return candidate;
        }

        var inData = Path.Combine(DataDir, ".env");
        return File.Exists(inData) ? inData : null;
    }

    internal static Dictionary<string, string> ParseEnv(IEnumerable<string> lines)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim().Trim('"', '\'');
            result[key] = value;
        }
        return result;
    }
}
