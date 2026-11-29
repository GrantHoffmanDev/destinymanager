using DestinyManager.Core.Builds;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Profile;
using DestinyManager.Core.Wishlists;

namespace DestinyManager.Core.Optimization;

/// <summary>
/// Works out how to reach a goal loadout from what the player owns: which copies to use,
/// what to move/equip/socket, what's missing (and where to get it), and what to dismantle or infuse.
/// Pure logic; nothing here calls the Bungie API.
/// </summary>
public sealed class Optimizer(Manifest.Manifest manifest, WishlistService wishlist)
{
    const double DismantleStatRatio = 0.8;
    const string ArtificeCategory = "enhancements.artifice";
    const string GeneralCategory = "enhancements.v2_general";

    BuildPlan? _build;

    /// <summary>Lock the gear the build uses (on by default; the user can turn it off on the Inventory tab).</summary>
    public bool LockChosen { get; init; } = true;

    /// <param name="metaReasons">Weapon name → why it's considered meta; those are always kept.</param>
    public OptimizationResult Optimize(ProfileSnapshot profile, BuildPlan? build, string? preferredCharacterId,
        IReadOnlyDictionary<string, string>? metaReasons = null)
    {
        _build = build;
        var character = PickCharacter(profile, build, preferredCharacterId, out var characterNote);
        var result = new OptimizationResult { Character = character };
        if (!profile.InventoryShared)
        {
            result.Notes.Add("Bungie only shared your equipped gear, not your vault or character inventories. " +
                "On bungie.net/en/Application, open Destiny Manager, tick \"Read your Destiny 2 information\" and " +
                "\"Move or equip Destiny gear\", save, then Sign out and sign back in here.");
        }
        if (characterNote is not null) result.Notes.Add(characterNote);
        if (character is null) return result;

        var weights = StatWeights(build);
        var chosen = new List<OwnedItem>();
        OwnedItem? subclass = null;

        if (build is not null)
        {
            subclass = PlanSubclass(profile, build, character, result);
            if (subclass is not null) chosen.Add(subclass);

            foreach (var bi in build.Weapons)
            {
                var pick = PickWeapon(profile, bi, chosen, result);
                if (pick is not null) chosen.Add(pick);
            }

            foreach (var bi in build.Armor.OrderByDescending(a => a.Def!.IsExotic))
            {
                var pick = PickArmor(profile, bi, character, chosen, weights, result);
                if (pick is not null) chosen.Add(pick);
            }

            var unknown = build.Items.Count(i => i.Def is null);
            if (unknown > 0)
                result.Notes.Add($"{unknown} item(s) in this build aren't in the current game data (they may have been removed from the game).");

            PlanMoves(profile, character, chosen, result);
            if (subclass is not null) PlanSubclassSockets(build.Subclass!, subclass, character, result);
            PlanMods(build, chosen.Where(i => i.Def.IsArmor).ToList(), character, result);

            foreach (var item in chosen.Where(i => LockChosen && !i.Def.IsSubclass && !i.Locked))
            {
                result.Actions.Add(new PlannedAction
                {
                    Kind = ActionKind.Lock,
                    Item = item,
                    // Items left equipped on another character stay there; lock them in place.
                    CharacterId = item.Equipped && item.CharacterId is not null ? item.CharacterId : character.Id,
                    Description = $"Lock {item.Name} so it can't be dismantled by accident",
                });
            }
        }

        var keepIds = chosen.Select(i => i.InstanceId).ToHashSet();
        result.Rolls.AddRange(RollReviewer.Review(profile, manifest, wishlist, keepIds, metaReasons));
        PlanDismantle(profile, character, keepIds, weights, result);
        PlanInfusions(profile, character, chosen, keepIds, result);
        return result;
    }

    // ---------------------------------------------------------------- character

