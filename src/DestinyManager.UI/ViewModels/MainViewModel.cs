using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DestinyManager.Core.Builds;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Config;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Optimization;
using DestinyManager.Core.Profile;
using DestinyManager.Core.Wishlists;
using ManifestDb = DestinyManager.Core.Manifest.Manifest;

namespace DestinyManager.App.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    readonly AppSettings _settings = SettingsStore.Load();
    readonly WishlistService _wishlist = new();
    readonly BungieClient? _api;
    ManifestDb? _manifest;
    DestinyMembership? _membership;
    ProfileSnapshot? _profile;
    BuildPlan? _build;
    OptimizationResult? _result;
    string? _pendingState;
    bool _loadingCharacters;
    bool _switchingBuild;

    public LoadoutEditorViewModel Editor { get; }

    /// <summary>GUIDE section: what to play next, Power, this week (and Start here › Words explained).</summary>
    public GuideViewModel Guide { get; } = new();

    public MainViewModel()
    {
        Editor = new LoadoutEditorViewModel(SaveCustomBuildAsync);
        BuildUrl = IsCustom(_settings.LastBuildUrl) ? "" : _settings.LastBuildUrl ?? "";
        AutoApply = _settings.AutoApply;
        AutoLock = _settings.AutoLock;
        Mode = ModeOptions.Contains(_settings.Mode) ? _settings.Mode : "PvE";
        MetaHighlight = MetaHighlightOptions.Contains(_settings.MetaHighlight) ? _settings.MetaHighlight : "Off";
        _wishlist.Mode = CurrentMode;
        var stored = SavedBuildStore.Load();
        foreach (var saved in stored.Where(b => !IsLive(b.SourceUrl)).OrderByDescending(b => b.SavedAt)) SavedBuilds.Add(saved);
        if (stored.Any(b => IsLive(b.SourceUrl))) SavedBuildStore.Save(SavedBuilds); // "Best of my gear" is a button now, not a saved build
        RefreshVisibleBuilds();
        try
        {
            _api = new BungieClient(AppConfig.Load(), new TokenStore());
            // When a sign-in can't be renewed quietly (it ran out, or a copy of the site without the sign-in function,
            // where sign-ins last about an hour), reopen the Bungie window. Bungie remembers you, so it usually closes
            // by itself or needs one click.
            _api.Reauthorize = async _ =>
            {
                var state = NewState();
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    Status = "Your Bungie sign-in ran out. Renewing it...");
                return await Platform.Current.SignInAsync(_api.BuildAuthorizeUrl(state), state);
            };
            IsSignedIn = _api.IsSignedIn;
            Status = IsSignedIn ? "Loading..." : "Sign in with your Bungie.net account to get started.";
        }
        catch (Exception ex)
        {
            Status = ex.Message;
        }
    }

    // ------------------------------------------------------------ bindable state

    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsSignedIn { get; set; }
    [ObservableProperty] public partial string AccountName { get; set; } = "";
    [ObservableProperty] public partial bool ShowPasteBox { get; set; }
    [ObservableProperty] public partial string PastedRedirect { get; set; } = "";
    [ObservableProperty] public partial string BuildUrl { get; set; } = "";
    [ObservableProperty] public partial string BuildName { get; set; } = "No build loaded";
    [ObservableProperty] public partial string BuildDetail { get; set; } = "Paste a dim.gg share link (or a builders.gg page) above and press Import.";
    [ObservableProperty] public partial CharacterInfo? SelectedCharacter { get; set; }
    [ObservableProperty] public partial bool AutoApply { get; set; }
    /// <summary>Lock the gear a build uses when it's applied (Inventory tab toggle).</summary>
    [ObservableProperty] public partial bool AutoLock { get; set; }
    /// <summary>Inventory toggle: "Off", or "PvE"/"PvP" to light up meta weapons for that mode and fade everything else.</summary>
    [ObservableProperty] public partial string MetaHighlight { get; set; } = "Off";
    public string[] MetaHighlightOptions { get; } = ["Off", "PvE", "PvP"];
    [ObservableProperty] public partial string PlanHeader { get; set; } = "Steps";
    [ObservableProperty] public partial string PlanSectionHeader { get; set; } = "YOUR PLAN";
    [ObservableProperty] public partial string FarmHeader { get; set; } = "Missing gear";
    [ObservableProperty] public partial string DismantleHeader { get; set; } = "Dismantle";
    [ObservableProperty] public partial string InfuseHeader { get; set; } = "Infuse";
    [ObservableProperty] public partial string NotesHeader { get; set; } = "Notes";

    public bool IsSignedOut => !IsSignedIn;

    /// <summary>Desktop-only options (paste-a-link sign-in, editing a local file) are hidden on the website.</summary>
    public bool IsDesktop => Platform.Current?.IsWeb != true;

    public string SignInPrivacyNote => IsDesktop
        ? "Your sign-in is stored encrypted on this PC only."
        : "Your sign-in and settings stay in this browser only. You stay signed in for 90 days; after that, Bungie's page usually signs you straight back in.";

    [ObservableProperty] public partial SavedBuild? SelectedSavedBuild { get; set; }

    [ObservableProperty] public partial string VaultFilter { get; set; } = "";
    [ObservableProperty] public partial string RollsFilter { get; set; } = "Needs action";
    [ObservableProperty] public partial string RollsHeader { get; set; } = "Weapon rolls";

    public string[] RollsFilters { get; } = ["Needs action", "All", "× Dismantle", "↑ Infusion fuel", "Review", "★ God roll", "Keep"];
    public ObservableCollection<RollRow> Rolls { get; } = [];

    partial void OnRollsFilterChanged(string value) => ShowRolls();

    // ------------------------------------------------------------ recommendations (live meta builds)

    List<Recommendation> _recs = [];
    List<(MetaBuildListing listing, BuildPlan plan)> _metaBuilds = [];

    /// <summary>Weapon tiers from what this season's builds and top PvP players use (rebuilt when builds load).</summary>
    WeaponTiers _tiers = WeaponTiers.Empty;

    /// <summary>
    /// One line per mode for a weapon's hover text: its tier (from live usage) and how your copy's roll grades.
    /// "PvE: A tier · in 7 of 51 popular builds · your roll: God roll".
    /// </summary>
    IEnumerable<string> TierLines(OwnedItem weapon, string rollWord = "your roll")
    {
        if (_manifest is null) yield break;
        var (pve, pvp, _) = _wishlist.RollCount > 0 ? _wishlist.RateByMode(weapon, _manifest) : (null, null, false);
        foreach (var (mode, rating) in new[] { (GameMode.PvE, pve), (GameMode.PvP, pvp) })
        {
            var tier = _tiers.For(weapon.Name, mode);
            var roll = rating is null || rating.Grade == RollGrade.NotListed ? "" : $" · {rollWord}: {rating.Label}";
            yield return $"{tier.ModeName}: {tier.Text}{roll}";
        }
    }

    public string[] ModeOptions { get; } = ["PvE", "PvP", "Both"];
    [ObservableProperty] public partial string Mode { get; set; } = "PvE";
    [ObservableProperty] public partial string RecClass { get; set; } = "All my classes";
    [ObservableProperty] public partial List<string> RecClassOptions { get; set; } = ["All my classes"];
    [ObservableProperty] public partial string RecsInfo { get; set; } = "Loading this season's popular builds...";
    [ObservableProperty] public partial bool IsLoadingRecs { get; set; }
    public ObservableCollection<RecRow> Recommendations { get; } = [];

    GameMode CurrentMode => Mode switch { "PvP" => GameMode.PvP, "Both" => GameMode.Both, _ => GameMode.PvE };

    partial void OnModeChanged(string value)
    {
        _settings.Mode = value;
        SettingsStore.Save(_settings);
        _wishlist.Mode = CurrentMode;
        Recalculate();
        BuildInventory();
        ShowRecommendations();
    }

    partial void OnRecClassChanged(string value) => ShowRecommendations();

    /// <summary>Fetch popular builds (cached 12h) and score them against the inventory. Runs in the background.</summary>
    async Task LoadRecommendationsAsync(bool force)
    {
        if (_api is null || _manifest is null || _profile is null || IsLoadingRecs) return;
        IsLoadingRecs = true;
        try
        {
            var progress = new Progress<string>(s => RecsInfo = s);
            var listings = await MetaBuildSource.GetPopularAsync(_api.Http, _profile.Characters.Select(c => c.ClassName), force, progress);
            var builds = new List<(MetaBuildListing, BuildPlan)>();
            var i = 0;
            foreach (var listing in listings)
            {
                RecsInfo = $"Checking popular builds against your gear ({++i}/{listings.Count})...";
                var json = await MetaBuildSource.GetLoadoutJsonAsync(_api.Http, listing);
                if (json is null) continue;
                try
                {
                    builds.Add((listing, BuildImporter.Parse(json, _manifest, listing.DimUrl)));
                }
                catch
                {
                    // skip a build whose data can't be read
                }
            }
            _metaBuilds = builds;
            _tiers = new WeaponTiers(builds);
            ScoreRecommendations();
            Recalculate(); // popular-build weapons now count as meta
            BuildInventory();
            if (!IsBusy && _profile.InventoryShared && Status.StartsWith("Loaded ", StringComparison.Ordinal))
                Status = $"Loaded {_profile.Items.Count} items at {_profile.LoadedAt:t}. " + Summary(); // counts changed now that meta is known
        }
        catch (Exception ex)
        {
            RecsInfo = "Couldn't load popular builds right now (" + ex.Message + "). Try Find builds again later.";
        }
        finally
        {
            IsLoadingRecs = false;
        }
    }

    [RelayCommand]
    Task FindBuildsAsync() => LoadRecommendationsAsync(force: true);

    void ScoreRecommendations()
    {
        if (_profile is null || _manifest is null) return;
        _recs = _metaBuilds.Select(b => Recommender.Score(b.listing, b.plan, _profile, _manifest, _wishlist)).ToList();
        var classes = new List<string> { "All my classes" };
        classes.AddRange(_profile.Characters.Select(c => c.ClassName).Distinct());
        RecClassOptions = classes;
        if (!classes.Contains(RecClass)) RecClass = classes[0];
        ShowRecommendations();
    }

    void ShowRecommendations()
    {
        Recommendations.Clear();
        if (_recs.Count == 0) return;

        var mode = CurrentMode;
        var shown = _recs
            .Where(r => mode == GameMode.Both || r.Listing.Mode == mode)
            .Where(r => RecClass == "All my classes" || r.Listing.ClassName.Equals(RecClass, StringComparison.OrdinalIgnoreCase))
            .Where(r => _profile!.Characters.Any(c => c.ClassType == r.Plan.ClassType))
            .OrderByDescending(r => r.Fit)
            .ThenBy(r => r.Listing.PopularityRank)
            .ToList();

        foreach (var r in shown)
        {
            var exoticArmor = r.Plan.Armor.FirstOrDefault(a => a.Def!.IsExotic);
            var fromMatches = r.Listing.ShareId.StartsWith("pvp", StringComparison.Ordinal);
            var subtitle = $"{r.Listing.Subclass} {r.Listing.ClassName}  ·  {(r.Listing.Mode == GameMode.PvP ? "PvP" : "PvE")}  ·  " +
                           (fromMatches
                               ? $"#{r.Listing.PopularityRank} among strong {r.Listing.ClassName} PvP players"
                               : $"#{r.Listing.PopularityRank} most popular {r.Listing.ClassName} build")
                + (r.Listing.Tags.Length > 0 ? $"  ·  {r.Listing.Tags}" : "");
            var missingWeapons = r.Plan.Weapons.Count(w => r.Missing.Contains(w.Name));
            var missingArmor = r.Missing.Count - missingWeapons;
            var advice = r.Missing.Count == 0
                ? "You own everything this build uses. Click Use this build and the app will set it up for you."
                : r.Missing.Any(m => m.EndsWith("(exotic)"))
                    ? "This build depends on an exotic armor piece you don't have yet. Use this build to see where to get it in Your plan › Missing gear."
                    : missingWeapons == 0
                        ? "You have all the weapons and the exotic. The missing armor can be swapped for armor you already have, so you can play it now."
                        : missingArmor == 0
                            ? $"You're missing {missingWeapons} weapon{(missingWeapons == 1 ? "" : "s")}. Use this build to see where to get {(missingWeapons == 1 ? "it" : "them")} in Your plan › Missing gear."
                            : $"You're missing {missingWeapons} weapon{(missingWeapons == 1 ? "" : "s")} and some armor. Use this build to see where to get them in Your plan › Missing gear; other armor can stand in meanwhile.";
            Recommendations.Add(new RecRow(
                r,
                r.Plan.Name,
                subtitle,
                $"You own {r.Have} of {r.Total} pieces",
                advice,
                r.Owned.Count > 0 ? "You have: " + string.Join(", ", r.Owned) : "",
                r.Missing.Count > 0 ? "Missing: " + string.Join(", ", r.Missing) : "",
                exoticArmor?.Def?.IconUrl ?? r.Plan.Subclass?.Def?.IconUrl));
        }

        RecsInfo = shown.Count > 0
            ? mode == GameMode.PvP
                ? $"{shown.Count} PvP builds, best match for your gear first. They're what strong players are running this week, " +
                  "worked out from Bungie's own match reports (Trials, Competitive, Iron Banner and Crucible), grouped by class, subclass and exotic. Updated every 6 hours."
                : $"{shown.Count} popular builds from builders.gg this season{(mode == GameMode.Both ? " and this week's PvP builds from Bungie's match reports" : "")}, " +
                  "best match for your gear first. Updated automatically."
            : mode == GameMode.PvP
                ? "This week's PvP builds aren't available right now (they're worked out from Bungie's match reports every 6 hours). Try Find builds again later, or switch to PvE."
                : "No popular builds found for that filter.";
        ComputeQuickStart();
    }

    /// <summary>Recommendations tab: make a meta build the active build (and save it).</summary>
    [RelayCommand]
    void UseRecommendation(RecRow? row)
    {
        if (row is null) return;
        var switching = SelectedCharacter is { } current && !BuildFits(row.Rec.Plan, current);
        SetBuild(row.Rec.Plan);
        EnsureCharacterFor(row.Rec.Plan);
        RememberBuild(row.Rec.Plan);
        BuildUrl = row.DimUrl;
        Recalculate();
        Status = $"\"{row.Title}\" is now your active build" + (switching ? $" and your {SelectedCharacter?.ClassName} is selected" : "") +
                 ". Open Your plan to see the steps and what you're missing.";
    }

    /// <summary>Meta weapons: weapons in this season's popular builds, in your saved builds, or on your meta list.</summary>
    Dictionary<string, string> MetaReasons()
    {
        var reasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in MetaWeaponList.Load()) reasons[name] = "on your meta list";
        if (_manifest is null) return reasons;

        foreach (var group in _metaBuilds
                     .Where(b => CurrentMode == GameMode.Both || b.listing.Mode == CurrentMode)
                     .SelectMany(b => b.plan.Weapons.Select(w => w.Name))
                     .GroupBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            reasons.TryAdd(group.Key, group.Count() == 1 ? "used in a popular build this season" : $"used in {group.Count()} popular builds this season");
        }

        foreach (var saved in SavedBuilds)
        {
            try
            {
                var plan = BuildImporter.Parse(saved.LoadoutJson, _manifest, saved.SourceUrl);
                foreach (var w in plan.Weapons) reasons.TryAdd(w.Name, $"used in your saved build \"{saved.Name}\"");
            }
            catch
            {
                // A corrupt saved build shouldn't stop the review.
            }
        }
        return reasons;
    }

    /// <summary>Locks every god roll and kept meta weapon that isn't locked yet.</summary>
    [RelayCommand]
    async Task LockKeepersAsync()
    {
        if (_result is null || _profile is null || _api is null || _membership is null) return;
        var fallbackCharacter = SelectedCharacter?.Id ?? _profile.Characters.FirstOrDefault()?.Id;
        var actions = _result.Rolls
            .Where(r => r.ShouldLock && !r.Item.Locked)
            .Select(r => new PlannedAction
            {
                Kind = ActionKind.Lock,
                Item = r.Item,
                CharacterId = r.Item.CharacterId ?? fallbackCharacter,
                Description = $"Lock {r.Item.Name}",
            })
            .ToList();

        if (actions.Count == 0)
        {
            Status = "All your god rolls and meta weapons are already locked.";
            return;
        }

        await RunBusy(async () =>
        {
            var progress = new Progress<PlannedAction>(a => Status = $"{a.Description}...");
            await new ActionExecutor(_api, _membership).RunAsync(actions, progress);
            var done = actions.Count(a => a.Status == ActionStatus.Done);
            var failed = actions.Where(a => a.Status == ActionStatus.Failed).ToList();
            await LoadProfileAsync();
            Status = $"Locked {done} weapon(s)." + (failed.Count > 0 ? $" {failed.Count} failed: {failed[0].Result}" : "");
        });
    }

    [RelayCommand]
    static void OpenMetaList()
    {
        MetaWeaponList.Load(); // creates the file with instructions if it doesn't exist yet
        Platform.Current.OpenFile(MetaWeaponList.FilePath);
    }

    void ShowRolls()
    {
        Rolls.Clear();
        if (_result is null || _profile is null) return;
        foreach (var r in _result.Rolls)
        {
            var include = RollsFilter switch
            {
                "All" => true,
                "Needs action" => r.Verdict is RollVerdict.Dismantle or RollVerdict.InfusionFuel or RollVerdict.Review,
                _ => r.VerdictLabel == RollsFilter,
            };
            if (!include) continue;
            var detail = $"{r.Item.Def.ItemTypeDisplayName}  ·  {r.Item.Power}  ·  {_profile.LocationName(r.Item)}" + (r.Item.Locked ? "  ·  Locked" : "");
            Rolls.Add(new RollRow(r.Item.Name, detail, r.Rating.Label, r.VerdictLabel, r.Advice, r.Item.Def.IconUrl, r.Badge));
        }
        var dismantle = _result.Rolls.Count(r => r.Verdict == RollVerdict.Dismantle);
        var fuel = _result.Rolls.Count(r => r.Verdict == RollVerdict.InfusionFuel);
        var god = _result.Rolls.Count(r => r.Verdict == RollVerdict.GodRoll);
        RollsHeader = $"Weapon rolls (★{god} ↑{fuel} ×{dismantle})";
    }

    public ObservableCollection<InventoryColumn> InventoryColumns { get; } = [];
    public ObservableCollection<BucketRow> InventoryRows { get; } = [];
    public ObservableCollection<SavedBuild> SavedBuilds { get; } = [];
    public ObservableCollection<CharacterInfo> Characters { get; } = [];
    public ObservableCollection<SlotRow> Slots { get; } = [];
    public ObservableCollection<SubclassRow> SubclassChoices { get; } = [];
    public ObservableCollection<string> Mods { get; } = [];
    public ObservableCollection<ArtifactRow> ArtifactPerks { get; } = [];
    public ObservableCollection<ActionRow> Actions { get; } = [];
    public ObservableCollection<FarmEntry> Farm { get; } = [];
    public ObservableCollection<DismantleRow> Dismantle { get; } = [];
    public ObservableCollection<InfuseRow> Infuse { get; } = [];
    public ObservableCollection<string> Notes { get; } = [];

    partial void OnIsSignedInChanged(bool value) => OnPropertyChanged(nameof(IsSignedOut));

    partial void OnSelectedCharacterChanged(CharacterInfo? value)
    {
        if (_loadingCharacters || value is null) return;
        _settings.SelectedCharacterId = value.Id;
        SettingsStore.Save(_settings);
        RefreshVisibleBuilds();
        if (!_keepBuildOnSwitch) SwitchBuildForCharacter(value);
        Recalculate();
        ShowArtifactPerks();
        RefreshFashion();
        RefreshVendorsForCharacter();
        if (_manifest is not null && _profile is not null) Editor.SetContext(_manifest, _profile, _wishlist, value);
        if (_manifest is not null && _profile is not null && _api is not null && _membership is not null)
            Guide.SetContext(_api, _membership, _manifest, _profile, value);
        ComputeQuickStart();
        if (IsNarrow) BuildInventory(); // phones show only the selected character
    }

    // ------------------------------------------------------------ builds belong to a character's class

    bool _keepBuildOnSwitch;

    /// <summary>Saved builds for the selected character only (its class, or its own live build).</summary>
    public ObservableCollection<SavedBuild> VisibleSavedBuilds { get; } = [];

    static bool BelongsTo(SavedBuild b, CharacterInfo ch) =>
        IsLive(b.SourceUrl) ? LiveCharacterId(b.SourceUrl) == ch.Id : b.ClassType is 3 or -1 || b.ClassType == ch.ClassType;

    static bool BuildFits(BuildPlan plan, CharacterInfo ch) =>
        IsLive(plan.SourceUrl) ? LiveCharacterId(plan.SourceUrl) == ch.Id : plan.ClassType == 3 || plan.ClassType == ch.ClassType;

    /// <summary>False when this character has no saved builds: the list is greyed out instead of opening empty.</summary>
    public bool HasVisibleSavedBuilds => VisibleSavedBuilds.Count > 0;

    void RefreshVisibleBuilds()
    {
        var ch = SelectedCharacter;
        var keep = SelectedSavedBuild;
        _switchingBuild = true;
        VisibleSavedBuilds.Clear();
        foreach (var b in SavedBuilds.Where(b => ch is null || BelongsTo(b, ch))) VisibleSavedBuilds.Add(b);
        _switchingBuild = false;
        var active = VisibleSavedBuilds.FirstOrDefault(b => b.SourceUrl == _build?.SourceUrl);
        SelectSavedQuietly(keep is not null && VisibleSavedBuilds.Contains(keep) ? keep : active);
        OnPropertyChanged(nameof(SavedBuildsPlaceholder));
        OnPropertyChanged(nameof(HasVisibleSavedBuilds));
    }

    /// <summary>On a character switch: bring back the build last used on that character (or its newest saved build).</summary>
    void SwitchBuildForCharacter(CharacterInfo ch)
    {
        if (_manifest is null) return;
        if (_build is not null && BuildFits(_build, ch))
        {
            SelectSavedQuietly(VisibleSavedBuilds.FirstOrDefault(b => b.SourceUrl == _build.SourceUrl));
            return;
        }

        var remembered = IsLive(_settings.LastBuildUrl) && LiveCharacterId(_settings.LastBuildUrl!) == ch.Id
            ? _settings.LastBuildUrl // "Best of my gear" was the last thing used on this character
            : _settings.BuildByCharacter.GetValueOrDefault(ch.Id);
        if (IsLive(remembered) && _profile is not null)
        {
            SetBuild(BuildLivePlan(ch)); // last used "Best of my gear" on this character: re-pick it fresh
            BuildUrl = "";
            SelectSavedQuietly(null);
            return;
        }
        var saved = VisibleSavedBuilds.FirstOrDefault(b => b.SourceUrl == remembered) ?? VisibleSavedBuilds.FirstOrDefault();
        if (saved is null)
        {
            _build = null;
            OnPropertyChanged(nameof(SavedBuildsPlaceholder));
            BuildName = $"No build chosen for your {ch.ClassName} yet";
            BuildDetail = "Use Start here or Builds › Recommended, make one in the Loadout editor, or use Import build at the top.";
            BuildUrl = "";
            ShowArtifactPerks();
            RefreshFashion();
            SelectSavedQuietly(null);
            return;
        }

        try
        {
            SetBuild(BuildImporter.Parse(saved.LoadoutJson, _manifest, saved.SourceUrl));
            BuildUrl = IsCustom(saved.SourceUrl) ? "" : saved.SourceUrl;
            SelectSavedQuietly(saved);
        }
        catch (Exception ex)
        {
            Status = "Couldn't open that saved build: " + ex.Message;
        }
    }

    /// <summary>A build for another class switches to a character that can use it.</summary>
    void EnsureCharacterFor(BuildPlan plan)
    {
        if (_profile is null || SelectedCharacter is null || BuildFits(plan, SelectedCharacter)) return;
        var target = IsLive(plan.SourceUrl)
            ? Characters.FirstOrDefault(c => c.Id == LiveCharacterId(plan.SourceUrl))
            : Characters.FirstOrDefault(c => c.ClassType == plan.ClassType);
        if (target is null) return;

        _keepBuildOnSwitch = true;
        try
        {
            SelectedCharacter = target;
        }
        finally
        {
            _keepBuildOnSwitch = false;
        }
    }

    /// <summary>Saved tab order (tab tags), or null for the default order.</summary>
    public IReadOnlyList<string>? TabOrder => _settings.TabOrder;

    public void SaveTabOrder(List<string>? order)
    {
        _settings.TabOrder = order;
        SettingsStore.Save(_settings);
    }

    /// <summary>Builds made in the app (custom or live) have no web link to show in the link box.</summary>
    static bool IsCustom(string? sourceUrl) =>
        sourceUrl?.StartsWith("custom:", StringComparison.Ordinal) == true || sourceUrl?.StartsWith("live:", StringComparison.Ordinal) == true;

    /// <summary>Loadout editor's Save: store the custom loadout as a saved build and make it active.</summary>
    async Task SaveCustomBuildAsync(string name, string sourceUrl, string json)
    {
        if (_manifest is null) return;
        await RunBusy(() =>
        {
            var plan = BuildImporter.Parse(json, _manifest, sourceUrl);
            SetBuild(plan);
            EnsureCharacterFor(plan);
            RememberBuild(plan);
            BuildUrl = "";
            Recalculate();
            Status = $"Saved custom loadout \"{name}\". " + Summary();
            return Task.CompletedTask;
        });
    }

    /// <summary>Loadout editor's "Start from active build".</summary>
    [RelayCommand]
    void EditActiveBuild()
    {
        if (_build is null || _result is null)
        {
            Editor.Info = "Pick or import a build first.";
            return;
        }
        Editor.StartFrom(_build, _result);
    }

    partial void OnMetaHighlightChanged(string value)
    {
        if (_settings.MetaHighlight == value) return; // loading the saved setting
        _settings.MetaHighlight = value;
        SettingsStore.Save(_settings);
        BuildInventory();
    }

    partial void OnAutoLockChanged(bool value)
    {
        if (_settings.AutoLock == value) return; // loading the saved setting
        _settings.AutoLock = value;
        SettingsStore.Save(_settings);
        if (_profile is not null) Recalculate(); // add or drop the lock steps in the plan
        Status = value
            ? "Auto-lock is on: gear a build uses gets locked when you apply it."
            : "Auto-lock is off: applying a build won't lock anything. \"Lock keepers\" in Gear › Weapon rolls still works.";
    }

    partial void OnAutoApplyChanged(bool value)
    {
        _settings.AutoApply = value;
        SettingsStore.Save(_settings);
    }

    // ------------------------------------------------------------ startup

    public async Task InitializeAsync()
    {
        if (_api is not null && Platform.Current?.TakePendingSignInCode() is { } code)
        {
            await FinishSignInAsync(code);
            return;
        }
        if (_api is null || !_api.IsSignedIn) return;
        await RunBusy(LoadEverythingAsync);
    }

    async Task LoadEverythingAsync()
    {
        var progress = new Progress<string>(s => Status = s);
        // The item data, the god-roll list and your account don't depend on each other: fetch them at the same time.
        var membership = _membership is null ? ProfileService.GetMembershipAsync(_api!) : Task.FromResult(_membership);
        var wishlist = _wishlist.RollCount == 0 ? _wishlist.LoadAsync(_api!.Http, progress) : Task.CompletedTask;
        _manifest ??= await new ManifestService().LoadAsync(_api!, progress);
        await wishlist;

        Status = "Finding your Destiny account...";
        _membership = await membership;
        AccountName = _membership.DisplayName;

        // A live "Best of my gear" is re-picked once the inventory has loaded (see SwitchBuildForCharacter).
        if (_build is null && !string.IsNullOrWhiteSpace(_settings.LastBuildUrl) && !IsLive(_settings.LastBuildUrl))
        {
            try
            {
                Status = "Re-loading your last build...";
                var saved = SavedBuilds.FirstOrDefault(b => b.SourceUrl == _settings.LastBuildUrl);
                if (saved is not null)
                {
                    SetBuild(BuildImporter.Parse(saved.LoadoutJson, _manifest, saved.SourceUrl));
                    SelectSavedQuietly(saved);
                }
                else
                {
                    // Builds from before saving existed: fetch once, then keep a local copy.
                    SetBuild(await BuildImporter.ImportAsync(_settings.LastBuildUrl, _api!.Http, _manifest));
                    RememberBuild(_build!);
                }
            }
            catch (Exception ex)
            {
                Status = "Couldn't re-load the last build: " + ex.Message;
            }
        }

        await LoadProfileAsync();
    }

    /// <summary>Everything worked out from the inventory: the plan, the editor, recommendations and Start here.</summary>
    void RefreshDerived()
    {
        if (_profile is null) return;
        Recalculate();
        Editor.SetContext(_manifest!, _profile, _wishlist, SelectedCharacter);
        Guide.SetContext(_api!, _membership!, _manifest!, _profile, SelectedCharacter);
        if (_metaBuilds.Count == 0) _ = LoadRecommendationsAsync(force: false); // background: don't hold up the inventory
        else ScoreRecommendations();
        ComputeQuickStart();
    }

    async Task LoadProfileAsync()
    {
        Status = "Loading your inventory...";
        _profile = await ProfileService.LoadAsync(_api!, _membership!, _manifest!);
        _artifacts = null; // re-read (only if the build uses artifact perks)

        _loadingCharacters = true;
        Characters.Clear();
        foreach (var c in _profile.Characters) Characters.Add(c);
        SelectedCharacter = Characters.FirstOrDefault(c => c.Id == (SelectedCharacter?.Id ?? _settings.SelectedCharacterId))
            ?? Characters.FirstOrDefault();
        _loadingCharacters = false;

        // Show only this character's builds, and make sure the active build is one it can use.
        RefreshVisibleBuilds();
        if (SelectedCharacter is { } selected && (_build is null || !BuildFits(_build, selected)))
            SwitchBuildForCharacter(selected);

        BuildInventory();
        RefreshDerived();
        ShowArtifactPerks();
        RefreshFashion();
        Status = _profile.InventoryShared
            ? $"Loaded {_profile.Items.Count} items at {_profile.LoadedAt:t}. " + Summary()
            : "Bungie only shared your equipped gear, not your vault or inventory. The app's Bungie permissions need updating (see Notes).";

        if (AutoApply && _result is not null && _result.Actions.Count > 0)
            await ApplyAsync();
    }

    // ------------------------------------------------------------ sign-in

    [RelayCommand]
    async Task SignInAsync()
    {
        if (_api is null) return;
        _pendingState = NewState();
        try
        {
            Status = "Waiting for you to sign in to Bungie.net...";
            var code = await Platform.Current.SignInAsync(_api.BuildAuthorizeUrl(_pendingState), _pendingState);
            if (code is null)
            {
                Status = "Sign-in cancelled.";
                return;
            }
            await FinishSignInAsync(code);
        }
        catch (Exception ex)
        {
            Status = ex.Message + " You can use \"Sign in with my browser\" instead.";
        }
    }

    [RelayCommand]
    void SignInWithBrowser()
    {
        if (_api is null) return;
        _pendingState = NewState();
        Platform.Current.OpenUrl(_api.BuildAuthorizeUrl(_pendingState));
        ShowPasteBox = true;
        Status = "After you approve, your browser will show an error page for localhost. Copy that page's full address and paste it below.";
    }

    [RelayCommand]
    async Task CompletePastedSignInAsync()
    {
        if (!Uri.TryCreate(PastedRedirect.Trim(), UriKind.Absolute, out var uri))
        {
            Status = "That doesn't look like a web address. Paste the whole address from the browser's address bar.";
            return;
        }
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (string.IsNullOrEmpty(query["code"]))
        {
            Status = "That address has no sign-in code in it.";
            return;
        }
        if (_pendingState is not null && query["state"] != _pendingState)
        {
            Status = "That address is from a different sign-in attempt. Click \"Sign in with my browser\" again.";
            return;
        }
        await FinishSignInAsync(query["code"]!);
    }

    async Task FinishSignInAsync(string code)
    {
        await RunBusy(async () =>
        {
            Status = "Finishing sign-in...";
            await _api!.CompleteSignInAsync(code);
            IsSignedIn = true;
            ShowPasteBox = false;
            PastedRedirect = "";
            await LoadEverythingAsync();
        });
    }

    [RelayCommand]
    void SignOut()
    {
        _api?.SignOut();
        IsSignedIn = false;
        _membership = null;
        _artifacts = null;
        _profile = null;
        AccountName = "";
        Characters.Clear();
        ClearResults();
        Status = "Signed out.";
    }

    static string NewState() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    // ------------------------------------------------------------ build + optimize

    [RelayCommand]
    async Task ImportBuildAsync()
    {
        if (_api is null) return;
        await RunBusy(async () =>
        {
            if (_manifest is null)
            {
                Status = "Sign in first so the game data can load.";
                return;
            }
            Status = "Importing build...";
            SetBuild(await BuildImporter.ImportAsync(BuildUrl, _api.Http, _manifest));
            EnsureCharacterFor(_build!);
            RememberBuild(_build!);
            Recalculate();
            Status = $"Imported \"{_build!.Name}\". " + Summary();
            if (AutoApply && _result is { Actions.Count: > 0 }) await ApplyAsync();
        });
    }

    [RelayCommand]
    async Task RefreshAsync()
    {
        if (_api is null || !_api.IsSignedIn) return;
        await RunBusy(async () =>
        {
            if (_manifest is null || _membership is null) await LoadEverythingAsync();
            else await LoadProfileAsync();
        });
    }

    /// <summary>
    /// The "Optimize now" button: reload the inventory first (so new drops and unlocks count,
    /// and a live build re-picks itself), then run every pending step.
    /// </summary>
    [RelayCommand]
    async Task OptimizeNowAsync()
    {
        if (_profile is null || _api is null) return;
        await RunBusy(async () =>
        {
            var autoApply = AutoApply;
            AutoApply = false; // the refresh below must not apply on its own; we apply right after
            try
            {
                await LoadProfileAsync();
            }
            finally
            {
                AutoApply = autoApply;
            }
            if (_result is not null) await ApplyAsync();
        });
    }

    async Task ApplyAsync() => await ApplyWithResultAsync();

    /// <summary>Reloads the inventory after changes; doesn't loop: the reload must not trigger another auto-apply.</summary>
    async Task ReloadWithoutAutoApplyAsync()
    {
        var autoApply = AutoApply;
        AutoApply = false;
        try
        {
            await LoadProfileAsync();
        }
        finally
        {
            AutoApply = autoApply;
        }
    }

    /// <summary>Runs every pending plan step, reloads the inventory, and returns the steps that ran.</summary>
    async Task<List<PlannedAction>> ApplyWithResultAsync()
    {
        var pending = _result!.Actions.Where(a => a.Status is ActionStatus.Pending or ActionStatus.Failed).ToList();
        if (pending.Count == 0)
        {
            // The gear is right; the build's attached look may still need putting on.
            var look = await ApplyAttachedLookAsync();
            if (look.Length > 0) await ReloadWithoutAutoApplyAsync();
            Status = "Nothing to do. Your character already matches the build." + look;
            return pending;
        }

        foreach (var a in pending) a.Status = ActionStatus.Pending;
        var rows = Actions.ToDictionary(r => r.Action);
        var progress = new Progress<PlannedAction>(a =>
        {
            if (rows.TryGetValue(a, out var row)) row.Refresh();
            Status = $"{a.Description}...";
        });

        await new ActionExecutor(_api!, _membership!).RunAsync(pending, progress);

        var failed = pending.Count(a => a.Status == ActionStatus.Failed);
        var done = pending.Count(a => a.Status == ActionStatus.Done);

        await ReloadWithoutAutoApplyAsync();
        // Then the look attached to this build (Gear › Fashion), on the gear that's on now.
        var lookLine = await ApplyAttachedLookAsync();
        if (lookLine.Length > 0) await ReloadWithoutAutoApplyAsync();
        Status = $"Optimize finished: {done} done, {failed} failed. " + (failed > 0 ? "Failed steps are listed under Notes. " : "") + Summary() + lookLine;
        foreach (var a in pending.Where(a => a.Status == ActionStatus.Failed))
            Notes.Insert(0, $"Failed: {a.Description} ({a.Result})");
        return pending;
    }

    // ------------------------------------------------------------ Start here (one-click setup)

    BuildPlan? _quickPlan;
    [ObservableProperty] public partial string QuickTitle { get; set; } = "Loading your gear...";
    [ObservableProperty] public partial string QuickWhy { get; set; } = "";
    [ObservableProperty] public partial string QuickGear { get; set; } = "";
    public ObservableCollection<string> QuickResults { get; } = [];

    /// <summary>Name → number of this mode's popular builds using it (armor only counts the given class).</summary>
    Dictionary<string, int> MetaUsage(int classType)
    {
        var usage = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (listing, plan) in _metaBuilds.Where(b => CurrentMode == GameMode.Both || b.listing.Mode == CurrentMode))
        {
            foreach (var w in plan.Weapons) usage[w.Name] = usage.GetValueOrDefault(w.Name) + 1;
            if (plan.ClassType != classType) continue;
            foreach (var a in plan.Armor) usage[a.Name] = usage.GetValueOrDefault(a.Name) + 1;
        }
        return usage;
    }

    // A "live" build is regenerated from the current inventory and meta on every recalculation.
    // ("custom:best-" is how the first version saved it; treat those as live too.)
    static bool IsLive(string? sourceUrl) =>
        sourceUrl?.StartsWith("live:best:", StringComparison.Ordinal) == true || sourceUrl?.StartsWith("custom:best-", StringComparison.Ordinal) == true;

    static string LiveCharacterId(string sourceUrl) =>
        sourceUrl.StartsWith("live:best:", StringComparison.Ordinal) ? sourceUrl["live:best:".Length..] : sourceUrl["custom:best-".Length..];

    /// <summary>"Best of my gear" for a character, from the current inventory, meta and mode.</summary>
    BuildPlan BuildLivePlan(CharacterInfo ch)
    {
        // Subclass setup comes from what this season's popular builds (this class and mode) use.
        var metaForClass = _metaBuilds
            .Where(b => b.plan.ClassType == ch.ClassType && (CurrentMode == GameMode.Both || b.listing.Mode == CurrentMode))
            .Select(b => b.plan)
            .ToList();
        return BestGearPlanner.Build(_profile!, _manifest!, _wishlist, ch, MetaUsage(ch.ClassType),
            $"Best of my gear: {ch.ClassName}, {Mode} (auto-updates)", $"live:best:{ch.Id}", metaForClass);
    }

    /// <summary>Choose what "Set it up for me" will do for the selected character and mode.</summary>
    void ComputeQuickStart()
    {
        var ch = SelectedCharacter;
        if (_profile is null || _manifest is null || ch is null) return;

        var best = _recs
            .Where(r => r.Plan.ClassType == ch.ClassType && (CurrentMode == GameMode.Both || r.Listing.Mode == CurrentMode))
            .OrderByDescending(r => r.Fit).ThenBy(r => r.Listing.PopularityRank)
            .FirstOrDefault();

        if (best is not null && best.Fit >= 0.6)
        {
            _quickPlan = best.Plan;
            QuickTitle = best.Plan.Name;
            QuickWhy = $"This is the popular {best.Listing.Subclass} {ch.ClassName} build that best matches your gear right now: you own {best.Have} of its {best.Total} pieces. " +
                       "Anything you're missing is swapped for the closest thing you own.";
        }
        else
        {
            _quickPlan = BuildLivePlan(ch);
            QuickTitle = $"Best of your {ch.ClassName}'s gear (updates automatically)";
            QuickWhy = (_metaBuilds.Count == 0
                    ? "Popular builds are still loading, so for now this uses the strongest gear you own. "
                    : "None of this season's popular builds fit your gear well yet, so this mixes the strongest gear you own with what's popular. ") +
                "Low-level gear can still be picked (the app then tells you what to infuse to level it up). " +
                "Press Best of my gear at the top any time to re-pick it from your newest gear and unlocks.";
        }

        var gear = _quickPlan.Weapons.Concat(_quickPlan.Armor).Select(i => i.Name);
        QuickGear = _quickPlan.Explanation.Count > 0
            ? "• " + string.Join("\n• ", _quickPlan.Explanation)
            : "Gear: " + string.Join(", ", gear) + (_quickPlan.Subclass is { } sc ? $"\nSubclass: {sc.Name}" : "");
    }

    /// <summary>The Start here tab's big button: pick, save and equip the loadout, then summarize.</summary>
    [RelayCommand]
    async Task SetMeUpAsync()
    {
        ComputeQuickStart();
        if (_quickPlan is null || _api is null) return;
        var plan = _quickPlan;

        await RunBusy(async () =>
        {
            QuickResults.Clear();
            SetBuild(plan);
            RememberBuild(plan);
            BuildUrl = IsCustom(plan.SourceUrl) ? "" : plan.SourceUrl;
            Recalculate();

            QuickResults.Add($"Setting up \"{plan.Name}\"...");
            var ran = await ApplyWithResultAsync();
            QuickResults.Clear();

            var done = ran.Count(a => a.Status == ActionStatus.Done);
            var failed = ran.Where(a => a.Status == ActionStatus.Failed).ToList();
            QuickResults.Add(ran.Count == 0
                ? "✓ Your character already had this loadout equipped."
                : failed.Count == 0
                    ? $"✓ Done! {done} steps: gear moved from your vault, equipped, subclass and mods set" + (AutoLock ? ", and your new gear locked so you can't delete it by accident." : ".")
                    : $"Finished {done} of {ran.Count} steps. {failed.Count} didn't work; the most common reason is being in an activity. Go to orbit or the Tower and press the button again.");
            foreach (var f in failed.Take(3)) QuickResults.Add($"× {f.Description}: {f.Result}");

            if (_result is not null)
            {
                foreach (var inf in _result.Infuse.Take(5))
                    QuickResults.Add($"⬆ Level up: {inf.Note}. (In game: open the item, choose Infuse, pick {inf.Fuel.Name}.)");
                foreach (var farm in _result.Farm.Take(4))
                    QuickResults.Add($"→ Worth getting: {farm.Item}. {farm.Where.Split('\n')[0]}");
            }
            QuickResults.Add("Want something different? Try Builds › Recommended, or change anything in the Loadout editor.");
        });
    }

    /// <summary>Plan tab "Run" button: do one step, plus any earlier unfinished steps it depends on.</summary>
    [RelayCommand]
    async Task RunStepAsync(ActionRow? row)
    {
        if (row is null || _result is null || _api is null || _membership is null) return;
        var steps = WithPrerequisites(row.Action);
        var rows = Actions.ToDictionary(r => r.Action);

        await RunBusy(async () =>
        {
            foreach (var s in steps) s.Status = ActionStatus.Pending;
            var progress = new Progress<PlannedAction>(a =>
            {
                if (rows.TryGetValue(a, out var r)) r.Refresh();
                Status = $"{a.Description}...";
            });
            await new ActionExecutor(_api, _membership).RunAsync(steps, progress);

            var failed = steps.FirstOrDefault(s => s.Status == ActionStatus.Failed);
            Status = failed is null
                ? (steps.Count > 1 ? $"Done: {row.Description} (plus {steps.Count - 1} step(s) it needed first)." : $"Done: {row.Description}.")
                : $"{failed.Description} failed: {failed.Result}";
            if (failed is not null) Notes.Insert(0, $"Failed: {failed.Description} ({failed.Result})");
            // Leave the plan as-is so the remaining steps stay visible; Refresh inventory recalculates it.
        });
    }

    List<PlannedAction> WithPrerequisites(PlannedAction target)
    {
        var all = _result!.Actions;
        var index = all.IndexOf(target);
        var itemIds = target.Item is not null
            ? new HashSet<string> { target.Item.InstanceId }
            : target.EquipItems.Select(i => i.InstanceId).ToHashSet();
        var isFragment = target.Description.Contains("set fragment", StringComparison.OrdinalIgnoreCase);

        var steps = all.Take(Math.Max(index, 0))
            .Where(p => p.Status != ActionStatus.Done)
            .Where(p =>
                // the item has to be moved onto the character first
                (p.Kind is ActionKind.TransferToVault or ActionKind.TransferToCharacter && p.Item is not null && itemIds.Contains(p.Item.InstanceId))
                // a socket that has to be emptied first to free energy
                || (target.Kind == ActionKind.InsertPlug && p.Kind == ActionKind.InsertPlug && p.Item?.InstanceId == target.Item?.InstanceId
                    && (p.SocketIndex == target.SocketIndex || p.Description.Contains(": clear ", StringComparison.OrdinalIgnoreCase)))
                // aspects decide how many fragment slots there are
                || (isFragment && p.Description.Contains("set aspect", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        steps.Add(target);
        return steps;
    }

    [RelayCommand]
    void Recalculate()
    {
        if (_manifest is null || _profile is null) return;

        // Live build: re-pick from the newest inventory, unlocks and meta every time.
        if (_build is not null && IsLive(_build.SourceUrl) && _profile.Character(LiveCharacterId(_build.SourceUrl)) is { } liveCharacter)
        {
            var fresh = BuildLivePlan(liveCharacter);
            var migrated = fresh.SourceUrl != _build.SourceUrl; // first-version "custom:best-" save
            SetBuild(fresh);
            if (migrated) RememberBuild(fresh);
        }

        _result = new Optimizer(_manifest, _wishlist) { LockChosen = AutoLock }.Optimize(_profile, _build, SelectedCharacter?.Id, MetaReasons());
        ShowResult(_result);
    }

    [RelayCommand]
    static void OpenLink(string? url)
    {
        if (!string.IsNullOrEmpty(url)) Platform.Current.OpenUrl(url);
    }

    // ------------------------------------------------------------ inventory tab (manual moves)

    /// <summary>
    /// True on phone-sized screens (set by the view). The Inventory tab then shows only the selected character
    /// and the vault, stacked full-width per slot, instead of every character side by side.
    /// </summary>
    [ObservableProperty] public partial bool IsNarrow { get; set; }

    double CharacterColumnWidth => IsNarrow ? double.NaN : 226;
    const double VaultColumnWidth = double.NaN; // fills whatever width is left (the full width on phones)

    partial void OnIsNarrowChanged(bool value) => BuildInventory();
    partial void OnVaultFilterChanged(string value) => BuildInventory();

    void BuildInventory()
    {
        InventoryColumns.Clear();
        InventoryRows.Clear();
        EmblemRows.Clear();
        if (_profile is null || _manifest is null) return;

        var columns = _profile.Characters
            .Where(c => !IsNarrow || c.Id == SelectedCharacter?.Id)
            .Select(c => new InventoryColumn(c.Display, c.EmblemPath is null ? null : BungieClient.Root + c.EmblemPath, c.Id, CharacterColumnWidth))
            .Append(new InventoryColumn("Vault", null, null, VaultColumnWidth))
            .ToList();
        foreach (var c in columns.Where(c => c.CharacterId is not null)) InventoryColumns.Add(c); // the vault has its own header

        var filter = VaultFilter.Trim();
        // Emblems are shown under Gear › Fashion; everything else here.
        foreach (var bucket in Buckets.Weapons.Concat(Buckets.Armor).Concat(Buckets.Cosmetics))
        {
            var row = new BucketRow { Name = _manifest.BucketName(bucket) };
            foreach (var col in columns)
            {
                var items = _profile.Items.Where(i => i.BucketHash == bucket && i.CharacterId == col.CharacterId).ToList();
                var equipped = items.FirstOrDefault(i => i.Equipped);
                var cell = new BucketCell
                {
                    BucketHash = bucket,
                    CharacterId = col.CharacterId,
                    Width = col.Width,
                    Title = col.CharacterId is null ? "Vault" : col.Title,
                    Equipped = equipped is null ? null : Tile(equipped),
                };

                var rest = items.Where(i => !i.Equipped);
                if (col.CharacterId is null && filter.Length > 0)
                    rest = rest.Where(i => i.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || (i.Def.ItemTypeDisplayName ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase));
                foreach (var item in rest.OrderByDescending(i => i.Def.IsExotic).ThenByDescending(i => i.Power).ThenBy(i => i.Name))
                    cell.Items.Add(Tile(item));

                if (col.CharacterId is null) row.Vault = cell;
                else row.Cells.Add(cell);
            }
            (bucket == Buckets.Emblem ? EmblemRows : InventoryRows).Add(row);
        }
    }

    ItemTile Tile(OwnedItem item)
    {
        // Only weapons and armor have power; a sparrow's number is its speed, not power.
        var hasPower = item.Power > 0 && (item.Def.IsWeapon || item.Def.IsArmor);
        var lines = new List<string> { item.Name, hasPower ? $"{item.Def.ItemTypeDisplayName}  ·  Power {item.Power}" : item.Def.ItemTypeDisplayName ?? "" };
        var review = item.Def.IsWeapon ? _result?.Rolls.FirstOrDefault(r => r.Item.InstanceId == item.InstanceId) : null;
        if (review is not null)
        {
            lines.Add($"Roll: {review.Rating.Label}  ·  {review.VerdictLabel}");
            lines.Add(review.Advice);
        }
        if (item.Def.IsWeapon) lines.AddRange(TierLines(item));
        if (item.Def.IsArmor)
        {
            lines.Add($"Stat total: {item.BaseStatTotal}");
            lines.Add(string.Join("  ", ArmorStats.All.Select(s => $"{_manifest!.StatName(s)} {item.BaseStats.GetValueOrDefault(s)}")));
        }
        if (item.Locked) lines.Add("Locked");
        lines.Add("Drag to move · drop on the big slot to equip · double-click to equip on the selected character");
        // Meta highlight on: show that mode's tier, light up meta weapons and fade everything else.
        GameMode? highlight = MetaHighlight switch { "PvE" => GameMode.PvE, "PvP" => GameMode.PvP, _ => null };
        var tier = !item.Def.IsWeapon ? ""
            : highlight is { } hm ? _tiers.For(item.Name, hm).Letter ?? ""
            : _tiers.Letter(item.Name, CurrentMode) ?? "";
        return new ItemTile(item, item.Def.IconUrl, hasPower ? item.Power.ToString() : "", string.Join("\n", lines), item.Def.IsExotic,
            review?.Badge ?? "", tier) { Highlighted = highlight is not null && tier.Length > 0, Faded = highlight is not null && tier.Length == 0 };
    }

    /// <summary>Called by the Inventory tab when an item is dropped (or double-clicked).</summary>
    public async Task MoveItemAsync(OwnedItem item, string? targetCharacterId, bool equip)
    {
        if (_profile is null || _api is null || _membership is null) return;
        await RunBusy(async () =>
        {
            var actions = MovePlanner.Plan(_profile, item, targetCharacterId, equip, out var error);
            if (error is not null)
            {
                Status = error;
                return;
            }
            if (actions.Count == 0)
            {
                Status = $"{item.Name} is already there.";
                return;
            }

            Status = string.Join(", then ", actions.Select(a => a.Description)) + "...";
            await new ActionExecutor(_api, _membership).RunAsync(actions, null);
            var failed = actions.FirstOrDefault(a => a.Status == ActionStatus.Failed);

            // Show the move straight away from what Bungie confirmed, instead of reloading everything.
            foreach (var action in actions) MovePlanner.ApplyLocally(_profile, action);
            BuildInventory();
            Status = failed is null
                ? actions[^1].Description + ": done."
                : $"{failed.Description} failed: {failed.Result}";

            // Then let the screen draw before re-checking the plan and recommendations (slow in the browser).
            await Task.Delay(50);
            RefreshDerived();
        });
    }

    /// <summary>Double-click: equip on the item's own character, or on the selected character if it's in the vault.</summary>
    public Task EquipAsync(OwnedItem item) =>
        MoveItemAsync(item, item.CharacterId ?? SelectedCharacter?.Id, equip: true);

    // ------------------------------------------------------------ saved builds

    /// <summary>Saves (or updates) the build locally and makes it the one that reopens next launch.</summary>
    void RememberBuild(BuildPlan build)
    {
        // "Best of my gear" isn't a saved build (it's re-picked every time); just remember it was last used.
        if (IsLive(build.SourceUrl))
        {
            SelectSavedQuietly(null);
            _settings.LastBuildUrl = build.SourceUrl;
            _settings.BuildByCharacter[LiveCharacterId(build.SourceUrl)] = build.SourceUrl;
            SettingsStore.Save(_settings);
            OnPropertyChanged(nameof(SavedBuildsPlaceholder));
            return;
        }

        var saved = SavedBuilds.FirstOrDefault(b => b.SourceUrl == build.SourceUrl);
        if (saved is null)
        {
            saved = new SavedBuild { SourceUrl = build.SourceUrl };
            SavedBuilds.Insert(0, saved);
        }
        saved.Name = build.Name;
        saved.LoadoutJson = build.RawJson;
        saved.SavedAt = DateTimeOffset.Now;
        saved.ClassType = build.ClassType;
        SavedBuildStore.Save(SavedBuilds);

        RefreshVisibleBuilds();
        SelectSavedQuietly(saved);
        _settings.LastBuildUrl = build.SourceUrl;
        if (SelectedCharacter is { } ch && BuildFits(build, ch)) _settings.BuildByCharacter[ch.Id] = build.SourceUrl;
        SettingsStore.Save(_settings);
    }

    void SelectSavedQuietly(SavedBuild? saved)
    {
        _switchingBuild = true;
        SelectedSavedBuild = null; // force the ComboBox to refresh a renamed entry
        SelectedSavedBuild = saved;
        _switchingBuild = false;
    }

    partial void OnSelectedSavedBuildChanged(SavedBuild? value)
    {
        if (_switchingBuild || value is null || _manifest is null) return;
        try
        {
            SetBuild(BuildImporter.Parse(value.LoadoutJson, _manifest, value.SourceUrl));
            BuildUrl = IsCustom(value.SourceUrl) ? "" : value.SourceUrl;
            _settings.LastBuildUrl = value.SourceUrl;
            if (SelectedCharacter is { } ch) _settings.BuildByCharacter[ch.Id] = value.SourceUrl;
            SettingsStore.Save(_settings);
            Recalculate();
            Status = $"Switched to \"{value.Name}\". " + Summary();
        }
        catch (Exception ex)
        {
            Status = "Couldn't open that saved build: " + ex.Message;
        }
    }

    [RelayCommand]
    void RemoveSavedBuild()
    {
        var saved = SelectedSavedBuild;
        if (saved is null) return;
        SavedBuilds.Remove(saved);
        SavedBuildStore.Save(SavedBuilds);
        RefreshVisibleBuilds();
        SelectSavedQuietly(null);

        if (_build?.SourceUrl == saved.SourceUrl)
        {
            _build = null;
            _settings.LastBuildUrl = null;
            SettingsStore.Save(_settings);
            BuildName = "No build loaded";
            BuildDetail = "Paste a dim.gg share link (or a builders.gg page) above and press Import.";
            ShowArtifactPerks();
            RefreshFashion();
            Recalculate();
        }
        Status = $"Removed \"{saved.Name}\" from saved builds.";
    }

    /// <summary>What the Saved builds box says when no saved build is selected.</summary>
    public string SavedBuildsPlaceholder => _build is not null && IsLive(_build.SourceUrl)
        ? "Using: Best of my gear"
        : VisibleSavedBuilds.Count == 0 ? "No saved builds for this character yet" : "Choose a saved build";

    /// <summary>
    /// The "Best of my gear" button: reload the inventory, re-pick the best loadout for the selected
    /// character from everything they own right now (gear, subclass, aspects, fragments, mods), and equip it.
    /// </summary>
    [RelayCommand]
    async Task BestOfMyGearAsync()
    {
        if (_profile is null || _api is null || SelectedCharacter is null) return;
        await RunBusy(async () =>
        {
            var autoApply = AutoApply;
            AutoApply = false;
            try
            {
                Status = "Checking your newest gear...";
                await LoadProfileAsync();
            }
            finally
            {
                AutoApply = autoApply;
            }

            var ch = SelectedCharacter!;
            var plan = BuildLivePlan(ch);
            SetBuild(plan);
            RememberBuild(plan);
            BuildUrl = "";
            Recalculate();

            var ran = await ApplyWithResultAsync();
            var done = ran.Count(a => a.Status == ActionStatus.Done);
            var failed = ran.Count(a => a.Status == ActionStatus.Failed);
            Status = ran.Count == 0
                ? $"Your {ch.ClassName} already has the best of your gear for {Mode} equipped. " + Summary()
                : $"Best of my gear ({Mode}, {ch.ClassName}): {done} of {ran.Count} steps done" + (failed > 0 ? $", {failed} failed (see Notes; most often that's from being in an activity). " : ". ") +
                  "Builds › Active build explains each pick; Gear › Infuse and Your plan › Missing gear show what to do next.";
        });
    }

    /// <summary>Why the app picked what it did (shown on the Loadout tab for app-made builds).</summary>
    public ObservableCollection<string> BuildExplanation { get; } = [];
    [ObservableProperty] public partial bool HasBuildExplanation { get; set; }

    void SetBuild(BuildPlan build)
    {
        _build = build;
        BuildName = build.Name;
        OnPropertyChanged(nameof(SavedBuildsPlaceholder));
        BuildExplanation.Clear();
        foreach (var line in build.Explanation) BuildExplanation.Add(line);
        HasBuildExplanation = BuildExplanation.Count > 0;
        var parts = new[]
        {
            ClassNames.Of(build.ClassType),
            build.Subclass?.Name,
            $"{build.Weapons.Count()} weapons",
            $"{build.Armor.Count()} armor",
            $"{build.ArmorMods.Count} mods",
        };
        BuildDetail = string.Join("  ·  ", parts.Where(p => !string.IsNullOrEmpty(p)));

        ShowArtifactPerks();
        RefreshFashion();
    }

    void ShowResult(OptimizationResult r)
    {
        Slots.Clear();
        foreach (var s in r.Slots)
            Slots.Add(new SlotRow(s.Slot, s.Wanted, s.Chosen?.ToString() ?? "Missing", s.Status, s.IconUrl, s.Ok));

        SubclassChoices.Clear();
        foreach (var c in r.SubclassChoices) SubclassChoices.Add(new SubclassRow(c.Group, c.Name, c.IconUrl, c.Unlocked));

        Mods.Clear();
        foreach (var m in r.ModSummary) Mods.Add(m);

        Actions.Clear();
        foreach (var a in r.Actions)
        {
            var row = new ActionRow(a);
            row.Refresh();
            Actions.Add(row);
        }

        Farm.Clear();
        foreach (var f in r.Farm) Farm.Add(f);

        Dismantle.Clear();
        foreach (var d in r.Dismantle.OrderBy(d => d.ReviewOnly).ThenBy(d => d.Item.BucketHash))
        {
            Dismantle.Add(new DismantleRow(d.Item.Name, d.Item.Def.ItemTypeDisplayName ?? "", d.Item.Power.ToString(), d.Reason,
                d.ReviewOnly ? "Review" : "Dismantle", d.Item.Def.IconUrl));
        }

        Infuse.Clear();
        foreach (var i in r.Infuse) Infuse.Add(new InfuseRow(i.Target.ToString(), i.Fuel.ToString(), i.Note, i.Target.Def.IconUrl, i.Fuel.Def.IconUrl));

        Notes.Clear();
        foreach (var n in r.Notes) Notes.Add(n);

        ShowRolls();
        PlanHeader = $"Steps ({Actions.Count})";
        PlanSectionHeader = $"YOUR PLAN ({Actions.Count})";
        FarmHeader = $"Missing gear ({Farm.Count})";
        DismantleHeader = $"Dismantle ({Dismantle.Count})";
        InfuseHeader = $"Infuse ({Infuse.Count})";
        NotesHeader = $"Notes ({Notes.Count})";
    }

    void ClearResults()
    {
        _result = null;
        Slots.Clear();
        SubclassChoices.Clear();
        Mods.Clear();
        Actions.Clear();
        Farm.Clear();
        Dismantle.Clear();
        Infuse.Clear();
        Notes.Clear();
    }

    string Summary()
    {
        if (_result is null) return "";
        static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
        return $"{Count(_result.Actions.Count, "step", "steps")} to apply, {Count(_result.Farm.Count, "thing", "things")} to farm, " +
               $"{_result.Dismantle.Count} to dismantle or review, {Count(_result.Infuse.Count, "infusion", "infusions")} suggested.";
    }

    async Task RunBusy(Func<Task> work)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            Status = "Error: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
