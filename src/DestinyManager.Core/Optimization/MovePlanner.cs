using DestinyManager.Core.Profile;

namespace DestinyManager.Core.Optimization;

/// <summary>Plans a single manual move/equip (the Inventory tab's drag and drop).</summary>
public static class MovePlanner
{
    /// <param name="targetCharacterId">Character to move to, or null for the vault.</param>
    /// <param name="equip">Equip the item once it's on the target character.</param>
    /// <param name="error">Set when the move isn't possible; the returned list is then empty.</param>
    public static List<PlannedAction> Plan(ProfileSnapshot profile, OwnedItem item, string? targetCharacterId, bool equip, out string? error)
    {
        error = null;
        var actions = new List<PlannedAction>();
        var target = targetCharacterId is null ? null : profile.Character(targetCharacterId);
        var targetName = target is null ? "the vault" : $"your {target.ClassName}";

        if (item.Def.IsSubclass)
        {
            error = "Subclasses can't be moved between characters.";
            return actions;
        }

        if (target is null && equip)
        {
            error = "Items can't be equipped in the vault.";
            return actions;
        }

        if (equip && item.Def.IsArmor && item.Def.ClassType != 3 && target!.ClassType != item.Def.ClassType)
        {
            error = $"{item.Name} is {ClassNames.Of(item.Def.ClassType)} armor; your {target.ClassName} can't equip it.";
            return actions;
        }

        var alreadyThere = item.CharacterId == targetCharacterId;
        if (alreadyThere && (!equip || item.Equipped))
        {
            if (!equip && item.Equipped && target is not null)
                error = $"{item.Name} is already equipped on {targetName}.";
            return actions;
        }

        if (!alreadyThere && item.Equipped)
        {
            error = $"{item.Name} is equipped on your {profile.LocationName(item)}. Equip something else in that slot first.";
            return actions;
        }

        if (!alreadyThere)
        {
            if (item.CharacterId is not null)
            {
                actions.Add(new PlannedAction
                {
                    Kind = ActionKind.TransferToVault,
                    Item = item,
                    CharacterId = item.CharacterId,
                    Description = $"Move {item.Name} to the vault",
                });
            }
            if (target is not null)
            {
                actions.Add(new PlannedAction
                {
                    Kind = ActionKind.TransferToCharacter,
                    Item = item,
                    CharacterId = target.Id,
                    Description = $"Move {item.Name} to {targetName}",
                });
            }
        }

        if (equip)
        {
            actions.Add(new PlannedAction
            {
                Kind = ActionKind.Equip,
                CharacterId = target!.Id,
                EquipItems = [item],
                Description = $"Equip {item.Name} on {targetName}",
            });
        }

        return actions;
    }

    /// <summary>
    /// Updates the loaded profile to match a move Bungie just confirmed, so the screen can update without
    /// reloading the whole inventory (Bungie's profile can also lag a few seconds behind a transfer).
    /// </summary>
    public static void ApplyLocally(ProfileSnapshot profile, PlannedAction action)
    {
        if (action.Status != ActionStatus.Done) return;
        switch (action.Kind)
        {
            case ActionKind.TransferToVault when action.Item is { } item:
                item.CharacterId = null;
                item.Equipped = false;
                break;
            case ActionKind.TransferToCharacter when action.Item is { } item:
                item.CharacterId = action.CharacterId;
                item.Equipped = false;
                break;
            case ActionKind.Equip:
                foreach (var item in action.EquipItems)
                {
                    foreach (var other in profile.Items.Where(i => i.CharacterId == action.CharacterId && i.BucketHash == item.BucketHash))
                        other.Equipped = false;
                    item.CharacterId = action.CharacterId;
                    item.Equipped = true;
                }
                break;
        }
    }
}
