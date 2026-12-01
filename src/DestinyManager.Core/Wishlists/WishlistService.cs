using DestinyManager.Core.Config;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Profile;

namespace DestinyManager.Core.Wishlists;

/// <summary>Which game mode a roll (or a build) is meant for.</summary>
public enum GameMode
{
    Both,
    PvE,
    PvP,
}

public sealed record WishRoll(uint ItemHash, uint[] Perks, bool Trash, string? Notes, GameMode Mode = GameMode.Both);

public enum RollGrade
{
    GodRoll,
    Partial,
    NoMatch,
    Trash,
    NotListed,
}

public sealed record RollRating(RollGrade Grade, double Score, string Summary, string? Notes, string? MissingPerks = null)
{
    public string Label => Grade switch
    {
        RollGrade.GodRoll => "God roll",
        RollGrade.Partial => $"Partial ({Score:P0})",
        RollGrade.NoMatch => "No match",
        RollGrade.Trash => "Trash roll",
        _ => "Not on wishlist",
    };

    /// <summary>Single number for sorting copies of the same weapon (higher is better).</summary>
    public double SortValue => Grade switch
    {
        RollGrade.GodRoll => 3,
        RollGrade.Partial => 1 + Score,
        RollGrade.NotListed => 1,
        RollGrade.NoMatch => 0.5,
        _ => 0,
    };
}

/// <summary>Reads DIM-format wishlists (dimwishlist:item=...&amp;perks=...) and grades weapon rolls against them.</summary>
public sealed class WishlistService
{
    public const string DefaultUrl = "https://raw.githubusercontent.com/48klocs/dim-wish-list-sources/master/voltron.txt";

    readonly Dictionary<uint, List<WishRoll>> _byItem = [];
    string FilePath => Path.Combine(AppConfig.DataDir, "wishlist-voltron.txt");

    public int RollCount { get; private set; }
    public DateTime? LoadedFrom { get; private set; }

    public async Task LoadAsync(HttpClient http, IProgress<string>? progress, CancellationToken ct = default)
    {
        var info = new FileInfo(FilePath);
        if (!info.Exists || info.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1))
        {
            try
            {
                progress?.Report("Downloading weapon wishlist (voltron)...");
                var text = await http.GetStringAsync(DefaultUrl, ct);
                Directory.CreateDirectory(AppConfig.DataDir);
                await File.WriteAllTextAsync(FilePath, text, ct);
            }
            catch (Exception) when (info.Exists)
            {
                progress?.Report("Couldn't refresh the wishlist; using the cached copy.");
            }
        }