    static CharacterInfo? PickCharacter(ProfileSnapshot profile, BuildPlan? build, string? preferredId, out string? note)
    {
        note = null;
        var preferred = profile.Character(preferredId) ?? profile.Characters.FirstOrDefault();
        if (build is null || build.ClassType == 3 || preferred?.ClassType == build.ClassType) return preferred;

        var match = profile.Characters.FirstOrDefault(c => c.ClassType == build.ClassType);
        if (match is null)
        {
            note = $"This build is for a {ClassNames.Of(build.ClassType)} and you don't have one. Showing dismantle/infuse info only.";
            return preferred;
        }
        note = $"This build is for a {ClassNames.Of(build.ClassType)}, so the plan targets your {match.ClassName}.";
        return match;
    }

    Dictionary<uint, double> StatWeights(BuildPlan? build)
    {
        var weights = ArmorStats.All.ToDictionary(s => s, _ => 1.0);
        if (build is null) return weights;
        var rank = 0;
        foreach (var stat in build.StatPriority.Where(weights.ContainsKey))
            weights[stat] = Math.Max(1, 6 - rank++);

        // Stats the build's fragments/aspects lower are worth more when picking armor, to make up for it.
        return build.Subclass is { } sc
            ? ArmorStatPlanner.BoostLowered(weights, ArmorStatPlanner.SubclassStatChanges(sc.SocketOverrides.Values, manifest))
            : weights;
    }

    static double ArmorScore(OwnedItem item, Dictionary<uint, double> weights) =>
        ArmorStats.All.Sum(s => item.BaseStats.GetValueOrDefault(s) * weights[s]);

    // ---------------------------------------------------------------- mod sockets

    /// <summary>The armor slot a mod category belongs to, or null for general / artifice mods.</summary>
    static uint? ModBucket(string category) => category.ToLowerInvariant() switch
    {
        var c when c.EndsWith("v2_head") => Buckets.Helmet,
        var c when c.EndsWith("v2_arms") => Buckets.Gauntlets,
        var c when c.EndsWith("v2_chest") => Buckets.Chest,
        var c when c.EndsWith("v2_legs") => Buckets.Legs,
        var c when c.EndsWith("v2_class_item") => Buckets.ClassItem,
        _ => null,
    };

    /// <summary>Mod sockets on an armor piece: socket index plus the plug categories each accepts.</summary>
    List<(int index, IReadOnlySet<string> cats)> ModSockets(OwnedItem piece) =>
        (piece.Def.Sockets?.SocketEntries ?? [])
            .Select((entry, index) => (index, cats: manifest.SocketCategories(entry.SocketTypeHash)))
            .Where(s => s.cats.Any(c => c.StartsWith("enhancements.", StringComparison.OrdinalIgnoreCase)))
            .ToList();

    /// <summary>How many of the build's mods meant for this slot (plus general/artifice) the piece has sockets for.</summary>
    int ModFit(OwnedItem piece)
    {
        if (_build is null || _build.ArmorMods.Count == 0) return 0;
        var sockets = ModSockets(piece);
        var used = new bool[sockets.Count];
        var wanted = _build.ArmorMods
            .Select(h => manifest.Item(h)?.Plug?.PlugCategoryIdentifier)
            .OfType<string>()
            .Where(c => ModBucket(c) is null || ModBucket(c) == piece.BucketHash)
            .OrderBy(c => ModBucket(c) is null); // slot mods first so general ones don't take their sockets

        var fit = 0;
        foreach (var cat in wanted)
        {
            var idx = sockets.FindIndex(s => !used[sockets.IndexOf(s)] && s.cats.Contains(cat));
            if (idx < 0) continue;
            used[idx] = true;
            fit++;
        }
        return fit;
    }

    // ---------------------------------------------------------------- picks

    OwnedItem? PlanSubclass(ProfileSnapshot profile, BuildPlan build, CharacterInfo character, OptimizationResult result)
    {
        var sc = build.Subclass;
        if (sc is null) return null;

        var inst = profile.Items.FirstOrDefault(i => i.Hash == sc.Hash && i.CharacterId == character.Id);
        result.Slots.Add(new SlotResult("Subclass", sc.Name, inst, inst is null ? "Not on this character" : inst.Equipped ? "Equipped" : "Will equip",
            sc.Def?.IconUrl, inst is not null));
        if (inst is null)
            result.Farm.Add(new FarmEntry(sc.Name, "Subclass not unlocked on this character", "Unlock it through its campaign / quest line.", sc.Def?.IconUrl, null));
        return inst;
    }

