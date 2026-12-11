namespace Atm360.AssetManagement;

/// <summary>
/// The allowed asset state moves. The same table is in <c>fleet.usp_ChangeAssetState</c>; change both together
/// (a test compares this table with the one in the script).
/// </summary>
public static class AssetLifecycle
{
    private static readonly Dictionary<AssetState, AssetState[]> Allowed = new()
    {
        [AssetState.Ordered] = [AssetState.Received, AssetState.Cancelled],
        [AssetState.Received] = [AssetState.InStock],
        [AssetState.InStock] = [AssetState.Provisioning, AssetState.Decommissioning, AssetState.Lost],
        [AssetState.Provisioning] = [AssetState.Active, AssetState.InStock],
        [AssetState.Active] = [AssetState.Maintenance, AssetState.Decommissioning, AssetState.Lost],
        [AssetState.Maintenance] = [AssetState.Active, AssetState.Decommissioning],
        [AssetState.Decommissioning] = [AssetState.Decommissioned],
        [AssetState.Decommissioned] = [AssetState.Disposed],
        [AssetState.Lost] = [AssetState.Active, AssetState.Decommissioned],
        [AssetState.Disposed] = [],
        [AssetState.Cancelled] = [],
    };

    public static bool CanMove(AssetState from, AssetState to) => Allowed[from].Contains(to);

    public static IReadOnlyList<AssetState> NextStates(AssetState from) => Allowed[from];

    public static IEnumerable<(AssetState From, AssetState To)> AllMoves() => Allowed.SelectMany(kv => kv.Value.Select(t => (kv.Key, t)));

    /// <summary>Disposed and Cancelled never come back, so their serial number and tag may be registered again.</summary>
    public static bool IsEnded(AssetState s) => s is AssetState.Disposed or AssetState.Cancelled;

    /// <summary>States in which the machine is in service or can be put in service; used by roll-ups and reconciliation.</summary>
    public static bool IsOperational(AssetState s) => s is AssetState.Active or AssetState.Maintenance;
}
