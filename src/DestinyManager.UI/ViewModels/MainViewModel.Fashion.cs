using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DestinyManager.Core.Cosmetics;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Optimization;
using DestinyManager.Core.Profile;

namespace DestinyManager.App.ViewModels;

/// <summary>One gear slot's look: shader and ornament (either may be missing).</summary>
public sealed record LookRow(string Slot, string? ItemName, string? ItemIcon, string ShaderName, string? ShaderIcon, string OrnamentName, string? OrnamentIcon);

/// <summary>An in-game loadout slot, name, icon or color to pick from.</summary>
public sealed record InGameChoice(uint Hash, int Index, string Label, string? ImageUrl)
{
    public override string ToString() => Label;
}

// Gear › Fashion (shaders, ornaments and emblems) and Save as in-game loadout. Both need the shader, ornament
// and loadout-name data (cosmetics.json), which only downloads the first time one of them is used.
public partial class MainViewModel
{
    // ------------------------------------------------------------ Fashion

    public ObservableCollection<LookRow> BuildLook { get; } = [];
    public ObservableCollection<LookRow> WornLook { get; } = [];
    public ObservableCollection<BucketRow> EmblemRows { get; } = [];
    [ObservableProperty] public partial bool HasBuildLook { get; set; }
    [ObservableProperty] public partial string BuildLookTitle { get; set; } = "";
    [ObservableProperty] public partial string FashionStatus { get; set; } = "";

    CosmeticDataService.Index? _cosmetics;
    bool _fashionWanted;

    /// <summary>Called when Gear › Fashion opens.</summary>
    public async Task EnsureFashionLoadedAsync()
    {
        _fashionWanted = true;
        if (_cosmetics is null && !await LoadCosmeticsAsync()) return;
        RefreshFashion();
    }

    async Task<bool> LoadCosmeticsAsync()
    {
        if (_cosmetics is not null) return true;
        if (_api is null) return false;
        try
        {
            FashionStatus = "Loading shaders and ornaments...";
            _cosmetics = await CosmeticDataService.LoadAsync(_api);
            FashionStatus = "";
            return true;
        }
        catch (Exception ex)
        {
            FashionStatus = "Couldn't load the shader and ornament data: " + ex.Message;
            return false;
        }
    }

    /// <summary>Re-reads the looks (after a profile load, a character switch or a build change), if Fashion has been opened.</summary>
    void RefreshFashion()
    {
        if (!_fashionWanted || _cosmetics is null || _manifest is null) return;
        BuildLook.Clear();
        WornLook.Clear();
        var ch = SelectedCharacter;
        if (_profile is null || ch is null) return;

        var equipped = _profile.Items.Where(i => i.CharacterId == ch.Id && i.Equipped && (i.Def.IsArmor || i.Def.IsWeapon))
            .OrderBy(i => i.Def.IsArmor ? 0 : 1).ThenBy(i => Array.IndexOf(Buckets.Armor, i.BucketHash)).ThenBy(i => Array.IndexOf(Buckets.Weapons, i.BucketHash));
        foreach (var item in equipped)
        {
            var worn = FashionPlanner.Worn(item, _cosmetics);
            WornLook.Add(new LookRow(_manifest.BucketName(item.BucketHash), item.Name, item.Def.IconUrl,
                worn.Shader?.Name ?? "No shader", worn.Shader?.IconUrl, worn.Ornament?.Name ?? "No ornament", worn.Ornament?.IconUrl));
        }

        var look = _build is null ? [] : FashionPlanner.Look(_build, _manifest, _cosmetics);
        foreach (var s in look)
        {
            var on = _profile.Items.FirstOrDefault(i => i.CharacterId == ch.Id && i.Equipped && i.BucketHash == s.BucketHash);
            BuildLook.Add(new LookRow(s.Slot, on?.Name, on?.Def.IconUrl, s.Shader?.Name ?? "(keeps its shader)", s.Shader?.IconUrl,
                s.Ornament?.Name ?? "(keeps its ornament)", s.Ornament?.IconUrl));
        }
        HasBuildLook = BuildLook.Count > 0;
        BuildLookTitle = _build is null ? "" : $"THE LOOK FROM \"{_build.Name.ToUpperInvariant()}\"";
    }

    /// <summary>Puts the active build's shaders and ornaments on what the selected character is wearing.</summary>
    [RelayCommand]
    async Task ApplyLookAsync()
    {
        if (_api is null || _membership is null || _profile is null || _manifest is null || _build is null || SelectedCharacter is not { } ch) return;
        if (!await LoadCosmeticsAsync()) return;
        await RunBusy(async () =>
        {
            var steps = FashionPlanner.Plan(_build, _profile, ch.Id, _manifest, _cosmetics!);
            if (steps.Count == 0)
            {
                FashionStatus = Status = $"Your {ch.ClassName} already has this look (on the gear it's wearing now).";
                return;
            }
            Status = $"Applying the look: {steps.Count} changes...";
            await new ActionExecutor(_api, _membership).RunAsync(steps, null);
            var failed = steps.Where(s => s.Status == ActionStatus.Failed).ToList();
            await LoadProfileAsync();
            FashionStatus = Status = failed.Count == 0
                ? $"✓ Look applied: {steps.Count} shader and ornament changes."
                : $"Look applied with {failed.Count} of {steps.Count} changes failed (usually a shader or ornament you haven't unlocked yet): "
                  + string.Join("; ", failed.Take(3).Select(f => f.Description));
        });
    }

    // ------------------------------------------------------------ Save as in-game loadout

