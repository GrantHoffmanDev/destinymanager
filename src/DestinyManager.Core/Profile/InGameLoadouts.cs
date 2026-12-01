using System.Text.Json;
using DestinyManager.Core.Bungie;

namespace DestinyManager.Core.Profile;

/// <summary>One of a character's in-game loadout slots (the game's own loadouts, picked from the character screen).</summary>
public sealed record InGameLoadoutSlot(int Index, uint NameHash, uint IconHash, uint ColorHash, int ItemCount)
{
    public bool IsEmpty => ItemCount == 0;
}

/// <summary>Reads and saves the game's own loadouts. Saving copies what the character is wearing right now.</summary>
public static class InGameLoadouts
{
    public static async Task<List<InGameLoadoutSlot>> LoadAsync(BungieClient api, DestinyMembership m, string characterId, CancellationToken ct = default)
    {
        // 206: character loadouts.
        var r = await api.GetAsync($"/Destiny2/{m.MembershipType}/Profile/{m.MembershipId}/?components=206", ct: ct);
        var slots = new List<InGameLoadoutSlot>();
        if (!r.TryGetProperty("characterLoadouts", out var cl) || !cl.TryGetProperty("data", out var data)
            || !data.TryGetProperty(characterId, out var ch) || !ch.TryGetProperty("loadouts", out var loadouts)) return slots;

        var index = 0;
        foreach (var l in loadouts.EnumerateArray())
        {
            var count = l.TryGetProperty("items", out var items)
                ? items.EnumerateArray().Count(i => i.TryGetProperty("itemInstanceId", out var id) && id.GetString() is { } s && s != "0")
                : 0;
            slots.Add(new InGameLoadoutSlot(index++, Hash(l, "nameHash"), Hash(l, "iconHash"), Hash(l, "colorHash"), count));
        }
        return slots;
    }

    /// <summary>Saves what the character has equipped now (gear, subclass and mods) into a loadout slot, with this name, icon and color.</summary>
    public static Task<ActionResult> SaveAsync(BungieClient api, DestinyMembership m, string characterId, int slotIndex,
        uint nameHash, uint iconHash, uint colorHash, CancellationToken ct = default) =>
        api.PostActionAsync("/Destiny2/Actions/Loadouts/SnapshotLoadout/", new
        {
            loadoutIndex = slotIndex,
            nameHash,
            iconHash,
            colorHash,
            characterId,
            membershipType = m.MembershipType,
        }, ct);

    static uint Hash(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.TryGetUInt32(out var h) ? h : 0;
}
