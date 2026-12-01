using System.Globalization;
using System.Text.Json;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Profile;

namespace DestinyManager.Core.Vendors;

/// <summary>One currency or material a sale costs, and how much of it you have (-1 = unknown).</summary>
public sealed record VendorCostLine(uint ItemHash, string Name, string? IconUrl, int Quantity, int Have)
{
    public bool Short => Have >= 0 && Have < Quantity;
}

/// <summary>Something a vendor is selling (or giving as a reward) right now, for the selected character.</summary>
public sealed class VendorSale
{
    public required VendorStock Vendor { get; init; }
    public required int Index { get; init; }
    public required uint ItemHash { get; init; }
    public required string Name { get; init; }
    public string? IconUrl { get; init; }
    public string? Type { get; init; }
    public int Tier { get; init; }
    public int ItemType { get; init; }
    public int ClassType { get; init; } = 3;
    public int Quantity { get; init; } = 1;
    public string Category { get; init; } = "";
    public int CategoryOrder { get; init; }
    public List<VendorCostLine> Costs { get; init; } = [];
    /// <summary>Why it can't be bought right now ("Requires Rank 10").</summary>
    public List<string> Failures { get; init; } = [];
    /// <summary>Bungie's sale status flags (VendorItemStatus): 2 = not enough currency, 4096 = already owned...</summary>
    public int SaleStatus { get; init; }
    /// <summary>Bungie's sale item state flags (VendorItemState): 4 = claimed, 128 = owned...</summary>
    public int Augments { get; init; }
    /// <summary>Collections: true = collected, false = not yet, null = not a collectible.</summary>
    public bool? Collected { get; init; }
    /// <summary>Weapons and armor: the actual roll (perks, stats), shaped like an owned item so rolls can be rated.</summary>
    public OwnedItem? Roll { get; set; }

    public bool Owned => (Augments & 128) != 0 || (Augments & 4) != 0 || (SaleStatus & 4096) != 0 || Collected == true;
    public bool CanAfford => Costs.All(c => !c.Short) && (SaleStatus & 2) == 0;
    public bool Free => Costs.Count == 0;
    public bool IsExotic => Tier == Tiers.Exotic;
    public bool IsWeapon => ItemType == ItemTypes.Weapon;
    public bool IsArmor => ItemType == ItemTypes.Armor;
    public int StatTotal => Roll is null ? 0 : ArmorStats.All.Sum(s => Roll.BaseStats.GetValueOrDefault(s));
}

/// <summary>A vendor and what it has for the selected character right now.</summary>
public sealed class VendorStock
{
    public required VendorInfo Info { get; init; }
    /// <summary>The vendor group shown in the game ("Tower"); empty for Bungie's hidden sub-menus.</summary>
    public string Group { get; set; } = "";
    public int GroupOrder { get; set; }
    public string? Location { get; set; }
    public DateTimeOffset? NextRefresh { get; init; }
    public List<VendorSale> Sales { get; } = [];
    public string Name => Info.Name;
    public uint Hash => Info.Hash;
    public bool IsXur => VendorService.XurHashes.Contains(Hash) || Name.StartsWith("Xûr", StringComparison.OrdinalIgnoreCase) || Name.Equals("Xur", StringComparison.OrdinalIgnoreCase);
    /// <summary>Xûr or one of his sub-menus (Strange Gear Offers, where his exotics are).</summary>
    public bool IsXurShop => IsXur || Hash is 3751514131 or 537912098 || Name.Contains("Strange Offers", StringComparison.OrdinalIgnoreCase) || Name.Contains("Strange Gear", StringComparison.OrdinalIgnoreCase);
}

public sealed class VendorSnapshot
{
    public required string CharacterId { get; init; }
    public required List<VendorStock> Vendors { get; init; }
    /// <summary>Currencies and materials you have (Glimmer, Bright Dust, Engrams...): item hash → amount.</summary>
    public Dictionary<uint, int> Currencies { get; init; } = [];
    public DateTimeOffset LoadedAt { get; init; } = DateTimeOffset.Now;
    public VendorStock? Xur => Vendors.FirstOrDefault(v => v.IsXur);
}

public static class VendorService
{
    public static readonly uint[] XurHashes = [2190858386, 3442679730];

    // 400 vendors, 401 categories, 402 sales, 300 instances, 304 stats, 305 sockets, 310 reusable plugs, 600 currency lookups
    const string Components = "400,401,402,300,304,305,310,600";

