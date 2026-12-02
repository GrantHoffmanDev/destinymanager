using System.Text.Json;

namespace DestinyManager.Core.Config;

public sealed class AppSettings
{
    /// <summary>Source link of the build that was active when the app closed.</summary>
    public string? LastBuildUrl { get; set; }
    public string? SelectedCharacterId { get; set; }
    public bool AutoApply { get; set; }
    /// <summary>Lock the gear a build uses when it is applied, so it can't be dismantled by accident.</summary>
    public bool AutoLock { get; set; } = true;
    /// <summary>"PvE", "PvP" or "Both": which god rolls and builds to recommend.</summary>
    public string Mode { get; set; } = "PvE";
    /// <summary>Inventory meta highlight: "Off", "PvE" or "PvP".</summary>
    public string MetaHighlight { get; set; } = "Off";
    /// <summary>The user's tab order (tab tags, left to right). Null = default order.</summary>
    public List<string>? TabOrder { get; set; }
    /// <summary>Character id → source link of the build last used on that character.</summary>
    public Dictionary<string, string> BuildByCharacter { get; set; } = [];
}

public static class SettingsStore
{
    static string FilePath => Path.Combine(AppConfig.DataDir, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new()
                : new();
        }
        catch
        {
            return new();
        }
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(AppConfig.DataDir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        AppConfig.NotifySaved(FilePath);
    }
}
