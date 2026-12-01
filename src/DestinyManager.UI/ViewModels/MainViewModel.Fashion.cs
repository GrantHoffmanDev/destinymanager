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

/// <summary>One gear slot's look: shader and ornament (either may be missing). Used for a build's own look.</summary>
public sealed record LookRow(string Slot, string? ItemName, string? ItemIcon, string ShaderName, string? ShaderIcon, string OrnamentName, string? OrnamentIcon);

/// <summary>
/// A piece the character has on, in Gear › Fashion: its shader and ornament, with your picks (not applied yet)
/// in place of what it's wearing.
/// </summary>
public sealed record FashionRow(OwnedItem Item, string Slot, string? ItemIcon,
    string ShaderName, string? ShaderIcon, string? ShaderWas, bool HasShaderSocket,
    string OrnamentName, string? OrnamentIcon, string? OrnamentWas, bool HasOrnamentSocket)
{
    public string ItemName => Item.Name;
    public bool ShaderChanged => ShaderWas is not null;
    public bool OrnamentChanged => OrnamentWas is not null;
    public bool Changed => ShaderChanged || OrnamentChanged;
    public string ShaderWasText => ShaderWas is null ? "" : "was " + ShaderWas;
    public string OrnamentWasText => OrnamentWas is null ? "" : "was " + OrnamentWas;
}

/// <summary>A shader or ornament in the picker.</summary>
public sealed record PlugChoice(CosmeticPlug Plug, bool IsCurrent, bool IsPicked)
{
    public string Name => Plug.Name;
    public string? IconUrl => Plug.IconUrl;
    public string? PreviewUrl => Plug.ScreenshotUrl ?? Plug.IconUrl;
    public bool HasScreenshot => Plug.ScreenshotUrl is not null;
    public string Marker => IsPicked ? "Your pick" : IsCurrent ? "On now" : "";
    public bool HasMarker => IsPicked || IsCurrent;
}

/// <summary>A saved look in Gear › Fashion.</summary>
public sealed record SavedLookRow(SavedLook Look, string Detail, bool IsAttached, bool CanAttach)
{
    public string Name => Look.Name;
}

/// <summary>An in-game loadout slot, name, icon or color to pick from.</summary>
public sealed record InGameChoice(uint Hash, int Index, string Label, string? ImageUrl)
{
    public override string ToString() => Label;
}

// Gear › Fashion (shaders, ornaments and emblems) and Save as in-game loadout. Both need the shader, ornament
// and loadout-name data (cosmetics.json), which only downloads the first time one of them is used.
//
// Fashion works like a changing room: tap a piece's shader or ornament to pick from the ones you've unlocked,
// your picks collect as changes, and nothing happens in the game until Apply. Looks can be saved, and one
// can be attached to a build so Optimize puts it on with the gear.
public partial class MainViewModel
{
    // ------------------------------------------------------------ Fashion

    public ObservableCollection<LookRow> BuildLook { get; } = [];
    public ObservableCollection<FashionRow> FashionRows { get; } = [];
    public ObservableCollection<BucketRow> EmblemRows { get; } = [];
    public ObservableCollection<SavedLookRow> SavedLooks { get; } = [];
    [ObservableProperty] public partial bool HasBuildLook { get; set; }
    [ObservableProperty] public partial string BuildLookTitle { get; set; } = "";
    [ObservableProperty] public partial string FashionStatus { get; set; } = "";
    [ObservableProperty] public partial bool HasDraft { get; set; }
    [ObservableProperty] public partial string DraftSummary { get; set; } = "";
    [ObservableProperty] public partial string NewLookName { get; set; } = "";
    [ObservableProperty] public partial bool HasSavedLooks { get; set; }
    [ObservableProperty] public partial string AttachedLookText { get; set; } = "";

    CosmeticDataService.Index? _cosmetics;
    bool _fashionWanted;

    /// <summary>Your picks, not applied yet: gear slot → (shader, ornament). Null = keep what it has on.</summary>
    readonly Dictionary<uint, (uint? Shader, uint? Ornament)> _draft = [];
    string? _draftCharacterId;
    readonly List<SavedLook> _savedLooks = SavedLookStore.Load();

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

    IEnumerable<OwnedItem> EquippedGear(string characterId) =>
        _profile is null ? [] : _profile.Items
            .Where(i => i.CharacterId == characterId && i.Equipped && (i.Def.IsArmor || i.Def.IsWeapon))
            .OrderBy(i => FashionPlanner.SlotOrder(i.BucketHash));

