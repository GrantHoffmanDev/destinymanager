using System.Text.Json;
using System.Text.Json.Serialization;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Config;
using DestinyManager.Core.Manifest;

namespace DestinyManager.Core.Progress;

/// <summary>
/// What the Guide needs from Bungie's game data: quest steps, bounties, their objectives and the weekly milestones.
/// Kept apart from the main item data (progress.json, well under 1 MB) so it only downloads when the Guide is opened.
/// </summary>
public sealed class ProgressData
{
    public string Version { get; set; } = "";
    public List<PursuitDef> Pursuits { get; set; } = [];
    public List<ObjectiveDef> Objectives { get; set; } = [];
    public List<MilestoneDef> Milestones { get; set; } = [];

    /// <summary>Names of the activities weekly milestones point at (e.g. "Last Wish: Standard").</summary>
    public Dictionary<uint, string> ActivityNames { get; set; } = [];

    /// <summary>Guardian Ranks and the objectives each asks for.</summary>
    public List<GuardianRankDef> GuardianRanks { get; set; } = [];
}

/// <summary>A quest step, quest or bounty.</summary>
public sealed class PursuitDef
{
    public uint Hash { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string? Icon { get; set; }
    public int ItemType { get; set; }
    public string? QuestLine { get; set; }
    public string? Summary { get; set; }

    /// <summary>Every step of the quest line, in order (this step included).</summary>
    public List<uint>? Steps { get; set; }
    public List<uint>? ObjectiveHashes { get; set; }

    /// <summary>Bungie's quest categories: "new_light", "onramp", "campaign", "exotic", "seasonal", "event", "playlists", "featured".</summary>
    public List<string>? Tags { get; set; }

    [JsonIgnore] public string? IconUrl => string.IsNullOrEmpty(Icon) ? null : BungieClient.Root + Icon;
    [JsonIgnore] public bool IsBounty => ItemType == 26;
    public bool Has(string tag) => Tags?.Contains(tag) == true;
}

public sealed class ObjectiveDef
{
    public uint Hash { get; set; }
    public string Description { get; set; } = "";
    public int CompletionValue { get; set; }
}

public sealed class MilestoneDef
{
    public uint Hash { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string? Icon { get; set; }

    /// <summary>Reward entry hash → name ("Clan Rewards: Nightfall").</summary>
    public Dictionary<uint, string>? Rewards { get; set; }
    [JsonIgnore] public string? IconUrl => string.IsNullOrEmpty(Icon) ? null : BungieClient.Root + Icon;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProgressData))]
internal sealed partial class ProgressJsonContext : JsonSerializerContext;

public static class ProgressDataService
{
    public const string FileName = "progress.json";

    /// <summary>Lookups built once from the file.</summary>
    public sealed class Index(ProgressData data)
    {
        public ProgressData Data { get; } = data;
        public Dictionary<uint, PursuitDef> Pursuits { get; } = data.Pursuits.GroupBy(p => p.Hash).ToDictionary(g => g.Key, g => g.First());
        public Dictionary<uint, ObjectiveDef> Objectives { get; } = data.Objectives.GroupBy(o => o.Hash).ToDictionary(g => g.Key, g => g.First());
        public Dictionary<uint, MilestoneDef> Milestones { get; } = data.Milestones.GroupBy(m => m.Hash).ToDictionary(g => g.Key, g => g.First());
    }

    /// <summary>Website: the copy the GitHub job publishes. Desktop: the copy saved next to the item data.</summary>
    public static async Task<Index> LoadAsync(BungieClient api, CancellationToken ct = default)
    {
        ProgressData? data;
        if (AppConfig.MirrorBaseUrl is { } mirror)
        {
            await using var stream = await api.Http.GetStreamAsync(mirror + FileName, ct);
            data = await JsonSerializer.DeserializeAsync(stream, ProgressJsonContext.Default.ProgressData, ct);
        }
        else
        {
            var file = Directory.Exists(ManifestService.CacheDir)
                ? Directory.GetFiles(ManifestService.CacheDir, "progress-*.json").FirstOrDefault()
                : null;
            if (file is null)
                throw new InvalidOperationException("The quest data isn't downloaded yet. Press Refresh inventory, then try again.");
            await using var fs = File.OpenRead(file);
            data = await JsonSerializer.DeserializeAsync(fs, ProgressJsonContext.Default.ProgressData, ct);
        }
        return new Index(data ?? throw new InvalidOperationException("The quest data is missing."));
    }

    public static void Save(ProgressData data, string path)
    {
        using var fs = File.Create(path);
        JsonSerializer.Serialize(fs, data, ProgressJsonContext.Default.ProgressData);
    }

