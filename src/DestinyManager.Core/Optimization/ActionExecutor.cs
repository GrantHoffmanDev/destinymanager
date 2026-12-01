using System.Text.Json;
using DestinyManager.Core.Bungie;
using DestinyManager.Core.Profile;

namespace DestinyManager.Core.Optimization;

/// <summary>Runs planned actions against the Bungie API one at a time, in order.</summary>
public sealed class ActionExecutor(BungieClient api, DestinyMembership membership)
{
    static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(350);

    public async Task RunAsync(IReadOnlyList<PlannedAction> actions, IProgress<PlannedAction>? progress, CancellationToken ct = default)
    {
        var failedItems = new HashSet<string>();

        foreach (var action in actions)
        {
            ct.ThrowIfCancellationRequested();
            if (action.Status == ActionStatus.Done) continue;

            if (action.Item is not null && failedItems.Contains(action.Item.InstanceId))
            {
                action.Status = ActionStatus.Skipped;
                action.Result = "Skipped because an earlier step for this item failed";
                progress?.Report(action);
                continue;
            }

            action.Status = ActionStatus.Running;
            progress?.Report(action);

            var (ok, message) = await RunOneAsync(action, failedItems, ct);
            if (!ok && message.Contains("AccessNotPermittedByApplicationScope", StringComparison.OrdinalIgnoreCase))
            {
                message = "Bungie hasn't given this app permission to change gear. On bungie.net/en/Application, tick " +
                          "\"Move or equip Destiny gear\" for Destiny Manager, save, then Sign out and sign back in here.";
            }
            action.Status = ok ? ActionStatus.Done : ActionStatus.Failed;
            action.Result = message;
            if (!ok && action.Item is not null) failedItems.Add(action.Item.InstanceId);
            progress?.Report(action);

            await Task.Delay(Spacing, ct);
        }
    }

    async Task<(bool ok, string message)> RunOneAsync(PlannedAction a, HashSet<string> failedItems, CancellationToken ct)
    {
        var type = membership.MembershipType;
        switch (a.Kind)
        {
            case ActionKind.TransferToVault:
            case ActionKind.TransferToCharacter:
            {
                var r = await api.PostActionAsync("/Destiny2/Actions/Items/TransferItem/", new
                {
                    itemReferenceHash = a.Item!.Hash,
                    stackSize = 1,
                    transferToVault = a.Kind == ActionKind.TransferToVault,
                    itemId = a.Item.InstanceId,
                    characterId = a.CharacterId,
                    membershipType = type,
                }, ct);
                return (r.Success, r.Message);
            }

            case ActionKind.Equip:
            {
                var items = a.EquipItems.Where(i => !failedItems.Contains(i.InstanceId)).ToList();
                if (items.Count == 0) return (false, "Nothing left to equip");
                var r = await api.PostActionAsync("/Destiny2/Actions/Items/EquipItems/", new
                {
                    itemIds = items.Select(i => i.InstanceId).ToArray(),
                    characterId = a.CharacterId,
                    membershipType = type,
                }, ct);
                if (!r.Success) return (false, r.Message);

                var failures = new List<string>();
                if (r.Response.ValueKind == JsonValueKind.Object && r.Response.TryGetProperty("equipResults", out var results))
                {
                    foreach (var er in results.EnumerateArray())
                    {
                        var status = er.TryGetProperty("equipStatus", out var s) ? s.GetInt32() : 1;
                        if (status == 1) continue;
                        var id = er.TryGetProperty("itemInstanceId", out var iid) ? iid.ToString() : "";
                        var item = items.FirstOrDefault(i => i.InstanceId == id);
                        failures.Add($"{item?.Name ?? id} (code {status})");
                        if (item is not null) failedItems.Add(item.InstanceId);
                    }
                }
                return failures.Count == 0 ? (true, "OK") : (false, "Couldn't equip: " + string.Join(", ", failures));
            }

            case ActionKind.InsertPlug:
            {
                var r = await api.PostActionAsync("/Destiny2/Actions/Items/InsertSocketPlugFree/", new
                {
                    plug = new { socketIndex = a.SocketIndex, socketArrayType = 0, plugItemHash = a.PlugHash },
                    itemId = a.Item!.InstanceId,
                    characterId = a.CharacterId,
                    membershipType = type,
                }, ct);
                return (r.Success, r.Message);
            }

            case ActionKind.Lock:
            case ActionKind.Unlock:
            {
                var r = await api.PostActionAsync("/Destiny2/Actions/Items/SetLockState/", new
                {
                    state = a.Kind == ActionKind.Lock,
                    itemId = a.Item!.InstanceId,
                    characterId = a.CharacterId,
                    membershipType = type,
                }, ct);
                return (r.Success, r.Message);
            }

            default:
                return (false, "Unknown action");
        }
    }
}
