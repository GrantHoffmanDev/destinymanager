using System.Text.Json;
using System.Text.Json.Serialization;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Config;

namespace DestinyManager.Core.Manifest;

/// <summary>What gets cached to disk after the first download (a small fraction of Bungie's full manifest).</summary>
public sealed class ManifestData
{
    public string Version { get; set; } = "";
    public List<ItemDef> Items { get; set; } = [];
    public List<CollectibleDef> Collectibles { get; set; } = [];
    public List<NamedDef> Stats { get; set; } = [];
    public List<NamedDef> Buckets { get; set; } = [];
    public List<SocketTypeDef> SocketTypes { get; set; } = [];
    public Dictionary<uint, List<string>> VendorIndex { get; set; } = [];

    /// <summary>Plug sets used by armor sockets (which mods each mod socket can take).</summary>
    public Dictionary<uint, List<uint>> PlugSets { get; set; } = [];
}

public sealed class Manifest
{
    readonly Dictionary<uint, ItemDef> _items;
    readonly Dictionary<uint, CollectibleDef> _collectibles;
    readonly Dictionary<uint, string> _stats;
    readonly Dictionary<uint, string> _buckets;
    readonly Dictionary<uint, HashSet<string>> _socketCategories;
    readonly Dictionary<uint, List<string>> _vendorIndex;
    readonly Dictionary<string, List<ItemDef>> _byName;
    readonly Dictionary<uint, List<uint>> _plugSets;

    /// <summary>Plugs a socket's reusable plug set offers (armor mod sockets).</summary>
    public IReadOnlyList<uint> PlugSetItems(uint? plugSetHash) =>
        plugSetHash is { } h && _plugSets.TryGetValue(h, out var list) ? list : [];

    /// <summary>All mods whose plug category is one of the given categories (fallback when a socket has no plug set).</summary>
    public IEnumerable<ItemDef> ModsForCategories(IReadOnlySet<string> categories) =>
        _items.Values.Where(i => i.Plug?.PlugCategoryIdentifier is { } c && categories.Contains(c) && !string.IsNullOrWhiteSpace(i.Name));

    public Manifest(ManifestData data)
    {
        Version = data.Version;
        _items = data.Items.GroupBy(i => i.Hash).ToDictionary(g => g.Key, g => g.First());
        _collectibles = data.Collectibles.GroupBy(c => c.Hash).ToDictionary(g => g.Key, g => g.First());
        _stats = data.Stats.GroupBy(s => s.Hash).ToDictionary(g => g.Key, g => g.First().DisplayProperties.Name);
        _buckets = data.Buckets.GroupBy(b => b.Hash).ToDictionary(g => g.Key, g => g.First().DisplayProperties.Name);
        _socketCategories = data.SocketTypes.GroupBy(s => s.Hash).ToDictionary(
            g => g.Key, g => g.First().PlugWhitelist.Select(w => w.CategoryIdentifier).ToHashSet(StringComparer.OrdinalIgnoreCase));
        _vendorIndex = data.VendorIndex;
        _plugSets = data.PlugSets;
        _byName = _items.Values
            .Where(i => (i.IsWeapon || i.IsArmor) && !string.IsNullOrWhiteSpace(i.Name))
            .GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
    }

    public string Version { get; }
    public int ItemCount => _items.Count;

    public ItemDef? Item(uint hash) => _items.GetValueOrDefault(hash);

    /// <summary>Every seasonal artifact perk, from every season (names repeat across seasons).</summary>
    public IEnumerable<ItemDef> ArtifactPerkDefs() =>
        _items.Values.Where(i => i.Plug?.PlugCategoryIdentifier == "artifact_perks" && !string.IsNullOrWhiteSpace(i.Name));

    public string ItemName(uint hash) => Item(hash)?.Name is { Length: > 0 } n ? n : $"Unknown item {hash}";

    public IReadOnlyList<ItemDef> ItemsNamed(string name) =>
        _byName.TryGetValue(name, out var list) ? list : [];

    public string StatName(uint hash) => _stats.GetValueOrDefault(hash) ?? hash.ToString();

    public string BucketName(uint hash) => _buckets.GetValueOrDefault(hash) ?? "Other";

    public IReadOnlySet<string> SocketCategories(uint socketTypeHash) =>
        _socketCategories.TryGetValue(socketTypeHash, out var set) ? set : new HashSet<string>();

    /// <summary>Collections source text ("Source: ...") for this item or any same-named version of it.</summary>
    public string? SourceFor(ItemDef def)
    {
        foreach (var candidate in new[] { def }.Concat(ItemsNamed(def.Name)))
        {
            if (candidate.CollectibleHash is { } ch && _collectibles.TryGetValue(ch, out var c) && !string.IsNullOrWhiteSpace(c.SourceString))
                return c.SourceString;
        }
        return null;
    }

    /// <summary>Vendors whose static sale list includes this item (or a same-named version).</summary>
    public IReadOnlyList<string> VendorsFor(ItemDef def)
    {
        var result = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in new[] { def }.Concat(ItemsNamed(def.Name)))
        {
            if (_vendorIndex.TryGetValue(candidate.Hash, out var vendors))
                foreach (var v in vendors) result.Add(v);
        }
        return result.ToList();
    }
}

