using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DestinyManager.Core.Optimization;
using DestinyManager.Core.Profile;

namespace DestinyManager.App.ViewModels;

/// <summary>One choice in an item's tap menu ("Equip on Warlock", "Move to vault", "Lock").</summary>
public sealed record ItemChoice(string Label, Func<Task> Run, bool Primary = false);

// Phones: tapping an item opens a menu with its details and what you can do with it, in place of
// drag-and-drop (awkward by finger) and the hover tooltip (phones have no hover).
public partial class MainViewModel
{
    /// <summary>The item's details: the same lines as its desktop tooltip, without the mouse instructions.</summary>
    public static string ItemDetails(ItemTile tile) =>
        string.Join("\n", tile.ToolTip.Split('\n').Skip(1).Where(l => !l.StartsWith("Drag to move", StringComparison.Ordinal)));

    public IReadOnlyList<ItemChoice> ItemChoices(OwnedItem item)
    {
        var choices = new List<ItemChoice>();
        if (_profile is null) return choices;
        var selected = SelectedCharacter;
        var isGear = item.Def.IsWeapon || item.Def.IsArmor;

        // Equip: on the selected character first (it can only be worn by its class), then on the one holding it.
        if (selected is not null && !(item.Equipped && item.CharacterId == selected.Id) && FitsClass(item, selected))
            choices.Add(new ItemChoice($"Equip on {selected.ClassName}", () => MoveItemAsync(item, selected.Id, equip: true), Primary: true));
        if (item.CharacterId is { } holder && holder != selected?.Id && !item.Equipped
            && _profile.Character(holder) is { } holding && FitsClass(item, holding))
            choices.Add(new ItemChoice($"Equip on {holding.ClassName}", () => MoveItemAsync(item, holder, equip: true)));

        foreach (var c in _profile.Characters.Where(c => c.Id != item.CharacterId))
            choices.Add(new ItemChoice($"Move to {c.ClassName}", () => MoveItemAsync(item, c.Id, equip: false)));
        if (!item.InVault && !item.Equipped)
            choices.Add(new ItemChoice("Move to vault", () => MoveItemAsync(item, null, equip: false)));

        if (isGear)
            choices.Add(item.Locked
                ? new ItemChoice("Unlock", () => SetItemLockAsync(item, false))
                : new ItemChoice("Lock (so it can't be dismantled)", () => SetItemLockAsync(item, true)));
        return choices;
    }

    /// <summary>Class armor only goes on its own class; weapons and everything else fit anyone.</summary>
    static bool FitsClass(OwnedItem item, CharacterInfo c) => item.Def.ClassType is 3 || item.Def.ClassType == c.ClassType || !item.Def.IsArmor;

    public async Task SetItemLockAsync(OwnedItem item, bool locked)
    {
        if (_profile is null || _api is null || _membership is null) return;
        await RunBusy(async () =>
        {
            var action = new PlannedAction
            {
                Kind = locked ? ActionKind.Lock : ActionKind.Unlock,
                Item = item,
                CharacterId = item.CharacterId ?? SelectedCharacter?.Id ?? _profile.Characters.FirstOrDefault()?.Id,
                Description = $"{(locked ? "Lock" : "Unlock")} {item.Name}",
            };
            await new ActionExecutor(_api, _membership).RunAsync([action], null);
            if (action.Status == ActionStatus.Done) item.Locked = locked;
            BuildInventory();
            Status = action.Status == ActionStatus.Done ? $"{action.Description}: done." : $"{action.Description} failed: {action.Result}";
        });
    }
}
