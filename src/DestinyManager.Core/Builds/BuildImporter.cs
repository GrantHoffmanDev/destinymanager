using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using DestinyManager.Core.Manifest;

namespace DestinyManager.Core.Builds;

public sealed class BuildItem
{
    public required uint Hash { get; init; }
    public ItemDef? Def { get; init; }

    /// <summary>The exact copy to use, when it's one of the player's own items (custom loadouts).</summary>
    public string? InstanceId { get; init; }
    public Dictionary<int, uint> SocketOverrides { get; init; } = [];
    public string Name => Def?.Name ?? $"Unknown item {Hash}";
}

/// <summary>A goal loadout imported from a DIM share link.</summary>
/// <summary>Name, icon and color of an in-game loadout (hashes into Bungie's loadout definitions).</summary>
public sealed record InGameIdentifiers(uint NameHash, uint IconHash, uint ColorHash);

public sealed class BuildPlan
{
    public required string Name { get; init; }
    public required int ClassType { get; init; }
    public required string SourceUrl { get; init; }
    public List<BuildItem> Items { get; init; } = [];
    public List<uint> ArmorMods { get; init; } = [];

    /// <summary>Armor stats in priority order (from DIM stat constraints), if the build specified any.</summary>
    public List<uint> StatPriority { get; init; } = [];

    /// <summary>The DIM loadout JSON this plan was parsed from (saved so builds reload offline).</summary>
    public string RawJson { get; init; } = "";

    /// <summary>Plain-language reasons for the choices (filled for app-generated builds like "Best of my gear").</summary>
    public List<string> Explanation { get; } = [];

    /// <summary>Seasonal artifact perks the build uses (these have to be picked in game).</summary>
    public List<uint> ArtifactPerks { get; init; } = [];

    /// <summary>Artifact perks the build only names in its notes ("Artifact: Dielectric, Flashover ..."), as written.</summary>
    public List<string> ArtifactPerkNames { get; init; } = [];

    /// <summary>The build author's notes (stat advice, artifact picks and so on), if any.</summary>
    public string Notes { get; init; } = "";

    /// <summary>The build's look: shader and ornament per gear slot (DIM's modsByBucket: bucket hash → plugs).</summary>
    public Dictionary<uint, List<uint>> Fashion { get; init; } = [];

    /// <summary>The in-game loadout name, icon and color the build's author picked (DIM's inGameIdentifiers), if any.</summary>
    public InGameIdentifiers? InGameIds { get; init; }

    public BuildItem? Subclass => Items.FirstOrDefault(i => i.Def?.IsSubclass == true);
    public IEnumerable<BuildItem> Weapons => Items.Where(i => i.Def?.IsWeapon == true);
    public IEnumerable<BuildItem> Armor => Items.Where(i => i.Def?.IsArmor == true);
}

public static partial class BuildImporter
{
    [GeneratedRegex(@"[?&]loadout=([^""'&\s<>]+)")]
    private static partial Regex LoadoutParam();

    [GeneratedRegex(@"https?://dim\.gg/[A-Za-z0-9]+[^""'\s<>]*")]
    private static partial Regex DimShareLink();

    // dim.gg/<id>/... and builders.gg/destiny/dim-builds/<id>/... use the same share id.
    [GeneratedRegex(@"(?:dim\.gg|/dim-builds)/([A-Za-z0-9]{5,})")]
    private static partial Regex ShareIdIn();

    /// <summary>
    /// Accepts a dim.gg share link, an app.destinyitemmanager.com ?loadout= link, or a page
    /// (such as builders.gg) that links to a dim.gg share.
    /// </summary>
    public static async Task<BuildPlan> ImportAsync(string input, HttpClient http, Manifest.Manifest manifest, CancellationToken ct = default)
    {
        var url = input.Trim();
        if (url.Length == 0) throw new ArgumentException("Paste a build link first.");
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) url = "https://" + url;

