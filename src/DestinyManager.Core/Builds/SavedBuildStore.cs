using System.Text.Json;
using DestinyManager.Core.Config;

namespace DestinyManager.Core.Builds;

/// <summary>A build the user imported, stored with its full loadout data so it reloads without the internet.</summary>
public sealed class SavedBuild
{
    public string Name { get; set; } = "";
    public string SourceUrl { get; set; } = "";
    public string LoadoutJson { get; set; } = "";
    public DateTimeOffset SavedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>0 Titan, 1 Hunter, 2 Warlock, 3 any class; -1 = not known yet (older saves).</summary>
    public int ClassType { get; set; } = -1;

    public override string ToString() => Name;
}

public static class SavedBuildStore
{
    static string FilePath => Path.Combine(AppConfig.DataDir, "builds.json");

    public static List<SavedBuild> Load()
    {
        try
        {
            var builds = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<List<SavedBuild>>(File.ReadAllText(FilePath)) ?? []
                : [];
            // Saves from before class tracking: read the class from the loadout itself.
            foreach (var b in builds.Where(b => b.ClassType < 0))
            {
                try
                {
                    using var doc = JsonDocument.Parse(b.LoadoutJson);
                    b.ClassType = doc.RootElement.TryGetProperty("classType", out var ct) && ct.ValueKind == JsonValueKind.Number ? ct.GetInt32() : 3;
                }
                catch (JsonException)
                {
                    b.ClassType = 3;
                }
            }
            return builds;
        }
        catch
        {
            return [];
        }
    }

    public static void Save(IEnumerable<SavedBuild> builds)
    {
        Directory.CreateDirectory(AppConfig.DataDir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(builds, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, FilePath, overwrite: true);
        AppConfig.NotifySaved(FilePath);
    }
}
