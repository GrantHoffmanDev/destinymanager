using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using DestinyManager.Core.Builds;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Profile;

namespace DestinyManager.App.ViewModels;

/// <summary>A build's artifact perk, and whether the selected character already has it picked.</summary>
public sealed record ArtifactRow(string Name, string? IconUrl, string Status, bool Active);

// The active build's seasonal artifact perks. Bungie doesn't let apps pick these, so the app shows which
// ones the character already has and which to pick in game. Builds often only list them in their notes.
public partial class MainViewModel
{
    [ObservableProperty] public partial bool HasArtifactPerks { get; set; }
    [ObservableProperty] public partial string ArtifactSummary { get; set; } = "";
    [ObservableProperty] public partial string BuildNotes { get; set; } = "";
    [ObservableProperty] public partial bool HasBuildNotes { get; set; }

    /// <summary>Each character's artifact, read only when the active build uses artifact perks.</summary>
    Dictionary<string, CharacterArtifact>? _artifacts;
    bool _loadingArtifacts;

    void ShowArtifactPerks()
    {
        ArtifactPerks.Clear();
        BuildNotes = _build?.Notes ?? "";
        HasBuildNotes = BuildNotes.Length > 0;
        if (_build is null || _manifest is null || _build.ArtifactPerks.Count + _build.ArtifactPerkNames.Count == 0)
        {
            HasArtifactPerks = false;
            ArtifactSummary = "";
            return;
        }
        HasArtifactPerks = true;

        if (_artifacts is null) _ = LoadArtifactsAsync();
        var mine = SelectedCharacter is { } ch && _artifacts?.TryGetValue(ch.Id, out var a) == true ? a : null;
        // This season's perks, by name (a perk's hash changes from season to season; its name usually doesn't).
        var season = mine?.Perks.Select(p => (Def: _manifest.Item(p.Hash), p.Active)).Where(p => p.Def is not null).ToList();

        var rows = new List<ArtifactRow>();
        foreach (var hash in _build.ArtifactPerks)
            if (_manifest.Item(hash) is { } def) rows.Add(Row(def.Name, def, season));
        foreach (var written in _build.ArtifactPerkNames)
        {
            var def = season?.FirstOrDefault(p => BuildImporter.SameArtifactPerk(written, p.Def!.Name)).Def
                      ?? _manifest.ArtifactPerkDefs().FirstOrDefault(d => BuildImporter.SameArtifactPerk(written, d.Name));
            rows.Add(Row(def?.Name ?? written, def, season));
        }
        foreach (var r in rows.DistinctBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(r => r.Active ? 1 : r.Status.StartsWith("Pick", StringComparison.Ordinal) ? 0 : 2))
            ArtifactPerks.Add(r);

        var fromNotes = _build.ArtifactPerks.Count == 0 ? " The build lists them in its notes." : "";
        var who = SelectedCharacter?.ClassName ?? "character";
        ArtifactSummary = mine is null
            ? "Bungie doesn't let apps pick artifact perks, so choose these in game (Director › Seasonal Artifact)." + fromNotes
            : $"Bungie doesn't let apps pick artifact perks, so choose these in game (Director › Seasonal Artifact). " +
              $"Your {who} has {ArtifactPerks.Count(r => r.Active)} of them active ({mine.PointsUsed} artifact points spent)." + fromNotes;
    }

    static ArtifactRow Row(string name, ItemDef? def, List<(ItemDef? Def, bool Active)>? season)
    {
        if (season is null)
            return new ArtifactRow(name, def?.IconUrl, def is null ? "Not found in any artifact" : "Pick this in game", false);
        var match = season.FirstOrDefault(p => p.Def!.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (match.Def is null)
            return new ArtifactRow(name, def?.IconUrl, "Not in this season's artifact (from an older season)", false);
        return match.Active
            ? new ArtifactRow(name, match.Def.IconUrl, "✓ Active", true)
            : new ArtifactRow(name, match.Def.IconUrl, "Pick this in game", false);
    }

    async Task LoadArtifactsAsync()
    {
        if (_loadingArtifacts || _api is null || _membership is null) return;
        _loadingArtifacts = true;
        try
        {
            _artifacts = await ArtifactService.LoadAsync(_api, _membership);
        }
        catch (Exception)
        {
            _artifacts = []; // show the list without live status rather than nothing
        }
        finally
        {
            _loadingArtifacts = false;
        }
        ShowArtifactPerks();
    }
}
