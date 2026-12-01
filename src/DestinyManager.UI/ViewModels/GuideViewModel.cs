using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Profile;
using DestinyManager.Core.Progress;

namespace DestinyManager.App.ViewModels;

/// <summary>One quest step or bounty on the Play next page.</summary>
public sealed record QuestRow(string Name, string? IconUrl, string Context, string Description, IReadOnlyList<string> Objectives,
    double Percent, string Badge)
{
    public bool HasContext => Context.Length > 0;
    public bool HasBadge => Badge.Length > 0;
}

/// <summary>A group on the Play next page ("Story campaigns", "Exotic quests"...).</summary>
public sealed record QuestGroup(string Title, string Intro, IReadOnlyList<QuestRow> Quests);

/// <summary>One equipped slot on the Power page.</summary>
public sealed record PowerRow(string Slot, string Equipped, int EquippedPower, string Better, bool HasBetter);

/// <summary>One weekly milestone or expiring pursuit on the This week page.</summary>
public sealed record WeeklyRow(string Name, string? IconUrl, string Description, IReadOnlyList<string> Details, string State, bool Done)
{
    public bool HasDescription => Description.Length > 0;
}

/// <summary>
/// The GUIDE section: what to play next (live quests), how to raise Power, and this week's checklist.
/// Quest and weekly data are fetched the first time the section is opened, so start-up doesn't pay for them.
/// </summary>
public sealed partial class GuideViewModel : ViewModelBase
{
    BungieClient? _api;
    DestinyMembership? _membership;
    ProfileSnapshot? _profile;
    Manifest? _manifest;
    CharacterInfo? _character;
    ProgressDataService.Index? _defs;
    ProgressSnapshot? _snapshot;
    Task? _loading;

    [ObservableProperty] public partial string Status { get; set; } = "Open this section to load your quests.";
    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial QuestRow? NextStep { get; set; }
    [ObservableProperty] public partial string NextStepWhy { get; set; } = "";
    [ObservableProperty] public partial string PowerSummary { get; set; } = "";
    [ObservableProperty] public partial string PowerAdvice { get; set; } = "";
    [ObservableProperty] public partial string ResetText { get; set; } = "";

    public bool HasNextStep => NextStep is not null;
    partial void OnNextStepChanged(QuestRow? value) => OnPropertyChanged(nameof(HasNextStep));

    public ObservableCollection<QuestGroup> QuestGroups { get; } = [];
    public ObservableCollection<PowerRow> PowerRows { get; } = [];
    public ObservableCollection<WeeklyRow> Weekly { get; } = [];
    public ObservableCollection<WeeklyRow> Endgame { get; } = [];
    public ObservableCollection<WeeklyRow> Expiring { get; } = [];

    // Start here › Words explained
    [ObservableProperty] public partial string WordsFilter { get; set; } = "";
    public ObservableCollection<GlossaryTerm> Words { get; } = new(Glossary.Terms);
    partial void OnWordsFilterChanged(string value)
    {
        Words.Clear();
        var f = value.Trim();
        foreach (var t in Glossary.Terms.Where(t => f.Length == 0 || t.Term.Contains(f, StringComparison.OrdinalIgnoreCase)
                     || t.Meaning.Contains(f, StringComparison.OrdinalIgnoreCase)))
            Words.Add(t);
    }

    public bool HasEndgame => Endgame.Count > 0;
    public bool HasExpiring => Expiring.Count > 0;

    /// <summary>Called whenever the inventory or the selected character changes.</summary>
    public void SetContext(BungieClient api, DestinyMembership membership, Manifest manifest, ProfileSnapshot profile, CharacterInfo? character)
    {
        var accountChanged = !ReferenceEquals(_membership, membership);
        (_api, _membership, _manifest, _profile, _character) = (api, membership, manifest, profile, character);
        if (accountChanged) _snapshot = null;
        ShowPower();
        ShowProgress();
        if (_wanted && _snapshot is null && _loading is null) _loading = LoadAsync(); // opened before the inventory had loaded
    }

    /// <summary>The section was opened: load quests and weeklies once (Refresh reloads them).</summary>
    public Task EnsureLoadedAsync()
    {
        _wanted = true;
        if (_snapshot is not null || _api is null) return Task.CompletedTask;
        return _loading ??= LoadAsync();
    }

    bool _wanted;

    [RelayCommand]
    Task Refresh() => _loading is { IsCompleted: false } ? _loading : _loading = LoadAsync();

