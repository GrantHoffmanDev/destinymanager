using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DestinyManager.Core.Builds;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Optimization;
using DestinyManager.Core.Profile;
using DestinyManager.Core.Wishlists;
using ManifestDb = DestinyManager.Core.Manifest.Manifest;

namespace DestinyManager.App.ViewModels;

/// <summary>An entry in one of the editor's dropdowns: an owned item, or a plug (mod / ability / aspect / fragment).</summary>
public sealed record PickOption(string Label, string? IconUrl, OwnedItem? Item, uint PlugHash)
{
    public override string ToString() => Label;
}

/// <summary>One socket dropdown: an armor mod slot, or a subclass ability/aspect/fragment slot.</summary>
public sealed partial class EditorSocket : ObservableObject
{
    public required string Label { get; init; }
    public required int SocketIndex { get; init; }
    public required List<PickOption> Options { get; init; }
    public uint EmptyPlug { get; init; }

    [ObservableProperty] public partial PickOption? Selected { get; set; }
}

/// <summary>One gear slot (Kinetic, Helmet, ...): which owned copy to use, plus its mod sockets for armor.</summary>
public sealed partial class EditorSlot : ObservableObject
{
    public required string Name { get; init; }
    public required uint BucketHash { get; init; }
    public required bool IsArmor { get; init; }
    public required List<PickOption> Options { get; init; }
    public ObservableCollection<EditorSocket> Mods { get; } = [];
    public Action<EditorSlot>? SelectionChanged { get; set; }

    [ObservableProperty] public partial PickOption? Selected { get; set; }

    partial void OnSelectedChanged(PickOption? value) => SelectionChanged?.Invoke(this);
}

/// <summary>The Loadout editor tab: build a loadout from owned gear and save it alongside imported builds.</summary>
public sealed partial class LoadoutEditorViewModel(Func<string, string, string, Task> save) : ObservableObject
{
    static readonly string[] SubclassKeywords = ["supers", "class_abilities", "movement", "melee", "grenades", "aspects", "fragments"];

    ManifestDb? _manifest;
    ProfileSnapshot? _profile;
    WishlistService? _wishlist;
    CharacterInfo? _character;
    string? _sourceUrl;

    [ObservableProperty] public partial string Name { get; set; } = "My loadout";
    [ObservableProperty] public partial string Info { get; set; } = "Sign in to start building a loadout.";
    [ObservableProperty] public partial List<PickOption> SubclassOptions { get; set; } = [];
    [ObservableProperty] public partial PickOption? SelectedSubclass { get; set; }

    public ObservableCollection<EditorSocket> SubclassSockets { get; } = [];
    public ObservableCollection<EditorSlot> Slots { get; } = [];

    partial void OnSelectedSubclassChanged(PickOption? value) => BuildSubclassSockets(value?.Item);

    /// <summary>Called whenever the inventory reloads or the selected character changes.</summary>
    public void SetContext(ManifestDb manifest, ProfileSnapshot profile, WishlistService wishlist, CharacterInfo? character)
    {
        var characterChanged = _character?.Id != character?.Id;
        _manifest = manifest;
        _profile = profile;
        _wishlist = wishlist;
        _character = character;
        if (character is null) return;
        if (characterChanged || Slots.Count == 0) StartFromCurrent();
    }

    // ------------------------------------------------------------ starting points

    [RelayCommand]
    void StartFromCurrent()
    {
        if (!Ready()) return;
        _sourceUrl = null;
        Name = $"{_character!.ClassName} loadout {DateTime.Now:MMM d}";
        BuildSlots(item => item.CharacterId == _character.Id && item.Equipped);
        SelectSubclass(_profile!.Items.FirstOrDefault(i => i.Def.IsSubclass && i.CharacterId == _character.Id && i.Equipped));
        Info = $"Started from what your {_character.ClassName} has equipped. Change anything, then Save loadout.";
    }

    [RelayCommand]
    void StartEmpty()
    {
        if (!Ready()) return;
        _sourceUrl = null;
        Name = "My loadout";
        BuildSlots(_ => false);
        SelectSubclass(null);
        Info = "Empty loadout. Pick a subclass and gear, then Save loadout.";
    }

