using DestinyManager.Core.Builds;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Profile;
using DestinyManager.Core.Wishlists;

namespace DestinyManager.Core.Optimization;

/// <summary>
/// Builds a "best of my gear" loadout when no popular build fits well: for each slot, the owned item
/// that's most used in this season's popular builds, then the best roll, then the best stats.
/// Power is ignored on purpose: low-level meta gear is picked and then listed for infusion.
/// </summary>
public static class BestGearPlanner
{
    /// <param name="metaUsage">Item name to how many popular builds (for this mode) use it.</param>
    /// <param name="metaBuilds">This season's popular builds for the character's class and mode (for the subclass setup).</param>
    public static BuildPlan Build(ProfileSnapshot profile, Manifest.Manifest manifest, WishlistService wishlist,
        CharacterInfo character, IReadOnlyDictionary<string, int> metaUsage, string name, string sourceUrl,
        IReadOnlyList<BuildPlan>? metaBuilds = null)
    {
        int Uses(OwnedItem i) => metaUsage.TryGetValue(i.Name, out var n) ? n : 0;

        // Gear equipped on another character can't be moved, so leave it out.
        bool Available(OwnedItem i) => !(i.Equipped && i.CharacterId != character.Id);

        // ---- What's equipped now, and power level ----
        // Keep what the character is wearing unless something is clearly better, and only pick
        // lower-level gear when there's something to infuse into it to bring it back up.
        var equipped = profile.Items.Where(i => i.CharacterId == character.Id && i.Equipped && (i.Def.IsWeapon || i.Def.IsArmor))
            .GroupBy(i => i.BucketHash).ToDictionary(g => g.Key, g => g.First());
        bool IsEquipped(OwnedItem i) => equipped.TryGetValue(i.BucketHash, out var e) && e.InstanceId == i.InstanceId;
        int SlotPower(OwnedItem i) => equipped.TryGetValue(i.BucketHash, out var e) ? e.Power : character.Light;
        int PowerGap(OwnedItem i) => Math.Max(0, SlotPower(i) - i.Power);
        bool CanInfuseUp(OwnedItem i) => PowerGap(i) == 0 || profile.Items.Any(f =>
            f.InstanceId != i.InstanceId && !f.Equipped && !f.Locked && f.BucketHash == i.BucketHash && f.Power >= SlotPower(i)
            && (!i.Def.IsArmor || f.Def.ClassType == i.Def.ClassType));

        // Weapons, in "score" units (a god roll is worth 3): low-level gear has to be clearly better.
        double WeaponPowerPenalty(OwnedItem w) => PowerGap(w) == 0 ? 0 : CanInfuseUp(w) ? 1.0 : 5 + PowerGap(w) * 0.05;
        const double KeepEquippedWeapon = 0.75;

        double WeaponScore(OwnedItem w)
        {
            var r = wishlist.Rate(w, manifest);
            var roll = r.Grade switch
            {
                RollGrade.GodRoll => 3,
                RollGrade.Partial => 1 + r.Score,
                RollGrade.NotListed => 0.8,
                RollGrade.NoMatch => 0.3,
                _ => 0,
            };
            return Uses(w) * 2 + roll + (w.Def.IsExotic ? 0.5 : 0) + (IsEquipped(w) ? KeepEquippedWeapon : 0) - WeaponPowerPenalty(w);
        }

        // Armor, in stat points: switching needs a real stat gain; low-level armor needs a bigger one (and fuel).
        double ArmorAdjust(OwnedItem a) =>
            (IsEquipped(a) ? 5 : 0) - (PowerGap(a) == 0 ? 0 : CanInfuseUp(a) ? 8 : 50 + PowerGap(a) * 0.5);

        // Weapons: best per slot, but only one exotic.
        var weapons = new Dictionary<uint, OwnedItem>();
        var exoticTaken = false;
        var candidates = Buckets.Weapons
            .SelectMany(b => profile.Items.Where(i => i.Def.IsWeapon && i.BucketHash == b && Available(i)))
            .Select(w => (w, score: WeaponScore(w)))
            .OrderByDescending(x => x.score)
            .ThenByDescending(x => x.w.Power);
        foreach (var (w, _) in candidates)
        {
            if (weapons.ContainsKey(w.BucketHash)) continue;
            if (w.Def.IsExotic && exoticTaken) continue;
            weapons[w.BucketHash] = w;
            exoticTaken |= w.Def.IsExotic;
        }

        // Armor: the class's most-used exotic you own (else your best-stat exotic), best stats elsewhere.
        var classArmor = profile.Items.Where(i => i.Def.IsArmor && (i.Def.ClassType == character.ClassType || i.Def.ClassType == 3) && Available(i)).ToList();
        // Exotic: popularity matters most (each popular build using it ≈ 15 stat points), then stats,
        // with the same keep-equipped / low-level rules as other armor.
        var exotic = classArmor.Where(i => i.Def.IsExotic)
            .OrderByDescending(i => Uses(i) * 15 + i.BaseStatTotal + ArmorAdjust(i)).ThenByDescending(i => i.Power)
            .FirstOrDefault();
        // Subclass, abilities, aspects, fragments and mods: what this season's popular builds use
        // (weighted toward builds wearing the same exotic), else keep the current setup.
        var subclass = SubclassRecommender.Recommend(profile, manifest, character, exotic, metaBuilds ?? []);
        var currentSubclass = profile.Items.FirstOrDefault(i => i.Def.IsSubclass && i.CharacterId == character.Id && i.Equipped);
        var subclassPlugs = subclass is not null
            ? MergedPlugs(subclass.Subclass, profile.Items.First(i => i.InstanceId == subclass.Subclass.InstanceId))
            : currentSubclass?.Plugs ?? [];

        // Legendary armor: chosen together, so stats come out best after the fragments/aspects change them.
        var statChanges = ArmorStatPlanner.SubclassStatChanges(subclassPlugs, manifest);
        var weights = ArmorStatPlanner.WeightsFrom(subclass?.StatPriority ?? []);
        var armorCandidates = Buckets.Armor.Where(b => exotic?.BucketHash != b)
            .ToDictionary(b => b, b => classArmor.Where(i => !i.Def.IsExotic && i.BucketHash == b).ToList());
        IEnumerable<OwnedItem> fixedPieces = exotic is null ? [] : [exotic];

        // First: the best set ignoring fragments. Then: make up what the fragments take away, up to that level.
        var noChanges = ArmorStats.All.ToDictionary(s => s, _ => 0);
        var withoutFragments = ArmorStatPlanner.ChooseSet(armorCandidates, fixedPieces, weights, noChanges, itemAdjust: ArmorAdjust);
        var levelsWithout = ArmorStatPlanner.Totals(fixedPieces.Concat(withoutFragments.Values), noChanges);
        var recoverTo = ArmorStats.All.Where(s => statChanges[s] < 0).ToDictionary(s => s, s => levelsWithout[s]);
        var chosenSet = ArmorStatPlanner.ChooseSet(armorCandidates, fixedPieces, weights, statChanges, recoverTo, ArmorAdjust);

        var armor = new List<OwnedItem>();
        if (exotic is not null) armor.Add(exotic);
        armor.AddRange(chosenSet.Values);
        var swappedForFragments = chosenSet
            .Where(kv => withoutFragments.TryGetValue(kv.Key, out var plain) && plain.InstanceId != kv.Value.InstanceId)
            .Select(kv => $"{kv.Value.Name} instead of {withoutFragments[kv.Key].Name}")
            .ToList();

        var items = weapons.Values.Concat(armor).Select(i => new BuildImporter.CustomItem(i.InstanceId, i.Hash)).ToList();
        var explanation = new List<string>();
        if (subclass is not null)
        {
            items.Insert(0, new BuildImporter.CustomItem(subclass.Subclass.InstanceId!, subclass.Subclass.Hash, subclass.Subclass.SocketOverrides));
        }
        else
        {
            if (currentSubclass is not null) items.Insert(0, new BuildImporter.CustomItem(currentSubclass.InstanceId, currentSubclass.Hash));
            explanation.Add("Subclass: your current setup is kept, because none of this season's popular builds for this mode use a subclass this character has unlocked.");
        }

        // Why each piece was picked, in plain words.
        string WeaponReason(OwnedItem w)
        {
            var uses = Uses(w);
            var why = IsEquipped(w) ? "already equipped; nothing you own is clearly better"
                : uses > 0 ? $"in {uses} popular build{(uses == 1 ? "" : "s")}"
                : wishlist.Rate(w, manifest).Grade == RollGrade.GodRoll ? "god roll" : "your best roll";
            return $"{w.Name} ({why}{LowLevelNote(w)})";
        }
        string LowLevelNote(OwnedItem i) => PowerGap(i) > 0 ? $"; it's power {i.Power}, so infuse it up to {SlotPower(i)} (see the Infuse tab)" : "";

        explanation.Insert(0, "Weapons: " + string.Join(", ", weapons.Values.Select(WeaponReason)) + ".");
        var keptArmor = armor.Where(IsEquipped).Select(a => a.Name).ToList();
        var lowArmor = armor.Where(a => PowerGap(a) > 0).Select(a => $"{a.Name} (power {a.Power})").ToList();
        if (keptArmor.Count > 0 || lowArmor.Count > 0)
            explanation.Add((keptArmor.Count > 0 ? $"Kept what you're already wearing where nothing was clearly better: {string.Join(", ", keptArmor)}. " : "") +
                            (lowArmor.Count > 0 ? $"Lower-level picks worth levelling up (see the Infuse tab): {string.Join(", ", lowArmor)}." : ""));
        if (exotic is not null)
            explanation.Insert(1, Uses(exotic) > 0
                ? $"Exotic armor: {exotic.Name}, the most-used {character.ClassName} exotic you own (in {Uses(exotic)} popular build{(Uses(exotic) == 1 ? "" : "s")})."
                : $"Exotic armor: {exotic.Name}, your best-stat exotic (none of the exotics you own are in popular builds right now).");
        explanation.Insert(exotic is null ? 1 : 2, ArmorReason(armor, subclassPlugs, statChanges, subclass?.StatPriority ?? [], swappedForFragments, manifest));

        var json = BuildImporter.ToDimJson(name, character.ClassType, items, subclass?.Mods ?? []);
        var plan = BuildImporter.Parse(json, manifest, sourceUrl);
        plan.Explanation.AddRange(explanation);
        if (subclass is not null) plan.Explanation.AddRange(subclass.Explanation);
        return plan;
    }

