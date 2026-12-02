// Renders the real app window off-screen (with the signed-in user's live data) and saves a PNG
// per tab, at a normal, a narrow and a phone-sized window width, so the layout can be reviewed without a screen.
// Read-only: it loads data but never presses Optimize, Lock or any other button that changes gear.
// Usage: dotnet run --project tests/DestinyManager.UiShots -- <output folder>

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DestinyManager.App;
using DestinyManager.App.ViewModels;
using DestinyManager.App.Views;

Platform.Current = new ShotsPlatform();
var outDir = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "dm-shots");
Directory.CreateDirectory(outDir);

AppBuilder.Configure<App>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .WithInterFont()
    .SetupWithoutStarting();

void Pump(Func<bool> done, TimeSpan timeout)
{
    var until = DateTime.UtcNow + timeout;
    while (!done() && DateTime.UtcNow < until)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(25);
    }
    Dispatcher.UIThread.RunJobs();
}

var vm = new MainViewModel();
var view = new MainView();
var window = new Window { Content = view, DataContext = vm, Width = 1280, Height = 860 };
window.Show();

// The sign-in screen, as a new visitor sees it (shown signed out without touching the saved sign-in).
var wasSignedIn = vm.IsSignedIn;
vm.IsSignedIn = false;
foreach (var (width, height, label) in new[] { (1280.0, 860.0, "wide"), (390.0, 844.0, "phone") })
{
    window.Width = width;
    window.Height = height;
    Pump(() => false, TimeSpan.FromMilliseconds(600));
    var signIn = Path.Combine(outDir, $"{label}-signin.png");
    window.CaptureRenderedFrame()?.Save(signIn);
    Console.WriteLine(signIn);
}
window.Width = 1280;
window.Height = 860;
vm.IsSignedIn = wasSignedIn;

var init = vm.InitializeAsync();
Pump(() => init.IsCompleted, TimeSpan.FromMinutes(3));
Pump(() => !vm.IsLoadingRecs && vm.Recommendations.Count > 0, TimeSpan.FromMinutes(2));
Pump(() => false, TimeSpan.FromSeconds(4)); // let icons load
var guide = vm.Guide.EnsureLoadedAsync(); // the Guide's quests and weeklies (normally loaded when the section opens)
Pump(() => guide.IsCompleted, TimeSpan.FromMinutes(1));
Console.WriteLine("Guide: " + vm.Guide.Status);
Console.WriteLine("Status: " + vm.Status);

void Shot(string name)
{
    var file = Path.Combine(outDir, name + ".png");
    window.CaptureRenderedFrame()?.Save(file);
    Console.WriteLine(file);
}

