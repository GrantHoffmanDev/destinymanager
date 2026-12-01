using System.Text.Json;
using System.Text.Json.Serialization;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Config;
using DestinyManager.Core.Manifest;

namespace DestinyManager.Core.Vendors;

/// <summary>
/// What Gear › Vendors needs from Bungie's game data: each vendor's name, sections and possible locations,
/// vendor groups (Tower, Destinations...), place names, and the name and icon of everything vendors sell or charge.
/// Kept apart from the main item data (vendors.json) so it only downloads when Vendors opens.
/// </summary>
public sealed class VendorData
{
    public string Version { get; set; } = "";
    public List<VendorInfo> Vendors { get; set; } = [];
    public List<VendorGroupInfo> Groups { get; set; } = [];
    /// <summary>Destination hash → "The Last City, Earth".</summary>
    public Dictionary<uint, string> Places { get; set; } = [];
    public List<VendorItemInfo> Items { get; set; } = [];
}

public sealed class VendorInfo
{
    public uint Hash { get; set; }
    public string Name { get; set; } = "";
    public string? Subtitle { get; set; }
    public string? Icon { get; set; }
    /// <summary>Section titles ("Featured Rewards"), by Bungie's display category index.</summary>
    public Dictionary<int, string> Categories { get; set; } = [];
    /// <summary>Where the vendor can be, by location index (Xûr moves between them).</summary>
    public List<uint> Locations { get; set; } = [];
    /// <summary>Why something can't be bought ("Requires Rank 10"), by failure index.</summary>
    public List<string> FailureStrings { get; set; } = [];
    [JsonIgnore] public string? IconUrl => string.IsNullOrEmpty(Icon) ? null : BungieClient.Root + Icon;
}

public sealed class VendorGroupInfo
{
    public uint Hash { get; set; }
    public string Name { get; set; } = "";
    public int Order { get; set; }
}

/// <summary>Something a vendor sells, or a currency it charges.</summary>
public sealed class VendorItemInfo
{
    public uint Hash { get; set; }
    public string Name { get; set; } = "";
    public string? Icon { get; set; }
    public string? Type { get; set; }
    public int Tier { get; set; }
    public int ItemType { get; set; }
    public int ClassType { get; set; } = 3;
    public uint? CollectibleHash { get; set; }
    [JsonIgnore] public string? IconUrl => string.IsNullOrEmpty(Icon) ? null : BungieClient.Root + Icon;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(VendorData))]
internal sealed partial class VendorJsonContext : JsonSerializerContext;

// Bungie's vendor table, only the fields used here.
public sealed class VendorDefFull
{
    public uint Hash { get; set; }
    public VendorDisplay DisplayProperties { get; set; } = new();
    public List<VendorItemEntry> ItemList { get; set; } = [];
    public List<VendorCategoryDef> DisplayCategories { get; set; } = [];
    public List<VendorLocationDef> Locations { get; set; } = [];
    public List<string> FailureStrings { get; set; } = [];
    public bool Redacted { get; set; }
}

public sealed class VendorDisplay
{
    public string Name { get; set; } = "";
    public string? Subtitle { get; set; }
    public string? Icon { get; set; }
    public string? SmallTransparentIcon { get; set; }
}

public sealed class VendorCategoryDef
{
    public int Index { get; set; } = -1;
    public NamedDisplay DisplayProperties { get; set; } = new();
}

public sealed class NamedDisplay
{
    public string Name { get; set; } = "";
}

public sealed class VendorLocationDef
{
    public uint DestinationHash { get; set; }
}

public static class VendorDataService
{
    public const string FileName = "vendors.json";

    /// <summary>Lookups built once from the file.</summary>
    public sealed class Index(VendorData data)
    {
        public VendorData Data { get; } = data;
        public Dictionary<uint, VendorInfo> Vendors { get; } = data.Vendors.GroupBy(v => v.Hash).ToDictionary(g => g.Key, g => g.First());
        public Dictionary<uint, VendorGroupInfo> Groups { get; } = data.Groups.GroupBy(v => v.Hash).ToDictionary(g => g.Key, g => g.First());
        public Dictionary<uint, VendorItemInfo> Items { get; } = data.Items.GroupBy(v => v.Hash).ToDictionary(g => g.Key, g => g.First());

        public VendorItemInfo? Item(uint hash) => Items.GetValueOrDefault(hash);
        public string? Place(uint destinationHash) => Data.Places.GetValueOrDefault(destinationHash);
    }

