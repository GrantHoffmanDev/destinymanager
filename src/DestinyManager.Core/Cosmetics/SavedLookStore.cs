using System.Text.Json;
using DestinyManager.Core.Config;

namespace DestinyManager.Core.Cosmetics;

/// <summary>A named set of shaders and ornaments the user saved (Gear › Fashion).</summary>
public sealed class SavedLook
{
    public string Name { get; set; } = "";
    /// <summary>0 Titan, 1 Hunter, 2 Warlock (armor ornaments only fit one class).</summary>
    public int ClassType { get; set; }
    /// <summary>Gear slot (bucket hash) → the ornament and shader for it.</summary>
    public Dictionary<uint, List<uint>> Plugs { get; set; } = [];
    /// <summary>Source link of the build this look goes with: Optimize puts it on after the gear. Null = not attached.</summary>
    public string? BuildUrl { get; set; }
    public DateTimeOffset SavedAt { get; set; } = DateTimeOffset.Now;
}

public static class SavedLookStore
{
    static string FilePath => Path.Combine(AppConfig.DataDir, "looks.json");

    public static List<SavedLook> Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<SavedLook>>(File.ReadAllText(FilePath)) ?? [] : [];
        }
        catch
        {
            return [];
        }
    }

    public static void Save(IEnumerable<SavedLook> looks)
    {
        Directory.CreateDirectory(AppConfig.DataDir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(looks, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, FilePath, overwrite: true);
        AppConfig.NotifySaved(FilePath);
    }
}
