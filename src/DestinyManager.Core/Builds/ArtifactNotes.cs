namespace DestinyManager.Core.Builds;

public static partial class BuildImporter
{
    /// <summary>
    /// Artifact perks listed in a build's notes. Shared DIM loadouts often don't carry artifact picks,
    /// so authors write them out instead, usually as a block under an "Artifact" heading:
    /// <code>
    /// Artifact:
    /// Dielectric
    /// Photonic flare, Flashover
    /// </code>
    /// or on one line ("Artifact: Dielectric, Flashover").
    /// </summary>
    internal static List<string> ArtifactNamesInNotes(string notes)
    {
        var names = new List<string>();
        if (string.IsNullOrWhiteSpace(notes)) return names;

        var inBlock = false;
        foreach (var raw in notes.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim().TrimStart('-', '*', '•', '·', '>', ' ');
            var heading = HeadingText(line, out var rest);
            if (heading is not null)
            {
                inBlock = heading.Contains("artifact", StringComparison.OrdinalIgnoreCase);
                if (inBlock) AddAll(rest);
                continue;
            }
            if (line.Length == 0) { if (names.Count > 0) inBlock = false; continue; } // a blank line ends the block
            if (inBlock) AddAll(line);
        }
        return names;

        void AddAll(string text)
        {
            foreach (var part in text.Split([',', ';', '/', '|'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var name = part.TrimEnd('.', '!');
                if (name.Length is > 1 and < 40 && !names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
            }
        }
    }

    /// <summary>"Artifact:" or "Artifact perks: a, b" → the heading (and what follows it); null for an ordinary line.</summary>
    static string? HeadingText(string line, out string rest)
    {
        rest = "";
        var colon = line.IndexOf(':');
        if (colon > 0 && colon < 30)
        {
            rest = line[(colon + 1)..].Trim();
            return line[..colon];
        }
        // A bare "Artifact" or "Artifact perks" line with no colon.
        return line.Equals("artifact", StringComparison.OrdinalIgnoreCase) || line.Equals("artifact perks", StringComparison.OrdinalIgnoreCase)
            ? line : null;
    }

    /// <summary>
    /// Does a name typed in a build's notes mean this artifact perk? Ignores case and punctuation, and allows
    /// shortened words: "Defib blast" matches "Defibrillating Blast", "Photonic flare" matches "Photonic Flare".
    /// </summary>
    public static bool SameArtifactPerk(string written, string perkName)
    {
        var a = Words(written);
        var b = Words(perkName);
        if (a.Length == 0 || a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (!b[i].StartsWith(a[i], StringComparison.Ordinal) || (a[i].Length < 3 && a[i] != b[i])) return false;
        return true;

        static string[] Words(string s) => new string(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }
}
