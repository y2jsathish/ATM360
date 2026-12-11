using System.Text.RegularExpressions;

namespace Atm360.AssetManagement;

/// <summary>Everything is off by default (<c>FleetManagement:Enabled</c>).</summary>
public sealed class FleetManagementOptions
{
    public const string SectionName = "FleetManagement";

    public bool Enabled { get; set; }

    public AssetOptions Assets { get; set; } = new();
}

public sealed class AssetOptions
{
    /// <summary>Moves into these states need a second person. The requester can never be the approver.</summary>
    public HashSet<AssetState> RequireDualApprovalFor { get; set; } = [AssetState.Decommissioning, AssetState.Decommissioned, AssetState.Disposed, AssetState.Lost];

    public string AssetTagPattern { get; set; } = "^[A-Z0-9][A-Z0-9\\-]{2,31}$";

    public int MaxPageSize { get; set; } = 500;

    public IEnumerable<string> Validate()
    {
        if (MaxPageSize is < 1 or > 5000)
        {
            yield return "FleetManagement:Assets:MaxPageSize must be between 1 and 5000.";
        }

        string? bad = null;
        try
        {
            _ = new Regex(AssetTagPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        }
        catch (ArgumentException e)
        {
            bad = e.Message;
        }

        if (bad is not null)
        {
            yield return $"FleetManagement:Assets:AssetTagPattern is not a valid pattern: {bad}";
        }

        // The states that retire or lose a machine must always need a second person; a site may add states but not remove these.
        foreach (var s in new[] { AssetState.Decommissioned, AssetState.Disposed, AssetState.Lost })
        {
            if (!RequireDualApprovalFor.Contains(s))
            {
                yield return $"FleetManagement:Assets:RequireDualApprovalFor must include {s}.";
            }
        }
    }
}