    OwnedItem? PickWeapon(ProfileSnapshot profile, BuildItem bi, List<OwnedItem> taken, OptimizationResult result)
    {
        var def = bi.Def!;
        var candidates = profile.Items
            .Where(i => i.Def.IsWeapon && (i.Hash == bi.Hash || i.Name.Equals(def.Name, StringComparison.OrdinalIgnoreCase)))
            .Where(i => taken.All(t => t.InstanceId != i.InstanceId))
            .Select(i => (item: i, rating: wishlist.Rate(i, manifest)))
            .OrderByDescending(x => x.item.InstanceId == bi.InstanceId) // the exact copy a custom loadout picked
            .ThenByDescending(x => x.rating.SortValue)
            .ThenByDescending(x => x.item.Power)
            .ToList();

        var slot = manifest.BucketName(def.BucketHash);
        if (candidates.Count == 0)
        {
            result.Slots.Add(new SlotResult(slot, def.Name, null, "Not owned", def.IconUrl, false));
            result.Farm.Add(Farm(def, "You don't own this weapon yet"));
            return null;
        }

        var (pick, rating) = candidates[0];
        result.Slots.Add(new SlotResult(slot, def.Name, pick, $"{rating.Label} · {profile.LocationName(pick)}", def.IconUrl, true));
        if (rating.Grade is RollGrade.Partial or RollGrade.NoMatch or RollGrade.Trash)
            result.Farm.Add(Farm(def, $"Your best copy is {rating.Label.ToLowerInvariant()}. {rating.Summary}"));
        return pick;
    }

