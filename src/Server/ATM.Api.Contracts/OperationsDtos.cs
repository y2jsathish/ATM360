namespace Atm360.Api.Contracts;

/// <summary>Phase 17 operations screens: what the dashboard sends and receives. Moved here from the API project so the dashboard shares the same types.</summary>
public sealed record SubmitCommandRequest(string TerminalId, string Type, Dictionary<string, string>? Parameters, string Reason, string IdempotencyKey, string? ChangeTicket = null);

public sealed record ApproveRequest(string? Comment);

public sealed record CancelRequest(string? Reason);

public sealed record ApprovalDto(string Approver, DateTimeOffset AtUtc, string? Comment);

public sealed record CommandDto(
    Guid Id, Guid CorrelationId, string TerminalId, string Type, string Level, string State, IReadOnlyDictionary<string, string> Parameters, string Reason, string? ChangeTicket,
    string RequestedBy, DateTimeOffset CreatedUtc, DateTimeOffset ExpiresUtc, DateTimeOffset StateChangedUtc, int ApprovalsRequired, IReadOnlyList<ApprovalDto> Approvals,
    bool EmergencyOverride, int DeliveryAttempts, string? Result, string? Error);

public sealed record CommandTypeDto(string Type, string Title, string Level, int ApprovalsRequired, bool Enabled, IReadOnlyList<string> Parameters, string? RiskClass = null);

public sealed record EjSourceDto(string TerminalId, string RootId, string SourceFileName, long Batches, long LastSequence, long Bytes, long GapBatches, DateTimeOffset LastReceivedUtc);

public sealed record TransferDto(Guid TransferId, Guid CommandId, string TerminalId, string Direction, string RootId, string RelativeName, long SizeBytes, long ConfirmedOffset, string? Sha256, string State, int Attempts, DateTimeOffset StartedUtc, DateTimeOffset UpdatedUtc, DateTimeOffset? CompletedUtc, string? Error);

/// <summary>A file in the push library: what <c>file.push</c> may send. The hash is what the approver signs off on.</summary>
public sealed record LibraryFileDto(string Name, long SizeBytes, string Sha256, DateTimeOffset ModifiedUtc);

/// <summary>Request for journal content. The reason is recorded in the access audit. A range is by batch sequence, at most 5000 batches.</summary>
public sealed record EjDownloadRequest(string TerminalId, string RootId, string SourceFileName, long FromSequence, long ToSequence, string Reason);

/// <summary>Result of checking the EJ access audit chain. Rows is how many were checked; BadSeq is the first sequence that failed.</summary>
public sealed record EjAccessVerifyDto(bool Ok, int Rows, long? BadSeq, string? Problem);
