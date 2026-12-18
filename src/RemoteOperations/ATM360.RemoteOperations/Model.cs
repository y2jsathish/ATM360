namespace Atm360.RemoteOperations;

public enum CommandState : byte
{
    Pending = 1,
    Accepted = 2,
    Executing = 3,
    Completed = 4,
    Failed = 5,
    Canceled = 6,
    TimedOut = 7,
}

/// <summary>Risk level of an action. It decides the role needed, how many approvals are required and how long a signed command lives.</summary>
public enum RiskLevel : byte
{
    /// <summary>Read-only collection: logs, snapshots, diagnostics.</summary>
    Level1 = 1,

    /// <summary>Restart of ATM360 components or a local monitoring application.</summary>
    Level2 = 2,

    /// <summary>Restart of ATM middleware or the ATM application. Two-person approval.</summary>
    Level3 = 3,
}

/// <summary>Same numbering as the API's vendor scope, so a vendor claim means the same thing here.</summary>
public enum VendorFamily : byte
{
    Unknown = 0,
    DieboldNixdorf = 1,
    Ncr = 2,
    Hyosung = 3,
    Grg = 4,
    Oki = 5,
    GenericXfs = 6,
}

public static class OpsRoles
{
    public const string Viewer = "Viewer";
    public const string Operator = "Operator";
    public const string Supervisor = "Supervisor";
    public const string Administrator = "Administrator";
    public const string Auditor = "Auditor";

    /// <summary>Same ranking as the API: Administrator contains Supervisor contains Operator contains Viewer. Auditor reads only.</summary>
    public static int Rank(string role) => role switch
    {
        Viewer => 1,
        Auditor => 1,
        Operator => 2,
        Supervisor => 3,
        Administrator => 4,
        _ => 0,
    };
}

/// <summary>Who is asking. Built from the validated JWT; never from the request body.</summary>
public sealed record OperatorIdentity(string Name, IReadOnlySet<string> Roles, bool AllScopes, IReadOnlySet<string> Regions, IReadOnlySet<VendorFamily> Vendors, string? SourceIp = null)
{
    public int Rank => Roles.Select(OpsRoles.Rank).DefaultIfEmpty(0).Max();

    /// <summary>Deny by default: with no scope claim and no region or vendor, nothing is in scope.</summary>
    public bool InScope(string region, VendorFamily vendor) =>
        AllScopes || ((Regions.Count > 0 || Vendors.Count > 0)
            && (Regions.Count == 0 || Regions.Contains(region, StringComparer.OrdinalIgnoreCase))
            && (Vendors.Count == 0 || Vendors.Contains(vendor)));
}

/// <summary>The ATM a command is aimed at, as the device directory knows it.</summary>
public sealed record AtmTarget(int AtmId, string TerminalId, string Region, VendorFamily Vendor, bool Active, bool InChangeFreeze, bool AgentOnline);

public enum ParamKind
{
    /// <summary>One of <see cref="ParameterSpec.Allowed"/>.</summary>
    Choice,
    Integer,
    Boolean,

    /// <summary>
    /// A file name of the form <c>RootId/relative/path</c>, checked by <see cref="PathPolicy.IsSafeTransferName"/>. Used only by the file transfer commands. The agent still resolves the root
    /// from its own site policy, so the name can never leave an approved folder.
    /// </summary>
    FileName,

    /// <summary>A SHA-256 as 64 hexadecimal characters. Used to pin the exact content approvers approved for a file push.</summary>
    Sha256,
}

public sealed record ParameterSpec(string Name, ParamKind Kind, bool Required = false, IReadOnlyList<string>? Allowed = null, int Min = 0, int Max = int.MaxValue);

/// <summary>One entry of the allow-list. A command type that has no definition cannot be requested, queued, signed or run.</summary>
public sealed record CommandDefinition(
    string Type,
    string Title,
    RiskLevel Level,
    TimeSpan Timeout,
    bool SafeToRepeat,
    IReadOnlyList<ParameterSpec> Parameters);

public sealed record CommandRequest(
    string TerminalId,
    string Type,
    IReadOnlyDictionary<string, string> Parameters,
    string Reason,
    string IdempotencyKey,
    Guid? CorrelationId = null,
    string? ChangeTicket = null);

public sealed record Approval(string Approver, DateTimeOffset AtUtc, string? Comment);

public sealed record CommandRecord
{
    public required Guid Id { get; init; }

    public required Guid CorrelationId { get; init; }

    public required string RequestedBy { get; init; }

    public required string IdempotencyKey { get; init; }

    /// <summary>Hash of the request content, so the same key with different content is refused rather than returning the wrong command.</summary>
    public required string RequestHash { get; init; }

    public required int AtmId { get; init; }

    public required string TerminalId { get; init; }

    public required string Region { get; init; }

    public required VendorFamily Vendor { get; init; }

    public required string Type { get; init; }

    public required RiskLevel Level { get; init; }

    public required IReadOnlyDictionary<string, string> Parameters { get; init; }

    public required string Reason { get; init; }

    public string? ChangeTicket { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    /// <summary>A command not delivered by this time is timed out rather than run late.</summary>
    public required DateTimeOffset ExpiresUtc { get; init; }

    public CommandState State { get; init; } = CommandState.Pending;

    public DateTimeOffset StateChangedUtc { get; init; }

    public int ApprovalsRequired { get; init; }

    public IReadOnlyList<Approval> Approvals { get; init; } = [];

    public bool EmergencyOverride { get; init; }

    public string? OverrideBy { get; init; }

    public string? OverrideReason { get; init; }

    public int DeliveryAttempts { get; init; }

    public DateTimeOffset? NextDeliveryUtc { get; init; }

    public DateTimeOffset? LeaseUntilUtc { get; init; }

    public DateTimeOffset? ExecutionStartedUtc { get; init; }

    public string? Result { get; init; }

    public string? Error { get; init; }

    /// <summary>Optimistic concurrency token; the store increments it on every accepted update.</summary>
    public int Version { get; init; }

    public bool ApprovalsSatisfied => EmergencyOverride || Approvals.Select(a => a.Approver).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= ApprovalsRequired;
}
