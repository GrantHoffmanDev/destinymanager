// Collects the data the website can't fetch by itself and writes it where GitHub Pages will serve it:
//   <out>/manifest.json            Bungie's item data, slimmed to what the app uses (~24 MB instead of hundreds)
//   <out>/meta-builds/popular.json this season's popular builds from builders.gg (browsers can't read that site)
//   <out>/meta-builds/<id>.json    each popular build's DIM loadout
//   <out>/meta-builds/pvp.json     PvP builds worked out from Bungie's match reports (PvpMetaCollector)
//   <out>/progress.json            quests, bounties and weekly milestones for the Guide (loaded only when it opens)
//   <out>/cosmetics.json           shaders, ornaments and in-game loadout names/icons (loaded only for Fashion and Save in game)
//   <out>/vendors.json             vendor names, sections, locations and the items they sell (loaded only for Gear › Vendors)
//   <out>/info.json                when this ran and which Bungie data version it used
//
// Usage: dotnet run --project tools/DestinyManager.DataMirror -- <out folder> [<previous data folder>]
// The previous folder (the live site's data) lets unchanged build loadouts be reused instead of re-downloaded.

using System.Text.Json;
using DestinyManager.Core.Builds;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Config;
using DestinyManager.Core.Manifest;
using DestinyManager.Core.Progress;
using DestinyManager.Core.Cosmetics;
using DestinyManager.Core.Vendors;

if (args.Length < 1)
{
    Console.Error.WriteLine("Usage: DestinyManager.DataMirror <out folder> [<previous data folder>]");
    return 2;
}

var outDir = Path.GetFullPath(args[0]);
Console.WriteLine($"Writing to: {outDir}");
Directory.CreateDirectory(Path.Combine(outDir, "meta-builds"));
var progress = new Progress<string>(Console.WriteLine);

// Work in a scratch data folder (DESTINY_MANAGER_DATA), seeded with last run's loadouts.
Console.WriteLine($"Working folder: {AppConfig.DataDir}");
var workBuilds = Path.Combine(AppConfig.DataDir, "meta-builds");
Directory.CreateDirectory(workBuilds);
if (args.Length > 1 && Directory.Exists(Path.Combine(args[1], "meta-builds")))
    foreach (var f in Directory.GetFiles(Path.Combine(args[1], "meta-builds"), "*.json").Where(f => Path.GetFileName(f) != "popular.json"))
        File.Copy(f, Path.Combine(workBuilds, Path.GetFileName(f)), overwrite: true);

// No sign-in needed: the item data and popular builds are public.
var api = new BungieClient(AppConfig.Web("https://destinyoptimizermanager.pages.dev/"), new TokenStore());

// Bungie's item data only changes with game updates: reuse last run's copy when the version matches.
var live = (await api.GetAsync("/Destiny2/Manifest/", auth: false)).GetProperty("version").GetString() ?? "";
var version = $"{ManifestService.CacheFormat}:{live}";
var previousInfo = args.Length > 1 ? Path.Combine(args[1], "info.json") : null;
var previousManifest = args.Length > 1 ? Path.Combine(args[1], "manifest.json") : null;
if (previousInfo is not null && File.Exists(previousInfo) && File.Exists(previousManifest) && File.Exists(Path.Combine(args[1], ProgressDataService.FileName)) && File.Exists(Path.Combine(args[1], CosmeticDataService.FileName)) && File.Exists(Path.Combine(args[1], VendorDataService.FileName))
    && JsonDocument.Parse(File.ReadAllText(previousInfo)).RootElement.TryGetProperty("manifest", out var pv) && pv.GetString() == version)
{
    Console.WriteLine($"Item data unchanged ({live}); reusing it.");
    File.Copy(previousManifest!, Path.Combine(outDir, "manifest.json"), overwrite: true);
    File.Copy(Path.Combine(args[1], ProgressDataService.FileName), Path.Combine(outDir, ProgressDataService.FileName), overwrite: true);
    File.Copy(Path.Combine(args[1], CosmeticDataService.FileName), Path.Combine(outDir, CosmeticDataService.FileName), overwrite: true);
    File.Copy(Path.Combine(args[1], VendorDataService.FileName), Path.Combine(outDir, VendorDataService.FileName), overwrite: true);
}
else
{
    var manifestFile = await new ManifestService().ExportSlimAsync(api, progress);
    File.Copy(manifestFile, Path.Combine(outDir, "manifest.json"), overwrite: true);
    // The Guide's quest and weekly data, built in the same download.
    File.Copy(Directory.GetFiles(ManifestService.CacheDir, "progress-*.json").Single(), Path.Combine(outDir, ProgressDataService.FileName), overwrite: true);
    File.Copy(Directory.GetFiles(ManifestService.CacheDir, "cosmetics-*.json").Single(), Path.Combine(outDir, CosmeticDataService.FileName), overwrite: true);
    File.Copy(Directory.GetFiles(ManifestService.CacheDir, "vendors-*.json").Single(), Path.Combine(outDir, VendorDataService.FileName), overwrite: true);
}