        var json = ExtractLoadoutJson(url);
        if (json is null && ShareIdIn().Match(url) is { Success: true } id)
        {
            // dim.gg and builders.gg links carry a DIM share id: read it from DIM's API, which
            // (unlike the dim.gg page) any website is allowed to read.
            json = await GetDimShareAsync(http, id.Groups[1].Value, ct);
            if (json is null && Config.AppConfig.MirrorBaseUrl is not null)
                json = await MetaBuildSource.GetMirroredLoadoutAsync(http, id.Groups[1].Value, ct);
        }
        if (json is null && Config.AppConfig.MirrorBaseUrl is not null)
            throw new InvalidOperationException(
                "Couldn't read that build. On the website, paste a dim.gg link (or a builders.gg build page); " +
                "your browser blocks reading other sites. The desktop app can read any build page.");
        if (json is null)
        {
            var html = await http.GetStringAsync(url, ct);
            json = ExtractLoadoutJson(html);
            if (json is null && DimShareLink().Match(WebUtility.HtmlDecode(html)) is { Success: true } link)
            {
                var dimHtml = await http.GetStringAsync(link.Value, ct);
                json = ExtractLoadoutJson(dimHtml);
            }
        }

        if (json is null)
            throw new InvalidOperationException("Couldn't find DIM loadout data at that link. Use a dim.gg share link, or a build page that links to one.");

