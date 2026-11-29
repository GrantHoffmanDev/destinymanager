// Smoke test that needs no Bungie sign-in: downloads/loads the manifest, the wishlist,
// imports a build link, and runs the optimizer against a fake empty profile.
// Usage: dotnet run --project tests/DestinyManager.Smoke [build-url]

using DestinyManager.Core.Builds;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Config;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Optimization;
using DestinyManager.Core.Profile;
using DestinyManager.Core.Wishlists;

if (args.Contains("--selftest"))
{
    // Made-up armor: does a fragment's −10 actually change which pieces get picked?
    // Stat order: Weapons, Health, Class, Grenade, Super, Melee.
    OwnedItem Piece(string name, uint bucket, params int[] s) => new()
    {
        InstanceId = name, Hash = 1, Def = new ItemDef { DisplayProperties = new DisplayProperties { Name = name }, ItemType = ItemTypes.Armor, Inventory = new InventoryBlock { BucketTypeHash = bucket } },
        BaseStats = ArmorStats.All.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => s[x.i]),
    };
    var helm = new List<OwnedItem> { Piece("Helm A (higher total, no Class)", Buckets.Helmet, 40, 10, 0, 10, 10, 15), Piece("Helm B (lower total, +30 Class)", Buckets.Helmet, 10, 10, 30, 10, 0, 5) };
    var cands = new Dictionary<uint, List<OwnedItem>> { [Buckets.Helmet] = helm };
    var rest = Piece("Rest of armor", Buckets.Chest, 60, 60, 15, 60, 60, 60);
    var flat = ArmorStatPlanner.WeightsFrom([]);
    var none = ArmorStats.All.ToDictionary(s => s, _ => 0);
    var minus = ArmorStats.All.ToDictionary(s => s, s => s == ArmorStats.All[2] ? -10 : 0);
    var plain = ArmorStatPlanner.ChooseSet(cands, [rest], flat, none);
    var levels = ArmorStatPlanner.Totals(plain.Values.Append(rest), none);
    Console.WriteLine("No fragments:                 picks " + plain[Buckets.Helmet].Name);
    Console.WriteLine("Fragment lowers Class by 10:  picks " + ArmorStatPlanner.ChooseSet(cands, [rest], flat, minus,
        new Dictionary<uint, int> { [ArmorStats.All[2]] = levels[ArmorStats.All[2]] })[Buckets.Helmet].Name);
    return;
}

var url = args.Length > 0 ? args[0] : "https://dim.gg/fu2wzta/ILLEGAL-WARLOCK-BUILD";
var api = new BungieClient(AppConfig.Load(), new TokenStore());
var progress = new Progress<string>(s => Console.WriteLine("  .. " + s));

var sw = System.Diagnostics.Stopwatch.StartNew();
var manifest = await new ManifestService().LoadAsync(api, progress);
Console.WriteLine($"Manifest {manifest.Version}: {manifest.ItemCount} items ({sw.Elapsed.TotalSeconds:F0}s)");

var wishlist = new WishlistService();
await wishlist.LoadAsync(api.Http, progress);
if (args.FirstOrDefault(a => a.StartsWith("--mode=")) is { } modeArg) wishlist.Mode = Enum.Parse<GameMode>(modeArg[7..], ignoreCase: true);
Console.WriteLine($"Wishlist: {wishlist.RollCount} rolls");

var build = await BuildImporter.ImportAsync(url, api.Http, manifest);
Console.WriteLine($"\nBuild: {build.Name} ({ClassNames.Of(build.ClassType)})");
foreach (var item in build.Items)
{
    var kind = item.Def is null ? "??" : item.Def.ItemTypeDisplayName;
    Console.WriteLine($"  {kind,-22} {item.Name}{(item.Def?.IsExotic == true ? " [exotic]" : "")}  bucket={manifest.BucketName(item.Def?.BucketHash ?? 0)}");
    foreach (var (idx, plug) in item.SocketOverrides.OrderBy(k => k.Key))
        Console.WriteLine($"      socket {idx,2}: {manifest.ItemName(plug)}  ({manifest.Item(plug)?.Plug?.PlugCategoryIdentifier})");
}
Console.WriteLine("  Armor mods:");
foreach (var m in build.ArmorMods)
    Console.WriteLine($"      {manifest.ItemName(m)}  ({manifest.Item(m)?.Plug?.PlugCategoryIdentifier}, {manifest.Item(m)?.EnergyCost} energy)");