    /// <summary>Builds the file from Bungie's full tables (run with the item data download).</summary>
    public static async Task<ProgressData> BuildAsync(string version, IEnumerable<ItemDef> items,
        Func<string, Task<Dictionary<string, JsonElement>>> table)
    {
        var pursuits = items
            .Where(i => !i.Redacted && i.ItemType is 12 or 15 or 26 && !string.IsNullOrWhiteSpace(i.Name))
            .Select(i => new PursuitDef
            {
                Hash = i.Hash,
                Name = i.Name,
                Description = i.DisplayProperties.Description,
                Icon = i.DisplayProperties.Icon,
                ItemType = i.ItemType,
                QuestLine = NullIfEmpty(i.SetData?.QuestLineName),
                Summary = NullIfEmpty(i.SetData?.QuestStepSummary),
                Steps = i.SetData?.ItemList is { Count: > 1 } steps ? steps.Select(s => s.ItemHash).ToList() : null,
                ObjectiveHashes = i.Objectives?.ObjectiveHashes is { Count: > 0 } o ? o : null,
                Tags = Tags(i.TraitIds),
            })
            .ToList();

        var guardianRanks = await GuardianRankService.BuildAsync(table);
        var wantedObjectives = pursuits.SelectMany(p => p.ObjectiveHashes ?? []).ToHashSet();
        wantedObjectives.UnionWith(guardianRanks.SelectMany(r => r.Groups).SelectMany(g => g.Records).SelectMany(r => r.ObjectiveHashes));
        var objectives = new List<ObjectiveDef>();
        foreach (var (key, o) in await table("DestinyObjectiveDefinition"))
        {
            if (!uint.TryParse(key, out var hash) || !wantedObjectives.Contains(hash)) continue;
            objectives.Add(new ObjectiveDef
            {
                Hash = hash,
                Description = CleanText(Str(o, "progressDescription")),
                CompletionValue = o.TryGetProperty("completionValue", out var cv) && cv.ValueKind == JsonValueKind.Number ? cv.GetInt32() : 1,
            });
        }

        var milestones = new List<MilestoneDef>();
        var activityHashes = new HashSet<uint>();
        foreach (var (key, m) in await table("DestinyMilestoneDefinition"))
        {
            if (!uint.TryParse(key, out var hash)) continue;
            var dp = m.GetProperty("displayProperties");
            var rewards = new Dictionary<uint, string>();
            if (m.TryGetProperty("rewards", out var cats) && cats.ValueKind == JsonValueKind.Object)
                foreach (var cat in cats.EnumerateObject())
                    if (cat.Value.TryGetProperty("rewardEntries", out var entries))
                        foreach (var e in entries.EnumerateObject())
                            if (uint.TryParse(e.Name, out var eh))
                                rewards[eh] = Str(e.Value.GetProperty("displayProperties"), "name");
            if (m.TryGetProperty("activities", out var acts) && acts.ValueKind == JsonValueKind.Array)
                foreach (var a in acts.EnumerateArray())
                    if (a.TryGetProperty("activityHash", out var ah)) activityHashes.Add(ah.GetUInt32());
            milestones.Add(new MilestoneDef
            {
                Hash = hash,
                Name = Str(dp, "name"),
                Description = Str(dp, "description"),
                Icon = NullIfEmpty(Str(dp, "icon")),
                Rewards = rewards.Count > 0 ? rewards : null,
            });
        }

        var activityNames = new Dictionary<uint, string>();
        foreach (var (key, a) in await table("DestinyActivityDefinition"))
            if (uint.TryParse(key, out var hash) && activityHashes.Contains(hash))
                activityNames[hash] = Str(a.GetProperty("displayProperties"), "name");

        return new ProgressData { Version = version, Pursuits = pursuits, Objectives = objectives, Milestones = milestones, ActivityNames = activityNames, GuardianRanks = guardianRanks };
    }

    /// <summary>Bungie's quest categories, without the long prefixes ("item.quest.campaign" → "campaign").</summary>
    static List<string>? Tags(List<string>? traits)
    {
        if (traits is null) return null;
        var tags = new List<string>();
        foreach (var t in traits)
        {
            if (t == "inventory_filtering.quest.featured") tags.Add("featured");
            else if (t.StartsWith("item.quest.", StringComparison.Ordinal)) tags.Add(t["item.quest.".Length..]);
        }
        return tags.Count > 0 ? tags : null;
    }

    /// <summary>Removes Bungie's inline icon codes ("[Quest] Mission completed" → "Mission completed").</summary>
    public static string CleanText(string s) =>
        System.Text.RegularExpressions.Regex.Replace(s, @"\[[^\]]*\]\s*", "").Trim();

    static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
