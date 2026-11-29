using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using DestinyManager.Core.Config;
using DestinyManager.Core.Wishlists;

namespace DestinyManager.Core.Builds;

/// <summary>A build from builders.gg's Popular list.</summary>
public sealed record MetaBuildListing(
    string DimUrl,
    string ShareId,
    string ClassName,
    string Subclass,
    string Tags,
    int PopularityRank,
    GameMode Mode,
    bool ModeTagged);

/// <summary>
/// Reads the current season's most popular builds from builders.gg (one list page per class),
/// then each build's loadout from its dim.gg share. Listings are cached for 12 hours and
/// loadouts forever (a dim.gg share never changes).
/// </summary>
public static partial class MetaBuildSource
{
    const string Site = "https://builders.gg";
    static readonly string CacheDir = Path.Combine(AppConfig.DataDir, "meta-builds");
    static readonly TimeSpan ListingMaxAge = TimeSpan.FromHours(12);
    static readonly TimeSpan Politeness = TimeSpan.FromMilliseconds(400);

    [GeneratedRegex(@"https://dim\.gg/([A-Za-z0-9]+)[^""'\s<]*")]
    private static partial Regex DimLink();

    [GeneratedRegex(@"(?<sub>Arc|Solar|Void|Stasis|Strand|Prismatic)\s+(?<cls>Hunter|Titan|Warlock)\s+•\s+\d{2}/\d{2}/\d{4}(?:\s+•\s+(?<tags>[^•]+?))?\s+Details\s*$")]
    private static partial Regex CardFooter();

    [GeneratedRegex(@"q%5Bseason%5D=(\d+)")]
    private static partial Regex SeasonParam();

    [GeneratedRegex(@"(?i)\b(pvp|trials|crucible|iron\s*banner|competitive|comp|osiris|flawless)\b")]
    private static partial Regex PvpWords();

    public static async Task<List<MetaBuildListing>> GetPopularAsync(HttpClient http, IEnumerable<string> classNames,
        bool forceRefresh, IProgress<string>? progress, CancellationToken ct = default)
    {
        if (AppConfig.MirrorBaseUrl is { } mirror)
        {
            // Web version: browsers can't read builders.gg, so a GitHub Action copies the list every few hours.
            progress?.Report("Reading this season's popular builds...");
            var wanted = classNames.Select(c => c.ToLowerInvariant()).ToHashSet();
            var all = JsonSerializer.Deserialize<CachedListings>(await http.GetStringAsync(mirror + "meta-builds/popular.json", ct));
            return all?.Listings.Where(l => wanted.Contains(l.ClassName.ToLowerInvariant())).ToList() ?? [];
        }

        Directory.CreateDirectory(CacheDir);
        var listingFile = Path.Combine(CacheDir, "popular.json");
        var classes = classNames.Select(c => c.ToLowerInvariant()).Distinct().OrderBy(c => c).ToList();

        if (!forceRefresh && File.Exists(listingFile) && File.GetLastWriteTimeUtc(listingFile) > DateTime.UtcNow - ListingMaxAge)
        {
            var cached = JsonSerializer.Deserialize<CachedListings>(await File.ReadAllTextAsync(listingFile, ct));
            if (cached is not null && cached.Classes.SequenceEqual(classes)) return cached.Listings;
        }

        progress?.Report("Reading this season's popular builds from builders.gg...");
        var first = await GetPageAsync(http, $"{Site}/destiny/dim-builds/popular", ct);
        var season = SeasonParam().Match(first) is { Success: true } m ? m.Groups[1].Value : null;

        var listings = new List<MetaBuildListing>();
        foreach (var cls in classes)
        {
            await Task.Delay(Politeness, ct);
            var url = $"{Site}/destiny/dim-builds?q%5Bdclass%5D={cls}" + (season is null ? "" : $"&q%5Bseason%5D={season}") +
                      "&q%5Bsort%5D=popularity&q%5Btop%5D=false&q%5Bview%5D=by_build";
            progress?.Report($"Reading popular {cls} builds...");
            listings.AddRange(ParseListing(await GetPageAsync(http, url, ct)));
        }

        var result = listings.DistinctBy(l => l.ShareId).ToList();
        await File.WriteAllTextAsync(listingFile, JsonSerializer.Serialize(new CachedListings(classes, result)), ct);
        return result;
    }