Console.WriteLine("\nFarm sources:");
foreach (var bi in build.Items.Where(i => i.Def is { IsWeapon: true } or { IsArmor: true }))
{
    var vendors = manifest.VendorsFor(bi.Def!);
    Console.WriteLine($"  {bi.Name}: {manifest.SourceFor(bi.Def!) ?? "(no collectible source)"}{(vendors.Count > 0 ? " | vendors: " + string.Join(", ", vendors) : "")}");
}

// With --raw: show which profile components Bungie returned and their privacy flags.
if (args.Contains("--raw") && api.IsSignedIn)
{
    var mem = await ProfileService.GetMembershipAsync(api);
    var raw = await api.GetAsync($"/Destiny2/{mem.MembershipType}/Profile/{mem.MembershipId}/?components=100,102,200,201,205");
    foreach (var p in raw.EnumerateObject())
    {
        if (p.Value.ValueKind != System.Text.Json.JsonValueKind.Object) { Console.WriteLine($"  {p.Name,-22} privacy=- value={p.Value}"); continue; }
        var privacy = p.Value.TryGetProperty("privacy", out var pv) ? pv.ToString() : "-";
        var hasData = p.Value.TryGetProperty("data", out _);
        Console.WriteLine($"  {p.Name,-22} privacy={privacy} data={hasData}");
    }
    return;
}