    /// <summary>The subclass's plugs after the recommended changes (unchanged sockets keep what's there now).</summary>
    static List<uint> MergedPlugs(BuildItem wanted, OwnedItem owned)
    {
        var plugs = owned.Plugs.ToList();
        foreach (var (index, plug) in wanted.SocketOverrides)
        {
            while (plugs.Count <= index) plugs.Add(0);
            plugs[index] = plug;
        }
        return plugs;
    }

    static string ArmorReason(List<OwnedItem> armor, List<uint> subclassPlugs, Dictionary<uint, int> statChanges,
        IReadOnlyList<uint> priority, List<string> swapped, Manifest.Manifest manifest)
    {
        var changes = ArmorStatPlanner.DescribeChanges(subclassPlugs, manifest);
        var totals = ArmorStatPlanner.Totals(armor, statChanges);
        var focus = priority.Count > 0
            ? $" Popular builds for this setup focus on {string.Join(", then ", priority.Take(3).Select(manifest.StatName))}."
            : "";
        var lowered = ArmorStats.All.Where(s => statChanges[s] < 0).Select(manifest.StatName).ToList();
        var compensation = lowered.Count == 0 ? ""
            : swapped.Count > 0
                ? $" To make up for the lower {string.Join(" and ", lowered)}, it picked {string.Join(" and ", swapped)}."
                : $" Your subclass lowers {string.Join(" and ", lowered)}, but none of your other armor makes up for it without losing more elsewhere.";
        return "Other armor: picked as a set for the best stats after your subclass changes them" +
               (changes.Count > 0 ? $" ({string.Join("; ", changes)})" : "") + "." +
               compensation + focus +
               $" Your stats with this armor (before mods): {string.Join(" · ", ArmorStats.All.Select(s => $"{manifest.StatName(s)} {totals[s]}"))}.";
    }
}