    /// <summary>
    /// Reads every vendor for the character, live. Bungie's API can only read vendors: buying has to be done in the game.
    /// </summary>
    public static async Task<VendorSnapshot> LoadAsync(BungieClient api, DestinyMembership m, string characterId,
        VendorDataService.Index data, Manifest.Manifest manifest, CancellationToken ct = default)
    {
        var vendorsTask = api.GetAsync($"/Destiny2/{m.MembershipType}/Profile/{m.MembershipId}/Character/{characterId}/Vendors/?components={Components}&filter=0", ct: ct);
        var collectiblesTask = LoadCollectiblesAsync(api, m, characterId, ct);
        var r = await vendorsTask;
        var collectibles = await collectiblesTask;

        var currencies = new Dictionary<uint, int>();
        if (TryPath(r, out var quantities, "currencyLookups", "data", "itemQuantities") && quantities.ValueKind == JsonValueKind.Object)
            foreach (var q in quantities.EnumerateObject())
                if (uint.TryParse(q.Name, out var h) && q.Value.TryGetInt32(out var n)) currencies[h] = n;

        // Vendor groups, in Bungie's order (Tower, Destinations...).
        var groupOf = new Dictionary<uint, (string Name, int Order)>();
        if (TryPath(r, out var groups, "vendorGroups", "data", "groups") && groups.ValueKind == JsonValueKind.Array)
        {
            var order = 0;
            foreach (var g in groups.EnumerateArray())
            {
                var gh = UInt(g, "vendorGroupHash");
                var name = data.Groups.GetValueOrDefault(gh)?.Name ?? "Other";
                if (g.TryGetProperty("vendorHashes", out var hashes))
                    foreach (var vh in hashes.EnumerateArray())
                        if (vh.TryGetUInt32(out var v)) groupOf.TryAdd(v, (name, order));
                order++;
            }
        }

        TryPath(r, out var vendorsData, "vendors", "data");
        TryPath(r, out var categories, "categories", "data");
        TryPath(r, out var sales, "sales", "data");
        TryPath(r, out var itemComponents, "itemComponents");

        var result = new List<VendorStock>();
        if (vendorsData.ValueKind != JsonValueKind.Object) return new VendorSnapshot { CharacterId = characterId, Vendors = result, Currencies = currencies };

        foreach (var vp in vendorsData.EnumerateObject())
        {
            if (!uint.TryParse(vp.Name, out var vendorHash) || !data.Vendors.TryGetValue(vendorHash, out var info)) continue;
            var v = vp.Value;
            if (v.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.False) continue;

            var locationIndex = Int(v, "vendorLocationIndex");
            string? location = locationIndex >= 0 && locationIndex < info.Locations.Count ? data.Place(info.Locations[locationIndex]) : null;
            DateTimeOffset? refresh = DateTimeOffset.TryParse(Str(v, "nextRefreshDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
                && d < DateTimeOffset.UtcNow.AddDays(60) ? d : null;
            var (group, groupOrder) = groupOf.TryGetValue(vendorHash, out var go) ? go : ("", int.MaxValue);
            var stock = new VendorStock { Info = info, Group = group, GroupOrder = groupOrder, Location = location, NextRefresh = refresh };

            // Which section each sale is in, and the sections' order.
            var categoryOf = new Dictionary<int, (string Title, int Order)>();
            if (categories.ValueKind == JsonValueKind.Object && categories.TryGetProperty(vp.Name, out var vc) && vc.TryGetProperty("categories", out var list))
            {
                var order = 0;
                foreach (var c in list.EnumerateArray())
                {
                    var title = info.Categories.GetValueOrDefault(Int(c, "displayCategoryIndex")) ?? "";
                    if (c.TryGetProperty("itemIndexes", out var idx))
                        foreach (var i in idx.EnumerateArray())
                            if (i.TryGetInt32(out var ii)) categoryOf.TryAdd(ii, (title, order));
                    order++;
                }
            }

            JsonElement components = default;
            if (itemComponents.ValueKind == JsonValueKind.Object) itemComponents.TryGetProperty(vp.Name, out components);

            if (sales.ValueKind == JsonValueKind.Object && sales.TryGetProperty(vp.Name, out var vs) && vs.TryGetProperty("saleItems", out var saleItems))
            {
                foreach (var sp in saleItems.EnumerateObject())
                {
                    var s = sp.Value;
                    var index = int.TryParse(sp.Name, out var ix) ? ix : Int(s, "vendorItemIndex");
                    var itemHash = UInt(s, "itemHash");
                    var item = data.Item(itemHash);
                    var def = manifest.Item(itemHash);
                    var name = item?.Name ?? def?.Name;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    var costs = new List<VendorCostLine>();
                    if (s.TryGetProperty("costs", out var cs) && cs.ValueKind == JsonValueKind.Array)
                        foreach (var c in cs.EnumerateArray())
                        {
                            var ch = UInt(c, "itemHash");
                            var qty = Int(c, "quantity");
                            if (ch == 0 || qty <= 0) continue;
                            var ci = data.Item(ch);
                            costs.Add(new VendorCostLine(ch, ci?.Name ?? manifest.Item(ch)?.Name ?? "Currency", ci?.IconUrl ?? manifest.Item(ch)?.IconUrl,
                                qty, currencies.TryGetValue(ch, out var have) ? have : -1));
                        }

                    var failures = new List<string>();
                    if (s.TryGetProperty("failureIndexes", out var fi) && fi.ValueKind == JsonValueKind.Array)
                        foreach (var f in fi.EnumerateArray())
                            if (f.TryGetInt32(out var fx) && fx >= 0 && fx < info.FailureStrings.Count && !string.IsNullOrWhiteSpace(info.FailureStrings[fx]))
                                failures.Add(info.FailureStrings[fx]);

                    var collectibleHash = item?.CollectibleHash ?? def?.CollectibleHash;
                    bool? collected = collectibleHash is { } colh && collectibles.TryGetValue(colh, out var state) ? (state & 1) == 0 : null;
                    var (category, categoryOrder) = categoryOf.TryGetValue(index, out var co) ? co : ("", int.MaxValue);

                    stock.Sales.Add(new VendorSale
                    {
                        Vendor = stock,
                        Index = index,
                        ItemHash = itemHash,
                        Name = name,
                        IconUrl = item?.IconUrl ?? def?.IconUrl,
                        Type = item?.Type ?? def?.ItemTypeDisplayName,
                        Tier = item?.Tier ?? def?.Inventory?.TierType ?? 0,
                        ItemType = item?.ItemType ?? def?.ItemType ?? 0,
                        ClassType = item?.ClassType ?? def?.ClassType ?? 3,
                        Quantity = Math.Max(1, Int(s, "quantity")),
                        Category = category,
                        CategoryOrder = categoryOrder,
                        Costs = costs,
                        Failures = failures.Distinct().ToList(),
                        SaleStatus = Int(s, "saleStatus"),
                        Augments = Int(s, "augments"),
                        Collected = collected,
                        Roll = def is not null && (def.IsWeapon || def.IsArmor) ? BuildRoll(def, vendorHash, index, components) : null,
                    });
                }
            }

            if (stock.Sales.Count > 0) result.Add(stock);
        }

        // Bungie also sends its hidden sub-menus (per-season kiosks, fragment and aspect menus...). Keep only what the game
        // shows, plus Xûr's offers (with Xûr) and the Monument's exotic kiosks (as their own group).
        var xur = result.FirstOrDefault(v => v.IsXur);
        var towerOrder = result.Where(v => v.Group == "Tower").Select(v => v.GroupOrder).DefaultIfEmpty(int.MaxValue - 1).First();
        foreach (var v in result.Where(v => v.Group.Length == 0))
        {
            if (v.IsXurShop && xur is not null) (v.Group, v.GroupOrder, v.Location) = (xur.Group, xur.GroupOrder, xur.Location);
            else if (v.Info.Subtitle == "Exotic Archive") (v.Group, v.GroupOrder) = ("Monument to Lost Lights", towerOrder);
        }
        result.RemoveAll(v => v.Group.Length == 0);

        result = result.OrderBy(v => v.GroupOrder).ThenBy(v => v.Group).ThenBy(v => v.IsXur ? 0 : v.IsXurShop ? 1 : 2).ToList();

        // Bungie leaves item details (perks, stats, Power) out of the all-vendors call, so read them per vendor, only for
        // vendors selling weapons or armor (not the Monument's kiosks, whose items have no roll yet), a few at a time.
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(result.Where(v => v.Group != "Monument to Lost Lights" && v.Sales.Any(s => s.Roll is not null)).Select(async v =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var vr = await api.GetAsync($"/Destiny2/{m.MembershipType}/Profile/{m.MembershipId}/Character/{characterId}/Vendors/{v.Hash}/?components=300,304,305,310", ct: ct);
                if (vr.TryGetProperty("itemComponents", out var ic))
                    foreach (var s in v.Sales.Where(s => s.Roll is not null))
                        s.Roll = BuildRoll(s.Roll!.Def, v.Hash, s.Index, ic);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Perks and stats are extra detail; the vendor still shows without them.
            }
            finally
            {
                gate.Release();
            }
        }));

        return new VendorSnapshot { CharacterId = characterId, Vendors = result, Currencies = currencies };
    }