// builders.gg sometimes times out or is down. Rather than failing the whole deploy, keep the popular builds from the
// last run (the live site's copy), so the site still updates and still has builds; the next run tries again.
int saved;
var buildsNote = "fresh";
try
{
    saved = await MetaBuildSource.MirrorAllAsync(api.Http, progress);
}
catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
{
    var previousList = args.Length > 1 ? Path.Combine(args[1], "meta-builds", "popular.json") : null;
    var workList = Path.Combine(workBuilds, "popular.json");
    if (previousList is not null && File.Exists(previousList)) File.Copy(previousList, workList, overwrite: true);
    if (!File.Exists(workList)) throw; // nothing to fall back on
    saved = 0;
    buildsNote = "kept last run's builds (builders.gg failed: " + ex.Message + ")";
    Console.WriteLine("Popular builds: " + buildsNote);
}
var listings = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(workBuilds, "popular.json")));
var wanted = listings.GetProperty("Listings").EnumerateArray().Select(l => l.GetProperty("ShareId").GetString() + ".json").ToHashSet();
wanted.Add("popular.json");
foreach (var f in Directory.GetFiles(workBuilds, "*.json").Where(f => wanted.Contains(Path.GetFileName(f))))
    File.Copy(f, Path.Combine(outDir, "meta-builds", Path.GetFileName(f)), overwrite: true);

// PvP builds: what strong players are running this week, from Bungie's own match reports.
// Collecting takes a few minutes, so only scheduled runs do it (PVP_COLLECT=1); other runs (website updates)
// reuse the last collected builds, kept in the working folder, so they deploy straight away.
var pvpSummary = "skipped";
var pvpLast = Path.Combine(AppConfig.DataDir, "pvp-last");
var collect = Environment.GetEnvironmentVariable("PVP_COLLECT") == "1" || !File.Exists(Path.Combine(pvpLast, MetaBuildSource.PvpListFile));
if (!collect)
{
    foreach (var f in Directory.GetFiles(pvpLast, "*.json"))
        File.Copy(f, Path.Combine(outDir, "meta-builds", Path.GetFileName(f)), overwrite: true);
    pvpSummary = "reused last collection from " + File.GetLastWriteTimeUtc(Path.Combine(pvpLast, MetaBuildSource.PvpListFile)).ToString("u");
    Console.WriteLine("PvP: " + pvpSummary);
}
else try
{
    var manifest = await new ManifestService().LoadAsync(api, progress);
    var pvp = await PvpMetaCollector.CollectAsync(api.Http, api.Config.ApiKey, manifest,
        Path.Combine(AppConfig.DataDir, "pvp-players.json"), progress);
    if (pvp.Listings.Count == 0) throw new InvalidOperationException("no PvP builds this time (" + pvp.Summary + ")");

    // A class this run couldn't cover (Bungie slow or refusing) keeps its builds from the last collection,
    // if that's under 3 days old, rather than disappearing from the site.
    var lastList = Path.Combine(pvpLast, MetaBuildSource.PvpListFile);
    var pvpListings = pvp.Listings.ToList();
    var pvpLoadouts = new Dictionary<string, string>(pvp.Loadouts);
    if (File.Exists(lastList) && File.GetLastWriteTimeUtc(lastList) > DateTime.UtcNow.AddDays(-3))
    {
        var covered = pvpListings.Select(l => l.ClassName).ToHashSet();
        foreach (var old in JsonSerializer.Deserialize<List<MetaBuildListing>>(File.ReadAllText(lastList)) ?? [])
        {
            var file = Path.Combine(pvpLast, old.ShareId + ".json");
            if (covered.Contains(old.ClassName) || !File.Exists(file)) continue;
            pvpListings.Add(old);
            pvpLoadouts[old.ShareId] = File.ReadAllText(file);
        }
        var kept = pvpListings.Count - pvp.Listings.Count;
        if (kept > 0) Console.WriteLine($"PvP: kept {kept} builds from the last collection for classes this run missed.");
    }
    pvp = pvp with { Listings = pvpListings, Loadouts = pvpLoadouts };

    if (Directory.Exists(pvpLast)) Directory.Delete(pvpLast, recursive: true);
    Directory.CreateDirectory(pvpLast);
    foreach (var (id, json) in pvp.Loadouts)
        File.WriteAllText(Path.Combine(pvpLast, id + ".json"), json);
    File.WriteAllText(Path.Combine(pvpLast, MetaBuildSource.PvpListFile), JsonSerializer.Serialize(pvp.Listings));
    foreach (var f in Directory.GetFiles(pvpLast, "*.json"))
        File.Copy(f, Path.Combine(outDir, "meta-builds", Path.GetFileName(f)), overwrite: true);
    pvpSummary = pvp.Summary;
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
    // Never let PvP collection break the site: keep the last collected PvP builds if there are any.
    Console.WriteLine("PvP builds failed: " + ex.Message);
    if (File.Exists(Path.Combine(pvpLast, MetaBuildSource.PvpListFile)))
    {
        foreach (var f in Directory.GetFiles(pvpLast, "*.json"))
            File.Copy(f, Path.Combine(outDir, "meta-builds", Path.GetFileName(f)), overwrite: true);
        pvpSummary = "kept last collection";
    }
}

File.WriteAllText(Path.Combine(outDir, "info.json"), JsonSerializer.Serialize(new
{
    updatedUtc = DateTime.UtcNow,
    manifest = version,
    popularBuilds = wanted.Count - 1,
    loadoutsSaved = saved,
    popularBuildsSource = buildsNote,
    pvp = pvpSummary,
}));
Console.WriteLine($"Done: manifest {version}, {saved} build loadouts, PvP: {pvpSummary}.");
return 0;
