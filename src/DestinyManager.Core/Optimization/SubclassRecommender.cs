using DestinyManager.Core.Builds;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Profile;

namespace DestinyManager.Core.Optimization;

/// <param name="StatPriority">Armor stats the matching popular builds prioritise, most important first (may be empty).</param>
public sealed record SubclassRecommendation(BuildItem Subclass, List<uint> Mods, List<string> Explanation, List<uint> StatPriority);

/// <summary>
/// Picks a subclass setup (super, abilities, aspects, fragments) from what this season's popular builds use.
/// Builds that wear the same exotic armor count more, since that's the strongest sign of what pairs well.
/// Fragments are limited to the slots the chosen aspects actually provide.
/// </summary>
public static class SubclassRecommender
{
    const int SameExoticWeight = 3;
    static readonly string[] Singles = ["Super", "Class ability", "Movement", "Melee", "Grenade"];

    /// <param name="metaBuilds">Popular builds for this character's class and the chosen mode.</param>
    public static SubclassRecommendation? Recommend(ProfileSnapshot profile, Manifest.Manifest manifest, CharacterInfo character,
        OwnedItem? exoticArmor, IReadOnlyList<BuildPlan> metaBuilds)
    {
        int Weight(BuildPlan b) => exoticArmor is not null && b.Armor.Any(a => a.Name.Equals(exoticArmor.Name, StringComparison.OrdinalIgnoreCase))
            ? SameExoticWeight : 1;

        var usable = metaBuilds
            .Where(b => b.Subclass is { SocketOverrides.Count: > 0 } s && profile.Items.Any(i => i.Hash == s.Hash && i.CharacterId == character.Id))
            .ToList();
        if (usable.Count == 0) return null;

        // 1. Subclass: most (weighted) popular among the ones this character has.
        var subclassHash = usable.GroupBy(b => b.Subclass!.Hash)
            .OrderByDescending(g => g.Sum(Weight)).ThenByDescending(g => g.Count())
            .First().Key;
        var group = usable.Where(b => b.Subclass!.Hash == subclassHash).ToList();
        var subclassDef = manifest.Item(subclassHash)!;
        var owned = profile.Items.First(i => i.Hash == subclassHash && i.CharacterId == character.Id);

        // 2. Which socket index holds which kind of choice, and what each socket accepts.
        var entries = subclassDef.Sockets?.SocketEntries ?? [];
        var sockets = new List<(int index, string group, HashSet<uint> options, uint empty)>();
        for (var i = 0; i < entries.Count; i++)
        {
            var options = owned.ReusablePlugs.TryGetValue(i, out var live) && live.Count > 0
                ? live
                : manifest.PlugSetItems(entries[i].ReusablePlugSetHash);
            var kind = options.Select(o => GroupOf(manifest.Item(o))).FirstOrDefault(g => g is not null);
            if (kind is not null) sockets.Add((i, kind, options.ToHashSet(), entries[i].SingleInitialItemHash));
        }

        // 3. Tally what the builds use, by kind (socket position doesn't matter).
        var tally = new Dictionary<uint, (int weight, int builds)>();
        foreach (var b in group)
        {
            foreach (var plug in b.Subclass!.SocketOverrides.Values.Distinct())
            {
                var t = tally.GetValueOrDefault(plug);
                tally[plug] = (t.weight + Weight(b), t.builds + 1);
            }
        }

        IEnumerable<uint> Ranked(string kind, HashSet<uint> allowed) => tally
            .Where(kv => allowed.Contains(kv.Key) && GroupOf(manifest.Item(kv.Key)) == kind && !IsEmptyPlug(manifest.Item(kv.Key)))
            .OrderByDescending(kv => kv.Value.weight).ThenByDescending(kv => kv.Value.builds)
            .Select(kv => kv.Key);

        var overrides = new Dictionary<int, uint>();
        var explanation = new List<string>();
        var sameExotic = exoticArmor is null ? 0 : group.Count(b => Weight(b) > 1);
        explanation.Add($"Subclass: {subclassDef.Name}, used by {group.Count} of this season's {metaBuilds.Count} popular {character.ClassName} builds" +
                        (sameExotic > 0 ? $" ({sameExotic} of them with {exoticArmor!.Name}, which you're wearing)." : "."));

        // Super, class ability, movement, melee, grenade: the most-used one each.
        var abilityNames = new List<string>();
        foreach (var kind in Singles)
        {
            var socket = sockets.FirstOrDefault(s => s.group == kind);
            if (socket.options is null) continue;
            var pick = Ranked(kind, socket.options).Cast<uint?>().FirstOrDefault();
            if (pick is null) continue;
            overrides[socket.index] = pick.Value;
            abilityNames.Add(manifest.ItemName(pick.Value));
        }
        if (abilityNames.Count > 0) explanation.Add("Super and abilities: " + string.Join(", ", abilityNames) + " (the most-used choice for each).");

        // Aspects: the most-used ones, one per aspect slot.
        var aspectSockets = sockets.Where(s => s.group == "Aspect").ToList();
        var aspects = aspectSockets.Count == 0 ? []
            : Ranked("Aspect", aspectSockets.SelectMany(s => s.options).ToHashSet()).Take(aspectSockets.Count).ToList();
        for (var i = 0; i < aspects.Count; i++) overrides[aspectSockets[i].index] = aspects[i];
        if (aspects.Count > 0)
            explanation.Add("Aspects: " + string.Join(", ", aspects.Select(a => $"{manifest.ItemName(a)} ({tally[a].builds} of {group.Count} builds)")) + ".");

        // Fragments: as many as the chosen aspects give slots for.
        var fragmentSockets = sockets.Where(s => s.group == "Fragment").ToList();
        var capacity = aspects.Sum(a => manifest.Item(a)?.Plug?.EnergyCapacity?.CapacityValue ?? 0);
        if (capacity == 0) // no capacity in the game data: use what the builds typically run
            capacity = (int)Math.Round(group.Select(b => b.Subclass!.SocketOverrides.Values.Count(p => GroupOf(manifest.Item(p)) == "Fragment" && !IsEmptyPlug(manifest.Item(p)))).DefaultIfEmpty(0).Average());
        capacity = Math.Min(capacity, fragmentSockets.Count);

        var fragments = capacity == 0 ? []
            : Ranked("Fragment", fragmentSockets.SelectMany(s => s.options).ToHashSet()).Take(capacity).ToList();
        for (var i = 0; i < fragmentSockets.Count; i++)
        {
            if (i < fragments.Count) overrides[fragmentSockets[i].index] = fragments[i];
            else if (fragmentSockets[i].empty != 0 && owned.PlugAt(fragmentSockets[i].index) is var current && current != 0
                     && !IsEmptyPlug(manifest.Item(current)) && !fragments.Contains(current))
                overrides[fragmentSockets[i].index] = fragmentSockets[i].empty; // clear a fragment that no longer has a slot
        }
        if (fragments.Count > 0)
            explanation.Add($"Fragments ({capacity} slots from your aspects): " +
                            string.Join(", ", fragments.Select(f => $"{manifest.ItemName(f)} ({tally[f].builds})")) + ".");

        // Armor mods: from the build that matches best (same subclass, same exotic first).
        var modDonor = group.OrderByDescending(Weight).ThenByDescending(b => b.ArmorMods.Count).First();
        if (modDonor.ArmorMods.Count > 0) explanation.Add($"Armor mods: copied from the popular build \"{modDonor.Name}\".");

        // Stat focus: combine the stat priorities those builds set (higher rank = more points).
        var statScore = new Dictionary<uint, double>();
        foreach (var b in group)
            for (var rank = 0; rank < b.StatPriority.Count; rank++)
                statScore[b.StatPriority[rank]] = statScore.GetValueOrDefault(b.StatPriority[rank]) + Math.Max(1, 6 - rank) * Weight(b);
        var statPriority = statScore.Where(kv => ArmorStats.All.Contains(kv.Key))
            .OrderByDescending(kv => kv.Value).Select(kv => kv.Key).ToList();

        explanation.Add("If you haven't unlocked one of these yet, that step will fail and the app tells you; everything else still gets set up.");
        return new SubclassRecommendation(new BuildItem { Hash = subclassHash, Def = subclassDef, SocketOverrides = overrides, InstanceId = owned.InstanceId },
            modDonor.ArmorMods.ToList(), explanation, statPriority);
    }

    public static string? GroupOf(ItemDef? plug)
    {
        var cat = plug?.Plug?.PlugCategoryIdentifier ?? "";
        if (cat.Contains("aspects", StringComparison.OrdinalIgnoreCase)) return "Aspect";
        if (cat.Contains("fragments", StringComparison.OrdinalIgnoreCase)) return "Fragment";
        if (cat.Contains("supers", StringComparison.OrdinalIgnoreCase)) return "Super";
        if (cat.Contains("class_abilities", StringComparison.OrdinalIgnoreCase)) return "Class ability";
        if (cat.Contains("movement", StringComparison.OrdinalIgnoreCase)) return "Movement";
        if (cat.Contains("melee", StringComparison.OrdinalIgnoreCase)) return "Melee";
        if (cat.Contains("grenades", StringComparison.OrdinalIgnoreCase)) return "Grenade";
        return null;
    }

    static bool IsEmptyPlug(ItemDef? plug) => plug?.Name.StartsWith("Empty", StringComparison.OrdinalIgnoreCase) == true;
}
