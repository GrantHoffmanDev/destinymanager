using System.Text.Json;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Profile;

namespace DestinyManager.Core.Progress;

public sealed record ObjectiveProgress(string Description, int Progress, int Completion, bool Complete)
{
    public string Text => Completion <= 1 ? (Complete ? "Done" : "Not done yet") : $"{Math.Min(Progress, Completion)} / {Completion}";

    /// <summary>"○ Defeat combatants: 12 / 25", or "✓ Complete the mission" for yes/no objectives.</summary>
    public string Line
    {
        get
        {
            var mark = Complete ? "✓" : "○";
            var what = Description.TrimEnd('.', ' ');
            if (what.Length == 0) return $"{mark} {Text}";
            return Completion <= 1 ? $"{mark} {what}" : $"{mark} {what}: {Text}";
        }
    }
}

/// <summary>A quest step or bounty a character is carrying, with its live progress.</summary>
public sealed class PursuitProgress
{
    public required string CharacterId { get; init; }
    public required PursuitDef Def { get; init; }
    public List<ObjectiveProgress> Objectives { get; init; } = [];
    public DateTimeOffset? Expires { get; init; }

    public bool Complete => Objectives.Count > 0 && Objectives.All(o => o.Complete);

    /// <summary>0..1: how far along this step is.</summary>
    public double Fraction => Objectives.Count == 0 ? 0
        : Objectives.Average(o => o.Complete ? 1.0 : o.Completion <= 0 ? 0 : Math.Clamp(o.Progress / (double)o.Completion, 0, 1));

    /// <summary>"Step 3 of 7" when the quest line is known.</summary>
    public string? StepText => Def.Steps is { Count: > 1 } steps && steps.IndexOf(Def.Hash) is >= 0 and var i ? $"Step {i + 1} of {steps.Count}" : null;
}

/// <summary>A weekly (or other repeating) milestone for one character.</summary>
public sealed class MilestoneProgress
{
    public required string CharacterId { get; init; }
    public required uint Hash { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public string? IconUrl { get; init; }
    public DateTimeOffset? Ends { get; init; }
    public List<ObjectiveProgress> Objectives { get; init; } = [];
    public List<(string Name, bool Earned)> Rewards { get; init; } = [];
    public List<string> Activities { get; init; } = [];

    /// <summary>Raids and the like: a lot for a new player, so the Guide lists them separately.</summary>
    public bool IsEndgame { get; init; }

    public bool Done => Objectives.Count > 0 ? Objectives.All(o => o.Complete) : Rewards.Count > 0 && Rewards.All(r => r.Earned);
}

public sealed class ProgressSnapshot
{
    public List<PursuitProgress> Pursuits { get; init; } = [];
    public List<MilestoneProgress> Milestones { get; init; } = [];
    public DateTimeOffset LoadedAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>Reads what each character is working on: quests, bounties and this week's milestones.</summary>
public static class ProgressService
{
    // 200 characters, 201 character inventories (quests and bounties live there), 202 character progressions
    // (milestones), 301 objectives. Asked for separately from the main inventory so start-up stays quick.
    const string Components = "200,201,202,301";

