// Collects the data the website can't fetch by itself and writes it where GitHub Pages will serve it:
//   <out>/manifest.json            Bungie's item data, slimmed to what the app uses (~24 MB instead of hundreds)
//   <out>/meta-builds/popular.json this season's popular builds from builders.gg (browsers can't read that site)
//   <out>/meta-builds/<id>.json    each popular build's DIM loadout
//   <out>/meta-builds/pvp.json     PvP builds worked out from Bungie's match reports (PvpMetaCollector)
//   <out>/info.json                when this ran and which Bungie data version it used
//
// Usage: dotnet run --project tools/DestinyManager.DataMirror -- <out folder> [<previous data folder>]
// The previous folder (the live site's data) lets unchanged build loadouts be reused instead of re-downloaded.

using System.Text.Json;
using DestinyManager.Core.Builds;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Config;
using DestinyManager.Core.Manifest;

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
var api = new BungieClient(AppConfig.Web("https://granthoffmandev.github.io/destinymanager/"), new TokenStore());

// Bungie's item data only changes with game updates: reuse last run's copy when the version matches.
var live = (await api.GetAsync("/Destiny2/Manifest/", auth: false)).GetProperty("version").GetString() ?? "";
var version = $"{ManifestService.CacheFormat}:{live}";
var previousInfo = args.Length > 1 ? Path.Combine(args[1], "info.json") : null;
var previousManifest = args.Length > 1 ? Path.Combine(args[1], "manifest.json") : null;
if (previousInfo is not null && File.Exists(previousInfo) && File.Exists(previousManifest)
    && JsonDocument.Parse(File.ReadAllText(previousInfo)).RootElement.TryGetProperty("manifest", out var pv) && pv.GetString() == version)
{
    Console.WriteLine($"Item data unchanged ({live}); reusing it.");
    File.Copy(previousManifest!, Path.Combine(outDir, "manifest.json"), overwrite: true);
}
else
{
    var manifestFile = await new ManifestService().ExportSlimAsync(api, progress);
    File.Copy(manifestFile, Path.Combine(outDir, "manifest.json"), overwrite: true);
}

var saved = await MetaBuildSource.MirrorAllAsync(api.Http, progress);
var listings = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(workBuilds, "popular.json")));
var wanted = listings.GetProperty("Listings").EnumerateArray().Select(l => l.GetProperty("ShareId").GetString() + ".json").ToHashSet();
wanted.Add("popular.json");
foreach (var f in Directory.GetFiles(workBuilds, "*.json").Where(f => wanted.Contains(Path.GetFileName(f))))
    File.Copy(f, Path.Combine(outDir, "meta-builds", Path.GetFileName(f)), overwrite: true);

// PvP builds: what strong players are running this week, from Bungie's own match reports.
var pvpSummary = "skipped";
try
{
    var manifest = await new ManifestService().LoadAsync(api, progress);
    var pvp = await PvpMetaCollector.CollectAsync(api.Http, api.Config.ApiKey, manifest,
        Path.Combine(AppConfig.DataDir, "pvp-players.json"), progress);
    foreach (var (id, json) in pvp.Loadouts)
        File.WriteAllText(Path.Combine(outDir, "meta-builds", id + ".json"), json);
    File.WriteAllText(Path.Combine(outDir, "meta-builds", MetaBuildSource.PvpListFile), JsonSerializer.Serialize(pvp.Listings));
    pvpSummary = pvp.Summary;
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
    // Never let PvP collection break the site: keep last run's PvP builds if there were any.
    Console.WriteLine("PvP builds failed: " + ex.Message);
    var previousPvp = args.Length > 1 ? Path.Combine(args[1], "meta-builds", MetaBuildSource.PvpListFile) : null;
    if (previousPvp is not null && File.Exists(previousPvp))
    {
        File.Copy(previousPvp, Path.Combine(outDir, "meta-builds", MetaBuildSource.PvpListFile), overwrite: true);
        foreach (var l in JsonDocument.Parse(File.ReadAllText(previousPvp)).RootElement.EnumerateArray())
        {
            var id = l.GetProperty("ShareId").GetString();
            var f = Path.Combine(args[1], "meta-builds", id + ".json");
            if (File.Exists(f)) File.Copy(f, Path.Combine(outDir, "meta-builds", id + ".json"), overwrite: true);
        }
        pvpSummary = "kept last run's";
    }
}

File.WriteAllText(Path.Combine(outDir, "info.json"), JsonSerializer.Serialize(new
{
    updatedUtc = DateTime.UtcNow,
    manifest = version,
    popularBuilds = wanted.Count - 1,
    loadoutsSaved = saved,
    pvp = pvpSummary,
}));
Console.WriteLine($"Done: manifest {version}, {saved} build loadouts, PvP: {pvpSummary}.");
return 0;