        Parse(await File.ReadAllLinesAsync(FilePath, ct));
        LoadedFrom = File.GetLastWriteTime(FilePath);
    }

    public void Parse(IEnumerable<string> lines)
    {
        _byItem.Clear();
        RollCount = 0;
        string? blockNotes = null;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("//notes:", StringComparison.OrdinalIgnoreCase))
            {
                blockNotes = line["//notes:".Length..].Trim();
                continue;
            }
            if (line.Length == 0)
            {
                blockNotes = null;
                continue;
            }
            if (!line.StartsWith("dimwishlist:", StringComparison.OrdinalIgnoreCase)) continue;

            var body = line["dimwishlist:".Length..];
            string? notes = blockNotes;
            var hashIdx = body.IndexOf("#notes:", StringComparison.OrdinalIgnoreCase);
            if (hashIdx >= 0)
            {
                notes = body[(hashIdx + "#notes:".Length)..].Trim();
                body = body[..hashIdx];
            }

            long item = 0;
            uint[] perks = [];
            foreach (var part in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2) continue;
                if (kv[0].Equals("item", StringComparison.OrdinalIgnoreCase)) long.TryParse(kv[1], out item);
                else if (kv[0].Equals("perks", StringComparison.OrdinalIgnoreCase))
                    perks = kv[1].Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(p => uint.TryParse(p.Trim(), out var h) ? h : 0).Where(h => h != 0).ToArray();
            }

            // -69420 is DIM's "any item" wildcard; skip it, it isn't tied to a weapon.
            if (item == 0 || item == -69420 || perks.Length == 0) continue;
            var trash = item < 0;
            var hash = (uint)Math.Abs(item);

            if (!_byItem.TryGetValue(hash, out var list)) _byItem[hash] = list = [];
            list.Add(new WishRoll(hash, perks, trash, notes, ModeFromNotes(notes)));
            RollCount++;
        }
    }

    /// <summary>Grade rolls for PvE, PvP, or both. Rolls the wishlist doesn't tag count for every mode.</summary>
    public GameMode Mode { get; set; } = GameMode.Both;

    /// <summary>Reads voltron's "|tags:PvE ..." / "|tags:PvP ..." note suffix.</summary>
    static GameMode ModeFromNotes(string? notes)
    {
        if (notes is null) return GameMode.Both;
        var idx = notes.IndexOf("|tags:", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return GameMode.Both;
        var tags = notes[(idx + 6)..].ToLowerInvariant();
        var pve = tags.Contains("pve");
        var pvp = tags.Contains("pvp");
        return pve == pvp ? GameMode.Both : pve ? GameMode.PvE : GameMode.PvP;
    }

    public bool HasEntries(ItemDef def, Manifest.Manifest manifest) => RollsFor(def, manifest).Any();

    IEnumerable<WishRoll> RollsFor(ItemDef def, Manifest.Manifest manifest) => RollsFor(def, manifest, Mode);

    IEnumerable<WishRoll> RollsFor(ItemDef def, Manifest.Manifest manifest, GameMode mode)
    {
        var all = AllRollsFor(def, manifest).ToList();
        if (mode == GameMode.Both) return all;
        var forMode = all.Where(r => r.Mode == GameMode.Both || r.Mode == mode).ToList();
        return forMode.Count > 0 ? forMode : all; // no rolls for this mode: fall back to every roll
    }

    IEnumerable<WishRoll> AllRollsFor(ItemDef def, Manifest.Manifest manifest)
    {
        if (_byItem.TryGetValue(def.Hash, out var direct))
            foreach (var r in direct) yield return r;

        // Reissued weapons get new hashes; fall back to other versions with the same name.
        foreach (var other in manifest.ItemsNamed(def.Name))
        {
            if (other.Hash == def.Hash || !_byItem.TryGetValue(other.Hash, out var list)) continue;
            foreach (var r in list) yield return r;
        }
    }

    public RollRating Rate(OwnedItem item, Manifest.Manifest manifest) => Rate(item, manifest, Mode);

    /// <summary>
    /// The roll graded for PvE and for PvP. Separate is false when the list doesn't split this weapon's rolls by mode
    /// (then both grades come from the same rolls).
    /// </summary>
    public (RollRating PvE, RollRating PvP, bool Separate) RateByMode(OwnedItem item, Manifest.Manifest manifest) =>
        (Rate(item, manifest, GameMode.PvE), Rate(item, manifest, GameMode.PvP),
         RollsFor(item.Def, manifest, GameMode.Both).Any(r => r.Mode != GameMode.Both));

    /// <summary>One line for tooltips: "PvE: God roll · PvP: Partial (75%)".</summary>
    public string ModeGrades(OwnedItem item, Manifest.Manifest manifest)
    {
        var (pve, pvp, separate) = RateByMode(item, manifest);
        if (pve.Grade == RollGrade.NotListed) return "PvE / PvP: not on the god-roll list";
        return separate ? $"PvE: {pve.Label}  ·  PvP: {pvp.Label}" : $"PvE and PvP: {pve.Label} (the list doesn't split this weapon by mode)";
    }

    public RollRating Rate(OwnedItem item, Manifest.Manifest manifest, GameMode mode)
    {
        var rolls = RollsFor(item.Def, manifest, mode).ToList();
        if (rolls.Count == 0) return new RollRating(RollGrade.NotListed, 0, "No wishlist entries for this weapon", null);

        var available = item.AllAvailablePlugs().Select(h => Normalize(manifest.ItemName(h))).ToHashSet();

        WishRoll? bestRoll = null;
        double best = -1;
        foreach (var roll in rolls.Where(r => !r.Trash))
        {
            var names = roll.Perks.Select(h => Normalize(manifest.ItemName(h))).Distinct().ToList();
            var score = names.Count == 0 ? 0 : names.Count(available.Contains) / (double)names.Count;
            if (score > best)
            {
                best = score;
                bestRoll = roll;
            }
        }

        foreach (var trash in rolls.Where(r => r.Trash))
        {
            var names = trash.Perks.Select(h => Normalize(manifest.ItemName(h))).Distinct().ToList();
            if (names.Count > 0 && names.All(available.Contains) && best < 1)
                return new RollRating(RollGrade.Trash, 0, "Matches a trash roll: " + Describe(trash, manifest), trash.Notes);
        }

        if (bestRoll is null) return new RollRating(RollGrade.NoMatch, 0, "Only trash rolls are listed for this weapon", null);

        var summary = Describe(bestRoll, manifest);
        var missing = string.Join(", ", bestRoll.Perks.Select(manifest.ItemName).Distinct()
            .Where(n => !available.Contains(Normalize(n))));
        if (best >= 0.999) return new RollRating(RollGrade.GodRoll, 1, "Has " + summary, bestRoll.Notes);
        if (best >= 0.5) return new RollRating(RollGrade.Partial, best, "Closest wishlist roll: " + summary, bestRoll.Notes, missing);
        return new RollRating(RollGrade.NoMatch, best, "Best wishlist roll would be: " + summary, bestRoll.Notes, missing);
    }

    static string Describe(WishRoll roll, Manifest.Manifest manifest) =>
        string.Join(", ", roll.Perks.Select(manifest.ItemName).Distinct());

    static string Normalize(string name) =>
        name.Replace("Enhanced ", "", StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant();
}
