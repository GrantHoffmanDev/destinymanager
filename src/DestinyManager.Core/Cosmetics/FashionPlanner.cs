using DestinyManager.Core.Builds;
using DestinyManager.Core.Optimization;
using DestinyManager.Core.Profile;
using ManifestDb = DestinyManager.Core.Manifest.Manifest;

namespace DestinyManager.Core.Cosmetics;

/// <summary>A piece of gear and the shader and ornament it has on.</summary>
public sealed record WornLook(OwnedItem Item, CosmeticPlug? Shader, CosmeticPlug? Ornament);

/// <summary>A build's look for one gear slot: the shader and ornament its author chose.</summary>
public sealed record LookSlot(uint BucketHash, string Slot, CosmeticPlug? Shader, CosmeticPlug? Ornament);

/// <summary>Shaders and ornaments: what gear is wearing, and the steps to put a build's look on.</summary>
public static class FashionPlanner
{
    /// <summary>The socket on this item that takes this shader or ornament, if any.</summary>
    public static int? SocketFor(OwnedItem item, CosmeticPlug plug, ManifestDb manifest)
    {
        var entries = item.Def.Sockets?.SocketEntries;
        if (entries is null) return null;
        for (var i = 0; i < entries.Count; i++)
            if (manifest.SocketCategories(entries[i].SocketTypeHash).Contains(plug.Category)) return i;
        return null;
    }

    public static WornLook Worn(OwnedItem item, CosmeticDataService.Index cosmetics)
    {
        CosmeticPlug? shader = null, ornament = null;
        foreach (var hash in item.Plugs)
            if (cosmetics.Plug(hash) is { } p)
            {
                if (p.IsShader) shader ??= p;
                else ornament ??= p;
            }
        return new WornLook(item, shader, ornament);
    }

    /// <summary>The build's look, slot by slot (empty when the build doesn't include one).</summary>
    public static List<LookSlot> Look(BuildPlan build, ManifestDb manifest, CosmeticDataService.Index cosmetics) =>
        build.Fashion
            .Select(kv =>
            {
                var plugs = kv.Value.Select(cosmetics.Plug).OfType<CosmeticPlug>().ToList();
                return new LookSlot(kv.Key, manifest.BucketName(kv.Key), plugs.FirstOrDefault(p => p.IsShader), plugs.FirstOrDefault(p => !p.IsShader));
            })
            .Where(s => s.Shader is not null || s.Ornament is not null)
            .OrderBy(s => SlotOrder(s.BucketHash))
            .ToList();

    /// <summary>
    /// Steps to put the build's look on what the character has equipped. Shaders and ornaments have to be
    /// unlocked (in Collections) for Bungie to apply them; ones that aren't come back as failed steps.
    /// </summary>
    public static List<PlannedAction> Plan(BuildPlan build, ProfileSnapshot profile, string characterId,
        ManifestDb manifest, CosmeticDataService.Index cosmetics)
    {
        var actions = new List<PlannedAction>();
        foreach (var slot in Look(build, manifest, cosmetics))
        {
            var item = profile.Items.FirstOrDefault(i => i.CharacterId == characterId && i.Equipped && i.BucketHash == slot.BucketHash);
            if (item is null) continue;
            foreach (var plug in new[] { slot.Ornament, slot.Shader }.OfType<CosmeticPlug>())
            {
                if (SocketFor(item, plug, manifest) is not { } socket || item.PlugAt(socket) == plug.Hash) continue;
                actions.Add(new PlannedAction
                {
                    Kind = ActionKind.InsertPlug,
                    Item = item,
                    CharacterId = characterId,
                    SocketIndex = socket,
                    PlugHash = plug.Hash,
                    Description = $"{slot.Slot} ({item.Name}): {(plug.IsShader ? "shader" : "ornament")} {plug.Name}",
                });
            }
        }
        return actions;
    }

    static int SlotOrder(uint bucket)
    {
        var i = Manifest.Buckets.Armor.IndexOf(bucket);
        if (i >= 0) return i;
        i = Manifest.Buckets.Weapons.IndexOf(bucket);
        return i >= 0 ? 10 + i : 100;
    }
}
