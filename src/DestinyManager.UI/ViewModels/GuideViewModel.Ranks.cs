using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using DestinyManager.Core.Progress;

namespace DestinyManager.App.ViewModels;

/// <summary>A Guardian Rank in the list: number, name, how many objectives are done, and whether it's yours.</summary>
public sealed record RankRow(RankProgress Progress, bool IsCurrent, bool IsNext, bool Reached)
{
    public int Rank => Progress.Def.Rank;
    public string Title => $"Rank {Rank}: {Progress.Def.Name}";
    public string Count => Progress.Total == 0 ? "" : $"{Progress.Done} of {Progress.Total} done";
    public string Badge => IsCurrent ? "You're here" : IsNext ? "Next" : Reached ? "Reached" : "";
    public bool HasBadge => Badge.Length > 0;
    public double Fraction => Progress.Total == 0 ? 0 : Progress.Done / (double)Progress.Total;
}

/// <summary>One objective a rank asks for: what it says, your progress, and words in it explained.</summary>
public sealed record RankObjectiveRow(string Name, string Group, string Description, IReadOnlyList<string> Progress, bool Complete, string Tip)
{
    public bool HasGroup => Group.Length > 0;
    public bool HasDescription => Description.Length > 0;
    public bool HasTip => Tip.Length > 0;
    public double CardOpacity => Complete ? 0.6 : 1;
}

// Guide › Guardian Rank: your rank, every rank's objectives with your progress, and plain-English help for each.
public sealed partial class GuideViewModel
{
    public ObservableCollection<RankRow> RankRows { get; } = [];
    public ObservableCollection<RankObjectiveRow> RankObjectives { get; } = [];
    [ObservableProperty] public partial RankRow? SelectedRank { get; set; }
    [ObservableProperty] public partial string RankSummary { get; set; } = "";
    [ObservableProperty] public partial string RankDetailTitle { get; set; } = "";
    [ObservableProperty] public partial string RankDetailText { get; set; } = "";
    [ObservableProperty] public partial bool HideDoneObjectives { get; set; }

    GuardianRankSnapshot? _ranks;

    /// <summary>Glossary words to look for in objective text (longest first, so "Iron Banner" wins over "Banner").</summary>
    static readonly List<(Regex Pattern, GlossaryTerm Term)> TipWords = Glossary.Terms
        .Select(t => (Word: t.Term, Term: t)) // whole terms only: "Energy" alone shouldn't pull in the weapon-slot entry
        .Where(x => x.Word.Length > 3 && x.Term.Group != "This app")
        .OrderByDescending(x => x.Word.Length)
        .Select(x => (new Regex(@"\b" + Regex.Escape(x.Word) + @"(s|es)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), x.Term))
        .ToList();

    static readonly Regex BuyFrom = new(@"\b(purchase|buy)\w*\b.*\bfrom\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    void ShowRanks()
    {
        var keep = SelectedRank?.Rank;
        RankRows.Clear();
        if (_ranks is null || _ranks.Ranks.Count == 0)
        {
            RankSummary = _ranks is null ? "" : "Bungie didn't send any Guardian Rank data.";
            SelectedRank = null;
            return;
        }

        var current = _ranks.Current;
        foreach (var r in _ranks.Ranks)
            RankRows.Add(new RankRow(r, r.Def.Rank == current, r.Def.Rank == current + 1, r.Def.Rank <= current));

        var currentDef = _ranks.Ranks.FirstOrDefault(r => r.Def.Rank == current)?.Def;
        var here = _ranks.Ranks.FirstOrDefault(r => r.Def.Rank == current);
        var next = _ranks.Ranks.FirstOrDefault(r => r.Def.Rank == current + 1);
        // A rank's objectives are what it takes to finish it: completing rank 4's moves you up to rank 5.
        RankSummary = $"You're Guardian Rank {current}" + (currentDef is { } cd && cd.Name.Length > 0 ? $" ({cd.Name})" : "") + "."
            + (next is null ? " That's the top rank."
               : here is { Total: > 0 } h ? $" To reach rank {next.Def.Rank}, finish rank {current}'s objectives: {h.Done} of {h.Total} done."
               : $" Next is rank {next.Def.Rank}.")
            + (_ranks.Highest > current ? $" Your highest ever is {_ranks.Highest}; the higher ranks start over each season." : "");

        SelectedRank = RankRows.FirstOrDefault(r => r.Rank == keep)
            ?? RankRows.FirstOrDefault(r => r.IsCurrent)
            ?? RankRows.FirstOrDefault(r => r.IsNext)
            ?? RankRows[0];
        ShowRankObjectives();
    }

    partial void OnSelectedRankChanged(RankRow? value) => ShowRankObjectives();
    partial void OnHideDoneObjectivesChanged(bool value) => ShowRankObjectives();

    void ShowRankObjectives()
    {
        RankObjectives.Clear();
        if (SelectedRank is not { } row)
        {
            RankDetailTitle = RankDetailText = "";
            return;
        }
        var def = row.Progress.Def;
        RankDetailTitle = row.Title;
        RankDetailText = (def.Description.Length > 0 ? def.Description + " " : "")
            + (row.Progress.Total == 0 ? "" : $"{row.Progress.Done} of {row.Progress.Total} objectives done.");

        foreach (var o in row.Progress.Objectives.OrderBy(o => o.Complete))
        {
            if (HideDoneObjectives && o.Complete) continue;
            var progress = o.Objectives.Count > 1 || o.Objectives.Any(x => x.Completion > 1)
                ? o.Objectives.Select(x => $"{x.Description}: {x.Text}").ToList()
                : [];
            RankObjectives.Add(new RankObjectiveRow(o.Def.Name, o.Group, o.Def.Description, progress, o.Complete,
                o.Complete ? "" : Tip(o.Def.Name + " " + o.Def.Description + " " + o.Group)));
        }
    }

    /// <summary>Destiny words in the objective, explained (from Words explained), so a new player knows what to do.</summary>
    static string Tip(string text)
    {
        var used = new HashSet<GlossaryTerm>();
        var lines = new List<string>();
        if (BuyFrom.IsMatch(text)) lines.Add("Gear › Vendors in this app shows what every vendor sells right now and what you can afford.");
        foreach (var (pattern, term) in TipWords)
        {
            if (lines.Count == 3) break;
            if (used.Contains(term) || !pattern.IsMatch(text)) continue;
            used.Add(term);
            lines.Add($"{term.Term}: {term.Meaning}");
        }
        return string.Join("\n", lines);
    }
}
