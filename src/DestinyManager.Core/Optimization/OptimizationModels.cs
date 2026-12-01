using DestinyManager.Core.Profile;

namespace DestinyManager.Core.Optimization;

public enum ActionKind
{
    TransferToVault,
    TransferToCharacter,
    Equip,
    InsertPlug,
    Lock,
    Unlock,
}

public enum ActionStatus
{
    Pending,
    Running,
    Done,
    Failed,
    Skipped,
}

/// <summary>One Bungie API call the optimizer wants to make.</summary>
public sealed class PlannedAction
{
    public required ActionKind Kind { get; init; }
    public required string Description { get; init; }
    public OwnedItem? Item { get; init; }

    /// <summary>For transfers to vault: the character the item is leaving. Otherwise the character the item is on.</summary>
    public string? CharacterId { get; init; }

    public int SocketIndex { get; init; }
    public uint PlugHash { get; init; }
    public List<OwnedItem> EquipItems { get; init; } = [];

    public ActionStatus Status { get; set; } = ActionStatus.Pending;
    public string? Result { get; set; }
}

public sealed record SlotResult(string Slot, string Wanted, OwnedItem? Chosen, string Status, string? IconUrl, bool Ok);

public sealed record FarmEntry(string Item, string Reason, string Where, string? IconUrl, string? Link);

public sealed record DismantleEntry(OwnedItem Item, string Reason, bool ReviewOnly);

public sealed record InfuseEntry(OwnedItem Target, OwnedItem Fuel, string Note);

public sealed record SubclassChoice(string Group, string Name, string? IconUrl, bool Unlocked);

public sealed class OptimizationResult
{
    public CharacterInfo? Character { get; init; }
    public List<SlotResult> Slots { get; } = [];
    public List<SubclassChoice> SubclassChoices { get; } = [];
    public List<string> ModSummary { get; } = [];
    public List<PlannedAction> Actions { get; } = [];
    public List<FarmEntry> Farm { get; } = [];
    public List<DismantleEntry> Dismantle { get; } = [];
    public List<InfuseEntry> Infuse { get; } = [];
    public List<WeaponReview> Rolls { get; } = [];
    public List<string> Notes { get; } = [];
}