    /// <summary>Re-reads the looks (after a profile load, a character switch or a build change), if Fashion has been opened.</summary>
    void RefreshFashion()
    {
        if (!_fashionWanted || _cosmetics is null || _manifest is null) return;
        FashionRows.Clear();
        BuildLook.Clear();
        var ch = SelectedCharacter;
        if (_profile is null || ch is null)
        {
            UpdateDraftSummary();
            return;
        }
        if (_draftCharacterId != ch.Id)
        {
            _draft.Clear();
            _draftCharacterId = ch.Id;
        }

        foreach (var item in EquippedGear(ch.Id))
        {
            var worn = FashionPlanner.Worn(item, _manifest, _cosmetics);
            var picked = _draft.GetValueOrDefault(item.BucketHash);
            var shader = picked.Shader is { } s && s != worn.Shader?.Hash ? FashionPlanner.Describe(s, true, _manifest, _cosmetics) : null;
            var ornament = picked.Ornament is { } o && o != worn.Ornament?.Hash ? FashionPlanner.Describe(o, false, _manifest, _cosmetics) : null;
            var hasShader = FashionPlanner.ShaderSocket(item, _manifest) is not null;
            var hasOrnament = FashionPlanner.OrnamentSocket(item, _manifest) is not null;
            FashionRows.Add(new FashionRow(item, _manifest.BucketName(item.BucketHash), item.Def.IconUrl,
                (shader ?? worn.Shader)?.Name ?? (hasShader ? "No shader" : "Takes no shader"), (shader ?? worn.Shader)?.IconUrl,
                shader is null ? null : worn.Shader?.Name ?? "no shader", hasShader,
                (ornament ?? worn.Ornament)?.Name ?? (hasOrnament ? "No ornament" : "Takes no ornament"), (ornament ?? worn.Ornament)?.IconUrl,
                ornament is null ? null : worn.Ornament?.Name ?? "no ornament", hasOrnament));
        }

        if (_build is not null)
            foreach (var s in FashionPlanner.Look(_build, _manifest, _cosmetics))
            {
                var on = EquippedGear(ch.Id).FirstOrDefault(i => i.BucketHash == s.BucketHash);
                BuildLook.Add(new LookRow(s.Slot, on?.Name, on?.Def.IconUrl, s.Shader?.Name ?? "(keeps its shader)", s.Shader?.IconUrl,
                    s.Ornament?.Name ?? "(keeps its ornament)", s.Ornament?.IconUrl));
            }
        HasBuildLook = BuildLook.Count > 0;
        BuildLookTitle = _build is null ? "" : $"THE LOOK FROM \"{_build.Name.ToUpperInvariant()}\"";
        UpdateDraftSummary();
        RefreshSavedLooks();
    }

    void UpdateDraftSummary()
    {
        var changes = FashionRows.Sum(r => (r.ShaderChanged ? 1 : 0) + (r.OrnamentChanged ? 1 : 0));
        HasDraft = changes > 0;
        DraftSummary = changes switch
        {
            0 => "Tap a shader or ornament to change it. Nothing changes in the game until you press Apply.",
            1 => "1 change, not applied yet.",
            _ => $"{changes} changes, not applied yet.",
        };
    }

    /// <summary>The picks as a look (only the slots that change).</summary>
    Dictionary<uint, List<uint>> DraftLook() =>
        _draft.Where(kv => kv.Value.Shader is not null || kv.Value.Ornament is not null)
            .ToDictionary(kv => kv.Key, kv => new[] { kv.Value.Ornament, kv.Value.Shader }.OfType<uint>().ToList());

    void SetDraft(uint bucket, uint? shader = null, uint? ornament = null)
    {
        var current = _draft.GetValueOrDefault(bucket);
        _draft[bucket] = (shader ?? current.Shader, ornament ?? current.Ornament);
    }

    [RelayCommand]
    void ResetFashionRow(FashionRow? row)
    {
        if (row is null) return;
        _draft.Remove(row.Item.BucketHash);
        RefreshFashion();
    }

    [RelayCommand]
    void ClearDraft()
    {
        _draft.Clear();
        RefreshFashion();
        FashionStatus = "";
    }

    /// <summary>Puts your picks on (on the pieces your character has on now).</summary>
    [RelayCommand]
    async Task ApplyDraftAsync()
    {
        if (!HasDraft) return;
        if (await ApplyLookAsync(DraftLook(), "your changes")) _draft.Clear();
        RefreshFashion();
    }

