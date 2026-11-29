using System.Text.Json;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Manifest;

namespace DestinyManager.Core.Profile;

public static class ProfileService
{
    // 100 profile, 102 vault, 200 characters, 201 character inventories, 205 equipment,
    // 300 instances, 304 stats, 305 sockets, 310 reusable plugs
    const string Components = "100,102,200,201,205,300,304,305,310";

    public static async Task<DestinyMembership> GetMembershipAsync(BungieClient api, CancellationToken ct = default)
    {
        var r = await api.GetAsync("/User/GetMembershipsForCurrentUser/", ct: ct);
        var memberships = r.GetProperty("destinyMemberships").EnumerateArray().ToList();
        if (memberships.Count == 0) throw new InvalidOperationException("This Bungie account has no Destiny 2 profiles.");

        var primaryId = r.TryGetProperty("primaryMembershipId", out var p) ? p.GetString() : null;
        var chosen =
            memberships.FirstOrDefault(m => Int(m, "crossSaveOverride") != 0 && Int(m, "crossSaveOverride") == Int(m, "membershipType")) is { ValueKind: JsonValueKind.Object } cs ? cs
            : memberships.FirstOrDefault(m => Str(m, "membershipId") == primaryId) is { ValueKind: JsonValueKind.Object } pm ? pm
            : memberships[0];

        var global = Str(chosen, "bungieGlobalDisplayName");
        var code = chosen.TryGetProperty("bungieGlobalDisplayNameCode", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
        var name = !string.IsNullOrEmpty(global) ? $"{global}#{code:D4}" : Str(chosen, "displayName") ?? "Guardian";

        return new DestinyMembership(Int(chosen, "membershipType"), Str(chosen, "membershipId")!, name);
    }

    public static async Task<ProfileSnapshot> LoadAsync(BungieClient api, DestinyMembership m, Manifest.Manifest manifest, CancellationToken ct = default)
    {
        var r = await api.GetAsync($"/Destiny2/{m.MembershipType}/Profile/{m.MembershipId}/?components={Components}", ct: ct);

        var characters = new List<CharacterInfo>();
        if (TryPath(r, out var chars, "characters", "data"))
        {
            foreach (var prop in chars.EnumerateObject())
            {
                characters.Add(new CharacterInfo
                {
                    Id = prop.Name,
                    ClassType = Int(prop.Value, "classType"),
                    Light = Int(prop.Value, "light"),
                    EmblemPath = Str(prop.Value, "emblemPath"),
                });
            }
        }

        TryPath(r, out var instances, "itemComponents", "instances", "data");
        TryPath(r, out var stats, "itemComponents", "stats", "data");
        TryPath(r, out var sockets, "itemComponents", "sockets", "data");
        TryPath(r, out var reusable, "itemComponents", "reusablePlugs", "data");

        var items = new List<OwnedItem>();

        void AddItems(JsonElement array, string? characterId, bool equipped)
        {
            foreach (var it in array.EnumerateArray())
            {
                var instanceId = Str(it, "itemInstanceId");
                if (instanceId is null) continue;
                var hash = UInt(it, "itemHash");
                var def = manifest.Item(hash);
                if (def is null || !(def.IsWeapon || def.IsArmor || def.IsSubclass || Buckets.Cosmetics.Contains(def.BucketHash))) continue;
                items.Add(BuildItem(manifest, def, it, instanceId, characterId, equipped, instances, stats, sockets, reusable));
            }
        }

        var inventoryShared = TryPath(r, out var vault, "profileInventory", "data", "items");
        if (inventoryShared) AddItems(vault, null, false);
        if (TryPath(r, out var inv, "characterInventories", "data"))
            foreach (var c in inv.EnumerateObject())
                if (c.Value.TryGetProperty("items", out var arr)) AddItems(arr, c.Name, false);
        if (TryPath(r, out var eq, "characterEquipment", "data"))
            foreach (var c in eq.EnumerateObject())
                if (c.Value.TryGetProperty("items", out var arr)) AddItems(arr, c.Name, true);

        return new ProfileSnapshot { Membership = m, Characters = characters, Items = items, InventoryShared = inventoryShared };
    }

    static OwnedItem BuildItem(Manifest.Manifest manifest, ItemDef def, JsonElement it, string id, string? characterId, bool equipped,
        JsonElement instances, JsonElement stats, JsonElement sockets, JsonElement reusable)
    {
        var state = Int(it, "state");
        int power = 0, energyCap = 0, energyUsed = 0;
        if (instances.ValueKind == JsonValueKind.Object && instances.TryGetProperty(id, out var inst))
        {
            if (inst.TryGetProperty("primaryStat", out var ps)) power = Int(ps, "value");
            if (inst.TryGetProperty("energy", out var en))
            {
                energyCap = Int(en, "energyCapacity");
                energyUsed = Int(en, "energyUsed");
            }
        }

        var plugs = new List<uint>();
        if (sockets.ValueKind == JsonValueKind.Object && sockets.TryGetProperty(id, out var sk) && sk.TryGetProperty("sockets", out var arr))
            foreach (var s in arr.EnumerateArray()) plugs.Add(UInt(s, "plugHash"));

        var reusablePlugs = new Dictionary<int, List<uint>>();
        if (reusable.ValueKind == JsonValueKind.Object && reusable.TryGetProperty(id, out var rp) && rp.TryGetProperty("plugs", out var byIndex))
        {
            foreach (var p in byIndex.EnumerateObject())
            {
                if (!int.TryParse(p.Name, out var index)) continue;
                reusablePlugs[index] = p.Value.EnumerateArray().Select(x => UInt(x, "plugItemHash")).Where(h => h != 0).ToList();
            }
        }

        var statValues = new Dictionary<uint, int>();
        if (stats.ValueKind == JsonValueKind.Object && stats.TryGetProperty(id, out var st) && st.TryGetProperty("stats", out var sv))
            foreach (var s in sv.EnumerateObject()) statValues[UInt(s.Value, "statHash")] = Int(s.Value, "value");

        var baseStats = new Dictionary<uint, int>();
        if (def.IsArmor)
        {
            foreach (var statHash in ArmorStats.All) baseStats[statHash] = statValues.GetValueOrDefault(statHash);
            foreach (var plugHash in plugs)
            {
                var plug = manifest.Item(plugHash);
                if (plug?.Plug?.PlugCategoryIdentifier?.StartsWith("enhancements.", StringComparison.OrdinalIgnoreCase) != true) continue;
                foreach (var inv in plug.InvestmentStats ?? [])
                    if (baseStats.ContainsKey(inv.StatTypeHash)) baseStats[inv.StatTypeHash] -= inv.Value;
            }
        }

        return new OwnedItem
        {
            InstanceId = id,
            Hash = def.Hash,
            Def = def,
            CharacterId = characterId,
            Equipped = equipped,
            Locked = (state & 1) != 0,
            Power = power,
            EnergyCapacity = energyCap,
            EnergyUsed = energyUsed,
            Plugs = plugs,
            ReusablePlugs = reusablePlugs,
            Stats = statValues,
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
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;

    static uint UInt(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number) return 0;
        if (v.TryGetUInt32(out var u)) return u;
        return v.TryGetInt64(out var l) ? unchecked((uint)l) : 0;
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString() : null;
}
