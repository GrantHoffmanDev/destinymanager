using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Profile;
using DestinyManager.Core.Wishlists;

namespace DestinyManager.Core.Builds;

/// <summary>
/// Works out what strong PvP players are running this week, straight from Bungie (run by the GitHub Action).
///
/// 1. Find a few recent PvP matches (or reuse last run's players as a starting point).
/// 2. "Snowball": read those players' recent PvP match history, then the matches themselves (Bungie's
///    post-game reports), which lead to more players, until a few hundred recent matches are collected.
/// 3. Rate every player-character across those matches (wins, kills, deaths) and keep the strongest per class.
/// 4. Read what those characters have equipped (public on Bungie): weapons, armor, subclass, aspects, fragments.
/// 5. Group them by class, subclass and exotic armor; each group becomes a build made of its most common picks.
///
/// Builds are per class, so the app only ever suggests a Hunter build to a Hunter, and so on.
/// </summary>
public static class PvpMetaCollector
{
    const string Stats = "https://stats.bungie.net/Platform";
    const string Platform = "https://www.bungie.net/Platform";
    const int AllPvP = 5;
    static readonly int[] RankedModes = [84, 69, 19]; // Trials of Osiris, Competitive, Iron Banner count double
    static readonly TimeSpan Window = TimeSpan.FromDays(7);

    public sealed record Options
    {
        public int TargetMatches { get; init; } = 400;
        public int MaxHistoryLookups { get; init; } = 250;
        public int PlayersPerClass { get; init; } = 80;
        public int BuildsPerClass { get; init; } = 8;
        public int MinPlayersPerBuild { get; init; } = 2;
        public int Concurrency { get; init; } = 6;

        /// <summary>Collection stops early (with what it has) after this long, so it can never hold up the website.</summary>
        public TimeSpan TimeBudget { get; init; } = TimeSpan.FromMinutes(6);
    }

    public sealed record Result(List<MetaBuildListing> Listings, Dictionary<string, string> Loadouts, string Summary);

    sealed record Player(int MembershipType, string MembershipId, string CharacterId);

    sealed class Rating
    {
        public required Player Player { get; init; }
        public required int ClassType { get; init; }
        public int Games, Wins, Kills, Deaths, Assists, Ranked;
        public double Score => (Kills + Assists / 2.0) / Math.Max(Deaths, 1) * (0.5 + (double)Wins / Games) * (Ranked > 0 ? 1.15 : 1);
    }

    sealed record Loadout(int ClassType, uint Subclass, Dictionary<int, uint> SubclassPlugs, Dictionary<uint, uint> Weapons, Dictionary<uint, uint> Armor);