/// <summary>
/// Reading code for the cached item data, generated at build time. Much faster than working the types out at
/// run time, especially in the browser, where loading the item data was most of the start-up time.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ManifestData))]
internal sealed partial class ManifestJsonContext : JsonSerializerContext;

public sealed class ManifestService
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Writing the cache (and the website's copy): empty fields are left out, which keeps the file a lot smaller.</summary>
    static readonly JsonSerializerOptions WriteJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>
    /// Looks-only plugs (ornaments, shaders, emotes, ghost projections, ship effects, mementos): about a quarter of the item data,
    /// and nothing in the app uses them. Leaving them out makes the website's download and start-up quicker.
    /// Real armor carries an ornament category too (any armor piece can be worn as a look), so weapons and armor always stay.
    /// </summary>
    static bool IsCosmeticPlug(ItemDef i) => !i.IsWeapon && !i.IsArmor && i.Plug?.PlugCategoryIdentifier is { } c
        && (c.Contains("skins", StringComparison.OrdinalIgnoreCase) || c.Equals("shader", StringComparison.OrdinalIgnoreCase)
            || c.StartsWith("emote", StringComparison.OrdinalIgnoreCase) || c.StartsWith("hologram", StringComparison.OrdinalIgnoreCase)
            || c.Equals("ship.spawnfx", StringComparison.OrdinalIgnoreCase) || c.Equals("mementos", StringComparison.OrdinalIgnoreCase));

    /// <summary>Bump whenever the slim filter or fields change, so old caches (and the website copy) are rebuilt.</summary>
    public const string CacheFormat = "v11";

    /// <summary>Where the desktop app keeps the item data (and the Guide's quest data).</summary>
    public static string CacheDir => Path.Combine(AppConfig.DataDir, "manifest");

    string Dir => CacheDir;

    public async Task<Manifest> LoadAsync(BungieClient api, IProgress<string>? progress, CancellationToken ct = default)
    {
        if (AppConfig.MirrorBaseUrl is { } mirror)
        {
            // Web version: Bungie's full item list is too big to process in a browser, so the GitHub Action
            // publishes this same slimmed-down copy (refreshed every few hours, when Bungie updates).
            progress?.Report("Downloading Destiny item data...");
            await using var stream = await api.Http.GetStreamAsync(mirror + "manifest.json", ct);
            var mirrored = await JsonSerializer.DeserializeAsync(stream, ManifestJsonContext.Default.ManifestData, ct)
                ?? throw new InvalidOperationException("The website's copy of the Destiny item data is missing.");
            return new Manifest(mirrored);
        }

        progress?.Report("Checking Destiny manifest version...");
        var meta = await api.GetAsync("/Destiny2/Manifest/", auth: false, ct: ct);
        var version = meta.GetProperty("version").GetString() ?? "unknown";
        var slimPath = Path.Combine(Dir, $"slim-{CacheFormat}-{Sanitize(version)}.json");

        if (File.Exists(slimPath))
        {
            progress?.Report("Loading cached manifest...");
            await using var fs = File.OpenRead(slimPath);
            var cached = await JsonSerializer.DeserializeAsync(fs, ManifestJsonContext.Default.ManifestData, ct);
            if (cached is not null) return new Manifest(cached);
        }

        var paths = meta.GetProperty("jsonWorldComponentContentPaths").GetProperty("en");
        string PathFor(string table) => paths.GetProperty(table).GetString()!;

        var data = new ManifestData { Version = version };

        progress?.Report("Downloading item definitions (first run only, this is large)...");
        var items = await DownloadTableAsync<ItemDef>(api, PathFor("DestinyInventoryItemDefinition"), ct);

        // The Guide's quests, bounties and weekly milestones go in their own small file (loaded only when the Guide opens).
        progress?.Report("Collecting quest data...");
        var guideData = await Progress.ProgressDataService.BuildAsync(version, items.Values,
            table => DownloadTableAsync<JsonElement>(api, PathFor(table), ct));

        // Shaders, ornaments and in-game loadout names, colors and icons: also their own file (Fashion, Save in game).
        progress?.Report("Collecting shaders and ornaments...");
        var cosmeticData = await Cosmetics.CosmeticDataService.BuildAsync(version, items.Values,
            table => DownloadTableAsync<JsonElement>(api, PathFor(table), ct));

        // Vendor names, sections, locations and what they sell: their own file too (Gear › Vendors).
        progress?.Report("Downloading vendors...");
        var vendors = await DownloadTableAsync<Vendors.VendorDefFull>(api, PathFor("DestinyVendorDefinition"), ct);
        var vendorData = await Vendors.VendorDataService.BuildAsync(version, items, vendors.Values,
            table => DownloadTableAsync<JsonElement>(api, PathFor(table), ct));

        data.Items = items.Values
            .Where(i => !i.Redacted && !IsCosmeticPlug(i) && (i.IsWeapon || i.IsArmor || i.IsSubclass || i.ItemType == ItemTypes.Mod || i.Plug is not null
                || ItemTypes.IsCosmetic(i.ItemType)))
            .Select(Trim)
            .ToList();

        progress?.Report("Downloading collectible sources...");
        data.Collectibles = (await DownloadTableAsync<CollectibleDef>(api, PathFor("DestinyCollectibleDefinition"), ct))
            .Values.Where(c => !string.IsNullOrWhiteSpace(c.SourceString)).ToList();

        progress?.Report("Downloading stats, buckets and socket types...");
        data.Stats = (await DownloadTableAsync<NamedDef>(api, PathFor("DestinyStatDefinition"), ct)).Values.ToList();
        data.Buckets = (await DownloadTableAsync<NamedDef>(api, PathFor("DestinyInventoryBucketDefinition"), ct)).Values.ToList();
        data.SocketTypes = (await DownloadTableAsync<SocketTypeDef>(api, PathFor("DestinySocketTypeDefinition"), ct)).Values.ToList();

        var keep = data.Items.Where(i => i.IsWeapon || i.IsArmor).Select(i => i.Hash).ToHashSet();
        foreach (var vendor in vendors.Values)
        {
            var name = vendor.DisplayProperties.Name;
            if (string.IsNullOrWhiteSpace(name)) continue;
            foreach (var entry in vendor.ItemList)
            {
                if (!keep.Contains(entry.ItemHash)) continue;
                if (!data.VendorIndex.TryGetValue(entry.ItemHash, out var list)) data.VendorIndex[entry.ItemHash] = list = [];
                if (!list.Contains(name)) list.Add(name);
            }
        }

        progress?.Report("Downloading mod socket options...");
        var armorPlugSets = data.Items.Where(i => i.IsArmor || i.IsSubclass)
            .SelectMany(i => i.Sockets?.SocketEntries ?? [])
            .Select(e => e.ReusablePlugSetHash)
            .OfType<uint>()
            .ToHashSet();
        var plugSets = await DownloadTableAsync<PlugSetDef>(api, PathFor("DestinyPlugSetDefinition"), ct);
        foreach (var ps in plugSets.Values.Where(p => armorPlugSets.Contains(p.Hash)))
            data.PlugSets[ps.Hash] = ps.ReusablePlugItems.Where(p => p.CurrentlyCanRoll).Select(p => p.PlugItemHash).Distinct().ToList();

        progress?.Report("Saving manifest cache...");
        Directory.CreateDirectory(Dir);
        foreach (var old in Directory.GetFiles(Dir, "slim-*.json")) File.Delete(old);
        foreach (var old in Directory.GetFiles(Dir, "progress-*.json")) File.Delete(old);
        foreach (var old in Directory.GetFiles(Dir, "cosmetics-*.json")) File.Delete(old);
        foreach (var old in Directory.GetFiles(Dir, "vendors-*.json")) File.Delete(old);
        Progress.ProgressDataService.Save(guideData, Path.Combine(Dir, $"progress-{CacheFormat}-{Sanitize(version)}.json"));
        Cosmetics.CosmeticDataService.Save(cosmeticData, Path.Combine(Dir, $"cosmetics-{CacheFormat}-{Sanitize(version)}.json"));
        Vendors.VendorDataService.Save(vendorData, Path.Combine(Dir, $"vendors-{CacheFormat}-{Sanitize(version)}.json"));
        await using (var outFs = File.Create(slimPath))
            await JsonSerializer.SerializeAsync(outFs, data, WriteJson, ct);

        return new Manifest(data);
    }

    /// <summary>For the GitHub Action: build (or reuse) the slim manifest and return its file path.</summary>
    public async Task<string> ExportSlimAsync(BungieClient api, IProgress<string>? progress, CancellationToken ct = default)
    {
        await LoadAsync(api, progress, ct);
        return Directory.GetFiles(Dir, "slim-*.json").Single();
    }

    static async Task<Dictionary<string, T>> DownloadTableAsync<T>(BungieClient api, string path, CancellationToken ct)
    {
        await using var stream = await api.Http.GetStreamAsync(BungieClient.Root + path, ct);
        return await JsonSerializer.DeserializeAsync<Dictionary<string, T>>(stream, Json, ct) ?? [];
    }

    /// <summary>Drops fields we never need on plugs, to keep the cache small.</summary>
    static ItemDef Trim(ItemDef def)
    {
        if (!def.IsWeapon && !def.IsArmor && !def.IsSubclass) def.Sockets = null;
        if (def.IsWeapon || def.IsArmor) def.Plug = null; // their ornament category; never used
        def.TraitIds = null; // only the Guide's quest data uses these
        def.SetData = null;
        def.Screenshot = null; // ornament pictures live in cosmetics.json
        def.Objectives = null;
        if (!def.IsArmor && def.Plug is null) def.InvestmentStats = null;
        def.DisplayProperties.Description = def.IsSubclass || def.Plug is not null ? def.DisplayProperties.Description : "";
        return def;
    }

    static string Sanitize(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '_'));
}
