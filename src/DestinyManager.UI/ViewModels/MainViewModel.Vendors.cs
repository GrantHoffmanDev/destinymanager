using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Profile;
using DestinyManager.Core.Vendors;
using DestinyManager.Core.Wishlists;

namespace DestinyManager.App.ViewModels;

/// <summary>An entry in the Vendors list: this week's picks, a vendor group (header) or a vendor.</summary>
public sealed record VendorNavRow(string Key, string Title, string? Detail, string? IconUrl, bool IsGroup)
{
    public bool IsVendor => !IsGroup;
    public override string ToString() => IsGroup ? Title.ToUpperInvariant() : Title;
}

/// <summary>One thing a vendor sells, as a tile: icon, price, and marks for collected / worth buying.</summary>
public sealed record VendorTile(VendorSale Sale, string? Worth, string? Tier = null)
{
    public bool HasTier => Tier is not null;
    public bool IsTierS => Tier == "S";
    public bool IsTierA => Tier == "A";
    public string Name => Sale.Name;
    public string? IconUrl => Sale.IconUrl;
    public VendorCostLine? MainCost => Sale.Costs.FirstOrDefault();
    public string CostText => MainCost is { } c ? Compact(c.Quantity) : Sale.Free ? "Free" : "";
    public string? CostIcon => MainCost?.IconUrl;
    public bool HasCostIcon => CostIcon is not null;
    public bool CostShort => Sale.Costs.Any(c => c.Short);
    public bool Owned => Sale.Owned;
    public bool IsWorth => Worth is not null;
    public bool Unavailable => Sale.Failures.Count > 0 && !Sale.Owned;
    public double TileOpacity => Unavailable ? 0.45 : 1;
    public string QuantityText => Sale.Quantity > 1 ? "×" + Compact(Sale.Quantity) : "";
    public bool HasQuantity => Sale.Quantity > 1;
    public string Tip => Name + (Sale.Type is { } t ? " · " + t : "") + (Owned ? " · collected" : "") + (Worth is { } w ? "\n" + w : "");

    static string Compact(int n) => n >= 100000 ? (n / 1000).ToString(CultureInfo.CurrentCulture) + "k" : n.ToString("N0", CultureInfo.CurrentCulture);
}

public sealed record VendorCategoryRow(string Title, List<VendorTile> Tiles)
{
    public bool HasTitle => Title.Length > 0;
}

/// <summary>A vendor with its sections, on the Vendors page.</summary>
public sealed record VendorSection(VendorStock Stock, string Detail, List<VendorCategoryRow> Categories)
{
    public string Name => Stock.Name;
    public string? IconUrl => Stock.Info.IconUrl;
}

/// <summary>Worth buying this week: the tile, and why.</summary>
public sealed record VendorPickRow(VendorTile Tile, string Reason)
{
    public string Name => Tile.Name;
    public string? IconUrl => Tile.IconUrl;
    public string Where => (Tile.Sale.Vendor.IsXurShop && !Tile.Sale.Vendor.IsXur ? "Xûr › " : "") + Tile.Sale.Vendor.Name + (Tile.Sale.Vendor.Location is { } l ? " · " + l : "");
    public string Cost => string.Join(", ", Tile.Sale.Costs.Select(c => $"{c.Quantity:N0} {c.Name}")) is { Length: > 0 } s ? s : "Free";
}

/// <summary>A line in the details box ("Glimmer: 2,500 (you have 180,000)").</summary>
public sealed record DetailLine(string Text, bool Warn = false, string? IconUrl = null)
{
    public bool HasIcon => IconUrl is not null;
}