    public static async Task<Result> CollectAsync(HttpClient http, string apiKey, Manifest.Manifest manifest, string seedFile,
        IProgress<string>? progress, Options? options = null, CancellationToken ct = default)
    {
        options ??= new Options();
        var deadline = DateTime.UtcNow + options.TimeBudget;
        var api = new Api(http, apiKey, options.Concurrency, deadline);
        var since = DateTimeOffset.UtcNow - Window;

        // 1. Starting players: last run's strong players, topped up from a few freshly found PvP matches.
        var seeds = LoadSeeds(seedFile);
        progress?.Report($"PvP: {seeds.Count} players remembered from last run.");
        var matches = new ConcurrentDictionary<long, JsonElement>();
        if (seeds.Count < 10)
        {
            foreach (var (id, pgcr) in await FindRecentPvpMatchesAsync(api, 4, progress, ct))
            {
                matches[id] = pgcr;
                seeds.AddRange(PlayersIn(pgcr));
            }
        }

        // 2. Snowball through match histories until enough recent PvP matches are known.
        var queue = new Queue<Player>(seeds.DistinctBy(p => p.CharacterId));
        var visited = new HashSet<string>();
        var lookups = 0;
        // Leave a third of the time for reading loadouts.
        var snowballUntil = DateTime.UtcNow + options.TimeBudget * 0.6;
        while (queue.Count > 0 && matches.Count < options.TargetMatches && lookups < options.MaxHistoryLookups && DateTime.UtcNow < snowballUntil)
        {
            var batch = new List<Player>();
            while (batch.Count < options.Concurrency * 2 && queue.Count > 0)
            {
                var p = queue.Dequeue();
                if (visited.Add(p.CharacterId)) batch.Add(p);
            }
            lookups += batch.Count;

            var ids = (await Task.WhenAll(batch.Select(p => RecentPvpMatchIdsAsync(api, p, since, ct))))
                .SelectMany(x => x).Distinct().Where(id => !matches.ContainsKey(id)).Take(options.TargetMatches - matches.Count).ToList();
            var fetched = await Task.WhenAll(ids.Select(async id => (id, pgcr: await api.GetAsync($"{Stats}/Destiny2/Stats/PostGameCarnageReport/{id}/", ct))));
            foreach (var (id, pgcr) in fetched)
            {
                if (pgcr is not { } r) continue;
                matches[id] = r;
                // Winners first: they lead to stronger players.
                foreach (var next in PlayersIn(r, winnersOnly: true)) queue.Enqueue(next);
            }
            progress?.Report($"PvP: {matches.Count} recent matches from {lookups} players' histories...");
        }

        // 3. Rate each player-character over the matches they played.
        var ratings = new Dictionary<string, Rating>();
        var weaponKills = new Dictionary<(int cls, uint hash), int>();
        foreach (var pgcr in matches.Values)
        {
            var mode = pgcr.GetProperty("activityDetails").GetProperty("mode").GetInt32();
            foreach (var e in pgcr.GetProperty("entries").EnumerateArray())
            {
                if (ReadPlayer(e) is not { } p || ClassOf(e) is not { } cls) continue;
                if (!ratings.TryGetValue(p.CharacterId, out var r))
                    ratings[p.CharacterId] = r = new Rating { Player = p, ClassType = cls };
                r.Games++;
                if (Value(e, "standing") == 0) r.Wins++;
                r.Kills += (int)Value(e, "kills");
                r.Deaths += (int)Value(e, "deaths");
                r.Assists += (int)Value(e, "assists");
                if (RankedModes.Contains(mode)) r.Ranked++;
                if (e.TryGetProperty("extended", out var ext) && ext.TryGetProperty("weapons", out var ws))
                    foreach (var w in ws.EnumerateArray())
                    {
                        var key = (cls, w.GetProperty("referenceId").GetUInt32());
                        weaponKills[key] = weaponKills.GetValueOrDefault(key)
                            + (int)w.GetProperty("values").GetProperty("uniqueWeaponKills").GetProperty("basic").GetProperty("value").GetDouble();
                    }
            }
        }
        // Classes take turns (best Hunter, best Titan, best Warlock, next Hunter...), so if Bungie is slow and
        // time runs out, every class still gets its strongest players read rather than one class getting all of them.
        var strong = ratings.Values
            .Where(r => r.Games >= 2 && r.Kills + r.Assists >= 10)
            .GroupBy(r => r.ClassType)
            .SelectMany(g => g.OrderByDescending(r => r.Score).Take(options.PlayersPerClass).Select((r, i) => (r, i)))
            .OrderBy(x => x.i).ThenBy(x => x.r.ClassType)
            .Select(x => x.r)
            .ToList();
        progress?.Report($"PvP: rated {ratings.Count} characters; reading the loadouts of the {strong.Count} strongest...");

        // 4. What the strongest characters have equipped right now.
        var loadouts = (await Task.WhenAll(strong.Select(r => ReadLoadoutAsync(api, r, manifest, ct)))).OfType<Loadout>().ToList();
        progress?.Report($"PvP: {loadouts.Count} public loadouts.");
        SaveSeeds(seedFile, strong.OrderByDescending(r => r.Score).Take(300).Select(r => r.Player));

        // 5. Group into builds.
        var listings = new List<MetaBuildListing>();
        var files = new Dictionary<string, string>();
        foreach (var byClass in loadouts.GroupBy(l => l.ClassType))
        {
            var rank = 0;
            var groups = byClass
                .GroupBy(l => (l.Subclass, Exotic: l.Armor.Values.FirstOrDefault(h => manifest.Item(h)?.IsExotic == true)))
                .Where(g => g.Count() >= options.MinPlayersPerBuild)
                .OrderByDescending(g => g.Count())
                .Take(options.BuildsPerClass);
            foreach (var g in groups)
            {
                var (json, name, subclassName) = BuildLoadout(g.ToList(), g.Key.Subclass, g.Key.Exotic, byClass.Key, manifest, weaponKills);
                var shareId = "pvp" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..12].ToLowerInvariant();
                files[shareId] = json;
                listings.Add(new MetaBuildListing(
                    "https://app.destinyitemmanager.com/loadouts?loadout=" + Uri.EscapeDataString(json),
                    shareId,
                    ClassNames.Of(byClass.Key),
                    subclassName,
                    $"used by {g.Count()} top PvP players this week",
                    ++rank,
                    GameMode.PvP,
                    ModeTagged: true));
            }
        }

