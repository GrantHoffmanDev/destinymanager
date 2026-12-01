using System.Text.Json;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Profile;

namespace DestinyManager.Core.Progress;

/// <summary>A Guardian Rank and the objectives (Bungie "records") it asks for, grouped as the game groups them.</summary>
public sealed class GuardianRankDef
{
    public int Rank { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string? Icon { get; set; }
    public List<RankGroupDef> Groups { get; set; } = [];
}

public sealed class RankGroupDef
{
    public string Name { get; set; } = "";
    public List<RankRecordDef> Records { get; set; } = [];
}

public sealed class RankRecordDef
{
    public uint Hash { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<uint> ObjectiveHashes { get; set; } = [];
}

/// <summary>One rank objective and how far along you are.</summary>
public sealed record RankObjective(RankRecordDef Def, string Group, List<ObjectiveProgress> Objectives, bool Complete);

public sealed record RankProgress(GuardianRankDef Def, List<RankObjective> Objectives)
{
    public int Done => Objectives.Count(o => o.Complete);
    public int Total => Objectives.Count;
    public bool Complete => Total > 0 && Done == Total;
}

public sealed class GuardianRankSnapshot
{
    public int Current { get; init; }
    public int Highest { get; init; }
    public List<RankProgress> Ranks { get; init; } = [];
    public DateTimeOffset LoadedAt { get; init; } = DateTimeOffset.Now;
}

public static class GuardianRankService
{
    /// <summary>Builds the ranks from Bungie's tables (with the rest of the Guide's data).</summary>
    public static async Task<List<GuardianRankDef>> BuildAsync(Func<string, Task<Dictionary<string, JsonElement>>> table)
    {
        var ranks = await table("DestinyGuardianRankDefinition");
        if (ranks.Count == 0) return [];
        var nodes = await table("DestinyPresentationNodeDefinition");
        var records = await table("DestinyRecordDefinition");

        RankRecordDef? Record(uint hash)
        {
            if (!records.TryGetValue(hash.ToString(), out var r)) return null;
            if (r.TryGetProperty("redacted", out var red) && red.ValueKind == JsonValueKind.True) return null;
            var dp = r.GetProperty("displayProperties");
            var name = Str(dp, "name");
            if (name.Length == 0) return null;
            return new RankRecordDef
            {
                Hash = hash,
                Name = name,
                Description = ProgressDataService.CleanText(Str(dp, "description")),
                ObjectiveHashes = r.TryGetProperty("objectiveHashes", out var oh) && oh.ValueKind == JsonValueKind.Array
                    ? oh.EnumerateArray().Select(x => x.GetUInt32()).ToList() : [],
            };
        }

        (List<uint> Nodes, List<uint> Records) Children(uint nodeHash)
        {
            if (!nodes.TryGetValue(nodeHash.ToString(), out var n) || !n.TryGetProperty("children", out var c)) return ([], []);
            var childNodes = c.TryGetProperty("presentationNodes", out var pn) && pn.ValueKind == JsonValueKind.Array
                ? pn.EnumerateArray().Select(x => x.GetProperty("presentationNodeHash").GetUInt32()).ToList() : [];
            var childRecords = c.TryGetProperty("records", out var rc) && rc.ValueKind == JsonValueKind.Array
                ? rc.EnumerateArray().Select(x => x.GetProperty("recordHash").GetUInt32()).ToList() : [];
            return (childNodes, childRecords);
        }

        string NodeName(uint hash) => nodes.TryGetValue(hash.ToString(), out var n) && n.TryGetProperty("displayProperties", out var dp) ? Str(dp, "name") : "";

        IEnumerable<uint> AllRecords(uint nodeHash, int depth)
        {
            var (childNodes, childRecords) = Children(nodeHash);
            foreach (var r in childRecords) yield return r;
            if (depth < 4)
                foreach (var cn in childNodes)
                    foreach (var r in AllRecords(cn, depth + 1)) yield return r;
        }

        var result = new List<GuardianRankDef>();
        foreach (var r in ranks.Values)
        {
            var dp = r.GetProperty("displayProperties");
            var def = new GuardianRankDef
            {
                Rank = r.TryGetProperty("rankNumber", out var rn) && rn.ValueKind == JsonValueKind.Number ? rn.GetInt32() : 0,
                Name = Str(dp, "name"),
                Description = ProgressDataService.CleanText(Str(dp, "description")),
                Icon = Str(dp, "icon") is { Length: > 0 } i ? i : null,
            };
            if (r.TryGetProperty("presentationNodeHash", out var ph) && ph.TryGetUInt32(out var nodeHash))
            {
                var (childNodes, direct) = Children(nodeHash);
                var top = new RankGroupDef { Name = "" };
                top.Records.AddRange(direct.Select(Record).OfType<RankRecordDef>());
                if (top.Records.Count > 0) def.Groups.Add(top);
                foreach (var cn in childNodes)
                {
                    var g = new RankGroupDef { Name = NodeName(cn) };
                    g.Records.AddRange(AllRecords(cn, 0).Distinct().Select(Record).OfType<RankRecordDef>());
                    if (g.Records.Count > 0) def.Groups.Add(g);
                }
            }
            if (def.Rank > 0) result.Add(def);
        }
        return result.OrderBy(r => r.Rank).ToList();
    }