    /// <summary>Load the active build (imported or custom) using the copies the plan chose.</summary>
    public void StartFrom(BuildPlan build, OptimizationResult result)
    {
        if (!Ready()) return;
        var chosen = result.Slots.Select(s => s.Chosen).OfType<OwnedItem>().ToList();
        _sourceUrl = build.SourceUrl.StartsWith("custom:", StringComparison.Ordinal) ? build.SourceUrl : null;
        Name = _sourceUrl is null ? build.Name + " (my version)" : build.Name;

        BuildSlots(item => chosen.Any(c => c.InstanceId == item.InstanceId));
        SelectSubclass(chosen.FirstOrDefault(c => c.Def.IsSubclass));
        if (build.Subclass is { } sc)
        {
            foreach (var socket in SubclassSockets)
                if (sc.SocketOverrides.TryGetValue(socket.SocketIndex, out var plug))
                    socket.Selected = socket.Options.FirstOrDefault(o => o.PlugHash == plug) ?? socket.Selected;
        }

        // Spread the build's mods over the chosen armor: slot mods first, then general/artifice.
        var mods = build.ArmorMods.Select(h => _manifest!.Item(h)).OfType<ItemDef>().ToList();
        foreach (var slot in Slots.Where(s => s.IsArmor))
        {
            foreach (var socket in slot.Mods.OrderBy(s => s.Label.StartsWith("General") || s.Label.StartsWith("Artifice") ? 1 : 0))
            {
                var match = mods.FirstOrDefault(m => socket.Options.Any(o => o.PlugHash == m.Hash));
                if (match is null) continue;
                mods.Remove(match);
                socket.Selected = socket.Options.First(o => o.PlugHash == match.Hash);
            }
        }

        Info = _sourceUrl is null
            ? $"Loaded \"{build.Name}\" with the copies the plan picked. Saving creates a new custom loadout."
            : $"Editing your custom loadout \"{build.Name}\". Saving updates it.";
    }

    bool Ready()
    {
        if (_manifest is not null && _profile is not null && _character is not null) return true;
        Info = "Sign in and load your inventory first.";
        return false;
    }

    // ------------------------------------------------------------ slots

    void BuildSlots(Func<OwnedItem, bool> preselect)
    {
        foreach (var old in Slots) old.SelectionChanged = null;
        Slots.Clear();

        foreach (var bucket in Buckets.Weapons.Concat(Buckets.Armor))
        {
            var isArmor = Buckets.Armor.Contains(bucket);
            var items = _profile!.Items
                .Where(i => i.BucketHash == bucket && !i.Def.IsSubclass)
                .Where(i => !isArmor || i.Def.ClassType == 3 || i.Def.ClassType == _character!.ClassType)
                .OrderByDescending(i => i.Def.IsExotic).ThenBy(i => i.Name).ThenByDescending(i => i.Power)
                .ToList();

            var options = new List<PickOption> { new("(none)", null, null, 0) };
            options.AddRange(items.Select(i => new PickOption(ItemLabel(i), i.Def.IconUrl, i, 0)));

            var slot = new EditorSlot { Name = _manifest!.BucketName(bucket), BucketHash = bucket, IsArmor = isArmor, Options = options };
            slot.Selected = options.FirstOrDefault(o => o.Item is not null && preselect(o.Item)) ?? options[0];
            BuildModSockets(slot);
            slot.SelectionChanged = BuildModSockets;
            Slots.Add(slot);
        }
    }

    string ItemLabel(OwnedItem i)
    {
        var where = _profile!.LocationName(i) + (i.Equipped ? ", equipped" : "");
        var extra = i.Def.IsWeapon
            ? _wishlist!.Rate(i, _manifest!).Label
            : $"stats {i.BaseStatTotal}";
        return $"{i.Name}  ·  {i.Power}  ·  {where}  ·  {extra}{(i.Def.IsExotic ? "  ·  exotic" : "")}";
    }

    void BuildModSockets(EditorSlot slot)
    {
        slot.Mods.Clear();
        var item = slot.Selected?.Item;
        if (!slot.IsArmor || item is null) return;

        var entries = item.Def.Sockets?.SocketEntries ?? [];
        for (var i = 0; i < entries.Count; i++)
        {
            var cats = _manifest!.SocketCategories(entries[i].SocketTypeHash);
            if (!cats.Any(c => c.StartsWith("enhancements.", StringComparison.OrdinalIgnoreCase))) continue;

            var empty = entries[i].SingleInitialItemHash;
            var fromSet = _manifest.PlugSetItems(entries[i].ReusablePlugSetHash).Select(_manifest.Item).OfType<ItemDef>();
            var mods = fromSet.Any() ? fromSet : _manifest.ModsForCategories(cats);
            var options = new List<PickOption> { new("Empty", null, null, empty) };
            options.AddRange(mods
                .Where(m => m.Hash != empty && !string.IsNullOrWhiteSpace(m.Name) && !m.Name.StartsWith("Empty", StringComparison.OrdinalIgnoreCase))
                .DistinctBy(m => m.Hash)
                .OrderBy(m => m.Name)
                .Select(m => new PickOption($"{m.Name}  ({m.EnergyCost})", m.IconUrl, null, m.Hash)));

            var label = cats.Any(c => c.Contains("general", StringComparison.OrdinalIgnoreCase)) ? "General mod"
                : cats.Any(c => c.Contains("artifice", StringComparison.OrdinalIgnoreCase)) ? "Artifice mod"
                : $"{slot.Name} mod";
            var socket = new EditorSocket { Label = label, SocketIndex = i, Options = options, EmptyPlug = empty };
            socket.Selected = options.FirstOrDefault(o => o.PlugHash == item.PlugAt(i)) ?? options[0];
            slot.Mods.Add(socket);
        }
    }

