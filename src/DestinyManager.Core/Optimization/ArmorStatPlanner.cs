using DestinyManager.Core.Manifest;
using DestinyManager.Core.Profile;

namespace DestinyManager.Core.Optimization;

/// <summary>
/// Chooses legendary armor as a set, so the character's stats come out best after the subclass's
/// fragments and aspects add to or take away from them (e.g. Facet of Purpose: −10 Class).
/// </summary>
public static class ArmorStatPlanner
{
    const int StatCap = 200;          // Armor 3.0 stats run 0–200
    const int CandidatesPerSlot = 10; // keeps the search small (10^4 combinations at most)

    /// <summary>Total armor-stat change from a set of subclass plugs (fragments, aspects).</summary>
    public static Dictionary<uint, int> SubclassStatChanges(IEnumerable<uint> plugs, Manifest.Manifest manifest)
    {
        var deltas = ArmorStats.All.ToDictionary(s => s, _ => 0);
        foreach (var plug in plugs.Distinct())
            foreach (var inv in manifest.Item(plug)?.InvestmentStats ?? [])
                if (deltas.ContainsKey(inv.StatTypeHash)) deltas[inv.StatTypeHash] += inv.Value;
        return deltas;
    }

    /// <summary>"Facet of Purpose: −10 Class" style lines for each plug that changes stats.</summary>
    public static List<string> DescribeChanges(IEnumerable<uint> plugs, Manifest.Manifest manifest)
    {
        var lines = new List<string>();
        foreach (var plug in plugs.Distinct())
        {
            var def = manifest.Item(plug);
            var parts = (def?.InvestmentStats ?? [])
                .Where(i => ArmorStats.All.Contains(i.StatTypeHash) && i.Value != 0)
                .Select(i => $"{(i.Value > 0 ? "+" : "−")}{Math.Abs(i.Value)} {manifest.StatName(i.StatTypeHash)}")
                .ToList();
            if (parts.Count > 0) lines.Add($"{def!.Name}: {string.Join(", ", parts)}");
        }
        return lines;
    }

    /// <summary>Stat weights from a priority list (first = most important); equal weights when there's no list.</summary>
    public static Dictionary<uint, double> WeightsFrom(IReadOnlyList<uint> priority)
    {
        var weights = ArmorStats.All.ToDictionary(s => s, _ => 1.0);
        var rank = 0;
        foreach (var stat in priority.Where(weights.ContainsKey))
            weights[stat] = Math.Max(1, 6 - rank++);
        return weights;
    }

    /// <summary>Stats the subclass lowers count for more when picking armor: −10 → ×1.5, −20 or more → ×2.</summary>
    public static Dictionary<uint, double> BoostLowered(IReadOnlyDictionary<uint, double> weights, IReadOnlyDictionary<uint, int> changes)
    {
        var boosted = weights.ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (var (stat, change) in changes.Where(c => c.Value < 0 && boosted.ContainsKey(c.Key)))
            boosted[stat] *= 1 + Math.Min(1.0, -change / 20.0);
        return boosted;
    }

    // Value of a stat total: each extra point is worth a bit less as the stat gets high,
    // so making up a stat a fragment lowered beats stacking an already high one.
    static double Value(int total) => Math.Clamp(total, 0, StatCap) is var x ? x - x * (double)x / (2 * StatCap) : 0;

    public static double Utility(IReadOnlyDictionary<uint, int> totals, IReadOnlyDictionary<uint, double> weights) =>
        ArmorStats.All.Sum(s => weights[s] * Value(totals.GetValueOrDefault(s)));

    /// <summary>
    /// Best combination of one piece per slot. <paramref name="fixedPieces"/> (e.g. the exotic) always count;
    /// <paramref name="deltas"/> are the subclass's stat changes.
    /// </summary>
    /// <param name="recoverTo">
    /// For stats the subclass lowers: the level the stat would have had without the fragment. Points that
    /// climb back up to that level count double, so armor makes up for the loss but doesn't overshoot it.
    /// </param>
    public static Dictionary<uint, OwnedItem> ChooseSet(
        IReadOnlyDictionary<uint, List<OwnedItem>> candidatesBySlot,
        IEnumerable<OwnedItem> fixedPieces,
        IReadOnlyDictionary<uint, double> weights,
        IReadOnlyDictionary<uint, int> deltas,
        IReadOnlyDictionary<uint, int>? recoverTo = null,
        Func<OwnedItem, double>? itemAdjust = null)
    {
        // Per-piece bonus/penalty in stat-point units (e.g. keep what's equipped, avoid low-level gear).
        itemAdjust ??= _ => 0;
        double Score(IReadOnlyDictionary<uint, int> totals) =>
            Utility(totals, weights) +
            (recoverTo ?? new Dictionary<uint, int>()).Sum(kv => weights[kv.Key] * Math.Min(Math.Max(totals.GetValueOrDefault(kv.Key), 0), kv.Value));

        var baseTotals = ArmorStats.All.ToDictionary(s => s, s => deltas.GetValueOrDefault(s) + fixedPieces.Sum(p => p.BaseStats.GetValueOrDefault(s)));

        // Keep the strongest candidates per slot, plus the best few for any stat the subclass lowers.
        var lowered = ArmorStats.All.Where(s => deltas.GetValueOrDefault(s) < 0).ToList();
        var slots = candidatesBySlot.Where(kv => kv.Value.Count > 0).Select(kv =>
        {
            var byWeighted = kv.Value.OrderByDescending(i => ArmorStats.All.Sum(s => weights[s] * i.BaseStats.GetValueOrDefault(s)) + itemAdjust(i)).Take(CandidatesPerSlot);
            var forLowered = lowered.SelectMany(s => kv.Value.OrderByDescending(i => i.BaseStats.GetValueOrDefault(s)).Take(2));
            var favoured = kv.Value.Where(i => itemAdjust(i) > 0); // always consider what's equipped
            return (slot: kv.Key, items: byWeighted.Concat(forLowered).Concat(favoured).DistinctBy(i => i.InstanceId).ToList());
        }).ToList();

        var best = new Dictionary<uint, OwnedItem>();
        var bestUtility = double.MinValue;
        var current = new Dictionary<uint, OwnedItem>();
        var totals = new Dictionary<uint, int>(baseTotals);
        var adjust = 0.0;

        void Search(int depth)
        {
            if (depth == slots.Count)
            {
                var u = Score(totals) + adjust;
                if (u > bestUtility)
                {
                    bestUtility = u;
                    best = new Dictionary<uint, OwnedItem>(current);
                }
                return;
            }
            var (slot, items) = slots[depth];
            foreach (var item in items)
            {
                foreach (var s in ArmorStats.All) totals[s] += item.BaseStats.GetValueOrDefault(s);
                var a = itemAdjust(item);
                adjust += a;
                current[slot] = item;
                Search(depth + 1);
                adjust -= a;
                foreach (var s in ArmorStats.All) totals[s] -= item.BaseStats.GetValueOrDefault(s);
            }
            current.Remove(slot);
        }

        Search(0);
        return best;
    }

    /// <summary>Character stat totals for a set of armor plus subclass changes (before mods).</summary>
    public static Dictionary<uint, int> Totals(IEnumerable<OwnedItem> armor, IReadOnlyDictionary<uint, int> deltas) =>
        ArmorStats.All.ToDictionary(s => s, s => deltas.GetValueOrDefault(s) + armor.Sum(a => a.BaseStats.GetValueOrDefault(s)));
}