    /// <summary>Your current and highest rank, and each rank objective's progress (account-wide and this character's).</summary>
    public static async Task<GuardianRankSnapshot> LoadAsync(BungieClient api, DestinyMembership m, string? characterId,
        ProgressDataService.Index defs, CancellationToken ct = default)
    {
        // 100 profile (current and highest rank), 900 records (objective progress)
        var r = await api.GetAsync($"/Destiny2/{m.MembershipType}/Profile/{m.MembershipId}/?components=100,900", ct: ct);
        var data = r.TryGetProperty("profile", out var p) && p.TryGetProperty("data", out var pd) ? pd : default;
        int current = Int(data, "currentGuardianRank"), highest = Int(data, "lifetimeHighestGuardianRank");

        var states = new Dictionary<uint, JsonElement>();
        void Add(JsonElement recs)
        {
            if (recs.ValueKind != JsonValueKind.Object) return;
            foreach (var rec in recs.EnumerateObject())
                if (uint.TryParse(rec.Name, out var h)) states.TryAdd(h, rec.Value);
        }
        if (r.TryGetProperty("profileRecords", out var pr) && pr.TryGetProperty("data", out var prd) && prd.TryGetProperty("records", out var precs)) Add(precs);
        if (characterId is not null && r.TryGetProperty("characterRecords", out var cr) && cr.TryGetProperty("data", out var crd)
            && crd.TryGetProperty(characterId, out var mine) && mine.TryGetProperty("records", out var crecs)) Add(crecs);

        var ranks = new List<RankProgress>();
        foreach (var rank in defs.Data.GuardianRanks)
        {
            var objectives = new List<RankObjective>();
            foreach (var g in rank.Groups)
                foreach (var rec in g.Records)
                {
                    var state = states.TryGetValue(rec.Hash, out var s) ? s : default;
                    var progress = new List<ObjectiveProgress>();
                    if (state.ValueKind == JsonValueKind.Object && state.TryGetProperty("objectives", out var objs) && objs.ValueKind == JsonValueKind.Array)
                        foreach (var o in objs.EnumerateArray())
                        {
                            var oh = (uint)Int64(o, "objectiveHash");
                            var desc = defs.Objectives.TryGetValue(oh, out var od) && od.Description.Length > 0 ? od.Description : rec.Name;
                            var completion = Int(o, "completionValue") is > 0 and var cv ? cv : od?.CompletionValue ?? 1;
                            progress.Add(new ObjectiveProgress(desc, Int(o, "progress"), completion,
                                o.TryGetProperty("complete", out var c) && c.ValueKind == JsonValueKind.True));
                        }
                    // Record state flag 4 = an objective isn't complete yet.
                    var complete = state.ValueKind == JsonValueKind.Object ? (Int(state, "state") & 4) == 0 : false;
                    objectives.Add(new RankObjective(rec, g.Name, progress, complete));
                }
            ranks.Add(new RankProgress(rank, objectives));
        }
        return new GuardianRankSnapshot { Current = current, Highest = highest, Ranks = ranks };
    }

    static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static int Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;

    static long Int64(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var i) ? i : 0;
}