    static Index? _loaded;
    static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Website: the copy the GitHub job publishes. Desktop: the copy saved next to the item data. Loaded once.</summary>
    public static async Task<Index> LoadAsync(BungieClient api, CancellationToken ct = default)
    {
        if (_loaded is not null) return _loaded;
        await Gate.WaitAsync(ct);
        try
        {
            if (_loaded is not null) return _loaded;
            VendorData? data;
            if (AppConfig.MirrorBaseUrl is { } mirror)
            {
                await using var stream = await api.Http.GetStreamAsync(mirror + FileName, ct);
                data = await JsonSerializer.DeserializeAsync(stream, VendorJsonContext.Default.VendorData, ct);
            }
            else
            {
                var file = Directory.Exists(ManifestService.CacheDir)
                    ? Directory.GetFiles(ManifestService.CacheDir, "vendors-*.json").FirstOrDefault()
                    : null;
                if (file is null)
                    throw new InvalidOperationException("The vendor data isn't downloaded yet. Restart the app, then try again.");
                await using var fs = File.OpenRead(file);
                data = await JsonSerializer.DeserializeAsync(fs, VendorJsonContext.Default.VendorData, ct);
            }
            return _loaded = new Index(data ?? throw new InvalidOperationException("The vendor data is missing."));
        }
        finally
        {
            Gate.Release();
        }
    }

    public static void Save(VendorData data, string path)
    {
        using var fs = File.Create(path);
        JsonSerializer.Serialize(fs, data, VendorJsonContext.Default.VendorData);
    }

    /// <summary>Builds the file from Bungie's full tables (run with the item data download).</summary>
    public static async Task<VendorData> BuildAsync(string version, IReadOnlyDictionary<string, ItemDef> items,
        IEnumerable<VendorDefFull> vendors, Func<string, Task<Dictionary<string, JsonElement>>> table)
    {
        var data = new VendorData { Version = version };
        var wanted = new HashSet<uint>();
        foreach (var v in vendors)
        {
            if (v.Redacted || string.IsNullOrWhiteSpace(v.DisplayProperties.Name) || v.ItemList.Count == 0) continue;
            var categories = new Dictionary<int, string>();
            for (var i = 0; i < v.DisplayCategories.Count; i++)
            {
                var c = v.DisplayCategories[i];
                categories[c.Index >= 0 ? c.Index : i] = c.DisplayProperties.Name;
            }
            data.Vendors.Add(new VendorInfo
            {
                Hash = v.Hash,
                Name = v.DisplayProperties.Name,
                Subtitle = string.IsNullOrWhiteSpace(v.DisplayProperties.Subtitle) ? null : v.DisplayProperties.Subtitle,
                Icon = NullIfEmpty(v.DisplayProperties.SmallTransparentIcon) ?? NullIfEmpty(v.DisplayProperties.Icon),
                Categories = categories,
                Locations = v.Locations.Select(l => l.DestinationHash).ToList(),
                FailureStrings = v.FailureStrings,
            });
            foreach (var entry in v.ItemList)
            {
                wanted.Add(entry.ItemHash);
                foreach (var c in entry.Currencies ?? []) wanted.Add(c.ItemHash);
            }
        }

        foreach (var hash in wanted)
        {
            if (!items.TryGetValue(hash.ToString(), out var def) || def.Redacted || string.IsNullOrWhiteSpace(def.Name)) continue;
            data.Items.Add(new VendorItemInfo
            {
                Hash = hash,
                Name = def.Name,
                Icon = NullIfEmpty(def.DisplayProperties.Icon),
                Type = NullIfEmpty(def.ItemTypeDisplayName),
                Tier = def.Inventory?.TierType ?? 0,
                ItemType = def.ItemType,
                ClassType = def.ClassType,
                CollectibleHash = def.CollectibleHash,
            });
        }

        foreach (var g in (await table("DestinyVendorGroupDefinition")).Values)
        {
            var name = g.TryGetProperty("categoryName", out var n) ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(name)) continue;
            data.Groups.Add(new VendorGroupInfo
            {
                Hash = g.GetProperty("hash").GetUInt32(),
                Name = name,
                Order = g.TryGetProperty("order", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetInt32() : 0,
            });
        }

        var placeNames = (await table("DestinyPlaceDefinition")).Values
            .ToDictionary(p => p.GetProperty("hash").GetUInt32(), DisplayName);
        var usedDestinations = data.Vendors.SelectMany(v => v.Locations).ToHashSet();
        foreach (var d in (await table("DestinyDestinationDefinition")).Values)
        {
            var hash = d.GetProperty("hash").GetUInt32();
            if (!usedDestinations.Contains(hash)) continue;
            var name = DisplayName(d);
            var place = d.TryGetProperty("placeHash", out var ph) && ph.TryGetUInt32(out var p) ? placeNames.GetValueOrDefault(p) : null;
            var text = string.Join(", ", new[] { name, place }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
            if (text.Length > 0) data.Places[hash] = text;
        }
        return data;
    }

    static string DisplayName(JsonElement e) =>
        e.TryGetProperty("displayProperties", out var dp) && dp.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";

    static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