    async Task LoadAsync()
    {
        if (_api is null || _membership is null)
        {
            Status = "Sign in and wait for your inventory to load first.";
            _loading = null;
            return;
        }
        IsLoading = true;
        try
        {
            Status = "Loading your quests and this week's activities...";
            _defs ??= await ProgressDataService.LoadAsync(_api);
            _snapshot = await ProgressService.LoadAsync(_api, _membership, _defs);
            Status = $"Updated {_snapshot.LoadedAt:t}. Press Refresh after you play to see new progress.";
            ShowProgress();
            try
            {
                _ranks = await GuardianRankService.LoadAsync(_api, _membership, _character?.Id, _defs);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RankSummary = "Couldn't load your Guardian Rank: " + ex.Message;
            }
            ShowRanks();
        }
        catch (Exception ex)
        {
            Status = "Couldn't load your quests: " + ex.Message;
        }
        finally
        {
            IsLoading = false;
            _loading = null;
        }
    }

    // ------------------------------------------------------------ Play next

    /// <summary>Bungie's quest categories, in the order a new or returning player should take them.</summary>
    static readonly (string Tag, string Title, string Intro)[] Groups =
    [
        ("new_light", "The basics", "Start with these. They teach you the game and unlock the main activities."),
        ("onramp", "Getting started", "Short quests that introduce activities and systems as you reach them."),
        ("campaign", "Story campaigns", "Story missions. Play each quest line in order; finishing a step unlocks the next."),
        ("featured", "Featured right now", "Quests Bungie is highlighting at the moment."),
        ("seasonal", "This season", "Time-limited story and rewards. Finish these before the season ends."),
        ("event", "Events", "Limited-time event quests."),
        ("exotic", "Exotic quests", "Each one ends with an exotic weapon or armor piece."),
        ("playlists", "Activity quests", "Quests for strikes, the Crucible and Gambit."),
        ("", "Other quests", ""),
    ];

    void ShowProgress()
    {
        QuestGroups.Clear();
        Weekly.Clear();
        Endgame.Clear();
        Expiring.Clear();
        NextStep = null;
        NextStepWhy = "";
        ResetText = "";
        if (_snapshot is null || _character is null)
        {
            RaiseLists();
            return;
        }

        var mine = _snapshot.Pursuits.Where(p => p.CharacterId == _character.Id).ToList();
        var quests = mine.Where(p => !p.Def.IsBounty).ToList();
        var used = new HashSet<PursuitProgress>();
        foreach (var (tag, title, intro) in Groups)
        {
            var inGroup = quests.Where(q => !used.Contains(q) && (tag.Length == 0 || q.Def.Has(tag)))
                .OrderBy(q => q.Complete) // ready to turn in first
                .ThenByDescending(q => q.Fraction)
                .ToList();
            if (inGroup.Count == 0) continue;
            used.UnionWith(inGroup);
            QuestGroups.Add(new QuestGroup(title, intro, inGroup.Select(QuestRowFor).ToList()));

            if (NextStep is null && inGroup.FirstOrDefault(q => !q.Complete) is { } next)
            {
                NextStep = QuestRowFor(next);
                NextStepWhy = $"From \"{title}\": {intro}";
            }
        }

        var bounties = mine.Where(p => p.Def.IsBounty).OrderBy(b => b.Complete).ThenBy(b => b.Expires).ToList();
        if (bounties.Count > 0)
            QuestGroups.Add(new QuestGroup("Bounties", "Small tasks for quick rewards. Most expire at the weekly or daily reset.",
                bounties.Select(QuestRowFor).ToList()));

        if (NextStep is null && quests.Count == 0)
            NextStepWhy = "This character has no quests right now. Visit the Tower or the Director (map) to pick some up: the Quests tab in game shows what's available.";

        ShowWeek(mine);
        RaiseLists();
    }

    static QuestRow QuestRowFor(PursuitProgress p)
    {
        var context = string.Join("  ·  ", new[] { p.Def.QuestLine is { } line && line != p.Def.Name ? line : null, p.StepText }.OfType<string>());
        var objectives = p.Objectives.Select(o => SameText(o.Description, p.Def.Description) ? (o.Complete ? "✓ Done" : "○ Not done yet") : o.Line).ToList();
        var badge = p.Complete ? "Ready to turn in" : p.Expires is { } e && e - DateTimeOffset.Now < TimeSpan.FromDays(3) ? "Expires " + Relative(e) : "";
        var description = p.Def.Description.Length > 0 ? p.Def.Description : p.Def.Summary ?? "";
        return new QuestRow(p.Def.Name, p.Def.IconUrl, context, description, objectives, Math.Round(p.Fraction * 100), badge);
    }

    // ------------------------------------------------------------ This week

