using DestinyManager.Core.Builds;
using DestinyManager.Core.Profile;
using DestinyManager.Core.Wishlists;

namespace DestinyManager.Core.Optimization;

public sealed record Recommendation(
    MetaBuildListing Listing,
    BuildPlan Plan,
    double Fit,
    int Have,
    int Total,
    IReadOnlyList<string> Owned,
    IReadOnlyList<string> Missing,
    int GodRolls);

/// <summary>Scores meta builds by how much of each one the player already owns.</summary>
public static class Recommender
{
    // How much each kind of piece matters when you don't have it.
    const double ExoticArmorWeight = 3;
    const double ExoticWeaponWeight = 2;
    const double WeaponWeight = 1;
    const double LegendaryArmorWeight = 0.5; // easy to stand in with other armor

    public static Recommendation Score(MetaBuildListing listing, BuildPlan plan, ProfileSnapshot profile,
        Manifest.Manifest manifest, WishlistService wishlist)
    {
        double have = 0, total = 0;
        var owned = new List<string>();
        var missing = new List<string>();
        var godRolls = 0;

        foreach (var w in plan.Weapons)
        {
            var weight = w.Def!.IsExotic ? ExoticWeaponWeight : WeaponWeight;
            total += weight;
            var copies = profile.Items.Where(i => i.Def.IsWeapon && i.Name.Equals(w.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (copies.Count == 0)
            {
                missing.Add(w.Name);
                continue;
            }
            have += weight;
            var god = copies.Any(c => wishlist.Rate(c, manifest).Grade == RollGrade.GodRoll);
            if (god) godRolls++;
            owned.Add(god ? w.Name + " ★" : w.Name);
        }

        foreach (var a in plan.Armor)
        {
            var exotic = a.Def!.IsExotic;
            var weight = exotic ? ExoticArmorWeight : LegendaryArmorWeight;
            total += weight;
            var classOk = (Profile.OwnedItem i) => i.Def.ClassType == 3 || i.Def.ClassType == plan.ClassType;
            var exact = profile.Items.Any(i => i.Def.IsArmor && classOk(i) && i.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase));
            if (exact)
            {
                have += weight;
                owned.Add(a.Name);
            }
            else if (!exotic && a.Def.SetHash is { } set && profile.Items.Any(i => i.Def.IsArmor && classOk(i) && i.Def.SetHash == set))
            {
                have += weight * 0.75; // another piece of the same set
                owned.Add(a.Name + " (set piece)");
            }
            else
            {
                missing.Add(exotic ? a.Name + " (exotic)" : a.Name);
            }
        }

        var hasClass = profile.Characters.Any(c => c.ClassType == plan.ClassType);
        var fit = total == 0 || !hasClass ? 0 : have / total;
        var pieces = plan.Weapons.Count() + plan.Armor.Count();
        return new Recommendation(listing, plan, fit, pieces - missing.Count, pieces, owned, missing, godRolls);
    }
}