        var summary = $"{matches.Count} PvP matches, {ratings.Count} characters rated, {loadouts.Count} loadouts read, {listings.Count} builds ({api.Stats})";
        progress?.Report("PvP: " + summary);
        return new Result(listings, files, summary);
    }

    // ------------------------------------------------------------ building one build from a group

    static (string json, string name, string subclassName) BuildLoadout(List<Loadout> group, uint subclass, uint exotic, int classType,
        Manifest.Manifest manifest, Dictionary<(int, uint), int> weaponKills)
    {
        // Subclass: the most common plug in each socket (abilities, aspects, fragments).
        var plugs = group.SelectMany(l => l.SubclassPlugs)
            .GroupBy(p => p.Key)
            .ToDictionary(g => g.Key, g => g.GroupBy(p => p.Value).OrderByDescending(v => v.Count()).First().Key);

        // Weapons: the most common in each slot; ties go to whichever got more PvP kills for this class.
        var weapons = Buckets.Weapons
            .Select(b => group.Select(l => l.Weapons.GetValueOrDefault(b)).Where(h => h != 0)
                .GroupBy(h => h)
                .OrderByDescending(x => x.Count())
                .ThenByDescending(x => weaponKills.GetValueOrDefault((classType, x.Key)))
                .Select(x => x.Key).FirstOrDefault())
            .Where(h => h != 0).ToList();

        var armor = Buckets.Armor
            .Select(b => group.Select(l => l.Armor.GetValueOrDefault(b)).Where(h => h != 0)
                .GroupBy(h => h).OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefault())
            .Where(h => h != 0).ToList();

        var subclassDef = manifest.Item(subclass);
        var subclassName = subclassDef?.Name.Split(' ').FirstOrDefault() ?? "";
        var exoticName = exotic != 0 ? manifest.Item(exotic)?.Name : null;
        var weaponNames = weapons.Select(h => manifest.Item(h)?.Name).Where(n => !string.IsNullOrEmpty(n)).Take(2);
        var name = $"PvP {subclassDef?.Name ?? ClassNames.Of(classType)}" + (exoticName is null ? "" : $" with {exoticName}") +
                   $" ({string.Join(", ", weaponNames)})";

        var equipped = new List<Dictionary<string, object>>
        {
            new() { ["hash"] = subclass, ["socketOverrides"] = plugs.ToDictionary(p => p.Key.ToString(), p => (object)p.Value) },
        };
        equipped.AddRange(weapons.Concat(armor).Select(h => new Dictionary<string, object> { ["hash"] = h }));
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["name"] = name,
            ["classType"] = classType,
            ["equipped"] = equipped,
            ["unequipped"] = Array.Empty<object>(),
        });
        return (json, name, subclassName);
    }

    // ------------------------------------------------------------ Bungie reads

    static async Task<List<long>> RecentPvpMatchIdsAsync(Api api, Player p, DateTimeOffset since, CancellationToken ct)
    {
        var r = await api.GetAsync(
            $"{Platform}/Destiny2/{p.MembershipType}/Account/{p.MembershipId}/Character/{p.CharacterId}/Stats/Activities/?mode={AllPvP}&count=25", ct);
        var ids = new List<long>();
        if (r is not { } resp || !resp.TryGetProperty("activities", out var acts)) return ids;
        foreach (var a in acts.EnumerateArray())
        {
            if (!DateTimeOffset.TryParse(a.GetProperty("period").GetString(), out var when) || when < since) continue;
            if (long.TryParse(a.GetProperty("activityDetails").GetProperty("instanceId").GetString(), out var id)) ids.Add(id);
        }
        return ids;
    }

    static async Task<Loadout?> ReadLoadoutAsync(Api api, Rating r, Manifest.Manifest manifest, CancellationToken ct)
    {
        var p = r.Player;
        var resp = await api.GetAsync($"{Platform}/Destiny2/{p.MembershipType}/Profile/{p.MembershipId}/?components=205,305", ct);
        if (resp is not { } profile
            || !profile.TryGetProperty("characterEquipment", out var eq) || !eq.TryGetProperty("data", out var eqData)
            || !eqData.TryGetProperty(p.CharacterId, out var ch)) return null;

        profile.TryGetProperty("itemComponents", out var comps);
        JsonElement sockets = default;
        var hasSockets = comps.ValueKind == JsonValueKind.Object && comps.TryGetProperty("sockets", out var s) && s.TryGetProperty("data", out sockets);

        uint subclass = 0;
        var subclassPlugs = new Dictionary<int, uint>();
        var weapons = new Dictionary<uint, uint>();
        var armor = new Dictionary<uint, uint>();
        foreach (var item in ch.GetProperty("items").EnumerateArray())
        {
            var hash = item.GetProperty("itemHash").GetUInt32();
            if (manifest.Item(hash) is not { } def) continue;
            if (def.IsSubclass)
            {
                subclass = hash;
                if (hasSockets && item.TryGetProperty("itemInstanceId", out var iid) && sockets.TryGetProperty(iid.GetString()!, out var its))
                {
                    var i = 0;
                    foreach (var sock in its.GetProperty("sockets").EnumerateArray())
                    {
                        if (sock.TryGetProperty("plugHash", out var ph) && ph.GetUInt32() is var plug && plug != 0
                            && (!sock.TryGetProperty("isEnabled", out var en) || en.GetBoolean()))
                            subclassPlugs[i] = plug;
                        i++;
                    }
                }
            }
            else if (def.IsWeapon && Buckets.Weapons.Contains(def.BucketHash)) weapons[def.BucketHash] = hash;
            else if (def.IsArmor && Buckets.Armor.Contains(def.BucketHash)) armor[def.BucketHash] = hash;
        }
        return subclass == 0 || weapons.Count == 0 ? null : new Loadout(r.ClassType, subclass, subclassPlugs, weapons, armor);
    }

    /// <summary>The newest match reports are found by binary search on their (increasing) ids, then sampled backwards.</summary>
    static async Task<List<(long id, JsonElement pgcr)>> FindRecentPvpMatchesAsync(Api api, int wanted, IProgress<string>? progress, CancellationToken ct)
    {
        long lo = 10_000_000_000, hi = 40_000_000_000;
        while (hi - lo > 2000)
        {
            var mid = lo + (hi - lo) / 2;
            if (await api.GetAsync($"{Stats}/Destiny2/Stats/PostGameCarnageReport/{mid}/", ct) is not null) lo = mid;
            else hi = mid;
        }
        progress?.Report($"PvP: newest match report is around {lo}; looking for recent PvP matches...");

        var found = new List<(long, JsonElement)>();
        for (var round = 0; round < 20 && found.Count < wanted; round++)
        {
            var ids = Enumerable.Range(round * 60, 60).Select(i => lo - 5000 - i * 997L).ToList();
            var got = await Task.WhenAll(ids.Select(async id => (id, r: await api.GetAsync($"{Stats}/Destiny2/Stats/PostGameCarnageReport/{id}/", ct))));
            found.AddRange(got.Where(x => x.r is { } r && IsPvp(r)).Select(x => (x.id, x.r!.Value)));
        }
        return found;
    }

    // ------------------------------------------------------------ helpers

    static bool IsPvp(JsonElement pgcr) =>
        pgcr.GetProperty("activityDetails").TryGetProperty("modes", out var modes) && modes.EnumerateArray().Any(m => m.GetInt32() == AllPvP);

    static IEnumerable<Player> PlayersIn(JsonElement pgcr, bool winnersOnly = false) =>
        pgcr.GetProperty("entries").EnumerateArray()
            .Where(e => !winnersOnly || Value(e, "standing") == 0)
            .Select(ReadPlayer).OfType<Player>();

    static Player? ReadPlayer(JsonElement e)
    {
        if (!e.TryGetProperty("player", out var pl) || !pl.TryGetProperty("destinyUserInfo", out var ui)) return null;
        var mt = ui.TryGetProperty("membershipType", out var t) ? t.GetInt32() : 0;
        var mid = ui.TryGetProperty("membershipId", out var m) ? m.GetString() : null;
        var cid = e.TryGetProperty("characterId", out var c) ? c.GetString() : null;
        return mt > 0 && mid is not null && cid is not null ? new Player(mt, mid, cid) : null;
    }

    static int? ClassOf(JsonElement e) =>
        e.GetProperty("player").TryGetProperty("characterClass", out var c) ? c.GetString() switch
        {
            "Titan" => 0,
            "Hunter" => 1,
            "Warlock" => 2,
            _ => null,
        } : null;

    static double Value(JsonElement e, string name) =>
        e.TryGetProperty("values", out var v) && v.TryGetProperty(name, out var x) ? x.GetProperty("basic").GetProperty("value").GetDouble() : 0;

    static List<Player> LoadSeeds(string file)
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<List<Player>>(File.ReadAllText(file)) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    static void SaveSeeds(string file, IEnumerable<Player> players)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(players.ToList()));
    }

    /// <summary>Bungie GETs with an API key, limited concurrency and a retry; returns Response, or null on any error.</summary>
    sealed class Api(HttpClient http, string apiKey, int concurrency, DateTime deadline)
    {
        static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
        readonly SemaphoreSlim _gate = new(concurrency);
        int _requests, _failures;

        public string Stats => $"{_requests} requests, {_failures} failed";

        public async Task<JsonElement?> GetAsync(string url, CancellationToken ct)
        {
            if (DateTime.UtcNow > deadline) return null; // out of time: everything after this is skipped
            await _gate.WaitAsync(ct);
            try
            {
                for (var attempt = 0; attempt < 3 && DateTime.UtcNow < deadline; attempt++)
                {
                    Interlocked.Increment(ref _requests);
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(RequestTimeout);
                        using var req = new HttpRequestMessage(HttpMethod.Get, url);
                        req.Headers.Add("X-API-Key", apiKey);
                        using var res = await http.SendAsync(req, timeout.Token);
                        if ((int)res.StatusCode is 429 or >= 500)
                        {
                            Interlocked.Increment(ref _failures);
                            await Task.Delay(1000 * (attempt + 1), ct);
                            continue;
                        }
                        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(timeout.Token));
                        var root = doc.RootElement;
                        if (root.TryGetProperty("ThrottleSeconds", out var t) && t.GetInt32() > 0)
                            await Task.Delay(TimeSpan.FromSeconds(Math.Min(t.GetInt32(), 10)), ct);
                        return root.TryGetProperty("ErrorCode", out var c) && c.GetInt32() == 1 && root.TryGetProperty("Response", out var r)
                            ? r.Clone()
                            : null;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref _failures);
                        await Task.Delay(500, ct);
                    }
                }
                return null;
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
