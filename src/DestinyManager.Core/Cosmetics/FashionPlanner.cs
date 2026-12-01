using DestinyManager.Core.Builds;
using DestinyManager.Core.Optimization;
using DestinyManager.Core.Profile;
using ManifestDb = DestinyManager.Core.Manifest.Manifest;

namespace DestinyManager.Core.Cosmetics;

/// <summary>A piece of gear and the shader and ornament it has on.</summary>
public sealed record WornLook(OwnedItem Item, CosmeticPlug? Shader, CosmeticPlug? Ornament);

/// <summary>A look for one gear slot: a shader and/or an ornament.</summary>
public sealed record LookSlot(uint BucketHash, string Slot, CosmeticPlug? Shader, CosmeticPlug? Ornament);

/// <summary>The steps to put a look on, and the picks that couldn't go on (not unlocked, or made for other gear).</summary>
public sealed record LookPlan(List<PlannedAction> Actions, List<string> Skipped);

/// <summary>
/// Shaders and ornaments: what gear is wearing, what it could wear (only what the player has unlocked),
/// and the steps to put a look on. A look is bucket → the shader and ornament hashes for that slot,
/// the same shape DIM uses (modsByBucket), so it carries over to other gear in the same slot.
/// </summary>
public static class FashionPlanner
{
    /// <summary>The socket on this item that takes shaders, if any.</summary>
    public static int? ShaderSocket(OwnedItem item, ManifestDb manifest) =>
        FindSocket(item, manifest, c => CosmeticDataService.IsShaderCategory(c));

    /// <summary>The socket on this item that takes ornaments, if any.</summary>
    public static int? OrnamentSocket(OwnedItem item, ManifestDb manifest) =>
        FindSocket(item, manifest, CosmeticDataService.IsOrnamentCategory);

    public static int? SocketFor(OwnedItem item, bool shader, ManifestDb manifest) =>
        shader ? ShaderSocket(item, manifest) : OrnamentSocket(item, manifest);

    static int? FindSocket(OwnedItem item, ManifestDb manifest, Func<string, bool> accepts)
    {
        var entries = item.Def.Sockets?.SocketEntries;
        if (entries is null) return null;
        for (var i = 0; i < entries.Count; i++)
            if (manifest.SocketCategories(entries[i].SocketTypeHash).Any(accepts)) return i;
        return null;
    }

    /// <summary>
    /// A shader or ornament by hash. Most are in cosmetics.json; a few aren't (default shaders, and armor
    /// unlocked as universal ornaments, which are listed as armor), so fall back to the main item data.
    /// </summary>
    public static CosmeticPlug? Describe(uint hash, bool shader, ManifestDb manifest, CosmeticDataService.Index cosmetics)
    {
        if (hash == 0) return null;
        if (cosmetics.Plug(hash) is { } known) return known;
        var def = manifest.Item(hash);
        if (def is null || string.IsNullOrWhiteSpace(def.Name)) return null;
        return new CosmeticPlug
        {
            Hash = hash,
            Name = def.Name,
            Icon = def.DisplayProperties.Icon,
            Category = shader ? "shader" : "armor_skins",
        };
    }

    static bool LooksLikeShader(uint hash, ManifestDb manifest) =>
        manifest.Item(hash)?.Plug?.PlugCategoryIdentifier?.StartsWith("shader", StringComparison.OrdinalIgnoreCase) == true;

    public static WornLook Worn(OwnedItem item, ManifestDb manifest, CosmeticDataService.Index cosmetics)
    {
        CosmeticPlug? At(int? socket, bool shader) => socket is { } s ? Describe(item.PlugAt(s), shader, manifest, cosmetics) : null;
        return new WornLook(item, At(ShaderSocket(item, manifest), true), At(OrnamentSocket(item, manifest), false));
    }