    /// <summary>Loads a look into your changes. Returns how many picks the gear on now can't wear.</summary>
    int LoadIntoDraft(IReadOnlyDictionary<uint, List<uint>> look)
    {
        if (_profile is null || _manifest is null || _cosmetics is null || SelectedCharacter is not { } ch) return 0;
        var skipped = 0;
        foreach (var item in EquippedGear(ch.Id))
        {
            if (!look.TryGetValue(item.BucketHash, out var hashes)) continue;
            foreach (var shader in new[] { true, false })
            {
                var wanted = hashes.Where(h => FashionPlanner.Describe(h, shader, _manifest, _cosmetics) is { } p && p.IsShader == shader).ToList();
                if (wanted.Count == 0) continue;
                var options = FashionPlanner.Options(item, shader, _profile, _manifest, _cosmetics).Select(o => o.Hash).ToHashSet();
                var fits = wanted.Where(options.Contains).ToList();
                if (fits.Count == 0)
                {
                    skipped++;
                    continue;
                }
                if (shader) SetDraft(item.BucketHash, shader: fits[0]);
                else SetDraft(item.BucketHash, ornament: fits[0]);
            }
        }
        RefreshFashion();
        return skipped;
    }

    /// <summary>"Start from this look": the active build's shaders and ornaments become your changes.</summary>
    [RelayCommand]
    void UseBuildLook()
    {
        if (_build is null) return;
        var skipped = LoadIntoDraft(_build.Fashion);
        FashionStatus = (HasDraft ? "The build's look is loaded as your changes. Change anything you like, then press Apply." : "You already have the build's look on.")
                        + (skipped > 0 ? $" {skipped} of its picks were left out (not unlocked yet, or made for different gear)." : "");
    }

    /// <summary>Puts a look on the selected character's gear. True when it ran (even if some changes failed).</summary>
    async Task<bool> ApplyLookAsync(IReadOnlyDictionary<uint, List<uint>> look, string what)
    {
        if (_api is null || _membership is null || _profile is null || _manifest is null || SelectedCharacter is not { } ch) return false;
        if (!await LoadCosmeticsAsync()) return false;
        var ran = false;
        await RunBusy(async () =>
        {
            var plan = FashionPlanner.Plan(look, _profile, ch.Id, _manifest, _cosmetics!);
            ran = true;
            if (plan.Actions.Count == 0)
            {
                FashionStatus = Status = $"Nothing to change: your {ch.ClassName} already has {what} on."
                    + (plan.Skipped.Count > 0 ? $" Skipped {plan.Skipped.Count}: " + string.Join("; ", plan.Skipped.Take(3)) : "");
                return;
            }
            Status = $"Applying {what}: {plan.Actions.Count} changes...";
            await new ActionExecutor(_api, _membership).RunAsync(plan.Actions, null);
            var failed = plan.Actions.Where(s => s.Status == ActionStatus.Failed).ToList();
            await LoadProfileAsync();
            FashionStatus = Status = (failed.Count == 0
                    ? $"✓ Applied {what}: {plan.Actions.Count} shader and ornament changes."
                    : $"Applied {what} with {failed.Count} of {plan.Actions.Count} changes failed: " + string.Join("; ", failed.Take(3).Select(f => f.Description)))
                + (plan.Skipped.Count > 0 ? $" Skipped {plan.Skipped.Count}: " + string.Join("; ", plan.Skipped.Take(3)) : "");
        });
        return ran;
    }

    // ------------------------------------------------------------ The picker

    [ObservableProperty] public partial bool IsPickerOpen { get; set; }
    [ObservableProperty] public partial bool PickerIsShader { get; set; }
    [ObservableProperty] public partial string PickerTitle { get; set; } = "";
    [ObservableProperty] public partial string PickerSubtitle { get; set; } = "";
    [ObservableProperty] public partial string PickerQuery { get; set; } = "";
    [ObservableProperty] public partial PlugChoice? PickerSelected { get; set; }
    [ObservableProperty] public partial bool PickerEmpty { get; set; }
    public ObservableCollection<PlugChoice> PickerChoices { get; } = [];
    List<PlugChoice> _pickerAll = [];
    FashionRow? _pickerRow;

    [RelayCommand]
    void PickShader(FashionRow? row) => OpenPicker(row, shader: true);

    [RelayCommand]
    void PickOrnament(FashionRow? row) => OpenPicker(row, shader: false);