// With --profile: read (never change) the signed-in user's inventory and dump the armor socket layout.
if (args.Contains("--profile") && api.IsSignedIn)
{
    var membership = await ProfileService.GetMembershipAsync(api);
    var live = await ProfileService.LoadAsync(api, membership, manifest);
    var ch = live.Characters.First(c => c.ClassType == build.ClassType);
    var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var name in MetaWeaponList.Load()) meta[name] = "on your meta list";
    foreach (var a in args.Where(a => a.StartsWith("--meta="))) meta[a["--meta=".Length..]] = "test meta entry";
    foreach (var saved in SavedBuildStore.Load())
        foreach (var w in BuildImporter.Parse(saved.LoadoutJson, manifest, saved.SourceUrl).Weapons)
            meta.TryAdd(w.Name, $"used in your saved build \"{saved.Name}\"");
    var res = new Optimizer(manifest, wishlist).Optimize(live, build, ch.Id, meta);
    if (args.Contains("--rolls"))
    {
        foreach (var r in res.Rolls.Where(r => r.IsMeta))
            Console.WriteLine($"  [meta] [{r.VerdictLabel}] {r.Item.Name} ({live.LocationName(r.Item)}) lock={r.ShouldLock} locked={r.Item.Locked}: {r.Advice}");
        Console.WriteLine($"  Would lock: {res.Rolls.Count(r => r.ShouldLock && !r.Item.Locked)} weapons");
        Console.WriteLine($"  Meta names: {string.Join(", ", meta.Keys)}");
        Console.WriteLine($"  Owned meta: {string.Join(", ", live.Items.Where(i => i.Def.IsWeapon && meta.ContainsKey(i.Name)).Select(i => i.Name).Distinct())}");
    }
    Console.WriteLine($"\nLive profile ({ch.ClassName}): {res.Actions.Count} actions, {res.Notes.Count} notes");
    foreach (var piece in res.Slots.Select(s => s.Chosen).Where(c => c is { Def.IsArmor: true }).Cast<OwnedItem>())
    {
        Console.WriteLine($"  {piece.Name} (energy {piece.EnergyUsed}/{piece.EnergyCapacity})");
        var entries = piece.Def.Sockets?.SocketEntries ?? [];
        for (var i = 0; i < entries.Count; i++)
        {
            var cats = manifest.SocketCategories(entries[i].SocketTypeHash);
            Console.WriteLine($"     [{i}] {manifest.ItemName(piece.PlugAt(i)),-32} type={entries[i].SocketTypeHash} cats={string.Join("|", cats.Take(6))}{(cats.Count > 6 ? $"|+{cats.Count - 6}" : "")} reusable={(piece.ReusablePlugs.TryGetValue(i, out var rp) ? rp.Count : 0)}");
        }
    }
    foreach (var n in res.Notes) Console.WriteLine("  note: " + n);

    if (args.Contains("--recs"))
    {
        var listings = await MetaBuildSource.GetPopularAsync(api.Http, live.Characters.Select(c => c.ClassName), false, progress);
        Console.WriteLine($"\nPopular builds: {listings.Count} ({listings.Count(l => l.Mode == GameMode.PvP)} PvP)");
        var recs = new List<Recommendation>();
        foreach (var l in listings)
        {
            var json = await MetaBuildSource.GetLoadoutJsonAsync(api.Http, l);
            if (json is null) { Console.WriteLine($"  no loadout data: {l.DimUrl}"); continue; }
            recs.Add(Recommender.Score(l, BuildImporter.Parse(json, manifest, l.DimUrl), live, manifest, wishlist));
        }
        foreach (var r in recs.OrderByDescending(r => r.Fit).Take(8))
            Console.WriteLine($"  {r.Fit:P0} {r.Plan.Name} [{r.Listing.Subclass} {r.Listing.ClassName}, {r.Listing.Mode}, #{r.Listing.PopularityRank}, tags '{r.Listing.Tags}'] have {r.Have}/{r.Total}; missing: {string.Join(", ", r.Missing)}");
    }

    if (args.Contains("--quick"))
    {
        var listings = await MetaBuildSource.GetPopularAsync(api.Http, live.Characters.Select(c => c.ClassName), false, null);
        var metaBuilds = new List<(MetaBuildListing l, BuildPlan p)>();
        foreach (var l in listings)
            if (await MetaBuildSource.GetLoadoutJsonAsync(api.Http, l) is { } j) metaBuilds.Add((l, BuildImporter.Parse(j, manifest, l.DimUrl)));

        foreach (var c in live.Characters)
        {
            var best = metaBuilds.Where(b => b.p.ClassType == c.ClassType && (wishlist.Mode == GameMode.Both || b.l.Mode == wishlist.Mode))
                .Select(b => Recommender.Score(b.l, b.p, live, manifest, wishlist)).OrderByDescending(r => r.Fit).FirstOrDefault();
            BuildPlan pick;
            string why;
            if (best is not null && best.Fit >= 0.6) { pick = best.Plan; why = $"popular build, fit {best.Fit:P0}"; }
            else
            {
                var usage = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var (l, p) in metaBuilds.Where(b => wishlist.Mode == GameMode.Both || b.l.Mode == wishlist.Mode))
                {
                    foreach (var w in p.Weapons) usage[w.Name] = usage.GetValueOrDefault(w.Name) + 1;
                    if (p.ClassType == c.ClassType) foreach (var a in p.Armor) usage[a.Name] = usage.GetValueOrDefault(a.Name) + 1;
                }
                var classBuilds = metaBuilds.Where(b => b.p.ClassType == c.ClassType && (wishlist.Mode == GameMode.Both || b.l.Mode == wishlist.Mode)).Select(b => b.p).ToList();
                pick = BestGearPlanner.Build(live, manifest, wishlist, c, usage, "Best of my gear", $"live:best:{c.Id}", classBuilds);
                why = best is null ? "no builds for mode -> best of my gear" : $"best fit only {best.Fit:P0} -> best of my gear";
                foreach (var line in pick.Explanation) Console.WriteLine($"      why: {line}");
            }
            var res2 = new Optimizer(manifest, wishlist).Optimize(live, pick, c.Id);
            Console.WriteLine($"  [{wishlist.Mode}] {c.ClassName}: {pick.Name} ({why}); {res2.Actions.Count} steps, {res2.Infuse.Count} infusions");
            Console.WriteLine($"      gear: {string.Join(", ", res2.Slots.Where(s => s.Chosen is not null && !s.Chosen.Def.IsSubclass).Select(s => $"{s.Chosen!.Name} ({s.Chosen.Power})"))}");
            if (args.Contains("--vs-equipped"))
            {
                // Each slot: what's equipped now vs what Best of my gear picked (power, stat total / roll).
                var picked = res2.Slots.Select(s => s.Chosen).OfType<OwnedItem>().Where(i => !i.Def.IsSubclass).ToList();
                foreach (var bucket in Buckets.Weapons.Concat(Buckets.Armor))
                {
                    var eq = live.Items.FirstOrDefault(i => i.CharacterId == c.Id && i.Equipped && i.BucketHash == bucket);
                    var pk = picked.FirstOrDefault(i => i.BucketHash == bucket);
                    string Desc(OwnedItem? i) => i is null ? "-" : i.Def.IsArmor ? $"{i.Name} p{i.Power} stats{i.BaseStatTotal}" : $"{i.Name} p{i.Power} {wishlist.Rate(i, manifest).Label}";
                    var same = eq is not null && pk is not null && eq.InstanceId == pk.InstanceId;
                    Console.WriteLine($"      {manifest.BucketName(bucket),-16} now: {Desc(eq),-48} pick: {(same ? "(keep)" : Desc(pk))}");
                }
            }
            if (args.Contains("--compare"))
            {
                // Old way (highest stat total per slot) vs new way, same exotic and subclass changes.
                var armorNow = res2.Slots.Select(s => s.Chosen).OfType<OwnedItem>().Where(i => i.Def.IsArmor).ToList();
                var exo = armorNow.FirstOrDefault(i => i.Def.IsExotic);
                var oldWay = live.Items.Where(i => i.Def.IsArmor && !i.Def.IsExotic && (i.Def.ClassType == c.ClassType || i.Def.ClassType == 3) && !(i.Equipped && i.CharacterId != c.Id))
                    .Where(i => exo is null || i.BucketHash != exo.BucketHash)
                    .GroupBy(i => i.BucketHash).Select(g => g.OrderByDescending(i => i.BaseStatTotal).First()).ToList();
                if (exo is not null) oldWay.Add(exo);
                var sub = pick.Subclass;
                var subOwned = sub is null ? null : live.Items.FirstOrDefault(i => i.Hash == sub.Hash && i.CharacterId == c.Id);
                var merged = subOwned?.Plugs.ToList() ?? [];
                foreach (var (idx, p) in sub?.SocketOverrides ?? []) { while (merged.Count <= idx) merged.Add(0); merged[idx] = p; }
                var changes = ArmorStatPlanner.SubclassStatChanges(merged, manifest);
                string Fmt(Dictionary<uint, int> t) => string.Join(" ", ArmorStats.All.Select(s => $"{manifest.StatName(s)[..Math.Min(4, manifest.StatName(s).Length)]}={t[s]}"));
                foreach (var g in live.Items.Where(i => i.Def.IsArmor && !i.Def.IsExotic && (i.Def.ClassType == c.ClassType || i.Def.ClassType == 3)).GroupBy(i => i.BucketHash))
                    Console.WriteLine($"      options {manifest.BucketName(g.Key)}: {string.Join("; ", g.OrderByDescending(i => i.BaseStatTotal).Select(i => $"{i.Name} [{string.Join("/", ArmorStats.All.Select(s => i.BaseStats.GetValueOrDefault(s)))}]"))}");
                Console.WriteLine($"      subclass stat changes: {string.Join(", ", ArmorStats.All.Where(s => changes[s] != 0).Select(s => $"{manifest.StatName(s)} {changes[s]:+#;-#}"))}");
                Console.WriteLine($"      old armor: {string.Join(", ", oldWay.Select(i => i.Name))} -> {Fmt(ArmorStatPlanner.Totals(oldWay, changes))}");
                Console.WriteLine($"      new armor: {string.Join(", ", armorNow.Select(i => i.Name))} -> {Fmt(ArmorStatPlanner.Totals(armorNow, changes))}");
            }
            if (args.Contains("--steps"))
            {
                foreach (var a in res2.Actions)
                {
                    var extra = a.Kind == ActionKind.InsertPlug && a.Item is not null
                        ? $"  [socket {a.SocketIndex}, now={manifest.ItemName(a.Item.PlugAt(a.SocketIndex))}, live options={(a.Item.ReusablePlugs.TryGetValue(a.SocketIndex, out var o) ? o.Count.ToString() : "none")}, in options={(o?.Contains(a.PlugHash) ?? false)}]"
                        : "";
                    Console.WriteLine($"      step: {a.Description}{extra}");
                }
                foreach (var n in res2.Notes) Console.WriteLine($"      note: {n}");
            }
        }
    }

    if (args.Contains("--editor"))
    {
        var equipped = live.Items.Where(i => i.CharacterId == ch.Id && i.Equipped).ToList();
        foreach (var piece in equipped.Where(i => i.Def.IsArmor))
        {
            var entries = piece.Def.Sockets?.SocketEntries ?? [];
            var counts = entries.Select((e, idx) => (e, idx))
                .Where(x => manifest.SocketCategories(x.e.SocketTypeHash).Any(c => c.StartsWith("enhancements.")))
                .Select(x => $"[{x.idx}] {manifest.PlugSetItems(x.e.ReusablePlugSetHash).Count} opts (set {x.e.ReusablePlugSetHash})");
            Console.WriteLine($"  editor armor {piece.Name}: {string.Join(", ", counts)}");
        }
        var sc = equipped.First(i => i.Def.IsSubclass);
        Console.WriteLine($"  editor subclass {sc.Name}: " + string.Join(", ", (sc.Def.Sockets?.SocketEntries ?? []).Select((e, idx) =>
        {
            var opts = manifest.PlugSetItems(e.ReusablePlugSetHash);
            return $"[{idx}] {opts.Count} ({manifest.Item(opts.FirstOrDefault())?.Plug?.PlugCategoryIdentifier}) now={manifest.ItemName(sc.PlugAt(idx))}";
        })));

        var custom = BuildImporter.ToDimJson("Round trip", ch.ClassType,
            equipped.Where(i => !i.Def.IsSubclass).Select(i => new BuildImporter.CustomItem(i.InstanceId, i.Hash))
                .Prepend(new BuildImporter.CustomItem(sc.InstanceId, sc.Hash, sc.Plugs.Select((p, idx) => (p, idx))
                    .Where(x => sc.ReusablePlugs.ContainsKey(x.idx) && x.p != 0).ToDictionary(x => x.idx, x => x.p))),
            equipped.Where(i => i.Def.IsArmor).SelectMany(i => i.Plugs.Where(p => manifest.Item(p)?.Plug?.PlugCategoryIdentifier?.StartsWith("enhancements.") == true
                && manifest.Item(p)?.Name.StartsWith("Empty") == false)));
        var plan = BuildImporter.Parse(custom, manifest, "custom:test");
        var rt = new Optimizer(manifest, wishlist).Optimize(live, plan, ch.Id);
        Console.WriteLine($"  round trip: {plan.Items.Count} items, {plan.ArmorMods.Count} mods -> {rt.Actions.Count} actions: {string.Join(" | ", rt.Actions.Select(a => a.Description))}");
        Console.WriteLine($"  round trip slots: {string.Join(" | ", rt.Slots.Select(s => $"{s.Slot}={s.Chosen?.Name}{(s.Chosen is not null && equipped.Contains(s.Chosen) ? " (same copy)" : "")}"))}");
    }

    if (args.Contains("--rolls"))
    {
        Console.WriteLine($"\nRolls: {res.Rolls.Count} weapons");
        foreach (var g in res.Rolls.GroupBy(r => r.VerdictLabel)) Console.WriteLine($"  {g.Key}: {g.Count()}");
        foreach (var r in res.Rolls.GroupBy(r => r.Verdict).SelectMany(g => g.Take(3)))
            Console.WriteLine($"  [{r.VerdictLabel}] {r.Item.Name} ({r.Item.Power}, {live.LocationName(r.Item)}): {r.Advice}");
    }

    if (args.Contains("--scope-check"))
    {
        // Harmless write: re-lock an item that is already locked (no change in game).
        Console.WriteLine($"Locked items: {live.Items.Count(i => i.Locked)} of {live.Items.Count}");
        var locked = live.Items.First(i => i.Locked && !i.Def.IsSubclass);
        var r = await api.PostActionAsync("/Destiny2/Actions/Items/SetLockState/",
            new { state = true, itemId = locked.InstanceId, characterId = locked.CharacterId ?? ch.Id, membershipType = membership.MembershipType });
        Console.WriteLine($"\nScope check (re-lock already-locked {locked.Name}): {(r.Success ? "OK" : r.Message)}");
    }
    return;
}

// Empty profile with one Warlock: everything should show up as missing / to farm.
var profile = new ProfileSnapshot
{
    Membership = new DestinyMembership(3, "0", "test"),
    Characters = [new CharacterInfo { Id = "1", ClassType = 2, Light = 400 }],
    Items = [],
};
var result = new Optimizer(manifest, wishlist).Optimize(profile, build, "1");
Console.WriteLine($"\nOptimizer on empty profile: {result.Slots.Count} slots, {result.Farm.Count} farm entries, {result.Actions.Count} actions, {result.Notes.Count} notes");
foreach (var s in result.Slots) Console.WriteLine($"  {s.Slot,-16} {s.Wanted,-32} {s.Status}");
foreach (var n in result.Notes) Console.WriteLine("  note: " + n);