    // ------------------------------------------------------------ subclass

    void SelectSubclass(OwnedItem? subclass)
    {
        SubclassOptions = _profile!.Items
            .Where(i => i.Def.IsSubclass && i.CharacterId == _character!.Id)
            .OrderBy(i => i.Name)
            .Select(i => new PickOption(i.Name, i.Def.IconUrl, i, 0))
            .ToList();
        SelectedSubclass = SubclassOptions.FirstOrDefault(o => o.Item?.InstanceId == subclass?.InstanceId)
            ?? (subclass is null ? null : SubclassOptions.FirstOrDefault());
        BuildSubclassSockets(SelectedSubclass?.Item);
    }

    void BuildSubclassSockets(OwnedItem? subclass)
    {
        SubclassSockets.Clear();
        if (subclass is null || _manifest is null) return;

        var counts = new Dictionary<string, int>();
        var entries = subclass.Def.Sockets?.SocketEntries ?? [];
        for (var index = 0; index < entries.Count; index++)
        {
            // Bungie often omits an equipped subclass's options from the profile; fall back to the game data's plug set.
            var available = subclass.ReusablePlugs.TryGetValue(index, out var live) && live.Count > 0
                ? live
                : _manifest.PlugSetItems(entries[index].ReusablePlugSetHash);
            var defs = available.Select(_manifest.Item).OfType<ItemDef>().ToList();
            var category = defs.Select(d => d.Plug?.PlugCategoryIdentifier ?? "").FirstOrDefault(c => c.Length > 0) ?? "";
            var keyword = SubclassKeywords.FirstOrDefault(k => category.Contains(k, StringComparison.OrdinalIgnoreCase));
            if (keyword is null) continue;

            var group = keyword switch
            {
                "supers" => "Super",
                "class_abilities" => "Class ability",
                "movement" => "Movement",
                "melee" => "Melee",
                "grenades" => "Grenade",
                "aspects" => "Aspect",
                _ => "Fragment",
            };
            counts[group] = counts.GetValueOrDefault(group) + 1;
            var label = group is "Aspect" or "Fragment" ? $"{group} {counts[group]}" : group;

            var options = defs.DistinctBy(d => d.Hash).OrderBy(d => d.Name)
                .Select(d => new PickOption(d.Name, d.IconUrl, null, d.Hash)).ToList();
            var socket = new EditorSocket { Label = label, SocketIndex = index, Options = options };
            socket.Selected = options.FirstOrDefault(o => o.PlugHash == subclass.PlugAt(index));
            SubclassSockets.Add(socket);
        }
    }

    // ------------------------------------------------------------ save

    [RelayCommand]
    async Task SaveAsync()
    {
        if (!Ready()) return;

        var picked = Slots.Select(s => s.Selected?.Item).OfType<OwnedItem>().ToList();
        if (picked.Count(i => i.Def.IsWeapon && i.Def.IsExotic) > 1 || picked.Count(i => i.Def.IsArmor && i.Def.IsExotic) > 1)
        {
            Info = "A loadout can have only one exotic weapon and one exotic armor piece.";
            return;
        }
        if (string.IsNullOrWhiteSpace(Name))
        {
            Info = "Give the loadout a name first.";
            return;
        }

        var items = picked.Select(i => new BuildImporter.CustomItem(i.InstanceId, i.Hash)).ToList();
        if (SelectedSubclass?.Item is { } sc)
        {
            var overrides = SubclassSockets.Where(s => s.Selected is not null)
                .ToDictionary(s => s.SocketIndex, s => s.Selected!.PlugHash);
            items.Insert(0, new BuildImporter.CustomItem(sc.InstanceId, sc.Hash, overrides));
        }

        var mods = Slots.SelectMany(s => s.Mods)
            .Where(m => m.Selected is { PlugHash: > 0 } sel && sel.PlugHash != m.EmptyPlug)
            .Select(m => m.Selected!.PlugHash)
            .ToList();

        _sourceUrl ??= "custom:" + Guid.NewGuid().ToString("N");
        var json = BuildImporter.ToDimJson(Name.Trim(), _character!.ClassType, items, mods);
        await save(Name.Trim(), _sourceUrl, json);
        Info = $"Saved \"{Name.Trim()}\". It's now the active build in Saved builds; check the Plan tab, then Optimize now or Run steps.";
    }
}