    /// <summary>Collectible hash → state (1 = not acquired), account-wide and for the character.</summary>
    static async Task<Dictionary<uint, int>> LoadCollectiblesAsync(BungieClient api, DestinyMembership m, string characterId, CancellationToken ct)
    {
        var states = new Dictionary<uint, int>();
        try
        {
            var r = await api.GetAsync($"/Destiny2/{m.MembershipType}/Profile/{m.MembershipId}/?components=800", ct: ct);
            void Add(JsonElement collectibles)
            {
                if (collectibles.ValueKind != JsonValueKind.Object) return;
                foreach (var c in collectibles.EnumerateObject())
                    if (uint.TryParse(c.Name, out var h))
                    {
                        var st = Int(c.Value, "state");
                        // Acquired anywhere counts: keep the lowest "not acquired" bit.
                        states[h] = states.TryGetValue(h, out var old) ? old & st : st;
                    }
            }
            if (TryPath(r, out var pc, "profileCollectibles", "data", "collectibles")) Add(pc);
            if (TryPath(r, out var cc, "characterCollectibles", "data", characterId, "collectibles")) Add(cc);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Collected marks are a nice-to-have; vendors still show without them.
        }
        return states;
    }

    /// <summary>A vendor weapon's or armor piece's roll, shaped like an owned item (for roll ratings and stat totals).</summary>
    static OwnedItem BuildRoll(ItemDef def, uint vendorHash, int index, JsonElement components)
    {
        var key = index.ToString(CultureInfo.InvariantCulture);
        var plugs = new List<uint>();
        if (TryPath(components, out var sk, "sockets", "data", key, "sockets"))
            foreach (var s in sk.EnumerateArray()) plugs.Add(UInt(s, "plugHash"));

        var reusable = new Dictionary<int, List<uint>>();
        if (TryPath(components, out var rp, "reusablePlugs", "data", key, "plugs"))
            foreach (var p in rp.EnumerateObject())
                if (int.TryParse(p.Name, out var si))
                    reusable[si] = p.Value.EnumerateArray().Select(x => UInt(x, "plugItemHash")).Where(h => h != 0).ToList();

        var stats = new Dictionary<uint, int>();
        if (TryPath(components, out var st, "stats", "data", key, "stats"))
            foreach (var s in st.EnumerateObject()) stats[UInt(s.Value, "statHash")] = Int(s.Value, "value");

        var power = TryPath(components, out var inst, "instances", "data", key, "primaryStat") ? Int(inst, "value") : 0;
        var baseStats = def.IsArmor ? ArmorStats.All.ToDictionary(h => h, h => stats.GetValueOrDefault(h)) : [];

        return new OwnedItem
        {
            InstanceId = $"vendor-{vendorHash}-{index}",
            Hash = def.Hash,
            Def = def,
            CharacterId = null,
            Power = power,
            Plugs = plugs,
            ReusablePlugs = reusable,
            Stats = stats,
            BaseStats = baseStats,
        };
    }

    static bool TryPath(JsonElement root, out JsonElement result, params string[] path)
    {
        result = root;
        foreach (var segment in path)
        {
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty(segment, out result))
            {
                result = default;
                return false;
            }
        }
        return true;
    }

    static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : name == "vendorLocationIndex" ? -1 : 0;

    static uint UInt(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number) return 0;
        if (v.TryGetUInt32(out var u)) return u;
        return v.TryGetInt64(out var l) ? unchecked((uint)l) : 0;
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>When Xûr next arrives: Friday's weekly reset (17:00 UTC).</summary>
    public static DateTimeOffset NextXurArrival(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        var friday = new DateTimeOffset(utc.Year, utc.Month, utc.Day, 17, 0, 0, TimeSpan.Zero);
        while (friday.DayOfWeek != DayOfWeek.Friday || friday <= utc) friday = friday.AddDays(1);
        return friday;
    }
}