    sealed record CachedListings(List<string> Classes, List<MetaBuildListing> Listings);

    /// <summary>The DIM loadout JSON for a listing (cached on disk; shares never change).</summary>
    public static async Task<string?> GetLoadoutJsonAsync(HttpClient http, MetaBuildListing listing, CancellationToken ct = default)
    {
        if (AppConfig.MirrorBaseUrl is not null) return await GetMirroredLoadoutAsync(http, listing.ShareId, ct);

        var file = Path.Combine(CacheDir, listing.ShareId + ".json");
        if (File.Exists(file)) return await File.ReadAllTextAsync(file, ct);

        await Task.Delay(Politeness, ct);
        string html;
        try
        {
            html = await GetPageAsync(http, listing.DimUrl, ct);
        }
        catch (HttpRequestException)
        {
            return null; // a broken or deleted share: skip it, don't stop the whole list
        }
        var json = BuildImporter.ExtractLoadoutJson(html);
        if (json is not null) await File.WriteAllTextAsync(file, json, ct);
        return json;
    }

    /// <summary>Web version: a popular build's loadout, as copied by the GitHub Action (null if it isn't there).</summary>
    public static async Task<string?> GetMirroredLoadoutAsync(HttpClient http, string shareId, CancellationToken ct = default)
    {
        if (AppConfig.MirrorBaseUrl is not { } mirror || !shareId.All(char.IsLetterOrDigit)) return null;
        using var res = await http.GetAsync($"{mirror}meta-builds/{shareId}.json", ct);
        return res.IsSuccessStatusCode ? await res.Content.ReadAsStringAsync(ct) : null;
    }

    /// <summary>
    /// For the GitHub Action: fetch every class's popular builds and their loadouts into the data folder
    /// (DESTINY_MANAGER_DATA\meta-builds), which the workflow then publishes with the website.
    /// </summary>
    public static async Task<int> MirrorAllAsync(HttpClient http, IProgress<string>? progress, CancellationToken ct = default)
    {
        var listings = await GetPopularAsync(http, ["hunter", "titan", "warlock"], forceRefresh: true, progress, ct);
        var saved = 0;
        foreach (var listing in listings)
            if (await GetLoadoutJsonAsync(http, listing, ct) is not null) saved++;
        return saved;
    }

    static async Task<string> GetPageAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("DestinyManager/0.1 (personal desktop app)");
        using var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsStringAsync(ct);
    }

    internal static List<MetaBuildListing> ParseListing(string rawHtml)
    {
        var html = WebUtility.HtmlDecode(rawHtml);
        var result = new List<MetaBuildListing>();
        var previousEnd = 0;
        foreach (Match link in DimLink().Matches(html))
        {
            // The card's text ("Solar Warlock • 10/22/2026 • Solo Details") sits just before its DIM button.
            var segment = html[previousEnd..link.Index];
            previousEnd = link.Index + link.Length;
            segment = Regex.Replace(segment, "<[^>]*$", ""); // the DIM button's own unfinished <a ... href=" tag
            var text = Regex.Replace(Regex.Replace(segment, "<svg.*?</svg>", " ", RegexOptions.Singleline), "<[^>]+>", " ");
            text = Regex.Replace(text, @"\s+", " ").Trim();

            var footer = CardFooter().Match(text);
            if (!footer.Success) continue;

            var tags = footer.Groups["tags"].Value.Trim();
            var slugTitle = link.Value.Split('/').Last();
            var pvp = PvpWords().IsMatch(tags) || PvpWords().IsMatch(slugTitle.Replace('-', ' '));
            result.Add(new MetaBuildListing(
                link.Value,
                link.Groups[1].Value,
                footer.Groups["cls"].Value,
                footer.Groups["sub"].Value,
                tags,
                result.Count + 1,
                pvp ? GameMode.PvP : GameMode.PvE,
                ModeTagged: pvp || tags.Length > 0));
        }
        return result;
    }
}
