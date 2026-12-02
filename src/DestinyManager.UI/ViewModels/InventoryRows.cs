using System.Collections.ObjectModel;
using DestinyManager.Core.Profile;

namespace DestinyManager.App.ViewModels;

/// <summary>One item icon in the Inventory tab.</summary>
public sealed record ItemTile(OwnedItem Item, string? IconUrl, string Power, string ToolTip, bool IsExotic, string Badge = "", string Tier = "")
{
    public bool HasBadge => Badge.Length > 0;
    /// <summary>Weapon tier letter (S, A, B, C) from live usage; empty when not in the meta.</summary>
    public bool HasTier => Tier.Length > 0;
    public bool IsTierS => Tier == "S";
    public bool IsTierA => Tier == "A";
    public bool HasPower => Power.Length > 0;
    /// <summary>Meta highlight is on and this weapon is in that mode's meta.</summary>
    public bool Highlighted { get; init; }
    /// <summary>Meta highlight is on and this item isn't a meta weapon for that mode.</summary>
    public bool Faded { get; init; }
}

/// <summary>One meta build in the Recommendations tab.</summary>
public sealed record RecRow(
    DestinyManager.Core.Optimization.Recommendation Rec,
    string Title,
    string Subtitle,
    string FitText,
    string Advice,
    string OwnedText,
    string MissingText,
    string? IconUrl)
{
    public bool HasMissing => MissingText.Length > 0;
    public string DimUrl => Rec.Listing.DimUrl;
}

/// <summary>One weapon in the Rolls tab.</summary>
public sealed record RollRow(string Name, string Detail, string Grade, string Verdict, string Advice, string? IconUrl, string Badge);

/// <summary>Column header: a character or the vault.</summary>
public sealed record InventoryColumn(string Title, string? EmblemUrl, string? CharacterId, double Width);

/// <summary>One slot (bucket) for one character or the vault.</summary>
public sealed class BucketCell
{
    public required uint BucketHash { get; init; }
    public required string? CharacterId { get; init; }
    public required double Width { get; init; }

    /// <summary>"Warlock" or "Vault": shown above the cell in the phone layout, where cells are stacked.</summary>
    public string Title { get; init; } = "";
    public bool IsVault => CharacterId is null;
    public bool IsCharacter => CharacterId is not null;
    public ItemTile? Equipped { get; init; }
    public bool HasEquipped => Equipped is not null;
    public ObservableCollection<ItemTile> Items { get; } = [];
}

/// <summary>One row of the Inventory tab: a gear slot across every character, plus the vault (which fills the rest of the width).</summary>
public sealed class BucketRow
{
    public required string Name { get; init; }
    public ObservableCollection<BucketCell> Cells { get; } = [];
    public BucketCell? Vault { get; set; }
}
