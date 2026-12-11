namespace Atm360.RemoteOperations;

public sealed record ValidationResult(bool IsValid, IReadOnlyList<string> Errors, CommandDefinition? Definition = null, GuardResult? Prohibited = null)
{
    public bool IsProhibited => Prohibited is { Blocked: true };

    public static ValidationResult Fail(params string[] errors) => new(false, errors);
}

public sealed record AuthorizationDecision(bool Allowed, string? Reason = null)
{
    public static AuthorizationDecision Yes { get; } = new(true);

    public static AuthorizationDecision No(string reason) => new(false, reason);
}

public sealed record AuditEntry(string Action, string Actor, string ActorType, Guid CorrelationId, Guid? CommandId = null, string? TerminalId = null, string? Detail = null, string? SourceIp = null);

/// <summary>Checks that a request is a well-formed instance of an allow-listed command for a real, active ATM. It does not decide who may send it.</summary>
public interface ICommandValidator
{
    ValidationResult Validate(CommandRequest request, AtmTarget? target);
}

/// <summary>Decides whether this operator may send this command to this ATM: role (RBAC) and attributes (ABAC).</summary>
public interface ICommandAuthorizer
{
    AuthorizationDecision Authorize(OperatorIdentity who, CommandDefinition definition, AtmTarget target);
}

/// <summary>Appends to the tamper-evident audit trail. Implementations must not drop an entry silently: a failure to audit fails the operation.</summary>
public interface ICommandAuditService
{
    Task AppendAsync(AuditEntry entry, CancellationToken ct);
}

public interface IDeviceDirectory
{
    Task<AtmTarget?> FindByTerminalAsync(string terminalId, CancellationToken ct);
}

/// <summary>Persistence for commands. The in-memory store is for tests and development; production uses the ops.Command tables.</summary>
public interface ICommandStore
{
    Task<CommandRecord?> GetAsync(Guid id, CancellationToken ct);

    Task<CommandRecord?> FindByIdempotencyAsync(string requestedBy, string idempotencyKey, CancellationToken ct);

    /// <summary>Adds a command. Returns false when the (requester, key) pair already exists, so two racing requests cannot both create one.</summary>
    Task<bool> TryAddAsync(CommandRecord record, CancellationToken ct);

    /// <summary>Replaces a command only if its stored version is <paramref name="expectedVersion"/>; the store sets the new version to expected + 1.</summary>
    Task<bool> TryUpdateAsync(CommandRecord updated, int expectedVersion, CancellationToken ct);

    Task<IReadOnlyList<CommandRecord>> ListOpenForTerminalAsync(string terminalId, CancellationToken ct);

    Task<IReadOnlyList<CommandRecord>> ListOpenAsync(CancellationToken ct);

    Task<int> CountOpenForAtmAsync(int atmId, CancellationToken ct);

    /// <summary>Newest first. Used by the operator screens; the caller filters by the viewer's scope.</summary>
    Task<IReadOnlyList<CommandRecord>> ListAsync(string? terminalId, CommandState? state, int take, CancellationToken ct);
}

public sealed record DispatchResult(DispatchOutcome Outcome, CommandRecord? Command = null, string? Message = null)
{
    public bool Ok => Outcome is DispatchOutcome.Created or DispatchOutcome.Duplicate or DispatchOutcome.Updated;
}

public enum DispatchOutcome
{
    Created,
    Duplicate,
    Updated,
    Disabled,
    Invalid,
    Prohibited,
    NotFound,
    Forbidden,
    Conflict,
    Limited,
}

/// <summary>The operator-facing side: submit, approve, cancel. The agent-facing side (lease, report) is on <see cref="AgentGateway"/>.</summary>
public interface ICommandDispatcher
{
    Task<DispatchResult> SubmitAsync(CommandRequest request, OperatorIdentity who, CancellationToken ct);

    Task<DispatchResult> ApproveAsync(Guid commandId, OperatorIdentity approver, string? comment, CancellationToken ct);

    Task<DispatchResult> EmergencyOverrideAsync(Guid commandId, OperatorIdentity admin, string reason, CancellationToken ct);

    Task<DispatchResult> CancelAsync(Guid commandId, OperatorIdentity who, string? reason, CancellationToken ct);
}

public sealed record HandlerContext(Guid CommandId, Guid CorrelationId, string TerminalId, IReadOnlyDictionary<string, string> Parameters);

public sealed record HandlerResult(bool Success, string? Summary = null, string? Error = null);

/// <summary>Runs one allow-listed command on the ATM. The agent's registry accepts a handler only if its type is in the catalogue and clear of the prohibition guard.</summary>
public interface ICommandHandler
{
    string CommandType { get; }

    Task<HandlerResult> HandleAsync(HandlerContext context, CancellationToken ct);
}