    /// <summary>
    /// The shaders (or ornaments) this piece can wear: the ones the player has unlocked that fit it, plus whatever
    /// it has on now. "Default ..." first, then by name.
    /// </summary>
    public static List<CosmeticPlug> Options(OwnedItem item, bool shader, ProfileSnapshot profile, ManifestDb manifest,
        CosmeticDataService.Index cosmetics)
    {
        if (SocketFor(item, shader, manifest) is not { } socket) return [];
        var hashes = new HashSet<uint>();
        if (item.Def.Sockets!.SocketEntries[socket].ReusablePlugSetHash is { } set)
            hashes.UnionWith(profile.UnlockedPlugs(set, item.CharacterId));
        if (item.ReusablePlugs.TryGetValue(socket, out var own))
            hashes.UnionWith(own.Where(h => !item.LockedPlugs.Contains(h)));
        if (item.PlugAt(socket) is var current and not 0) hashes.Add(current);

        return hashes
            .Select(h => Describe(h, shader, manifest, cosmetics))
            .OfType<CosmeticPlug>()
            // An ornament socket's list also holds things that aren't ornaments for this piece; keep looks only.
            .Where(p => shader || !p.IsShader)
            .GroupBy(p => p.Hash).Select(g => g.First())
            .OrderBy(p => p.IsDefault ? 0 : 1).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>A look, slot by slot (only slots with something set).</summary>
    public static List<LookSlot> Look(IReadOnlyDictionary<uint, List<uint>> look, ManifestDb manifest, CosmeticDataService.Index cosmetics) =>
        look
            .Select(kv =>
            {
                var plugs = kv.Value.Select(h => Describe(h, LooksLikeShader(h, manifest), manifest, cosmetics)).OfType<CosmeticPlug>().ToList();
                return new LookSlot(kv.Key, manifest.BucketName(kv.Key), plugs.FirstOrDefault(p => p.IsShader), plugs.FirstOrDefault(p => !p.IsShader));
            })
            .Where(s => s.Shader is not null || s.Ornament is not null)
            .OrderBy(s => SlotOrder(s.BucketHash))
            .ToList();

    /// <summary>The build's own look (from DIM), slot by slot.</summary>
    public static List<LookSlot> Look(BuildPlan build, ManifestDb manifest, CosmeticDataService.Index cosmetics) =>
        Look(build.Fashion, manifest, cosmetics);

    /// <summary>
    /// Steps to put a look on what the character has equipped. Picks the piece can't wear (not unlocked, or an
    /// ornament made for different gear) are skipped and named, rather than sent to Bungie to fail.
    /// </summary>
    public static LookPlan Plan(IReadOnlyDictionary<uint, List<uint>> look, ProfileSnapshot profile, string characterId,
        ManifestDb manifest, CosmeticDataService.Index cosmetics)
    {
        var actions = new List<PlannedAction>();
        var skipped = new List<string>();
        foreach (var (bucket, hashes) in look.OrderBy(kv => SlotOrder(kv.Key)))
        {
            var item = profile.Items.FirstOrDefault(i => i.CharacterId == characterId && i.Equipped && i.BucketHash == bucket);
            if (item is null) continue;
            var slotName = manifest.BucketName(bucket);
            // Ornament first: some ornaments reset the shader slot.
            foreach (var shader in new[] { false, true })
            {
                if (SocketFor(item, shader, manifest) is not { } socket) continue;
                var options = Options(item, shader, profile, manifest, cosmetics);
                foreach (var hash in hashes)
                {
                    var plug = options.FirstOrDefault(o => o.Hash == hash);
                    if (plug is null)
                    {
                        // Only report picks meant for this kind of socket.
                        var described = cosmetics.Plug(hash);
                        if (described is not null && described.IsShader == shader)
                            skipped.Add($"{slotName}: {described.Name} ({(shader ? "not unlocked" : "not unlocked, or made for different gear")})");
                        continue;
                    }
                    if (item.PlugAt(socket) == plug.Hash) continue;
                    actions.Add(new PlannedAction
                    {
                        Kind = ActionKind.InsertPlug,
                        Item = item,
                        CharacterId = characterId,
                        SocketIndex = socket,
                        PlugHash = plug.Hash,
                        Description = $"{slotName} ({item.Name}): {(shader ? "shader" : "ornament")} {plug.Name}",
                    });
                    break;
                }
            }
        }
        return new LookPlan(actions, skipped);
    }

    /// <summary>What the character is wearing now, as a look (to save it).</summary>
    public static Dictionary<uint, List<uint>> CurrentLook(ProfileSnapshot profile, string characterId, ManifestDb manifest)
    {
        var look = new Dictionary<uint, List<uint>>();
        foreach (var item in profile.Items.Where(i => i.CharacterId == characterId && i.Equipped && (i.Def.IsArmor || i.Def.IsWeapon)))
        {
            var plugs = new[] { OrnamentSocket(item, manifest), ShaderSocket(item, manifest) }
                .OfType<int>().Select(item.PlugAt).Where(h => h != 0).ToList();
            if (plugs.Count > 0) look[item.BucketHash] = plugs;
        }
        return look;
    }

    public static int SlotOrder(uint bucket)
    {
        var i = Array.IndexOf(Manifest.Buckets.Armor, bucket);
        if (i >= 0) return i;
        i = Array.IndexOf(Manifest.Buckets.Weapons, bucket);
        return i >= 0 ? 10 + i : 100;
    }
}
