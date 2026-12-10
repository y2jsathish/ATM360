using System.Collections.Concurrent;

namespace Atm360.XfsExplorer.Core;

/// <summary>Every XFS manager operation the Explorer's native seam can be asked to perform.</summary>
public enum XfsOperation
{
    StartUp,
    CleanUp,
    CreateAppHandle,
    DestroyAppHandle,
    Open,
    Close,
    Register,
    Deregister,
    GetInfo,
    AsyncGetInfo,
    FreeResult,
    CancelAsyncRequest,
    CancelBlockingCall,
    Execute,
    AsyncExecute,
}

/// <summary>Thrown when something tries to perform an operation the read-only policy forbids.</summary>
public sealed class ReadOnlyViolationException : InvalidOperationException
{
    public ReadOnlyViolationException(XfsOperation operation, string message)
        : base(message)
    {
        Operation = operation;
    }

    public XfsOperation Operation { get; }
}

/// <summary>
/// The Explorer is READ-ONLY. Allowed: WFSGetInfo, WFSRegister, discovery, status monitoring, diagnostics, reporting.
/// Prohibited: any WFSExecute/WFSAsyncExecute (cash dispense or retract, card capture or eject, PIN operations,
/// customer transactions, any financial operation). This is an allow-list: a new operation is denied until added here.
/// </summary>
public static class ReadOnlyPolicy
{
    private static readonly HashSet<XfsOperation> Allowed =
    [
        XfsOperation.StartUp, XfsOperation.CleanUp, XfsOperation.CreateAppHandle, XfsOperation.DestroyAppHandle,
        XfsOperation.Open, XfsOperation.Close, XfsOperation.Register, XfsOperation.Deregister,
        XfsOperation.GetInfo, XfsOperation.AsyncGetInfo, XfsOperation.FreeResult,
        XfsOperation.CancelAsyncRequest, XfsOperation.CancelBlockingCall,
    ];

    public static bool IsAllowed(XfsOperation operation) => Allowed.Contains(operation);

    public static IReadOnlyCollection<XfsOperation> AllowedOperations => Allowed;

    public static IReadOnlyList<string> ProhibitedCapabilities { get; } =
    [
        "Cash dispense", "Cash retract", "Card capture", "Card eject", "PIN operations", "Customer transactions", "Any financial operation",
    ];
}

/// <summary>One decision of the read-only guard, kept for the audit trail and the certification report.</summary>
public sealed record SafetyAuditEntry(DateTimeOffset Timestamp, XfsOperation Operation, bool Allowed, string Detail);

/// <summary>Thread-safe record of every guarded call (allowed and denied).</summary>
public sealed class SafetyAuditLog(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentQueue<SafetyAuditEntry> _entries = new();
    private long _allowed;
    private long _denied;

    public const int MaxEntries = 5000;

    public long AllowedCount => Interlocked.Read(ref _allowed);

    public long DeniedCount => Interlocked.Read(ref _denied);

    public void Record(XfsOperation operation, bool allowed, string detail)
    {
        _ = allowed ? Interlocked.Increment(ref _allowed) : Interlocked.Increment(ref _denied);
        _entries.Enqueue(new SafetyAuditEntry(_time.GetUtcNow(), operation, allowed, detail));
        while (_entries.Count > MaxEntries && _entries.TryDequeue(out _))
        {
        }
    }

    public IReadOnlyList<SafetyAuditEntry> Snapshot() => [.. _entries];

    public IReadOnlyList<SafetyAuditEntry> Denied() => [.. _entries.Where(e => !e.Allowed)];
}
