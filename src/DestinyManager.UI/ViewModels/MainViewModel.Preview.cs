using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DestinyManager.Core.Optimization;
using DestinyManager.Core.Profile;

namespace DestinyManager.App.ViewModels;

// Builds › Recommended › View build: a look at a build's gear, subclass, mods, artifact perks and notes,
// checked against your gear, without making it the active build (nothing changes until Use this build).
public partial class MainViewModel
{
    public ObservableCollection<SlotRow> PreviewSlots { get; } = [];
    public ObservableCollection<SubclassRow> PreviewSubclass { get; } = [];
    public ObservableCollection<string> PreviewMods { get; } = [];
    public ObservableCollection<ArtifactRow> PreviewArtifact { get; } = [];
    public ObservableCollection<FarmEntry> PreviewMissing { get; } = [];
    [ObservableProperty] public partial bool IsPreviewOpen { get; set; }
    [ObservableProperty] public partial RecRow? PreviewRow { get; set; }
    [ObservableProperty] public partial string PreviewCheckedAgainst { get; set; } = "";
    [ObservableProperty] public partial string PreviewArtifactSummary { get; set; } = "";
    [ObservableProperty] public partial string PreviewNotes { get; set; } = "";
    [ObservableProperty] public partial bool HasPreviewArtifact { get; set; }
    [ObservableProperty] public partial bool HasPreviewNotes { get; set; }
    [ObservableProperty] public partial bool HasPreviewMissing { get; set; }

    [RelayCommand]
    void PreviewBuild(RecRow? row)
    {
        if (row is null) return;
        PreviewRow = row;
        RefreshPreview();
        IsPreviewOpen = true;
    }

    [RelayCommand]
    void ClosePreview() => IsPreviewOpen = false;

    /// <summary>View build › Use this build.</summary>
    [RelayCommand]
    void UsePreviewedBuild()
    {
        var row = PreviewRow;
        IsPreviewOpen = false;
        UseRecommendation(row);
    }

    void RefreshPreview()
    {
        PreviewSlots.Clear();
        PreviewSubclass.Clear();
        PreviewMods.Clear();
        PreviewArtifact.Clear();
        PreviewMissing.Clear();
        if (PreviewRow is not { } row || _manifest is null || _profile is null) return;
        var plan = row.Rec.Plan;

        // Checked against a character of the build's class (the selected one if it fits): only reading, no steps run.
        var ch = SelectedCharacter is { } sel && BuildFits(plan, sel) ? sel : _profile.Characters.FirstOrDefault(c => BuildFits(plan, c));
        var result = new Optimizer(_manifest, _wishlist) { LockChosen = false }.Optimize(_profile, plan, ch?.Id, MetaReasons());
        foreach (var s in result.Slots)
            PreviewSlots.Add(new SlotRow(s.Slot, s.Wanted, s.Chosen?.ToString() ?? "Missing", s.Status, s.IconUrl, s.Ok));
        foreach (var c in result.SubclassChoices) PreviewSubclass.Add(new SubclassRow(c.Group, c.Name, c.IconUrl, c.Unlocked));
        foreach (var m in result.ModSummary) PreviewMods.Add(m);
        foreach (var f in result.Farm) PreviewMissing.Add(f);
        HasPreviewMissing = PreviewMissing.Count > 0;

        var artifact = ArtifactRowsFor(plan, ch, out var summary);
        foreach (var a in artifact) PreviewArtifact.Add(a);
        PreviewArtifactSummary = summary;
        HasPreviewArtifact = PreviewArtifact.Count > 0;
        PreviewNotes = plan.Notes;
        HasPreviewNotes = PreviewNotes.Length > 0;
        PreviewCheckedAgainst = ch is null
            ? $"You don't have a {ClassNames.Of(plan.ClassType)} yet, so this shows the build as written."
            : $"Checked against your {ch.ClassName}'s gear. Nothing changes until you press Use this build.";
    }
}
