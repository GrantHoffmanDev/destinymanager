using DestinyManager.Core.Builds;
using DestinyManager.Core.Wishlists;

namespace DestinyManager.Core.Optimization;

/// <summary>A weapon's tier in one mode, from how many of this season's builds use it.</summary>
public sealed record WeaponTier(GameMode Mode, string? Letter, int Builds, int OutOf)
{
    public bool InMeta => Letter is not null;
    public string ModeName => Mode == GameMode.PvP ? "PvP" : "PvE";

    /// <summary>"A tier · in 7 of 51 popular builds" or "Not in the meta".</summary>
    public string Text => OutOf == 0 ? "no build data yet"
        : Letter is null ? "Not in the meta"
        : $"{Letter} tier · in {Builds} of {OutOf} {(Mode == GameMode.PvP ? "top PvP loadouts" : "popular builds")}";
}

/// <summary>
/// Weapon tiers worked out live from what people are using: PvE from this season's popular builds (builders.gg, dim.gg),
/// PvP from strong Crucible players' loadouts in Bungie's match reports. Nothing about what's good is written into the app,
/// so the tiers follow the meta as it changes.
/// </summary>
public sealed class WeaponTiers
{
    // Share of builds using the weapon → tier. Every weapon some builds use gets at least a C.
    static readonly (double Share, string Letter)[] Cutoffs = [(0.20, "S"), (0.10, "A"), (0.05, "B"), (0, "C")];

    readonly Dictionary<string, int> _pve = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, int> _pvp = new(StringComparer.OrdinalIgnoreCase);
    int _pveBuilds, _pvpBuilds;

    public static readonly WeaponTiers Empty = new([]);

    public WeaponTiers(IEnumerable<(MetaBuildListing Listing, BuildPlan Plan)> builds)
    {
        foreach (var (listing, plan) in builds)
        {
            var names = plan.Weapons.Select(w => w.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count == 0) continue;
            if (listing.Mode != GameMode.PvP)
            {
                _pveBuilds++;
                foreach (var n in names) _pve[n] = _pve.GetValueOrDefault(n) + 1;
            }
            if (listing.Mode != GameMode.PvE)
            {
                _pvpBuilds++;
                foreach (var n in names) _pvp[n] = _pvp.GetValueOrDefault(n) + 1;
            }
        }
    }

    public bool HasData => _pveBuilds + _pvpBuilds > 0;

    public WeaponTier For(string weaponName, GameMode mode)
    {
        var (counts, total) = mode == GameMode.PvP ? (_pvp, _pvpBuilds) : (_pve, _pveBuilds);
        var used = counts.GetValueOrDefault(weaponName);
        string? letter = null;
        if (used > 0 && total > 0)
            letter = Cutoffs.First(c => used / (double)total >= c.Share).Letter;
        return new WeaponTier(mode == GameMode.PvP ? GameMode.PvP : GameMode.PvE, letter, used, total);
    }

    /// <summary>The letter for a tile: the chosen mode's, or the better of the two when the app is set to both.</summary>
    public string? Letter(string weaponName, GameMode mode)
    {
        if (mode != GameMode.Both) return For(weaponName, mode).Letter;
        var a = For(weaponName, GameMode.PvE).Letter;
        var b = For(weaponName, GameMode.PvP).Letter;
        if (a is null) return b;
        if (b is null) return a;
        return Rank(a) <= Rank(b) ? a : b;
    }

    static int Rank(string letter) => Array.FindIndex(Cutoffs, c => c.Letter == letter);
}
