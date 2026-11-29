using DestinyManager.Core.Config;

namespace DestinyManager.Core.Wishlists;

/// <summary>
/// A user-editable list of weapon names to always keep (one per line, # for comments),
/// stored at %LOCALAPPDATA%\DestinyManager\meta-weapons.txt.
/// </summary>
public static class MetaWeaponList
{
    public static string FilePath => Path.Combine(AppConfig.DataDir, "meta-weapons.txt");

    public static IReadOnlyList<string> Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                Directory.CreateDirectory(AppConfig.DataDir);
                File.WriteAllLines(FilePath,
                [
                    "# Destiny Manager meta weapon list",
                    "# Put one weapon name per line, exactly as it appears in game (for example: Khvostov 7G-02).",
                    "# Weapons listed here are always marked Keep, never Dismantle, and get locked by \"Lock keepers\".",
                    "# Weapons used in any of your saved builds are treated as meta automatically.",
                    "",
                ]);
                AppConfig.NotifySaved(FilePath);
            }
            return File.ReadAllLines(FilePath)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith('#'))
                .ToList();
        }
        catch
        {
            return [];
        }
    }
}