// Gear › Vendors: what every vendor has for the selected character right now, live from Bungie, with prices,
// what you can afford and what you've collected. Bungie's API can't buy anything, so buying happens in the game;
// the page makes that trip quick (what to buy, where, and whether you can afford it).
public partial class MainViewModel
{
    public ObservableCollection<VendorNavRow> VendorNav { get; } = [];
    public ObservableCollection<VendorSection> VendorSections { get; } = [];
    public ObservableCollection<VendorPickRow> VendorPicks { get; } = [];
    public ObservableCollection<DetailLine> VendorDetailLines { get; } = [];
    [ObservableProperty] public partial VendorNavRow? SelectedVendorNav { get; set; }
    [ObservableProperty] public partial string VendorStatus { get; set; } = "";
    [ObservableProperty] public partial string XurText { get; set; } = "";
    [ObservableProperty] public partial bool XurHere { get; set; }
    [ObservableProperty] public partial string VendorQuery { get; set; } = "";
    [ObservableProperty] public partial bool VendorNotOwnedOnly { get; set; }
    [ObservableProperty] public partial bool VendorAffordableOnly { get; set; }
    [ObservableProperty] public partial bool ShowingPicks { get; set; } = true;
    [ObservableProperty] public partial bool HasVendorPicks { get; set; }
    [ObservableProperty] public partial bool VendorsEmpty { get; set; }
    [ObservableProperty] public partial bool IsLoadingVendors { get; set; }
    [ObservableProperty] public partial VendorTile? SelectedVendorTile { get; set; }
    [ObservableProperty] public partial string VendorDetailTitle { get; set; } = "";
    [ObservableProperty] public partial string VendorDetailSubtitle { get; set; } = "";
    [ObservableProperty] public partial string VendorHowToBuy { get; set; } = "";

    const string PicksKey = "picks";
    VendorDataService.Index? _vendorData;
    VendorSnapshot? _vendors;
    bool _vendorsWanted;
    Dictionary<VendorSale, string> _vendorWorth = [];

    public bool IsVendorDetailOpen => SelectedVendorTile is not null;

    /// <summary>The vendors as last read (screenshot tests print them).</summary>
    public VendorSnapshot? LoadedVendors => _vendors;

    /// <summary>Called when Gear › Vendors opens: loads once per character (Refresh reloads).</summary>
    public async Task EnsureVendorsLoadedAsync()
    {
        _vendorsWanted = true;
        if (_vendors is null || _vendors.CharacterId != SelectedCharacter?.Id) await LoadVendorsAsync();
    }

    [RelayCommand]
    async Task RefreshVendors() => await LoadVendorsAsync();

    async Task LoadVendorsAsync()
    {
        if (_api is null || _membership is null || _manifest is null || SelectedCharacter is not { } ch || IsLoadingVendors) return;
        IsLoadingVendors = true;
        try
        {
            VendorStatus = "Loading vendors...";
            _vendorData ??= await VendorDataService.LoadAsync(_api);
            _vendors = await VendorService.LoadAsync(_api, _membership, ch.Id, _vendorData, _manifest);
            VendorStatus = $"{_vendors.Vendors.Count} vendors for your {ch.ClassName}, as of {_vendors.LoadedAt:t}. Buying has to be done in the game: Bungie doesn't let apps buy.";
            BuildVendorWorth();
            BuildVendorNav();
            RefreshVendorView();
        }
        catch (Exception ex)
        {
            VendorStatus = "Couldn't load vendors: " + ex.Message;
        }
        finally
        {
            IsLoadingVendors = false;
        }
    }

    /// <summary>A character switch: vendors differ per character, so reload if the page has been opened.</summary>
    void RefreshVendorsForCharacter()
    {
        if (_vendorsWanted && _vendors is not null && _vendors.CharacterId != SelectedCharacter?.Id) _ = LoadVendorsAsync();
    }

    void BuildVendorNav()
    {
        var keep = SelectedVendorNav?.Key;
        VendorNav.Clear();
        if (_vendors is null) return;
        VendorNav.Add(new VendorNavRow(PicksKey, "Worth buying", "This week's picks and Xûr", null, false));
        foreach (var group in _vendors.Vendors.GroupBy(v => v.Group))
        {
            VendorNav.Add(new VendorNavRow("group:" + group.Key, group.Key, null, null, true));
            foreach (var v in group)
                VendorNav.Add(new VendorNavRow("vendor:" + v.Hash, v.Name, v.Location ?? v.Info.Subtitle, v.Info.IconUrl, false));
        }
        SelectedVendorNav = VendorNav.FirstOrDefault(n => n.Key == keep) ?? VendorNav[0];
    }

