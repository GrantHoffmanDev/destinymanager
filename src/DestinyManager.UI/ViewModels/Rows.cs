using CommunityToolkit.Mvvm.ComponentModel;
using DestinyManager.Core.Optimization;

namespace DestinyManager.App.ViewModels;

public sealed record SlotRow(string Slot, string Wanted, string Have, string Status, string? IconUrl, bool Ok)
{
    public string Marker => Ok ? "✔" : "✘";
}

public sealed record SubclassRow(string Group, string Name, string? IconUrl, bool Unlocked)
{
    public string Marker => Unlocked ? "" : "(not unlocked)";
}

public sealed record DismantleRow(string Name, string Type, string Power, string Reason, string Kind, string? IconUrl);

public sealed record InfuseRow(string Target, string Fuel, string Note, string? TargetIcon, string? FuelIcon);

public sealed partial class ActionRow(PlannedAction action) : ObservableObject
{
    public PlannedAction Action { get; } = action;
    public string Description => Action.Description;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Pending";

    [ObservableProperty]
    public partial string? Result { get; set; }

    /// <summary>Pending or failed steps can be run (or re-run) on their own.</summary>
    [ObservableProperty]
    public partial bool CanRun { get; set; } = true;

    public void Refresh()
    {
        CanRun = Action.Status is ActionStatus.Pending or ActionStatus.Failed or ActionStatus.Skipped;
        StatusText = Action.Status switch
        {
            ActionStatus.Pending => "Pending",
            ActionStatus.Running => "Running...",
            ActionStatus.Done => "Done",
            ActionStatus.Failed => "Failed",
            _ => "Skipped",
        };
        Result = Action.Result;
    }
}
