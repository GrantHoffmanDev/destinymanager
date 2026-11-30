using DestinyManager.Core.Profile;
using DestinyManager.Core.Wishlists;

namespace DestinyManager.Core.Optimization;

public enum RollVerdict
{
    GodRoll,
    Keep,
    InfusionFuel,
    Dismantle,
    Review,
}

public sealed record WeaponReview(OwnedItem Item, RollRating Rating, RollVerdict Verdict, string Advice, bool IsMeta = false)
{
    /// <summary>Worth protecting with a lock: god rolls, and the copy of a meta weapon we said to keep.</summary>
    public bool ShouldLock => Verdict == RollVerdict.GodRoll || (IsMeta && Verdict == RollVerdict.Keep);

    public string VerdictLabel => Verdict switch
    {
        RollVerdict.GodRoll => "★ God roll",
        RollVerdict.Keep => "Keep",
        RollVerdict.InfusionFuel => "↑ Infusion fuel",
        RollVerdict.Dismantle => "× Dismantle",
        _ => "Review",
    };

    public string Badge => Verdict switch
    {
        RollVerdict.GodRoll => "★",
        RollVerdict.InfusionFuel => "↑",
        RollVerdict.Dismantle => "×",
        _ => "",
    };
}

/// <summary>
/// Grades every owned weapon against the wishlist and decides what to do with it:
/// keep god rolls and best copies, use bad rolls as infusion fuel where they can level up a keeper,
/// otherwise dismantle.
/// </summary>
public static class RollReviewer
{
    /// <param name="metaReasons">Weapon name → why it's meta (e.g. "used in your saved build X"). Case-insensitive.</param>
    public static List<WeaponReview> Review(ProfileSnapshot profile, Manifest.Manifest manifest, WishlistService wishlist,
        IReadOnlySet<string> buildItemIds, IReadOnlyDictionary<string, string>? metaReasons = null)
    {
        metaReasons ??= new Dictionary<string, string>();
        var weapons = profile.Items.Where(i => i.Def.IsWeapon).ToList();
        var ratings = weapons.ToDictionary(w => w.InstanceId, w => wishlist.Rate(w, manifest));

        // Best copy of each weapon (by roll, then power).
        var bestCopy = weapons
            .GroupBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(w => ratings[w.InstanceId].SortValue).ThenByDescending(w => w.Power).First().InstanceId,
                StringComparer.OrdinalIgnoreCase);

        var reviews = new Dictionary<string, WeaponReview>();
        var bad = new List<(OwnedItem item, RollRating rating, string why)>();