    partial void OnSelectedVendorNavChanged(VendorNavRow? value) => RefreshVendorView();
    partial void OnVendorQueryChanged(string value) => RefreshVendorView();
    partial void OnVendorNotOwnedOnlyChanged(bool value) => RefreshVendorView();
    partial void OnVendorAffordableOnlyChanged(bool value) => RefreshVendorView();

    /// <summary>Shows this week's picks, a group of vendors or one vendor, with the filters applied. A search looks through every vendor.</summary>
    void RefreshVendorView()
    {
        VendorSections.Clear();
        VendorPicks.Clear();
        UpdateXurText();
        if (_vendors is null) return;

        var key = SelectedVendorNav?.Key ?? PicksKey;
        var query = VendorQuery.Trim();
        ShowingPicks = key == PicksKey && query.Length == 0;

        bool Keep(VendorSale s) =>
            (query.Length == 0 || s.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || (s.Type?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            && (!VendorNotOwnedOnly || !s.Owned)
            && (!VendorAffordableOnly || s.CanAfford);

        if (ShowingPicks)
        {
            foreach (var (sale, reason) in _vendorWorth.Where(p => Keep(p.Key)))
                VendorPicks.Add(new VendorPickRow(Tile(sale), reason));
            HasVendorPicks = VendorPicks.Count > 0;
            VendorsEmpty = false;
            return;
        }

        var vendors = query.Length > 0 ? _vendors.Vendors
            : key.StartsWith("group:", StringComparison.Ordinal) ? _vendors.Vendors.Where(v => "group:" + v.Group == key)
            : _vendors.Vendors.Where(v => "vendor:" + v.Hash == key || (v.IsXurShop && _vendors.Xur is { } x && key == "vendor:" + x.Hash)); // Xûr: with his offer menus
        foreach (var v in vendors)
        {
            var categories = v.Sales.Where(Keep)
                .GroupBy(s => (s.CategoryOrder, s.Category))
                .OrderBy(g => g.Key.CategoryOrder)
                .Select(g => new VendorCategoryRow(g.Key.Category.ToUpperInvariant(), g.OrderBy(s => s.Index).Select(Tile).ToList()))
                .ToList();
            if (categories.Count == 0) continue;
            VendorSections.Add(new VendorSection(v, VendorDetail(v), categories));
        }
        VendorsEmpty = VendorSections.Count == 0;
    }

    VendorTile Tile(VendorSale s) => new(s, _vendorWorth.GetValueOrDefault(s), s.IsWeapon ? _tiers.Letter(s.Name, CurrentMode) : null);

    static string VendorDetail(VendorStock v)
    {
        var parts = new List<string>();
        if (v.Info.Subtitle is { } sub) parts.Add(sub);
        if (v.Location is { } loc) parts.Add(loc);
        if (v.NextRefresh is { } r && r > DateTimeOffset.Now) parts.Add("new stock in " + Until(r));
        return string.Join(" · ", parts);
    }

    void UpdateXurText()
    {
        if (_vendors is null)
        {
            XurText = "";
            XurHere = false;
            return;
        }
        var now = DateTimeOffset.Now;
        if (_vendors.Xur is { } xur)
        {
            XurHere = true;
            var leaves = NextWeeklyReset(now);
            XurText = $"Xûr is here{(xur.Location is { } l ? ": " + l : "")}. He leaves at the weekly reset, {leaves.ToLocalTime():dddd h:mm tt} (in {Until(leaves)}).";
        }
        else
        {
            XurHere = false;
            var arrives = VendorService.NextXurArrival(now);
            XurText = $"Xûr is away. He's back {arrives.ToLocalTime():dddd h:mm tt} (in {Until(arrives)}), somewhere new each week: this page shows where once he's here.";
        }
    }

    [RelayCommand]
    void ShowXur()
    {
        if (_vendors?.Xur is { } xur) SelectedVendorNav = VendorNav.FirstOrDefault(n => n.Key == "vendor:" + xur.Hash);
    }

    /// <summary>Tuesday 17:00 UTC.</summary>
    static DateTimeOffset NextWeeklyReset(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        var t = new DateTimeOffset(utc.Year, utc.Month, utc.Day, 17, 0, 0, TimeSpan.Zero);
        while (t.DayOfWeek != DayOfWeek.Tuesday || t <= utc) t = t.AddDays(1);
        return t;
    }

    static string Until(DateTimeOffset when)
    {
        var span = when - DateTimeOffset.Now;
        if (span.TotalHours < 1) return $"{Math.Max(1, (int)span.TotalMinutes)} min";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours} h";
        return $"{(int)span.TotalDays} d {span.Hours} h";
    }

    /// <summary>
    /// Worth buying this week, for the selected character: weapons with a wishlist god roll, exotics you haven't
    /// collected, exotic armor with better stats than your copy, and everything Xûr has that fits.
    /// </summary>
    void BuildVendorWorth()
    {
        _vendorWorth = [];
        if (_vendors is null || _manifest is null || _profile is null || SelectedCharacter is not { } ch) return;
        var picks = new List<(VendorSale Sale, string Reason, int Rank)>();

        foreach (var v in _vendors.Vendors)
            foreach (var s in v.Sales)
            {
                if (s.ClassType != 3 && s.ClassType != ch.ClassType) continue;
                // Locked or display-only (Bungie flags beyond "not enough currency" / "no room"): not something you can buy.
                if ((s.SaleStatus & ~3) != 0) continue;

                if (s.IsWeapon && s.Roll is { } roll && _wishlist.RollCount > 0)
                {
                    var rating = _wishlist.Rate(roll, _manifest);
                    if (rating.Grade == RollGrade.GodRoll)
                    {
                        picks.Add((s, "Good roll. " + rating.Summary, v.IsXurShop ? 0 : 1));
                        continue;
                    }
                }

                if (s.IsExotic && s.IsArmor && s.StatTotal > 0)
                {
                    var mine = _profile.Items.Where(i => i.Def.Name == s.Name).Select(i => i.BaseStatTotal).DefaultIfEmpty(-1).Max();
                    if (mine < 0)
                    {
                        picks.Add((s, $"An exotic you don't have yet (stat total {s.StatTotal}).", v.IsXurShop ? 0 : 2));
                        continue;
                    }
                    if (s.StatTotal > mine)
                    {
                        picks.Add((s, $"Higher stats than your copy: {s.StatTotal} vs {mine}.", v.IsXurShop ? 0 : 2));
                        continue;
                    }
                }

                if (s.IsExotic && (s.IsWeapon || s.IsArmor) && s.Collected == false)
                {
                    picks.Add((s, "An exotic you haven't collected yet.", v.IsXurShop ? 0 : 3));
                    continue;
                }

                if (v.IsXurShop && s.IsExotic && (s.IsWeapon || s.IsArmor))
                    picks.Add((s, "Xûr's exotic this week.", 0));
            }

        foreach (var p in picks.OrderBy(p => p.Rank).ThenBy(p => p.Sale.Owned).ThenBy(p => p.Sale.Name)
                     .DistinctBy(p => p.Sale.Name).Take(40))
            _vendorWorth.TryAdd(p.Sale, p.Reason);
    }

    // ------------------------------------------------------------ details box

    [RelayCommand]
    void OpenVendorTile(VendorTile? tile) => SelectedVendorTile = tile;

    [RelayCommand]
    void CloseVendorTile() => SelectedVendorTile = null;

    partial void OnSelectedVendorTileChanged(VendorTile? value)
    {
        OnPropertyChanged(nameof(IsVendorDetailOpen));
        VendorDetailLines.Clear();
        if (value is null || _manifest is null) return;
        var s = value.Sale;
        VendorDetailTitle = s.Name + (s.Quantity > 1 ? $" ×{s.Quantity:N0}" : "");
        VendorDetailSubtitle = string.Join(" · ", new[] { s.Type, s.Vendor.Name, s.Category.Length > 0 ? s.Category : null }.Where(x => !string.IsNullOrWhiteSpace(x)));

        if (value.Worth is { } worth) VendorDetailLines.Add(new DetailLine("★ " + worth));
        if (s.Owned) VendorDetailLines.Add(new DetailLine("✓ Already collected or owned."));
        else if (s.Collected == false) VendorDetailLines.Add(new DetailLine("Not in your collection yet."));

        if (s.Costs.Count == 0) VendorDetailLines.Add(new DetailLine("Cost: free"));
        foreach (var c in s.Costs)
            VendorDetailLines.Add(new DetailLine($"{c.Quantity:N0} {c.Name}" + (c.Have >= 0 ? $" (you have {c.Have:N0})" : ""), c.Short, c.IconUrl));
        foreach (var f in s.Failures) VendorDetailLines.Add(new DetailLine(f, Warn: true));

        if (s.Roll is { } roll)
        {
            if (roll.Power > 0) VendorDetailLines.Add(new DetailLine($"Power {roll.Power}"));
            if (s.IsWeapon)
            {
                foreach (var column in PerkColumns(roll)) VendorDetailLines.Add(new DetailLine(column));
                if (_wishlist.RollCount > 0)
                {
                    var rating = _wishlist.Rate(roll, _manifest);
                    if (rating.Grade != RollGrade.NotListed) VendorDetailLines.Add(new DetailLine($"Roll: {rating.Label}. {rating.Summary}"));
                }
                foreach (var line in TierLines(roll, "this roll")) VendorDetailLines.Add(new DetailLine(line));
            }
            if (s.IsArmor)
            {
                var stats = string.Join(", ", ArmorStats.All.Select(h => $"{_manifest.StatName(h)} {roll.BaseStats.GetValueOrDefault(h)}"));
                VendorDetailLines.Add(new DetailLine($"Stats: {stats} (total {s.StatTotal})"));
                if (_profile is not null && s.IsExotic)
                {
                    var mine = _profile.Items.Where(i => i.Def.Name == s.Name).Select(i => i.BaseStatTotal).DefaultIfEmpty(-1).Max();
                    VendorDetailLines.Add(new DetailLine(mine < 0 ? "You don't have this exotic." : $"Your best copy: stat total {mine}."));
                }
            }
        }

        var vendorName = s.Vendor.IsXurShop && !s.Vendor.IsXur ? $"Xûr ({s.Vendor.Name})" : s.Vendor.Name;
        var where = s.Vendor.Location is { } loc ? $"{vendorName} ({loc})" : vendorName;
        VendorHowToBuy = $"To get it, visit {where} in the game" + (s.Category.Length > 0 ? $" and look under {s.Category}." : ".")
            + " Bungie doesn't let apps buy from vendors.";
    }

    /// <summary>A vendor weapon's perks, one line per column ("Barrel: Arrowhead Brake / Full Bore").</summary>
    IEnumerable<string> PerkColumns(OwnedItem roll)
    {
        for (var i = 0; i < roll.Plugs.Count; i++)
        {
            var options = roll.ReusablePlugs.TryGetValue(i, out var r) && r.Count > 0 ? r : roll.Plugs[i] != 0 ? [roll.Plugs[i]] : [];
            var defs = options.Select(h => _manifest!.Item(h)).OfType<ItemDef>().Where(IsPerk).ToList();
            if (defs.Count == 0) continue;
            var label = defs[0].ItemTypeDisplayName is { Length: > 0 } t ? t : "Perk";
            yield return $"{label}: {string.Join(" / ", defs.Select(d => d.Name).Distinct())}";
        }
    }

    static readonly string[] PerkCategories =
        ["frames", "intrinsics", "barrels", "magazines", "scopes", "stocks", "grips", "guards", "blades", "arrows", "bowstrings", "batteries", "tubes", "hafts", "origins"];

    static bool IsPerk(ItemDef d) => d.Plug?.PlugCategoryIdentifier is { } c && !string.IsNullOrWhiteSpace(d.Name)
        && PerkCategories.Any(p => c.Equals(p, StringComparison.OrdinalIgnoreCase) || c.StartsWith(p, StringComparison.OrdinalIgnoreCase));
}
