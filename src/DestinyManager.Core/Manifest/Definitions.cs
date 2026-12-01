using System.Text.Json.Serialization;
using DestinyManager.Core.Bungie;

namespace DestinyManager.Core.Manifest;

// Slimmed-down manifest definitions. Only the fields this app uses are deserialized;
// everything else in Bungie's (very large) JSON is skipped.

public static class ItemTypes
{
    public const int Armor = 2;
    public const int Weapon = 3;
    public const int Subclass = 16;
    public const int Mod = 19;
    public const int Emblem = 14;
    public const int Ship = 21;
    public const int Vehicle = 22;
    public const int Ghost = 24;

    public static bool IsCosmetic(int type) => type is Emblem or Ship or Vehicle or Ghost;
}

public static class Tiers
{
    public const int Legendary = 5;
    public const int Exotic = 6;
}

public static class Buckets
{
    public const uint Kinetic = 1498876634;
    public const uint Energy = 2465295065;
    public const uint Power = 953998645;
    public const uint Helmet = 3448274439;
    public const uint Gauntlets = 3551918588;
    public const uint Chest = 14239492;
    public const uint Legs = 20886954;
    public const uint ClassItem = 1585787867;
    public const uint Subclass = 3284755031;
    public const uint Ghost = 4023194814;
    public const uint Vehicle = 2025709351;
    public const uint Ship = 284967655;
    public const uint Emblem = 4274335291;

    public static readonly uint[] Weapons = [Kinetic, Energy, Power];
    public static readonly uint[] Armor = [Helmet, Gauntlets, Chest, Legs, ClassItem];
    /// <summary>Gear with no stats that the Inventory tab still lets you move and equip.</summary>
    public static readonly uint[] Cosmetics = [Ghost, Vehicle, Ship, Emblem];
}

/// <summary>The six armor stats (renamed in Armor 3.0; hashes are unchanged).</summary>
public static class ArmorStats
{
    public static readonly uint[] All = [2996146975, 392767087, 1943323491, 1735777505, 144602215, 4244567218];
}

public sealed class DisplayProperties
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string? Icon { get; set; }
}

public sealed class InventoryBlock
{
    public uint BucketTypeHash { get; set; }
    public int TierType { get; set; }
}

public sealed class EquippingBlock
{
    public uint EquipmentSlotTypeHash { get; set; }
    public uint? EquipableItemSetHash { get; set; }
}

public sealed class EnergyCostBlock
{
    public int EnergyCost { get; set; }
}

public sealed class EnergyCapacityBlock
{
    public int CapacityValue { get; set; }
}

public sealed class PlugBlock
{
    public string? PlugCategoryIdentifier { get; set; }
    public uint PlugCategoryHash { get; set; }
    public EnergyCostBlock? EnergyCost { get; set; }

    /// <summary>On subclass aspects: how many fragment slots the aspect provides.</summary>
    public EnergyCapacityBlock? EnergyCapacity { get; set; }
}

public sealed class SocketEntry
{
    public uint SocketTypeHash { get; set; }
    public uint SingleInitialItemHash { get; set; }
    public uint? ReusablePlugSetHash { get; set; }
}

public sealed class PlugSetItem
{
    public uint PlugItemHash { get; set; }
    public bool CurrentlyCanRoll { get; set; }
}

public sealed class PlugSetDef
{
    public uint Hash { get; set; }
    public List<PlugSetItem> ReusablePlugItems { get; set; } = [];
}

public sealed class SocketsBlock
{
    public List<SocketEntry> SocketEntries { get; set; } = [];
}

public sealed class InvestmentStat
{
    public uint StatTypeHash { get; set; }
    public int Value { get; set; }
}

public sealed class ItemDef
{
    public uint Hash { get; set; }
    public DisplayProperties DisplayProperties { get; set; } = new();
    public string? ItemTypeDisplayName { get; set; }
    public int ItemType { get; set; }
    public int ItemSubType { get; set; }
    public int ClassType { get; set; } = 3;
    public InventoryBlock? Inventory { get; set; }
    /// <summary>Bungie's preview picture. Kept only for ornaments (in cosmetics.json); left out of the main item data.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Screenshot { get; set; }
    public EquippingBlock? EquippingBlock { get; set; }
    public uint? CollectibleHash { get; set; }
    public PlugBlock? Plug { get; set; }
    public SocketsBlock? Sockets { get; set; }
    public List<InvestmentStat>? InvestmentStats { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Redacted { get; set; }

    // Quests and bounties only: read from Bungie's data to build the Guide's file (ProgressData), never kept in the item data.
    public List<string>? TraitIds { get; set; }
    public SetDataBlock? SetData { get; set; }
    public ObjectivesBlock? Objectives { get; set; }

    [JsonIgnore] public string Name => DisplayProperties.Name;
    [JsonIgnore] public string? IconUrl => string.IsNullOrEmpty(DisplayProperties.Icon) ? null : BungieClient.Root + DisplayProperties.Icon;
    [JsonIgnore] public bool IsWeapon => ItemType == ItemTypes.Weapon;
    [JsonIgnore] public bool IsArmor => ItemType == ItemTypes.Armor;
    [JsonIgnore] public bool IsSubclass => ItemType == ItemTypes.Subclass;
    [JsonIgnore] public bool IsExotic => Inventory?.TierType == Tiers.Exotic;
    [JsonIgnore] public uint BucketHash => Inventory?.BucketTypeHash ?? 0;
    [JsonIgnore] public uint? SetHash => EquippingBlock?.EquipableItemSetHash is > 0 ? EquippingBlock.EquipableItemSetHash : null;
    [JsonIgnore] public int EnergyCost => Plug?.EnergyCost?.EnergyCost ?? 0;
}

public sealed class CollectibleDef
{
    public uint Hash { get; set; }
    public string? SourceString { get; set; }
}

public sealed class NamedDef
{
    public uint Hash { get; set; }
    public DisplayProperties DisplayProperties { get; set; } = new();
}

public sealed class PlugWhitelistEntry
{
    public uint CategoryHash { get; set; }
    public string CategoryIdentifier { get; set; } = "";
}

public sealed class SocketTypeDef
{
    public uint Hash { get; set; }
    public List<PlugWhitelistEntry> PlugWhitelist { get; set; } = [];
}

public sealed class VendorItemEntry
{
    public uint ItemHash { get; set; }
}

public sealed class VendorDef
{
    public uint Hash { get; set; }
    public DisplayProperties DisplayProperties { get; set; } = new();
    public List<VendorItemEntry> ItemList { get; set; } = [];
}

/// <summary>A quest step's place in its quest line.</summary>
public sealed class SetDataBlock
{
    public List<SetDataItem> ItemList { get; set; } = [];
    public string? QuestLineName { get; set; }
    public string? QuestStepSummary { get; set; }
}

public sealed class SetDataItem
{
    public uint ItemHash { get; set; }
}

public sealed class ObjectivesBlock
{
    public List<uint> ObjectiveHashes { get; set; } = [];
}