    void OpenPicker(FashionRow? row, bool shader)
    {
        if (row is null || _profile is null || _manifest is null || _cosmetics is null) return;
        if (shader ? !row.HasShaderSocket : !row.HasOrnamentSocket) return;
        _pickerRow = row;
        PickerIsShader = shader;
        var worn = FashionPlanner.Worn(row.Item, _manifest, _cosmetics);
        var currentHash = (shader ? worn.Shader : worn.Ornament)?.Hash;
        var picked = _draft.GetValueOrDefault(row.Item.BucketHash);
        var pickedHash = shader ? picked.Shader : picked.Ornament;
        _pickerAll = FashionPlanner.Options(row.Item, shader, _profile, _manifest, _cosmetics)
            .Select(p => new PlugChoice(p, p.Hash == currentHash, p.Hash == pickedHash && pickedHash != currentHash))
            .ToList();
        PickerTitle = $"{(shader ? "Shader" : "Ornament")} for {row.ItemName}";
        PickerSubtitle = shader
            ? $"{_pickerAll.Count} shaders you've unlocked. Tap one, then choose which pieces get it."
            : _pickerAll.Count(c => !c.Plug.IsDefault) == 0
                ? "You haven't unlocked any ornaments for this piece yet."
                : $"{_pickerAll.Count} ornaments you've unlocked for this piece. Tap one to see it.";
        PickerQuery = "";
        FilterPicker();
        PickerSelected = _pickerAll.FirstOrDefault(c => c.IsPicked) ?? _pickerAll.FirstOrDefault(c => c.IsCurrent);
        IsPickerOpen = true;
    }

    partial void OnPickerQueryChanged(string value) => FilterPicker();

    void FilterPicker()
    {
        var words = PickerQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        PickerChoices.Clear();
        foreach (var c in _pickerAll.Where(c => words.All(w => c.Name.Contains(w, StringComparison.OrdinalIgnoreCase))))
            PickerChoices.Add(c);
        PickerEmpty = PickerChoices.Count == 0;
    }

    [RelayCommand]
    void ClosePicker() => IsPickerOpen = false;

    /// <summary>Where the picked shader goes: "piece", "armor", "weapons" or "all". Ornaments only fit their piece.</summary>
    [RelayCommand]
    void UsePicked(string? where)
    {
        if (PickerSelected is not { } choice || _pickerRow is not { } row || SelectedCharacter is not { } ch
            || _profile is null || _manifest is null || _cosmetics is null) return;
        if (!PickerIsShader || where is null or "piece")
        {
            if (PickerIsShader) SetDraft(row.Item.BucketHash, shader: choice.Plug.Hash);
            else SetDraft(row.Item.BucketHash, ornament: choice.Plug.Hash);
        }
        else
        {
            var pieces = EquippedGear(ch.Id).Where(i => where switch
            {
                "armor" => i.Def.IsArmor,
                "weapons" => i.Def.IsWeapon,
                _ => true,
            });
            foreach (var item in pieces)
                if (FashionPlanner.Options(item, true, _profile, _manifest, _cosmetics).Any(o => o.Hash == choice.Plug.Hash))
                    SetDraft(item.BucketHash, shader: choice.Plug.Hash);
        }
        IsPickerOpen = false;
        FashionStatus = "";
        RefreshFashion();
    }

    // ------------------------------------------------------------ Saved looks

    void RefreshSavedLooks()
    {
        SavedLooks.Clear();
        var ch = SelectedCharacter;
        if (ch is null) return;
        foreach (var look in _savedLooks.Where(l => l.ClassType == ch.ClassType).OrderByDescending(l => l.SavedAt))
        {
            var attached = _build is not null && look.BuildUrl == _build.SourceUrl;
            var detail = $"{look.Plugs.Count} pieces, saved {look.SavedAt.LocalDateTime:M/d/yyyy}"
                         + (look.BuildUrl is null ? "" : attached ? " · goes on with this build" : " · goes on with another build");
            SavedLooks.Add(new SavedLookRow(look, detail, attached, _build is not null && !attached));
        }
        HasSavedLooks = SavedLooks.Count > 0;
        AttachedLookText = _build is null ? "" :
            _savedLooks.FirstOrDefault(l => l.BuildUrl == _build.SourceUrl) is { } a
                ? $"Optimize puts on \"{a.Name}\" after the gear for \"{_build.Name}\"."
                : $"Attach a saved look to \"{_build.Name}\" and Optimize puts it on after the gear.";
    }