        foreach (var w in weapons)
        {
            var r = ratings[w.InstanceId];
            var isBest = bestCopy[w.Name] == w.InstanceId;
            var missing = string.IsNullOrEmpty(r.MissingPerks) ? "" : $" Missing: {r.MissingPerks}.";

            if (buildItemIds.Contains(w.InstanceId))
            {
                reviews[w.InstanceId] = new WeaponReview(w, r, r.Grade == RollGrade.GodRoll ? RollVerdict.GodRoll : RollVerdict.Keep,
                    $"Used by your current build. {r.Summary}.{missing}", IsMeta: metaReasons.ContainsKey(w.Name));
                continue;
            }

            if (metaReasons.TryGetValue(w.Name, out var metaWhy))
            {
                if (isBest || r.Grade == RollGrade.GodRoll)
                {
                    reviews[w.InstanceId] = new WeaponReview(w, r, r.Grade == RollGrade.GodRoll ? RollVerdict.GodRoll : RollVerdict.Keep,
                        $"Meta weapon ({metaWhy}); keep it. {r.Summary}.{missing}", IsMeta: true);
                }
                else
                {
                    reviews[w.InstanceId] = new WeaponReview(w, r, RollVerdict.Review,
                        $"Meta weapon ({metaWhy}), but you have a better copy ({ratings[bestCopy[w.Name]].Label}). Keep it if you want a spare roll.{missing}", IsMeta: true);
                }
                continue;
            }

            switch (r.Grade)
            {
                case RollGrade.GodRoll:
                    reviews[w.InstanceId] = new WeaponReview(w, r, RollVerdict.GodRoll, $"{r.Summary}." + (isBest ? "" : " (You have more than one god roll copy.)"));
                    continue;
                case RollGrade.Partial when isBest:
                    reviews[w.InstanceId] = new WeaponReview(w, r, RollVerdict.Keep, $"Your best copy for now. {r.Summary}.{missing} Farm for a better one.");
                    continue;
                case RollGrade.NotListed when w.Def.IsExotic || isBest:
                    reviews[w.InstanceId] = new WeaponReview(w, r, w.Def.IsExotic ? RollVerdict.Keep : RollVerdict.Review,
                        w.Def.IsExotic ? "Exotic with no wishlist entries; keep it." : "Not on the wishlist, so check the perks yourself.");
                    continue;
                case RollGrade.NotListed:
                    bad.Add((w, r, "Duplicate of a weapon that isn't on the wishlist; you have another copy."));
                    continue;
                case RollGrade.Partial:
                    bad.Add((w, r, $"Worse than your other copy ({ratings[bestCopy[w.Name]].Label}).{missing}"));
                    continue;
                case RollGrade.Trash:
                    bad.Add((w, r, r.Summary + "."));
                    continue;
                default: // NoMatch
                    bad.Add((w, r, $"Doesn't match any wishlist roll.{missing}"));
                    continue;
            }
        }

        // Bad rolls: infusion fuel if they're higher power than a keeper in the same slot, else dismantle.
        var keepers = reviews.Values
            .Where(v => v.Verdict is RollVerdict.GodRoll or RollVerdict.Keep || v.Item.Locked)
            .Select(v => v.Item)
            .Where(k => k.Power > 0)
            .ToList();
        var targeted = new HashSet<string>();

        // Never throw away a god roll for the other game mode just because it isn't one for this mode.
        if (wishlist.Mode != GameMode.Both)
        {
            var otherMode = wishlist.Mode == GameMode.PvE ? GameMode.PvP : GameMode.PvE;
            foreach (var b in bad.ToList())
            {
                if (wishlist.Rate(b.item, manifest, otherMode).Grade != RollGrade.GodRoll) continue;
                bad.Remove(b);
                reviews[b.item.InstanceId] = new WeaponReview(b.item, b.rating, RollVerdict.Keep,
                    $"Not a top {wishlist.Mode} roll, but it's a god roll for {otherMode}. Keep it in case you play {otherMode}.");
            }
        }

        foreach (var (item, rating, why) in bad.OrderByDescending(b => b.item.Power))
        {
            if (item.Locked)
            {
                reviews[item.InstanceId] = new WeaponReview(item, rating, RollVerdict.Review, $"{why} It's locked, so unlock it in game if you want to get rid of it.");
                continue;
            }

            var target = keepers
                .Where(k => k.BucketHash == item.BucketHash && k.Power < item.Power && !targeted.Contains(k.InstanceId))
                .OrderBy(k => k.Power)
                .FirstOrDefault();

            if (target is not null)
            {
                targeted.Add(target.InstanceId);
                reviews[item.InstanceId] = new WeaponReview(item, rating, RollVerdict.InfusionFuel,
                    $"{why} Infuse it into {target.Name} ({profile.LocationName(target)}): {target.Power} → {item.Power}.");
            }
            else
            {
                reviews[item.InstanceId] = new WeaponReview(item, rating, RollVerdict.Dismantle, why);
            }
        }

        return reviews.Values
            .OrderBy(v => v.Verdict switch
            {
                RollVerdict.Dismantle => 0,
                RollVerdict.InfusionFuel => 1,
                RollVerdict.Review => 2,
                RollVerdict.GodRoll => 3,
                _ => 4,
            })
            .ThenBy(v => v.Item.BucketHash)
            .ThenBy(v => v.Item.Name)
            .ToList();
    }
}