    OwnedItem? PickArmor(ProfileSnapshot profile, BuildItem bi, CharacterInfo character, List<OwnedItem> taken,
        Dictionary<uint, double> weights, OptimizationResult result)
    {
        var def = bi.Def!;
        var slot = manifest.BucketName(def.BucketHash);
        var owned = profile.Items
            .Where(i => i.Def.IsArmor && i.BucketHash == def.BucketHash && (i.Def.ClassType == character.ClassType || i.Def.ClassType == 3))
            .Where(i => taken.All(t => t.InstanceId != i.InstanceId))
            .ToList();

        if (def.IsExotic)
        {
            var copies = owned.Where(i => i.Hash == bi.Hash || i.Name.Equals(def.Name, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(i => i.InstanceId == bi.InstanceId)
                .ThenByDescending(ModFit).ThenByDescending(i => ArmorScore(i, weights)).ThenByDescending(i => i.Power).ToList();
            if (copies.Count == 0)
            {
                result.Slots.Add(new SlotResult(slot, def.Name, null, "Exotic not owned", def.IconUrl, false));
                result.Farm.Add(Farm(def, "You don't own this exotic yet"));
                return null;
            }
            var best = copies[0];
            result.Slots.Add(new SlotResult(slot, def.Name, best, $"Stats {best.BaseStatTotal} · {profile.LocationName(best)}", def.IconUrl, true));
            return best;
        }

        // Legendary armor: any piece for the slot works. Prefer the build's armor set (set bonus),
        // then pieces with sockets for the build's mods, then stats and energy.
        var legendary = owned.Where(i => !i.Def.IsExotic).ToList();
        var setHash = def.SetHash;
        var pick = legendary
            .OrderByDescending(i => i.InstanceId == bi.InstanceId) // the exact copy a custom loadout picked
            .ThenByDescending(i => setHash is not null && i.Def.SetHash == setHash)
            .ThenByDescending(i => i.Hash == bi.Hash)
            .ThenByDescending(ModFit)
            .ThenByDescending(i => ArmorScore(i, weights))
            .ThenByDescending(i => i.Power)                                         // when equal, prefer higher level...
            .ThenByDescending(i => i.Equipped && i.CharacterId == character.Id)     // ...then what's already worn
            .ThenByDescending(i => i.EnergyCapacity)
            .FirstOrDefault();

        if (pick is null)
        {
            result.Slots.Add(new SlotResult(slot, def.Name, null, "No armor for this slot", def.IconUrl, false));
            result.Farm.Add(Farm(def, "You have no legendary armor for this slot"));
            return null;
        }

        var sameItem = pick.Hash == bi.Hash || pick.Name.Equals(def.Name, StringComparison.OrdinalIgnoreCase);
        var inSet = sameItem || (setHash is not null && pick.Def.SetHash == setHash);
        var status = $"Stats {pick.BaseStatTotal} · {profile.LocationName(pick)}" + (inSet ? "" : " · stand-in");
        result.Slots.Add(new SlotResult(slot, def.Name, pick, status, pick.Def.IconUrl, true));
        if (!inSet) result.Farm.Add(Farm(def, $"Using {pick.Name} as a stand-in until you get this piece"));
        return pick;
    }

    FarmEntry Farm(ItemDef def, string reason)
    {
        var where = new List<string>();
        if (manifest.SourceFor(def) is { } source) where.Add(source);
        var vendors = manifest.VendorsFor(def);
        if (vendors.Count > 0) where.Add("Sold or offered by: " + string.Join(", ", vendors));
        if (where.Count == 0) where.Add("No source listed in the game data. It may be a world drop, a seasonal reward, or no longer obtainable.");
        // light.gg covers weapons and armor (D2Foundry's /w/ pages 404 for many current weapons).
        var link = $"https://www.light.gg/db/items/{def.Hash}/";
        return new FarmEntry(def.Name, reason, string.Join("\n", where), def.IconUrl, link);
    }

    // ---------------------------------------------------------------- actions

    void PlanMoves(ProfileSnapshot profile, CharacterInfo character, List<OwnedItem> chosen, OptimizationResult result)
    {
        var toEquip = new List<OwnedItem>();
        foreach (var item in chosen)
        {
            if (item.CharacterId == character.Id)
            {
                if (!item.Equipped) toEquip.Add(item);
                continue;
            }

            if (item.Def.IsSubclass) continue;

            if (item.CharacterId is not null)
            {
                if (item.Equipped)
                {
                    result.Notes.Add($"{item.Name} is equipped on your {profile.LocationName(item)}. Equip something else there first, then re-run Optimize.");
                    continue;
                }
                result.Actions.Add(new PlannedAction
                {
                    Kind = ActionKind.TransferToVault,
                    Item = item,
                    CharacterId = item.CharacterId,
                    Description = $"Move {item.Name} from {profile.LocationName(item)} to the vault",
                });
            }

            result.Actions.Add(new PlannedAction
            {
                Kind = ActionKind.TransferToCharacter,
                Item = item,
                CharacterId = character.Id,
                Description = $"Move {item.Name} from the vault to your {character.ClassName}",
            });
            toEquip.Add(item);
        }

        if (toEquip.Count > 0)
        {
            result.Actions.Add(new PlannedAction
            {
                Kind = ActionKind.Equip,
                CharacterId = character.Id,
                EquipItems = toEquip,
                Description = "Equip " + string.Join(", ", toEquip.Select(i => i.Name)),
            });
        }
    }

    /// <summary>
    /// Aspects and fragments are a set: the game refuses a fragment that's already in another slot.
    /// Keep the ones already equipped where they are and only put the missing ones into the other slots.
    /// </summary>
    Dictionary<int, uint> MatchAsSets(IReadOnlyDictionary<int, uint> overrides, OwnedItem subclass)
    {
        var final = new Dictionary<int, uint>(overrides);
        foreach (var group in new[] { "Aspect", "Fragment" })
        {
            var slots = overrides.Where(kv => SubclassGroup(manifest.Item(kv.Value)) == group).Select(kv => kv.Key).OrderBy(i => i).ToList();
            if (slots.Count == 0) continue;

            var stillNeeded = slots.Select(i => overrides[i]).ToList();
            var placed = new Dictionary<int, uint>();
            foreach (var slot in slots)
            {
                var current = subclass.PlugAt(slot);
                if (stillNeeded.Remove(current)) placed[slot] = current; // already equipped here: leave it
            }
            foreach (var slot in slots.Where(s => !placed.ContainsKey(s)))
            {
                placed[slot] = stillNeeded[0];
                stillNeeded.RemoveAt(0);
            }
            foreach (var (slot, plug) in placed) final[slot] = plug;
        }
        return final;
    }

    void PlanSubclassSockets(BuildItem wanted, OwnedItem subclass, CharacterInfo character, OptimizationResult result)
    {
        // Empty out slots first (e.g. a fragment losing its slot to a smaller aspect), then fill in index order.
        foreach (var (index, plugHash) in MatchAsSets(wanted.SocketOverrides, subclass)
                     .OrderBy(kv => manifest.Item(kv.Value)?.Name.StartsWith("Empty", StringComparison.OrdinalIgnoreCase) == true ? 0 : 1)
                     .ThenBy(kv => kv.Key))
        {
            var plug = manifest.Item(plugHash);
            var name = plug?.Name ?? plugHash.ToString();
            var group = SubclassGroup(plug);
            var unlocked = !subclass.ReusablePlugs.TryGetValue(index, out var options) || options.Count == 0
                || options.Contains(plugHash) || subclass.PlugAt(index) == plugHash;
            result.SubclassChoices.Add(new SubclassChoice(group, name, plug?.IconUrl, unlocked));

            if (subclass.PlugAt(index) == plugHash) continue;
            if (!unlocked)
            {
                result.Farm.Add(new FarmEntry(name, $"{group} not unlocked yet",
                    "Unlock it from the subclass's vendor or quest line (for Prismatic, the Prismatic Matrix in the Pale Heart).", plug?.IconUrl, null));
                continue;
            }

            result.Actions.Add(new PlannedAction
            {
                Kind = ActionKind.InsertPlug,
                Item = subclass,
                CharacterId = character.Id,
                SocketIndex = index,
                PlugHash = plugHash,
                Description = $"Subclass: set {group.ToLowerInvariant()} to {name}",
            });
        }
    }

    static string SubclassGroup(ItemDef? plug)
    {
        var cat = plug?.Plug?.PlugCategoryIdentifier ?? "";
        if (cat.Contains("aspects", StringComparison.OrdinalIgnoreCase)) return "Aspect";
        if (cat.Contains("fragments", StringComparison.OrdinalIgnoreCase)) return "Fragment";
        if (cat.Contains("supers", StringComparison.OrdinalIgnoreCase)) return "Super";
        if (cat.Contains("class_abilities", StringComparison.OrdinalIgnoreCase)) return "Class ability";
        if (cat.Contains("movement", StringComparison.OrdinalIgnoreCase)) return "Movement";
        if (cat.Contains("melee", StringComparison.OrdinalIgnoreCase)) return "Melee";
        if (cat.Contains("grenades", StringComparison.OrdinalIgnoreCase)) return "Grenade";
        return "Ability";
    }

    void PlanMods(BuildPlan build, List<OwnedItem> armor, CharacterInfo character, OptimizationResult result)
    {
        var mods = build.ArmorMods.Select(manifest.Item).OfType<ItemDef>()
            .Where(d => d.Plug?.PlugCategoryIdentifier is not null).ToList();
        if (mods.Count == 0) return;

        var sockets = armor.SelectMany(piece => ModSockets(piece).Select(s => (piece, s.index, s.cats))).ToList();

        // Assign each mod to a compatible socket: slot-specific mods first, then general, then artifice.
        // Within a piece, keep a mod where it already sits when possible.
        var assigned = new Dictionary<(string id, int index), ItemDef>();
        var unplaced = new List<ItemDef>();
        foreach (var def in mods.OrderBy(m => ModBucket(m.Plug!.PlugCategoryIdentifier!) is null ? 1 : 0))
        {
            var cat = def.Plug!.PlugCategoryIdentifier!;
            var open = sockets.Where(s => s.cats.Contains(cat) && !assigned.ContainsKey((s.piece.InstanceId, s.index))).ToList();
            var spot = open.FirstOrDefault(s => s.piece.PlugAt(s.index) == def.Hash);
            if (spot.piece is null) spot = open.FirstOrDefault();
            if (spot.piece is null)
            {
                unplaced.Add(def);
                continue;
            }
            assigned[(spot.piece.InstanceId, spot.index)] = def;
        }

        int Cost(uint h) => manifest.Item(h)?.EnergyCost ?? 0;

        foreach (var piece in armor)
        {
            var mine = assigned.Where(a => a.Key.id == piece.InstanceId).OrderBy(a => a.Key.index).ToList();
            if (mine.Count == 0) continue;

            // Energy: final total = mods we place + whatever stays in this piece's other mod sockets.
            var cap = piece.EnergyCapacity;
            var otherSockets = ModSockets(piece).Where(s => mine.All(m => m.Key.index != s.index));
            var keptCost = otherSockets.Sum(s => Cost(piece.PlugAt(s.index)));
            var dropped = new List<ItemDef>();
            if (cap > 0)
            {
                // Drop the most expensive new mods until it fits (mods already in place are kept).
                var total = keptCost + mine.Sum(m => m.Value.EnergyCost);
                foreach (var m in mine.Where(m => piece.PlugAt(m.Key.index) != m.Value.Hash).OrderByDescending(m => m.Value.EnergyCost).ToList())
                {
                    if (total <= cap) break;
                    total -= m.Value.EnergyCost;
                    dropped.Add(m.Value);
                    mine.Remove(m);
                    assigned.Remove(m.Key);
                }
                if (dropped.Count > 0)
                {
                    result.Notes.Add($"{piece.Name} has {cap} energy, not enough for every mod. Skipped: {string.Join(", ", dropped.Select(d => d.Name))}. " +
                        "Upgrading the armor raises its energy.");
                }
            }

            foreach (var m in mine)
                result.ModSummary.Add($"{manifest.BucketName(piece.BucketHash)} ({piece.Name}): {m.Value.Name} ({m.Value.EnergyCost} energy)");

            var changes = mine
                .Where(m => piece.PlugAt(m.Key.index) != m.Value.Hash)
                .Select(m => (index: m.Key.index, from: piece.PlugAt(m.Key.index), to: m.Value.Hash))
                .ToList();
            if (changes.Count == 0) continue;

            // If swapping one at a time would overflow energy part-way, empty the changed sockets first.
            var running = piece.EnergyUsed;
            var needsClear = false;
            foreach (var c in changes.OrderBy(c => Cost(c.to) - Cost(c.from)))
            {
                running += Cost(c.to) - Cost(c.from);
                if (cap > 0 && running > cap) needsClear = true;
            }

            if (needsClear)
            {
                foreach (var c in changes)
                {
                    var empty = piece.Def.Sockets!.SocketEntries[c.index].SingleInitialItemHash;
                    if (empty == 0 || c.from == empty || c.from == 0) continue;
                    result.Actions.Add(new PlannedAction
                    {
                        Kind = ActionKind.InsertPlug,
                        Item = piece,
                        CharacterId = character.Id,
                        SocketIndex = c.index,
                        PlugHash = empty,
                        Description = $"{piece.Name}: clear {manifest.ItemName(c.from)} to free energy",
                    });
                }
            }

            foreach (var c in changes.OrderBy(c => Cost(c.to) - Cost(c.from)))
            {
                result.Actions.Add(new PlannedAction
                {
                    Kind = ActionKind.InsertPlug,
                    Item = piece,
                    CharacterId = character.Id,
                    SocketIndex = c.index,
                    PlugHash = c.to,
                    Description = $"{piece.Name}: insert {manifest.ItemName(c.to)}",
                });
            }
        }

        ExplainUnplaced(build, armor, unplaced, result);
    }

    /// <summary>One readable note per reason instead of one per mod.</summary>
    void ExplainUnplaced(BuildPlan build, List<OwnedItem> armor, List<ItemDef> unplaced, OptimizationResult result)
    {
        static string Names(IEnumerable<ItemDef> mods) =>
            string.Join(", ", mods.GroupBy(m => m.Name).Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key));

        foreach (var group in unplaced.GroupBy(m => ModBucket(m.Plug!.PlugCategoryIdentifier!)).Where(g => g.Key is not null))
        {
            var bucket = group.Key!.Value;
            var slotName = manifest.BucketName(bucket);
            var piece = armor.FirstOrDefault(a => a.BucketHash == bucket);
            if (piece is null)
            {
                var wanted = build.Armor.FirstOrDefault(a => a.Def!.BucketHash == bucket)?.Name ?? slotName;
                result.Notes.Add($"{slotName} mods are waiting until you have {wanted}: {Names(group)}.");
            }
            else
            {
                result.Notes.Add($"{piece.Name} doesn't have enough {slotName.ToLowerInvariant()} mod sockets. Skipped: {Names(group)}. " +
                    "A piece with more mod sockets for this slot would fit them.");
            }
        }

        var artifice = unplaced.Where(m => m.Plug!.PlugCategoryIdentifier!.Equals(ArtificeCategory, StringComparison.OrdinalIgnoreCase)).ToList();
        if (artifice.Count > 0)
            result.Notes.Add($"These mods need artifice armor, and none of the chosen pieces have an artifice socket: {Names(artifice)}.");

        var general = unplaced.Where(m => m.Plug!.PlugCategoryIdentifier!.Equals(GeneralCategory, StringComparison.OrdinalIgnoreCase)).ToList();
        if (general.Count > 0)
            result.Notes.Add($"Not enough general mod sockets on the chosen armor (missing pieces count too). Skipped: {Names(general)}.");

        var other = unplaced.Where(m => ModBucket(m.Plug!.PlugCategoryIdentifier!) is null && !artifice.Contains(m) && !general.Contains(m)).ToList();
        if (other.Count > 0)
            result.Notes.Add($"No compatible socket for: {Names(other)}.");
    }

    // ---------------------------------------------------------------- dismantle & infuse

    void PlanDismantle(ProfileSnapshot profile, CharacterInfo character, HashSet<string> keepIds,
        Dictionary<uint, double> weights, OptimizationResult result)
    {
        var bag = profile.Items.Where(i => i.CharacterId == character.Id && !i.Equipped && (i.Def.IsWeapon || i.Def.IsArmor)
            && !keepIds.Contains(i.InstanceId)).ToList();

        foreach (var item in bag)
        {
            if (item.Locked) continue;

            if (item.Def.IsWeapon)
            {
                // Same verdicts as the Rolls tab, so the two never disagree.
                var review = result.Rolls.FirstOrDefault(r => r.Item.InstanceId == item.InstanceId);
                switch (review?.Verdict)
                {
                    case RollVerdict.Dismantle:
                        result.Dismantle.Add(new DismantleEntry(item, review.Advice, false));
                        break;
                    case RollVerdict.InfusionFuel:
                        result.Dismantle.Add(new DismantleEntry(item, "Bad roll; use it as infusion fuel instead of dismantling. " + review.Advice, false));
                        break;
                    case RollVerdict.Review:
                        result.Dismantle.Add(new DismantleEntry(item, review.Advice, true));
                        break;
                }
                continue;
            }

            // Armor
            if (item.Def.ClassType != 3 && item.Def.ClassType != character.ClassType)
            {
                result.Dismantle.Add(new DismantleEntry(item, $"{ClassNames.Of(item.Def.ClassType)} armor; move it to the vault or dismantle it", true));
                continue;
            }

            var peers = profile.Items.Where(o => o.Def.IsArmor && o.BucketHash == item.BucketHash && o.Def.ClassType == item.Def.ClassType
                && o.Def.IsExotic == item.Def.IsExotic && o.InstanceId != item.InstanceId).ToList();

            if (item.Def.IsExotic)
            {
                var better = peers.Where(o => o.Hash == item.Hash && ArmorScore(o, weights) > ArmorScore(item, weights)).OrderByDescending(o => ArmorScore(o, weights)).FirstOrDefault();
                if (better is not null)
                    result.Dismantle.Add(new DismantleEntry(item, $"Duplicate exotic; the copy in {profile.LocationName(better)} has better stats ({better.BaseStatTotal} vs {item.BaseStatTotal})", false));
                continue;
            }

            var bestTotal = peers.Select(o => o.BaseStatTotal).DefaultIfEmpty(0).Max();
            if (bestTotal > 0 && item.BaseStatTotal < bestTotal * DismantleStatRatio)
                result.Dismantle.Add(new DismantleEntry(item, $"Low stats: total {item.BaseStatTotal}, your best {manifest.BucketName(item.BucketHash).ToLowerInvariant()} has {bestTotal}", false));
        }
    }

    void PlanInfusions(ProfileSnapshot profile, CharacterInfo character, List<OwnedItem> chosen, HashSet<string> keepIds, OptimizationResult result)
    {
        var junkIds = result.Dismantle.Where(d => !d.ReviewOnly).Select(d => d.Item.InstanceId).ToHashSet();

        // Targets: build gear first, then keepers sitting in this character's inventory.
        var targets = chosen.Where(i => !i.Def.IsSubclass)
            .Concat(profile.Items.Where(i => i.CharacterId == character.Id && (i.Def.IsWeapon || i.Def.IsArmor)
                && !keepIds.Contains(i.InstanceId) && !junkIds.Contains(i.InstanceId) && (i.Locked || i.Equipped)))
            .Where(i => i.Power > 0)
            .DistinctBy(i => i.InstanceId)
            .ToList();

        // Fuel: unlocked, non-build gear in any character's inventory.
        var fuel = profile.Items.Where(i => i.CharacterId is not null && !i.Equipped && !i.Locked && i.Power > 0
            && (i.Def.IsWeapon || i.Def.IsArmor) && !keepIds.Contains(i.InstanceId)
            && targets.All(t => t.InstanceId != i.InstanceId)).ToList();

        var used = new HashSet<string>();
        foreach (var target in targets)
        {
            var best = fuel
                .Where(f => !used.Contains(f.InstanceId) && f.BucketHash == target.BucketHash && f.Power > target.Power
                    && (!target.Def.IsArmor || f.Def.ClassType == target.Def.ClassType))
                .OrderByDescending(f => junkIds.Contains(f.InstanceId))
                .ThenByDescending(f => f.Power)
                .FirstOrDefault();
            if (best is null) continue;

            used.Add(best.InstanceId);
            var where = best.CharacterId == character.Id ? "this character" : $"your {profile.LocationName(best)}";
            result.Infuse.Add(new InfuseEntry(target, best,
                $"Infuse {best.Name} ({best.Power}, on {where}) into {target.Name} ({target.Power}) → {target.Name} becomes {best.Power}"));
        }

        // Anything flagged for dismantling that's better used as fuel: say so.
        for (var i = 0; i < result.Dismantle.Count; i++)
        {
            var d = result.Dismantle[i];
            if (d.Reason.Contains("infusion fuel", StringComparison.OrdinalIgnoreCase)) continue;
            var inf = result.Infuse.FirstOrDefault(x => x.Fuel.InstanceId == d.Item.InstanceId);
            if (inf is not null)
                result.Dismantle[i] = d with { Reason = $"Use as infusion fuel for {inf.Target.Name} instead of dismantling. ({d.Reason})" };
        }
    }
}