    /// <summary>Saves what the character is wearing, with your changes, as a named look.</summary>
    [RelayCommand]
    void SaveLook()
    {
        if (_profile is null || _manifest is null || _cosmetics is null || SelectedCharacter is not { } ch) return;
        var look = FashionPlanner.CurrentLook(_profile, ch.Id, _manifest);
        foreach (var (bucket, picks) in _draft)
        {
            if (!look.TryGetValue(bucket, out var plugs)) look[bucket] = plugs = [];
            if (picks.Ornament is { } o) ReplacePart(plugs, o, shader: false);
            if (picks.Shader is { } s) ReplacePart(plugs, s, shader: true);
        }
        var name = string.IsNullOrWhiteSpace(NewLookName)
            ? $"{ch.ClassName} look {_savedLooks.Count(l => l.ClassType == ch.ClassType) + 1}"
            : NewLookName.Trim();
        // Saving under an existing name replaces it (and keeps its build).
        var old = _savedLooks.FirstOrDefault(l => l.ClassType == ch.ClassType && string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
        if (old is not null) _savedLooks.Remove(old);
        _savedLooks.Add(new SavedLook { Name = name, ClassType = ch.ClassType, Plugs = look, BuildUrl = old?.BuildUrl });
        SavedLookStore.Save(_savedLooks);
        NewLookName = "";
        FashionStatus = $"✓ Saved \"{name}\"" + (HasDraft ? " with your changes (they aren't applied in the game yet)." : ".");
        RefreshSavedLooks();
    }

    void ReplacePart(List<uint> plugs, uint hash, bool shader)
    {
        plugs.RemoveAll(h => FashionPlanner.Describe(h, shader, _manifest!, _cosmetics!) is { } p && p.IsShader == shader);
        plugs.Add(hash);
    }

    /// <summary>Loads a saved look as your changes, to adjust or apply.</summary>
    [RelayCommand]
    void LoadLook(SavedLookRow? row)
    {
        if (row is null) return;
        var skipped = LoadIntoDraft(row.Look.Plugs);
        FashionStatus = (HasDraft ? $"\"{row.Name}\" is loaded as your changes. Press Apply to put it on." : $"You already have \"{row.Name}\" on.")
                        + (skipped > 0 ? $" {skipped} of its picks don't fit the gear you have on now." : "");
    }

    [RelayCommand]
    async Task ApplySavedLookAsync(SavedLookRow? row)
    {
        if (row is null) return;
        await ApplyLookAsync(row.Look.Plugs, $"\"{row.Name}\"");
        RefreshFashion();
    }

    [RelayCommand]
    void AttachLook(SavedLookRow? row)
    {
        if (row is null || _build is null) return;
        foreach (var l in _savedLooks.Where(l => l.BuildUrl == _build.SourceUrl)) l.BuildUrl = null;
        row.Look.BuildUrl = _build.SourceUrl;
        SavedLookStore.Save(_savedLooks);
        FashionStatus = $"✓ \"{row.Name}\" now goes with \"{_build.Name}\": Optimize puts it on after the gear.";
        RefreshSavedLooks();
    }

    [RelayCommand]
    void DetachLook(SavedLookRow? row)
    {
        if (row is null) return;
        row.Look.BuildUrl = null;
        SavedLookStore.Save(_savedLooks);
        FashionStatus = $"\"{row.Name}\" no longer goes on with a build.";
        RefreshSavedLooks();
    }

    [RelayCommand]
    void DeleteLook(SavedLookRow? row)
    {
        if (row is null) return;
        _savedLooks.Remove(row.Look);
        SavedLookStore.Save(_savedLooks);
        FashionStatus = $"Deleted \"{row.Name}\".";
        RefreshSavedLooks();
    }

    /// <summary>After Optimize: puts on the look attached to the active build, if any. Returns a line for the status.</summary>
    async Task<string> ApplyAttachedLookAsync()
    {
        if (_build is null || _api is null || _membership is null || _profile is null || _manifest is null || SelectedCharacter is not { } ch) return "";
        if (_savedLooks.FirstOrDefault(l => l.BuildUrl == _build.SourceUrl && l.ClassType == ch.ClassType) is not { } look) return "";
        if (!await LoadCosmeticsAsync()) return "";
        var plan = FashionPlanner.Plan(look.Plugs, _profile, ch.Id, _manifest, _cosmetics!);
        if (plan.Actions.Count == 0) return "";
        Status = $"Putting on \"{look.Name}\"...";
        await new ActionExecutor(_api, _membership).RunAsync(plan.Actions, null);
        var failed = plan.Actions.Count(a => a.Status == ActionStatus.Failed);
        return failed == 0 ? $" Put on the look \"{look.Name}\"." : $" Look \"{look.Name}\": {failed} of {plan.Actions.Count} changes failed.";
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
