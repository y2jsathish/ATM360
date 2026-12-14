using System.Threading.Channels;

namespace Atm360.Xfs.Events;

/// <summary>Well-known XFS system event ids (WFS_SYSE_*).</summary>
public static class XfsSystemEventIds
{
    public const uint UndeliverableMessage = 1;
    public const uint HardwareError = 2;
    public const uint VersionError = 3;
    public const uint DeviceStatus = 4;
    public const uint ApplicationDisconnect = 5;
    public const uint SoftwareError = 6;
    public const uint UserError = 7;
    public const uint LockRequested = 8;
    public const uint FraudAttempt = 9;
}

/// <summary>An event delivered by the XFS manager (or raised by the framework itself) with its decoded payload.</summary>
public abstract record XfsEvent
{
    public required ushort ServiceHandle { get; init; }

    public required XfsServiceClass ServiceClass { get; init; }

    public required XfsEventClass EventClass { get; init; }

    public required uint EventId { get; init; }

    /// <summary>Monotonic per-process sequence number assigned by the dispatcher.</summary>
    public long Sequence { get; init; }

    public required DateTimeOffset ReceivedUtc { get; init; }

    /// <summary>Time stamp written by the service provider (local time of the ATM). Null if absent.</summary>
    public DateTime? DeviceTimestampLocal { get; init; }

    public int ResultCode { get; init; }

    /// <summary>Managed object produced by a registered decoder, or null when no decoder is registered for this event.</summary>
    public object? Payload { get; init; }
}

public sealed record XfsSystemEvent : XfsEvent;

public sealed record XfsServiceEvent : XfsEvent;

public sealed record XfsUserEvent : XfsEvent;

public sealed record XfsExecuteEvent : XfsEvent
{
    public uint RequestId { get; init; }
}

/// <summary>What a framework-raised diagnostic event is about.</summary>
public enum XfsDiagnosticKind
{
    ServiceHung = 1,
    EventsDropped = 2,
    CriticalEventOverflow = 3,
    MessagePumpFaulted = 4,
    DecoderFailed = 5,
    UnrecognisedMessage = 6,
}

/// <summary>Events raised by the framework itself (never by hardware), delivered through the same bus so monitors see them in order.</summary>
public sealed record XfsDiagnosticEvent : XfsEvent
{
    public required XfsDiagnosticKind Kind { get; init; }

    public string? Detail { get; init; }
}

/// <summary>Selects which events a subscriber receives. All properties are optional; unset means "any".</summary>
public sealed record XfsEventFilter
{
    public static XfsEventFilter Any { get; } = new();

    public XfsEventClass Classes { get; init; } = XfsEventClass.All;

    public ushort? ServiceHandle { get; init; }

    public XfsServiceClass? ServiceClass { get; init; }

    public bool IncludeDiagnostics { get; init; } = true;

    public bool Matches(XfsEvent e)
    {
        if (e is XfsDiagnosticEvent)
        {
            return IncludeDiagnostics;
        }

        return (Classes & e.EventClass) != 0
            && (ServiceHandle is null || ServiceHandle == e.ServiceHandle)
            && (ServiceClass is null || ServiceClass == e.ServiceClass);
    }
}

/// <summary>A pull-style subscription backed by a bounded channel (for slow consumers).</summary>
public interface IXfsEventReader : IDisposable
{
    ChannelReader<XfsEvent> Reader { get; }
}

/// <summary>Observable stream of XFS events (Observer pattern, Phase 1 section 5).</summary>
public interface IXfsEventSource : IObservable<XfsEvent>
{
    /// <summary>Fast, synchronous subscription. The handler runs on the dispatcher thread and must not block.</summary>
    IDisposable Subscribe(XfsEventFilter filter, Action<XfsEvent> handler);

    /// <summary>Slow-consumer subscription: events are queued in a private bounded channel (oldest dropped when full).</summary>
    IXfsEventReader OpenReader(XfsEventFilter filter, int capacity = 1024);

    XfsEventStatistics GetStatistics();
}

public sealed record XfsEventStatistics(long Received, long Delivered, long DroppedNormal, long CriticalOverflow, long DecoderFailures, int QueueDepth, DateTimeOffset? LastEventUtc = null);
