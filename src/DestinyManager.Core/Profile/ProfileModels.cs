using DestinyManager.Core.Manifest;

namespace DestinyManager.Core.Profile;

public sealed record DestinyMembership(int MembershipType, string MembershipId, string DisplayName);

public sealed class CharacterInfo
{
    public required string Id { get; init; }
    public required int ClassType { get; init; }
    public int Light { get; init; }
    public string? EmblemPath { get; init; }

    public string ClassName => ClassNames.Of(ClassType);
    public string Display => $"{ClassName}  ({Light})";
}

public static class ClassNames
{
    public static string Of(int classType) => classType switch
    {
        0 => "Titan",
        1 => "Hunter",
        2 => "Warlock",
        _ => "Any class",
    };
}

/// <summary>One instanced weapon, armor piece or subclass the player owns.</summary>
public sealed class OwnedItem
{
    public required string InstanceId { get; init; }
    public required uint Hash { get; init; }
    public required ItemDef Def { get; init; }

    /// <summary>Character holding the item, or null when it is in the vault. Updated in place after a manual move.</summary>
    public string? CharacterId { get; set; }
    public bool Equipped { get; set; }
    public bool Locked { get; set; }
    public int Power { get; init; }
    public int EnergyCapacity { get; init; }
    public int EnergyUsed { get; init; }

    /// <summary>Plug currently inserted in each socket index (0 = empty / unknown).</summary>
    public List<uint> Plugs { get; init; } = [];

    /// <summary>Plugs that can be inserted per socket index (rolled perk options, unlocked subclass options, etc.).</summary>
    public Dictionary<int, List<uint>> ReusablePlugs { get; init; } = [];

    /// <summary>Plugs listed in ReusablePlugs that Bungie says can't be inserted yet (e.g. ornaments not unlocked).</summary>
    public HashSet<uint> LockedPlugs { get; init; } = [];

    /// <summary>Current stat values (armor stats include mod bonuses).</summary>
    public Dictionary<uint, int> Stats { get; init; } = [];

    /// <summary>Armor stats with armor-mod bonuses removed.</summary>
    public Dictionary<uint, int> BaseStats { get; init; } = [];

    public string Name => Def.Name;
    public uint BucketHash => Def.BucketHash;
    public bool InVault => CharacterId is null;
    public int BaseStatTotal => ArmorStats.All.Sum(s => BaseStats.GetValueOrDefault(s));

    public uint PlugAt(int socketIndex) => socketIndex >= 0 && socketIndex < Plugs.Count ? Plugs[socketIndex] : 0;

    public IEnumerable<uint> AllAvailablePlugs() =>
        Plugs.Where(p => p != 0).Concat(ReusablePlugs.Values.SelectMany(v => v));

    public override string ToString() => Power > 0 && !Def.IsSubclass ? $"{Name} ({Power})" : Name;
}

public sealed class ProfileSnapshot
{
    public required DestinyMembership Membership { get; init; }
    public required List<CharacterInfo> Characters { get; init; }
    public required List<OwnedItem> Items { get; init; }
    public DateTimeOffset LoadedAt { get; init; } = DateTimeOffset.Now;

    /// <summary>False when Bungie withheld the vault and character inventories (missing OAuth scope).</summary>
    public bool InventoryShared { get; init; } = true;

    /// <summary>Unlocked plugs in account-wide plug sets (shaders, ornaments...): plug set hash → plugs that can be inserted.</summary>
    public Dictionary<uint, List<uint>> PlugSets { get; init; } = [];

    /// <summary>The same per character: character id → plug set hash → plugs that can be inserted.</summary>
    public Dictionary<string, Dictionary<uint, List<uint>>> CharacterPlugSets { get; init; } = [];

    /// <summary>Unlocked plugs in a plug set for this character (account-wide ones plus the character's own).</summary>
    public IEnumerable<uint> UnlockedPlugs(uint plugSetHash, string? characterId)
    {
        var shared = PlugSets.GetValueOrDefault(plugSetHash) ?? [];
        var own = characterId is not null && CharacterPlugSets.TryGetValue(characterId, out var sets) ? sets.GetValueOrDefault(plugSetHash) ?? [] : [];
        return shared.Concat(own);
    }

    public CharacterInfo? Character(string? id) => Characters.FirstOrDefault(c => c.Id == id);

    public string LocationName(OwnedItem item) =>
        item.CharacterId is null ? "Vault" : Character(item.CharacterId)?.ClassName ?? "Character";
}