        return Parse(json, manifest, url);
    }

    /// <summary>A dim.gg share's loadout JSON from DIM's public API, or null if it can't be read.</summary>
    static async Task<string?> GetDimShareAsync(HttpClient http, string shareId, CancellationToken ct)
    {
        try
        {
            // A plain GET with no extra headers, so browsers allow it without a CORS preflight.
            using var res = await http.GetAsync($"https://api.destinyitemmanager.com/loadout_share?shareId={Uri.EscapeDataString(shareId)}", ct);
            if (!res.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("loadout", out var loadout) && loadout.ValueKind == JsonValueKind.Object
                ? loadout.GetRawText()
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null; // fall back to reading the page (desktop) or the website's copy
        }
    }

    internal static string? ExtractLoadoutJson(string text)
    {
        var decoded = WebUtility.HtmlDecode(text);
        var match = LoadoutParam().Match(decoded);
        return match.Success ? WebUtility.UrlDecode(match.Groups[1].Value) : null;
    }

    public static BuildPlan Parse(string json, Manifest.Manifest manifest, string sourceUrl)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var items = new List<BuildItem>();
        foreach (var listName in new[] { "equipped", "unequipped" })
        {
            if (!root.TryGetProperty(listName, out var list) || list.ValueKind != JsonValueKind.Array) continue;
            foreach (var entry in list.EnumerateArray())
            {
                var hash = ReadHash(entry, "hash");
                if (hash == 0 || items.Any(i => i.Hash == hash)) continue;
                var overrides = new Dictionary<int, uint>();
                if (entry.TryGetProperty("socketOverrides", out var so) && so.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in so.EnumerateObject())
                        if (int.TryParse(p.Name, out var idx)) overrides[idx] = ReadHash(p.Value);
                }
                var instanceId = entry.TryGetProperty("id", out var idEl) ? idEl.ToString() : null;
                items.Add(new BuildItem { Hash = hash, Def = manifest.Item(hash), SocketOverrides = overrides, InstanceId = instanceId });
            }
        }

        var mods = new List<uint>();
        var priority = new List<uint>();
        if (root.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object)
        {
            if (parameters.TryGetProperty("mods", out var m) && m.ValueKind == JsonValueKind.Array)
                mods.AddRange(m.EnumerateArray().Select(x => ReadHash(x)).Where(h => h != 0));

            if (parameters.TryGetProperty("statConstraints", out var sc) && sc.ValueKind == JsonValueKind.Array)
                priority.AddRange(sc.EnumerateArray().Select(x => ReadHash(x, "statHash")).Where(h => h != 0));

            if (parameters.TryGetProperty("exoticArmorHash", out var ex) && ex.ValueKind == JsonValueKind.Number
                && ex.TryGetInt64(out var exHash) && exHash > 0 && items.All(i => i.Hash != (uint)exHash))
            {
                items.Add(new BuildItem { Hash = (uint)exHash, Def = manifest.Item((uint)exHash) });
            }
        }

        // DIM stores the seasonal artifact as an extra "item" whose sockets are artifact perks.
        var artifactPerks = new List<uint>();
        foreach (var artifact in items.Where(i => i.Def is null && i.SocketOverrides.Count > 0
                     && i.SocketOverrides.Values.All(p => manifest.Item(p)?.Plug?.PlugCategoryIdentifier?.Contains("artifact", StringComparison.OrdinalIgnoreCase) == true)).ToList())
        {
            artifactPerks.AddRange(artifact.SocketOverrides.OrderBy(kv => kv.Key).Select(kv => kv.Value));
            items.Remove(artifact);
        }
        if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("artifactUnlocks", out var au)
            && au.TryGetProperty("unlockedItemHashes", out var unlocked) && unlocked.ValueKind == JsonValueKind.Array)
        {
            artifactPerks.AddRange(unlocked.EnumerateArray().Select(x => ReadHash(x)).Where(h => h != 0 && !artifactPerks.Contains(h)));
        }

        var classType = root.TryGetProperty("classType", out var ct) && ct.ValueKind == JsonValueKind.Number ? ct.GetInt32() : 3;
        var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? "Imported build" : "Imported build";
        var fashion = new Dictionary<uint, List<uint>>();
        InGameIdentifiers? inGame = null;
        if (parameters.ValueKind == JsonValueKind.Object)
        {
            if (parameters.TryGetProperty("modsByBucket", out var mbb) && mbb.ValueKind == JsonValueKind.Object)
                foreach (var b in mbb.EnumerateObject())
                    if (uint.TryParse(b.Name, out var bucket) && b.Value.ValueKind == JsonValueKind.Array)
                        fashion[bucket] = b.Value.EnumerateArray().Select(x => ReadHash(x)).Where(h => h != 0).ToList();
            if (parameters.TryGetProperty("inGameIdentifiers", out var igi) && igi.ValueKind == JsonValueKind.Object)
                inGame = new InGameIdentifiers(ReadHash(igi, "nameHash"), ReadHash(igi, "iconHash"), ReadHash(igi, "colorHash"));
        }
        var notes = root.TryGetProperty("notes", out var nt) && nt.ValueKind == JsonValueKind.String ? (nt.GetString() ?? "").Trim() : "";
        var noteNames = ArtifactNamesInNotes(notes)
            .Where(name => !artifactPerks.Any(h => manifest.Item(h)?.Name.Equals(name, StringComparison.OrdinalIgnoreCase) == true)).ToList();

        return new BuildPlan
        {
            Name = name,
            ClassType = classType,
            SourceUrl = sourceUrl,
            Items = items,
            ArmorMods = mods,
            StatPriority = priority,
            ArtifactPerks = artifactPerks,
            ArtifactPerkNames = noteNames,
            Notes = notes,
            Fashion = fashion,
            InGameIds = inGame,
            RawJson = json,
        };
    }

    /// <summary>A loadout made in the app's editor, written in DIM's loadout format so it loads like an imported build.</summary>
    public sealed record CustomItem(string InstanceId, uint Hash, IReadOnlyDictionary<int, uint>? SocketOverrides = null);

    public static string ToDimJson(string name, int classType, IEnumerable<CustomItem> items, IEnumerable<uint> armorMods)
    {
        var loadout = new Dictionary<string, object>
        {
            ["name"] = name,
            ["classType"] = classType,
            ["equipped"] = items.Select(i =>
            {
                var entry = new Dictionary<string, object> { ["id"] = i.InstanceId, ["hash"] = i.Hash };
                if (i.SocketOverrides is { Count: > 0 } so)
                    entry["socketOverrides"] = so.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value);
                return entry;
            }).ToList(),
            ["unequipped"] = Array.Empty<object>(),
            ["parameters"] = new Dictionary<string, object> { ["mods"] = armorMods.ToList() },
        };
        return JsonSerializer.Serialize(loadout);
    }

    static uint ReadHash(JsonElement e, string? property = null)
    {
        if (property is not null && !e.TryGetProperty(property, out e)) return 0;
        if (e.ValueKind == JsonValueKind.Number)
        {
            if (e.TryGetUInt32(out var u)) return u;
            if (e.TryGetInt64(out var l)) return unchecked((uint)l);
        }
        if (e.ValueKind == JsonValueKind.String && uint.TryParse(e.GetString(), out var s)) return s;
        return 0;
    }
}
