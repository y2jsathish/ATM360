namespace Atm360.Agent.Transport;

public enum TransportState
{
    Starting,
    Idle,
    Sending,
    Backoff,
    Refused,
    CertificateProblem,
}

/// <summary>A point-in-time copy, safe to read from health checks and the status file.</summary>
public sealed record TransportSnapshot(
    TransportState State,
    long AcknowledgedSequence,
    long Backlog,
    DateTimeOffset? LastSuccessUtc,
    int ConsecutiveFailures,
    string? LastError,
    long Sent,
    long Duplicates,
    long Quarantined,
    long Rejected,
    long Lost,
    DateTimeOffset? CertificateExpiresUtc,
    int? ClockOffsetMs);

public interface ITransportStatus
{
    TransportSnapshot Snapshot();
}

public sealed class TransportStatus : ITransportStatus
{
    private readonly object _gate = new();
    private TransportSnapshot _s = new(TransportState.Starting, 0, 0, null, 0, null, 0, 0, 0, 0, 0, null, null);

    public TransportSnapshot Snapshot()
    {
        lock (_gate)
        {
            return _s;
        }
    }

    public void Update(Func<TransportSnapshot, TransportSnapshot> change)
    {
        lock (_gate)
        {
            _s = change(_s);
        }
    }
}