var tabs = view.FindControl<TabControl>("MainTabs")!;
foreach (var (width, height, label) in new[] { (1280.0, 860.0, "wide"), (1100.0, 860.0, "narrow"), (390.0, 844.0, "phone") })
{
    window.Width = width;
    window.Height = height;
    // Every page: sections, and each section's pages (sub-tabs).
    var pages = new List<(int section, int sub)>();
    for (var s = 0; s < tabs.ItemCount; s++)
    {
        var subTabs = (tabs.Items[s] as TabItem)?.Content as TabControl;
        if (subTabs is null) pages.Add((s, -1));
        else for (var p = 0; p < subTabs.ItemCount; p++) pages.Add((s, p));
    }
    for (var i = 0; i < pages.Count; i++)
    {
        var (sectionIndex, subIndex) = pages[i];
        tabs.SelectedIndex = sectionIndex;
        var section = (TabItem)tabs.Items[sectionIndex]!;
        TabItem page = section;
        if (subIndex >= 0 && section.Content is TabControl sub)
        {
            sub.SelectedIndex = subIndex;
            page = (TabItem)sub.Items[subIndex]!;
        }
        var tag = page.Tag as string ?? i.ToString();
        // DM_SHOTS_ONLY=vendors: just that page (quicker when working on one page).
        if (Environment.GetEnvironmentVariable("DM_SHOTS_ONLY") is { Length: > 0 } only && !only.Split(',').Contains(tag)) continue;
        Pump(() => false, TimeSpan.FromMilliseconds(600));
        var frame = window.CaptureRenderedFrame();
        var file = Path.Combine(outDir, $"{label}-{i:D2}-{tag}.png");
        frame?.Save(file);
        Console.WriteLine(file);

        if (tag == "inventory")
        {
            // Weapon hover text: the PvE / PvP grade line.
            var tips = vm.InventoryRows.SelectMany(r => r.Cells.Append(r.Vault)).Where(c => c is not null)
                .SelectMany(c => c!.Items.Prepend(c.Equipped)).OfType<ItemTile>()
                .Where(t => t.Item.Def.IsWeapon).Select(t => t.ToolTip).Distinct().Take(6);
            foreach (var t in tips) Console.WriteLine("  hover: " + t.Replace("\n", " // "));
            var weaponTiles = vm.InventoryRows.SelectMany(r => r.Cells.Append(r.Vault)).Where(c => c is not null)
                .SelectMany(c => c!.Items.Prepend(c.Equipped)).OfType<ItemTile>().Where(t => t.Item.Def.IsWeapon).ToList();
            Console.WriteLine($"  tiers: {weaponTiles.Count} weapons, " + string.Join(", ", weaponTiles.GroupBy(t => t.HasTier ? t.Tier : "none").OrderBy(g => g.Key).Select(g => $"{g.Key}: {g.Count()}")));
            foreach (var t in weaponTiles.Where(t => t.HasTier).DistinctBy(t => t.Item.Name).Take(8))
                Console.WriteLine($"  tier {t.Tier}: " + string.Join(" // ", t.ToolTip.Split('\n').Where(l => l.StartsWith("PvE") || l.StartsWith("PvP")).Prepend(t.Item.Name)));

            // Meta highlight: PvE and PvP each light up that mode's meta weapons and fade the rest; then back off.
            var before = vm.MetaHighlight;
            foreach (var hl in new[] { "PvE", "PvP", "Off" })
            {
                vm.MetaHighlight = hl;
                Pump(() => false, TimeSpan.FromMilliseconds(900));
                var all = vm.InventoryRows.SelectMany(r => r.Cells.Append(r.Vault)).Where(c => c is not null)
                    .SelectMany(c => c!.Items.Prepend(c.Equipped)).OfType<ItemTile>().ToList();
                var lit = all.Where(t => t.Highlighted).ToList();
                Console.WriteLine($"  highlight {hl}: {lit.Count} lit, {all.Count(t => t.Faded)} faded of {all.Count}; "
                    + string.Join(", ", lit.Select(t => $"{t.Item.Name} {t.Tier}").Distinct().Take(8)));
                if (hl != "Off")
                {
                    var hf = Path.Combine(outDir, $"{label}-{i:D2}-{tag}-meta-{hl}.png");
                    window.CaptureRenderedFrame()?.Save(hf);
                    Console.WriteLine(hf);
                }
            }
            vm.MetaHighlight = before;

            // Also the bottom rows (ghost, sparrow, ship, emblem), scrolled to the end.
            var scrollers = view.GetVisualDescendants().OfType<ScrollViewer>().Where(s => s.IsEffectivelyVisible).ToList();
            foreach (var s in scrollers) s.ScrollToEnd();
            Pump(() => false, TimeSpan.FromMilliseconds(1500));
            var end = Path.Combine(outDir, $"{label}-{i:D2}-{tag}-end.png");
            window.CaptureRenderedFrame()?.Save(end);
            Console.WriteLine(end);
            foreach (var s in scrollers) s.ScrollToHome();
        }

        if (tag == "fashion")
        {
            // The picker and some picks. Picks only change the draft on screen: Apply is never pressed.
            Pump(() => vm.FashionRows.Count > 0, TimeSpan.FromMinutes(1));
            Console.WriteLine($"Fashion: {vm.FashionRows.Count} pieces. {vm.FashionStatus}");
            var armor = vm.FashionRows.FirstOrDefault(r => r.Item.Def.IsArmor && r.HasOrnamentSocket);
            if (armor is not null)
            {
                vm.PickShaderCommand.Execute(armor);
                Console.WriteLine($"  shader picker: {vm.PickerChoices.Count} choices; {vm.PickerSubtitle}");
                Pump(() => false, TimeSpan.FromMilliseconds(1500));
                Shot($"{label}-{i:D2}-{tag}-shaders");
                vm.PickerSelected = vm.PickerChoices.FirstOrDefault(c => !c.IsCurrent && !c.Plug.IsDefault);
                vm.UsePickedCommand.Execute("armor");

                vm.PickOrnamentCommand.Execute(vm.FashionRows.First(r => r.Item.BucketHash == armor.Item.BucketHash));
                Console.WriteLine($"  ornament picker: {vm.PickerChoices.Count} choices ({string.Join(", ", vm.PickerChoices.Take(6).Select(c => c.Name))}); {vm.PickerSubtitle}");
                vm.PickerSelected = vm.PickerChoices.FirstOrDefault(c => !c.IsCurrent && c.HasScreenshot) ?? vm.PickerSelected;
                Pump(() => false, TimeSpan.FromMilliseconds(2500));
                Shot($"{label}-{i:D2}-{tag}-ornaments");
                vm.UsePickedCommand.Execute("piece");
                Pump(() => false, TimeSpan.FromMilliseconds(800));
                Console.WriteLine($"  draft: {vm.DraftSummary}");
                Shot($"{label}-{i:D2}-{tag}-draft");
                vm.ClearDraftCommand.Execute(null);
            }
            foreach (var r in vm.FashionRows)
                Console.WriteLine($"  {r.Slot}: {r.ItemName} | {r.ShaderName} | {r.OrnamentName}");
        }

        if (tag == "rank")
        {
            Console.WriteLine($"Rank: {vm.Guide.RankSummary}");
            foreach (var r in vm.Guide.RankRows) Console.WriteLine($"  {r.Title} | {r.Count} | {r.Badge}");
            Console.WriteLine($"  showing: {vm.Guide.RankDetailTitle} | {vm.Guide.RankDetailText}");
            foreach (var o in vm.Guide.RankObjectives.Take(8))
                Console.WriteLine($"  - {o.Name} [{(o.Complete ? "done" : "to do")}] {o.Group} | {o.Description} | {string.Join("; ", o.Progress)} | tip: {o.Tip.Replace("\n", " // ")}");
        }

        if (tag == "vendors")
        {
            // Vendors only read from Bungie: nothing here can buy or change anything.
            var load = vm.EnsureVendorsLoadedAsync();
            Pump(() => load.IsCompleted, TimeSpan.FromMinutes(2));
            Pump(() => !vm.IsLoadingVendors && vm.VendorNav.Count > 0, TimeSpan.FromMinutes(2));
            if (Environment.GetEnvironmentVariable("DM_VENDOR_DUMP") == "1" && vm.LoadedVendors is { } snap)
                foreach (var v in snap.Vendors)
                    Console.WriteLine($"  dump [{v.Group}] {v.Hash} {v.Name} | {v.Info.Subtitle} | {v.Location} | {v.Sales.Count} sales | "
                        + string.Join(" ", v.Sales.GroupBy(s => s.SaleStatus).Select(x => $"st{x.Key}:{x.Count()}"))
                        + " | " + string.Join("; ", v.Sales.Where(s => s.IsExotic && (s.IsWeapon || s.IsArmor)).Take(6)
                            .Select(s => $"{s.Name} st{s.SaleStatus} aug{s.Augments} t{s.StatTotal} {(s.Collected is { } c ? (c ? "col" : "notcol") : "")}")));
            Pump(() => false, TimeSpan.FromSeconds(3));
            Console.WriteLine($"Vendors: {vm.VendorStatus}");            Console.WriteLine($"  {vm.XurText}");
            Console.WriteLine($"  nav: {string.Join(", ", vm.VendorNav.Take(30).Select(n => n.IsGroup ? "[" + n.Title + "]" : n.Title + (n.Detail is { } d ? " (" + d + ")" : "")))}");
            foreach (var p in vm.VendorPicks.Take(12)) Console.WriteLine($"  pick: {p.Name} | {p.Reason} | {p.Where} | {p.Cost}");
            Shot($"{label}-{i:D2}-{tag}-picks");

            var vendorRow = vm.VendorNav.FirstOrDefault(n => n.Title.StartsWith("Xûr")) ?? vm.VendorNav.FirstOrDefault(n => n.Key.StartsWith("vendor:"));
            if (vendorRow is not null)
            {
                vm.SelectedVendorNav = vendorRow;
                Pump(() => false, TimeSpan.FromSeconds(3));
                foreach (var s in vm.VendorSections)
                    foreach (var c in s.Categories)
                        Console.WriteLine($"  {s.Name} / {c.Title}: {string.Join(", ", c.Tiles.Take(8).Select(t => $"{t.Name} [{t.CostText}{(t.Owned ? " ✓" : "")}{(t.CostShort ? " short" : "")}]"))}");
                Shot($"{label}-{i:D2}-{tag}-vendor");
                var tile = vm.VendorSections.SelectMany(s => s.Categories).SelectMany(c => c.Tiles).FirstOrDefault(t => t.Sale.IsWeapon && !t.Sale.IsExotic)
                    ?? vm.VendorSections.SelectMany(s => s.Categories).SelectMany(c => c.Tiles).FirstOrDefault(t => t.Sale.Roll is not null)
                    ?? vm.VendorSections.SelectMany(s => s.Categories).SelectMany(c => c.Tiles).FirstOrDefault();
                if (tile is not null)
                {
                    vm.OpenVendorTileCommand.Execute(tile);
                    Pump(() => false, TimeSpan.FromSeconds(2));
                    Console.WriteLine($"  details: {vm.VendorDetailTitle} | {vm.VendorDetailSubtitle}");
                    foreach (var l in vm.VendorDetailLines) Console.WriteLine($"    {l.Text}");
                    Console.WriteLine($"    {vm.VendorHowToBuy}");
                    Console.WriteLine($"    roll: {tile.Sale.Roll?.Plugs.Count} sockets, {tile.Sale.Roll?.ReusablePlugs.Count} with options, power {tile.Sale.Roll?.Power}, stats {tile.Sale.Roll?.Stats.Count}");
                    Shot($"{label}-{i:D2}-{tag}-details");
                    vm.CloseVendorTileCommand.Execute(null);
                }
                vm.SelectedVendorNav = vm.VendorNav.FirstOrDefault();
            }
        }
    }
}


/// <summary>Screenshots never sign in or open anything.</summary>
sealed class ShotsPlatform : IPlatform
{
    public bool IsWeb => false;
    public Task<string?> SignInAsync(string authorizeUrl, string state) => Task.FromResult<string?>(null);
    public void OpenUrl(string url) { }
    public void OpenFile(string path) { }
}
