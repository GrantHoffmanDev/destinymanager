using System.Text.Json;
using DestinyManager.Core.Bungie;

namespace DestinyManager.Core.Profile;

/// <summary>One character's seasonal artifact: every perk it offers this season, and which ones are picked.</summary>
public sealed class CharacterArtifact
{
    public int PointsUsed { get; init; }
    public List<(uint Hash, bool Active)> Perks { get; init; } = [];
}

/// <summary>
/// Reads each character's seasonal artifact. Bungie doesn't let apps pick artifact perks, so this is only
/// used to show which of a build's perks are already active and which to pick in game.
/// </summary>
public static class ArtifactService
{
    public static async Task<Dictionary<string, CharacterArtifact>> LoadAsync(BungieClient api, DestinyMembership m, CancellationToken ct = default)
    {
        // 202: character progressions, which include the character's artifact (perks are picked per character).
        var r = await api.GetAsync($"/Destiny2/{m.MembershipType}/Profile/{m.MembershipId}/?components=202", ct: ct);
        var result = new Dictionary<string, CharacterArtifact>();
        if (!r.TryGetProperty("characterProgressions", out var cp) || !cp.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object) return result;

        foreach (var ch in data.EnumerateObject())
        {
            if (!ch.Value.TryGetProperty("seasonalArtifact", out var art) || !art.TryGetProperty("tiers", out var tiers)) continue;
            var perks = new List<(uint, bool)>();
            foreach (var tier in tiers.EnumerateArray())
                if (tier.TryGetProperty("items", out var items))
                    foreach (var it in items.EnumerateArray())
                        if (it.TryGetProperty("itemHash", out var h) && h.TryGetUInt32(out var hash))
                            perks.Add((hash, it.TryGetProperty("isActive", out var a) && a.ValueKind == JsonValueKind.True));
            result[ch.Name] = new CharacterArtifact
            {
                PointsUsed = art.TryGetProperty("pointsUsed", out var pu) && pu.ValueKind == JsonValueKind.Number ? pu.GetInt32() : 0,
                Perks = perks,
            };
        }
        return result;
    }
}
