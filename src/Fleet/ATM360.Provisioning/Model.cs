using Atm360.AssetManagement;

namespace Atm360.Provisioning;

/// <summary>Options under <c>FleetManagement:Provisioning</c>. Off by default.</summary>
public sealed class ProvisioningOptions
{
    public bool Enabled { get; set; }
}

/// <summary>Same values as the <c>Kind</c> column of <c>fleet.WorkflowCase</c>.</summary>
public enum CaseKind : byte
{
    Provisioning = 1,
    Decommissioning = 2,
}

/// <summary>
/// Same values as the <c>State</c> column. Provisioning: Open then Completed or Cancelled. Decommissioning: Open (requested), Approved (the asset is now Decommissioning),
/// Completed (the asset is Decommissioned) or Cancelled (only before approval).
/// </summary>
public enum CaseState : byte
{
    Open = 1,
    Approved = 2,
    Completed = 3,
    Cancelled = 4,
}

public sealed record CaseStep(string Key, string Title, string? DoneBy = null, DateTimeOffset? DoneUtc = null, string? Note = null)
{
    public bool IsDone => DoneBy is not null;
}

public sealed record WorkflowCase
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public required CaseKind Kind { get; init; }

    public required Guid AssetId { get; init; }

    public required string BankCode { get; init; }

    public required string RegionCode { get; init; }

    public FleetVendor? Vendor { get; init; }

    public string? TerminalId { get; init; }

    public CaseState State { get; init; } = CaseState.Open;

    public required string Reason { get; init; }

    public required string OpenedBy { get; init; }

    public required DateTimeOffset OpenedUtc { get; init; }

    public string? ApprovedBy { get; init; }

    public DateTimeOffset? ApprovedUtc { get; init; }

    public string? CompletedBy { get; init; }

    public DateTimeOffset? CompletedUtc { get; init; }

    /// <summary>Set when a completed decommissioning case is followed by disposal of the machine.</summary>
    public string? DisposedBy { get; init; }

    public DateTimeOffset? DisposedUtc { get; init; }

    public string? CancelReason { get; init; }

    public required IReadOnlyList<CaseStep> Steps { get; init; }

    public long Revision { get; init; } = 1;

    public bool IsActive => State is CaseState.Open or CaseState.Approved;

    public bool AllStepsDone => Steps.All(s => s.IsDone);
}

/// <summary>One row of the append-only case history.</summary>
public sealed record CaseEvent(Guid CaseId, DateTimeOffset AtUtc, string Actor, string Action, string? Detail);

public sealed record CaseQuery
{
    public string? BankCode { get; init; }

    public string? RegionCode { get; init; }

    public CaseKind? Kind { get; init; }

    public CaseState? State { get; init; }

    public Guid? AssetId { get; init; }

    public long AfterSeq { get; init; }

    public int PageSize { get; init; } = 100;
}

/// <summary>The checklists. Each step is a person confirming something was done; none of them is performed by this platform. The wording avoids anything about cash, cards or accounts.</summary>
public static class WorkflowTemplates
{
    public const string TerminalLinked = "TerminalLinked";

    public static IReadOnlyList<CaseStep> For(CaseKind kind) => kind == CaseKind.Provisioning
        ?
        [
            new("SiteReady", "Site, power and network are ready"),
            new("HardwareVerified", "Hardware checked against the asset record and the inventory"),
            new("SoftwareBaselineChecked", "Software and firmware match the approved baseline"),
            new("CertificateRecorded", "Terminal certificate is recorded in the register"),
            new(TerminalLinked, "Asset is linked to its monitored terminal"),
            new("MonitoringConfirmed", "Monitoring shows the terminal reporting"),
        ]
        :
        [
            new("ServiceTicketsClosed", "Open service tickets are closed or moved"),
            new("MonitoringSuppressed", "Alerting for the terminal is suppressed or retired"),
            new("CertificatesRevoked", "Terminal certificates are revoked by the CA team"),
            new("DataWipeConfirmed", "Storage is wiped or destroyed and confirmed"),
            new("PhysicalRemovalConfirmed", "Machine is physically removed from site"),
            new("VendorNotified", "Vendor and service provider are told"),
        ];
}
