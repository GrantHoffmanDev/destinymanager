using System.Text.Json;
using System.Text.Json.Serialization;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Config;
using DestinyManager.Core.Manifest;

namespace DestinyManager.Core.Cosmetics;

/// <summary>
/// What Fashion and in-game loadouts need from Bungie's game data: every shader and ornament, and the names,
/// colors and icons in-game loadouts can use. Kept apart from the main item data (cosmetics.json) so it only
/// downloads when Fashion opens or a loadout is saved in game.
/// </summary>
public sealed class CosmeticData
{
    public string Version { get; set; } = "";
    public List<CosmeticPlug> Plugs { get; set; } = [];
    public List<LoadoutChoice> LoadoutNames { get; set; } = [];
    public List<LoadoutChoice> LoadoutColors { get; set; } = [];
    public List<LoadoutChoice> LoadoutIcons { get; set; } = [];
}

/// <summary>A shader or an ornament.</summary>
public sealed class CosmeticPlug
{
    public uint Hash { get; set; }
    public string Name { get; set; } = "";
    public string? Icon { get; set; }
    /// <summary>Bungie's plug category ("shader", "armor_skins_hunter_head", ...): which sockets accept it.</summary>
    public string Category { get; set; } = "";
    /// <summary>Ornaments: Bungie's preview picture of the item wearing it.</summary>
    public string? Screenshot { get; set; }
    [JsonIgnore] public bool IsShader => CosmeticDataService.IsShaderCategory(Category);
    [JsonIgnore] public string? IconUrl => string.IsNullOrEmpty(Icon) ? null : BungieClient.Root + Icon;
    [JsonIgnore] public string? ScreenshotUrl => string.IsNullOrEmpty(Screenshot) ? null : BungieClient.Root + Screenshot;
    /// <summary>"Default Shader" / "Default Ornament": puts the piece back to how it came.</summary>
    [JsonIgnore] public bool IsDefault => Name.StartsWith("Default ", StringComparison.OrdinalIgnoreCase);
}

/// <summary>An in-game loadout name ("Alpha"), color or icon. Text is the name, or the image's path.</summary>
public sealed class LoadoutChoice
{
    public uint Hash { get; set; }
    public int Index { get; set; }
    public string Text { get; set; } = "";
    [JsonIgnore] public string? ImageUrl => Text.StartsWith('/') ? BungieClient.Root + Text : null;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CosmeticData))]
internal sealed partial class CosmeticJsonContext : JsonSerializerContext;

public static class CosmeticDataService
{
    public const string FileName = "cosmetics.json";

    /// <summary>Lookups built once from the file.</summary>
    public sealed class Index(CosmeticData data)
    {
        public CosmeticData Data { get; } = data;
        public Dictionary<uint, CosmeticPlug> Plugs { get; } = data.Plugs.GroupBy(p => p.Hash).ToDictionary(g => g.Key, g => g.First());

        public CosmeticPlug? Plug(uint hash) => Plugs.GetValueOrDefault(hash);
        public LoadoutChoice? Name(uint hash) => Data.LoadoutNames.FirstOrDefault(n => n.Hash == hash);
        public LoadoutChoice? Color(uint hash) => Data.LoadoutColors.FirstOrDefault(n => n.Hash == hash);
        public LoadoutChoice? Icon(uint hash) => Data.LoadoutIcons.FirstOrDefault(n => n.Hash == hash);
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
            CosmeticData? data;
            if (AppConfig.MirrorBaseUrl is { } mirror)
            {
                await using var stream = await api.Http.GetStreamAsync(mirror + FileName, ct);
                data = await JsonSerializer.DeserializeAsync(stream, CosmeticJsonContext.Default.CosmeticData, ct);
            }
            else
            {
                var file = Directory.Exists(ManifestService.CacheDir)
                    ? Directory.GetFiles(ManifestService.CacheDir, "cosmetics-*.json").FirstOrDefault()
                    : null;
                if (file is null)
                    throw new InvalidOperationException("The shader and ornament data isn't downloaded yet. Restart the app, then try again.");
                await using var fs = File.OpenRead(file);
                data = await JsonSerializer.DeserializeAsync(fs, CosmeticJsonContext.Default.CosmeticData, ct);
            }
            return _loaded = new Index(data ?? throw new InvalidOperationException("The shader and ornament data is missing."));
        }
        finally
        {
            Gate.Release();
        }
    }

    public static void Save(CosmeticData data, string path)
    {
        using var fs = File.Create(path);
        JsonSerializer.Serialize(fs, data, CosmeticJsonContext.Default.CosmeticData);
    }

    /// <summary>Builds the file from Bungie's full tables (run with the item data download).</summary>
    public static async Task<CosmeticData> BuildAsync(string version, IEnumerable<ItemDef> items,
        Func<string, Task<Dictionary<string, JsonElement>>> table)
    {
        var plugs = items
            .Where(i => !i.Redacted && !i.IsWeapon && !i.IsArmor && !string.IsNullOrWhiteSpace(i.Name)
                        && i.Plug?.PlugCategoryIdentifier is { } c && (IsShaderCategory(c) || IsOrnamentCategory(c)))
            .Select(i => new CosmeticPlug
            {
                Hash = i.Hash,
                Name = i.Name,
                Icon = string.IsNullOrEmpty(i.DisplayProperties.Icon) ? null : i.DisplayProperties.Icon,
                Category = i.Plug!.PlugCategoryIdentifier!,
                Screenshot = IsShaderCategory(i.Plug!.PlugCategoryIdentifier!) || string.IsNullOrEmpty(i.Screenshot) ? null : i.Screenshot,
            })
            .ToList();

        return new CosmeticData
        {
            Version = version,
            Plugs = plugs,
            LoadoutNames = Choices(await table("DestinyLoadoutNameDefinition"), "name"),
            LoadoutColors = Choices(await table("DestinyLoadoutColorDefinition"), "colorImagePath"),
            LoadoutIcons = Choices(await table("DestinyLoadoutIconDefinition"), "iconImagePath"),
        };
    }

    public static bool IsShaderCategory(string c) => c.Equals("shader", StringComparison.OrdinalIgnoreCase);
    public static bool IsOrnamentCategory(string c) => c.Contains("skins", StringComparison.OrdinalIgnoreCase);

    static List<LoadoutChoice> Choices(Dictionary<string, JsonElement> rows, string field) => rows.Values
        .Where(r => !(r.TryGetProperty("redacted", out var red) && red.ValueKind == JsonValueKind.True))
        .Select(r => new LoadoutChoice
        {
            Hash = r.GetProperty("hash").GetUInt32(),
            Index = r.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number ? ix.GetInt32() : 0,
            Text = r.TryGetProperty(field, out var t) ? t.GetString() ?? "" : "",
        })
        .Where(c => c.Text.Length > 0)
        .OrderBy(c => c.Index)
        .ToList();
}