    public static async Task<ProgressSnapshot> LoadAsync(BungieClient api, DestinyMembership m, ProgressDataService.Index defs,
        CancellationToken ct = default)
    {
        var r = await api.GetAsync($"/Destiny2/{m.MembershipType}/Profile/{m.MembershipId}/?components={Components}", ct: ct);
        var pursuits = new List<PursuitProgress>();
        var milestones = new List<MilestoneProgress>();

        TryPath(r, out var instancedObjectives, "itemComponents", "objectives", "data");
        TryPath(r, out var uninstanced, "characterUninstancedItemComponents", "data");

        if (TryPath(r, out var inventories, "characterInventories", "data"))
        {
            foreach (var ch in inventories.EnumerateObject())
            {
                if (!ch.Value.TryGetProperty("items", out var items)) continue;
                foreach (var it in items.EnumerateArray())
                {
                    if (!defs.Pursuits.TryGetValue(UInt(it, "itemHash"), out var def)) continue;

                    // Objectives are kept per copy for instanced items, per item type otherwise.
                    JsonElement objectives = default;
                    var id = Str(it, "itemInstanceId");
                    var found = id is not null && instancedObjectives.ValueKind == JsonValueKind.Object
                        && instancedObjectives.TryGetProperty(id, out var io) && io.TryGetProperty("objectives", out objectives);
                    if (!found && uninstanced.ValueKind == JsonValueKind.Object && uninstanced.TryGetProperty(ch.Name, out var u)
                        && TryPath(u, out var byHash, "objectives", "data") && byHash.TryGetProperty(def.Hash.ToString(), out var uo))
                        uo.TryGetProperty("objectives", out objectives);

                    pursuits.Add(new PursuitProgress
                    {
                        CharacterId = ch.Name,
                        Def = def,
                        Objectives = ReadObjectives(objectives, defs),
                        Expires = Date(it, "expirationDate"),
                    });
                }
            }
        }

        if (TryPath(r, out var progressions, "characterProgressions", "data"))
        {
            foreach (var ch in progressions.EnumerateObject())
            {
                if (!ch.Value.TryGetProperty("milestones", out var ms)) continue;
                foreach (var mp in ms.EnumerateObject())
                {
                    var hash = UInt(mp.Value, "milestoneHash");
                    if (!defs.Milestones.TryGetValue(hash, out var def) || string.IsNullOrWhiteSpace(def.Name)) continue;

                    var objectives = new List<ObjectiveProgress>();
                    var activities = new List<string>();
                    if (mp.Value.TryGetProperty("availableQuests", out var quests))
                        foreach (var q in quests.EnumerateArray())
                            if (TryPath(q, out var steps, "status", "stepObjectives"))
                                objectives.AddRange(ReadObjectives(steps, defs));
                    if (mp.Value.TryGetProperty("activities", out var acts))
                        foreach (var a in acts.EnumerateArray())
                        {
                            if (defs.Data.ActivityNames.TryGetValue(UInt(a, "activityHash"), out var name) && !activities.Contains(name)) activities.Add(name);
                            if (a.TryGetProperty("challenges", out var challenges))
                                foreach (var c in challenges.EnumerateArray())
                                    if (c.TryGetProperty("objective", out var o))
                                        objectives.Add(ReadObjective(o, defs));
                        }

                    var rewards = new List<(string, bool)>();
                    if (mp.Value.TryGetProperty("rewards", out var cats))
                        foreach (var cat in cats.EnumerateArray())
                            if (cat.TryGetProperty("entries", out var entries))
                                foreach (var e in entries.EnumerateArray())
                                    if (def.Rewards?.TryGetValue(UInt(e, "rewardEntryHash"), out var rn) == true && !string.IsNullOrWhiteSpace(rn)
                                        && !rn.Contains("Last Week", StringComparison.OrdinalIgnoreCase)) // last week's, already over
                                        rewards.Add((rn, Bool(e, "earned")));

                    milestones.Add(new MilestoneProgress
                    {
                        CharacterId = ch.Name,
                        Hash = hash,
                        Name = def.Name,
                        Description = def.Description,
                        IconUrl = def.IconUrl,
                        Ends = Date(mp.Value, "endDate"),
                        Objectives = objectives.Where(o => o.Description.Length > 0 || o.Completion > 0).ToList(),
                        Rewards = rewards,
                        Activities = activities,
                        // Raids list their activities but no weekly reward entries; open-world weeklies list rewards.
                        IsEndgame = activities.Count > 0 && rewards.Count == 0,
                    });
                }
            }
        }

        return new ProgressSnapshot { Pursuits = pursuits, Milestones = milestones };
    }

    static List<ObjectiveProgress> ReadObjectives(JsonElement array, ProgressDataService.Index defs)
    {
        var list = new List<ObjectiveProgress>();
        if (array.ValueKind != JsonValueKind.Array) return list;
        foreach (var o in array.EnumerateArray())
        {
            if (o.TryGetProperty("visible", out var v) && v.ValueKind == JsonValueKind.False) continue;
            list.Add(ReadObjective(o, defs));
        }
        return list;
    }

    static ObjectiveProgress ReadObjective(JsonElement o, ProgressDataService.Index defs)
    {
        var def = defs.Objectives.GetValueOrDefault(UInt(o, "objectiveHash"));
        var completion = o.TryGetProperty("completionValue", out var cv) && cv.ValueKind == JsonValueKind.Number ? cv.GetInt32() : def?.CompletionValue ?? 1;
        return new ObjectiveProgress(def?.Description ?? "", Int(o, "progress"), completion, Bool(o, "complete"));
    }

    static bool TryPath(JsonElement e, out JsonElement result, params string[] path)
    {
        result = e;
        foreach (var p in path)
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty(p, out result)) { result = default; return false; }
        return true;
    }

    static string? Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static int Int(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
    static uint UInt(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetUInt32() : 0;
    static bool Bool(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
    static DateTimeOffset? Date(JsonElement e, string n) =>
        Str(e, n) is { } s && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