    public ObservableCollection<InGameChoice> InGameSlots { get; } = [];
    public ObservableCollection<InGameChoice> InGameNames { get; } = [];
    public ObservableCollection<InGameChoice> InGameIcons { get; } = [];
    public ObservableCollection<InGameChoice> InGameColors { get; } = [];
    [ObservableProperty] public partial InGameChoice? SelectedInGameSlot { get; set; }
    [ObservableProperty] public partial InGameChoice? SelectedInGameName { get; set; }
    [ObservableProperty] public partial InGameChoice? SelectedInGameIcon { get; set; }
    [ObservableProperty] public partial InGameChoice? SelectedInGameColor { get; set; }
    [ObservableProperty] public partial string InGameStatus { get; set; } = "";
    [ObservableProperty] public partial bool InGameReady { get; set; }

    List<InGameLoadoutSlot> _inGameSlots = [];

    /// <summary>Called when the Save in game box opens: reads the character's loadout slots and fills the choices.</summary>
    public async Task OpenSaveInGameAsync()
    {
        InGameReady = false;
        if (_api is null || _membership is null || SelectedCharacter is not { } ch) return;
        InGameStatus = "Reading your in-game loadouts...";
        if (!await LoadCosmeticsAsync())
        {
            InGameStatus = FashionStatus;
            return;
        }
        try
        {
            _inGameSlots = await InGameLoadouts.LoadAsync(_api, _membership, ch.Id);
        }
        catch (Exception ex)
        {
            InGameStatus = "Couldn't read your in-game loadouts: " + ex.Message;
            return;
        }

        var c = _cosmetics!;
        Fill(InGameNames, c.Data.LoadoutNames.Select(n => new InGameChoice(n.Hash, n.Index, n.Text, null)));
        Fill(InGameIcons, c.Data.LoadoutIcons.Select(n => new InGameChoice(n.Hash, n.Index, $"Icon {n.Index + 1}", n.ImageUrl)));
        Fill(InGameColors, c.Data.LoadoutColors.Select(n => new InGameChoice(n.Hash, n.Index, $"Color {n.Index + 1}", n.ImageUrl)));
        Fill(InGameSlots, _inGameSlots.Select(s => new InGameChoice((uint)s.Index, s.Index,
            $"Slot {s.Index + 1}: " + (s.IsEmpty ? "empty" : (c.Name(s.NameHash)?.Text ?? "in use") + " (will be replaced)"),
            c.Icon(s.IconHash)?.ImageUrl)));

        if (InGameSlots.Count == 0)
        {
            InGameStatus = $"Your {ch.ClassName} has no in-game loadout slots yet (they unlock with Guardian Ranks).";
            return;
        }
        SelectedInGameSlot = InGameSlots[_inGameSlots.FindIndex(s => s.IsEmpty) is >= 0 and var empty ? empty : 0];
        PickIdentifiers();
        InGameStatus = $"Saves what your {ch.ClassName} has on right now: weapons, armor, subclass and mods. Press Optimize now first if the build isn't on yet.";
        InGameReady = true;
    }

    partial void OnSelectedInGameSlotChanged(InGameChoice? value)
    {
        if (InGameReady) PickIdentifiers();
    }

    /// <summary>Name, icon and color: the build's own, else the slot's current ones, else the first unused name.</summary>
    void PickIdentifiers()
    {
        var slot = SelectedInGameSlot is { } s ? _inGameSlots.ElementAtOrDefault(s.Index) : null;
        var ids = _build?.InGameIds;
        InGameChoice? Pick(ObservableCollection<InGameChoice> list, uint? wanted, uint? current) =>
            list.FirstOrDefault(c => c.Hash == wanted) ?? list.FirstOrDefault(c => slot is { IsEmpty: false } && c.Hash == current);
        var usedNames = _inGameSlots.Where(x => !x.IsEmpty).Select(x => x.NameHash).ToHashSet();
        SelectedInGameName = Pick(InGameNames, ids?.NameHash, slot?.NameHash) ?? InGameNames.FirstOrDefault(n => !usedNames.Contains(n.Hash)) ?? InGameNames.FirstOrDefault();
        SelectedInGameIcon = Pick(InGameIcons, ids?.IconHash, slot?.IconHash) ?? InGameIcons.FirstOrDefault();
        SelectedInGameColor = Pick(InGameColors, ids?.ColorHash, slot?.ColorHash) ?? InGameColors.FirstOrDefault();
    }

    [RelayCommand]
    async Task SaveInGameAsync()
    {
        if (_api is null || _membership is null || SelectedCharacter is not { } ch || SelectedInGameSlot is not { } slot
            || SelectedInGameName is not { } name || SelectedInGameIcon is not { } icon || SelectedInGameColor is not { } color) return;
        InGameReady = false;
        InGameStatus = "Saving...";
        try
        {
            var r = await InGameLoadouts.SaveAsync(_api, _membership, ch.Id, slot.Index, name.Hash, icon.Hash, color.Hash);
            InGameStatus = r.Success
                ? $"✓ Saved to in-game loadout slot {slot.Index + 1} as \"{name.Label}\". In game, open your character screen's Loadouts to equip it."
                : "Bungie didn't save it: " + r.Message;
            Status = InGameStatus;
        }
        catch (Exception ex)
        {
            InGameStatus = "Couldn't save the loadout: " + ex.Message;
        }
        finally
        {
            InGameReady = true;
        }
    }

    static void Fill(ObservableCollection<InGameChoice> target, IEnumerable<InGameChoice> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }
}