    void ShowWeek(List<PursuitProgress> mine)
    {
        var milestones = _snapshot!.Milestones.Where(m => m.CharacterId == _character!.Id).ToList();
        if (milestones.Select(m => m.Ends).Where(e => e > DateTimeOffset.Now).Min() is { } reset)
            ResetText = $"Weekly reset {Relative(reset)} ({reset.ToLocalTime():ddd h:mm tt}).";

        foreach (var m in milestones.OrderBy(m => m.Done).ThenBy(m => m.Name))
        {
            var details = new List<string>();
            if (m.Activities.Count > 0) details.Add(string.Join(", ", m.Activities));
            details.AddRange(m.Objectives.Where(o => o.Description.Length > 0).Select(o => SameText(o.Description, m.Description) ? (o.Complete ? "✓ Done" : "○ Not done yet") : o.Line));
            details.AddRange(m.Rewards.Select(r => $"{(r.Earned ? "✓" : "○")} {r.Name}"));
            var state = m.Done ? "✓ Done" : m.Objectives.Count + m.Rewards.Count == 0 ? "Available" : "To do";
            var row = new WeeklyRow(m.Name, m.IconUrl, m.Description, details, state, m.Done);
            (m.IsEndgame ? Endgame : Weekly).Add(row);
        }

        foreach (var p in mine.Where(p => p.Expires is { } e && e > DateTimeOffset.Now && e - DateTimeOffset.Now < TimeSpan.FromDays(7) && !p.Complete)
                     .OrderBy(p => p.Expires))
            Expiring.Add(new WeeklyRow(p.Def.Name, p.Def.IconUrl, "", p.Objectives.Select(o => o.Line).ToList(),
                "Expires " + Relative(p.Expires!.Value), false));
    }

    void RaiseLists()
    {
        OnPropertyChanged(nameof(HasEndgame));
        OnPropertyChanged(nameof(HasExpiring));
    }

    // ------------------------------------------------------------ Power

    static readonly uint[] PowerSlots = [.. Buckets.Weapons, .. Buckets.Armor];

    /// <summary>Power from the inventory already loaded: no extra download.</summary>
    void ShowPower()
    {
        PowerRows.Clear();
        PowerSummary = "";
        PowerAdvice = "";
        if (_profile is null || _manifest is null || _character is null) return;
        var ch = _character;

        var equipped = PowerSlots.Select(b => _profile.Items.FirstOrDefault(i => i.CharacterId == ch.Id && i.Equipped && i.BucketHash == b)).ToList();
        if (equipped.Any(e => e is null)) return;
        var total = equipped.Sum(e => e!.Power);
        var average = total / PowerSlots.Length;
        var bonus = Math.Max(0, ch.Light - average);

        var gain = 0;
        foreach (var (bucket, item) in PowerSlots.Zip(equipped))
        {
            // The highest-Power copy this character could wear in this slot (not one another character is wearing).
            var best = _profile.Items
                .Where(i => i.BucketHash == bucket && i.Power > item!.Power && !(i.Equipped && i.CharacterId != ch.Id)
                    && (!i.Def.IsArmor || i.Def.ClassType == ch.ClassType || i.Def.ClassType == 3))
                .OrderByDescending(i => i.Power).FirstOrDefault();
            var better = best is null ? "" : $"{best.Name} ({best.Power}, {_profile.LocationName(best)}): +{best.Power - item!.Power}";
            if (best is not null) gain += best.Power - item!.Power;
            PowerRows.Add(new PowerRow(_manifest.BucketName(bucket), item!.Name, item.Power, better, best is not null));
        }

        PowerSummary = $"Your {ch.ClassName} is Power {ch.Light}: the average of the 8 weapons and armor pieces you're wearing ({average})"
            + (bonus > 0 ? $", plus {bonus} from bonuses such as the seasonal artifact." : ".");
        PowerAdvice = gain > 0
            ? $"You already own higher-Power gear. Wearing it would raise your average to about {(total + gain) / PowerSlots.Length}. "
              + "Equip it from the Inventory page, or press Best of my gear. You can only wear one exotic weapon and one exotic armor piece at a time."
            : "You're already wearing your highest-Power gear. To go higher, play activities: new gear drops a little above your current Power, "
              + "and weekly activities (see This week) give the biggest jumps.";
    }

    /// <summary>An objective that just repeats the description ("Complete the mission.").</summary>
    static bool SameText(string a, string b) =>
        string.Equals(a.Trim().TrimEnd('.'), b.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    static string Relative(DateTimeOffset when)
    {
        var span = when - DateTimeOffset.Now;
        if (span.TotalHours < 1) return "in under an hour";
        if (span.TotalHours < 48) return $"in {(int)span.TotalHours} hours";
        return $"in {(int)span.TotalDays} days";
    }
}
