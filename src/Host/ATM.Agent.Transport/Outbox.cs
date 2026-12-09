using Atm360.EventProcessing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Agent.Transport;

/// <summary>
/// Drains the journal to the server. The journal is the outbox: nothing is copied, the sender only remembers how far the server has acknowledged.
/// An event leaves the agent's care only after the server has answered 200 for the batch that held it, so a crash, a dropped connection or a lost
/// answer all lead to the same thing: the batch is sent again and the server, whose key is the event's own time and sequence, absorbs the repeats.
/// </summary>
public sealed class OutboxService : BackgroundService
{
    private readonly IEventJournal _journal;
    private readonly ICheckpointStore _checkpoint;
    private readonly Func<IIngestClient?> _client;
    private readonly TransportOptions _o;
    private readonly TransportStatus _status;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly Backoff _backoff;
    private int _batch;

    public OutboxService(IEventJournal journal, ICheckpointStore checkpoint, Func<IIngestClient?> client, IOptions<TransportOptions> options, TransportStatus status, TimeProvider time, ILogger<OutboxService> log, Func<double>? random = null)
    {
        _journal = journal;
        _checkpoint = checkpoint;
        _client = client;
        _o = options.Value;
        _status = status;
        _time = time;
        _log = log;
        _backoff = new Backoff(_o.BackoffInitial, _o.BackoffMax, random);
        _batch = _o.BatchSize;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var acked = _checkpoint.Load();
        if (_journal.LastSequence < acked)
        {
            // An in-memory journal starts again at 1 after a restart. Resuming at the old number would silently skip every new event.
            _log.LogWarning("The journal's last sequence {Last} is below the checkpoint {Checkpoint}; the journal was reset. Sending from the start.", _journal.LastSequence, acked);
            acked = 0;
            _checkpoint.Save(0);
        }

        Publish(acked, TransportState.Idle);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                acked = await StepAsync(acked, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A defect here must not stop reporting for good; log it and carry on after a pause.
                _log.LogError(ex, "The event sender hit an unexpected error.");
                _status.Update(s => s with { LastError = ex.GetBaseException().Message, ConsecutiveFailures = s.ConsecutiveFailures + 1 });
                await Delay(_backoff.Next(), ct);
            }
        }
    }

    internal async Task<long> StepAsync(long acked, CancellationToken ct)
    {
        var client = _client();
        if (client is null)
        {
            Publish(acked, TransportState.CertificateProblem);
            await Delay(_o.RefusedRetryInterval, ct);   // the certificate may be installed later; the factory tries again each call
            return acked;
        }

        var page = _journal.Read(acked, _batch);
        if (page.HasGap)
        {
            var lost = page.FirstAvailableSequence - 1 - acked;
            if (lost > 0)
            {
                _log.LogWarning("{Lost} events were removed from the journal by retention before they could be sent.", lost);
                _status.Update(s => s with { Lost = s.Lost + lost });
            }

            acked = Math.Max(acked, page.FirstAvailableSequence - 1);
            Save(acked);
        }

        if (page.Events.Count == 0)
        {
            Publish(acked, TransportState.Idle);
            await Delay(_o.PollInterval, ct);
            return acked;
        }

        Publish(acked, TransportState.Sending);
        var dtos = page.Events.Select(EventMapper.ToDto).ToList();
        var r = await client.SendEventsAsync(_o.TerminalId.Trim(), dtos, ct);
        var last = page.Events[^1].Sequence;
        switch (r.Outcome)
        {
            case SendOutcome.Ok:
                acked = last;
                Save(acked);
                _backoff.Reset();
                _batch = Math.Min(_o.BatchSize, _batch * 2);
                _status.Update(s => s with
                {
                    LastSuccessUtc = _time.GetUtcNow(),
                    ConsecutiveFailures = 0,
                    LastError = null,
                    Sent = s.Sent + r.Result!.Accepted,
                    Duplicates = s.Duplicates + r.Result.Duplicates,
                    Quarantined = s.Quarantined + r.Result.Quarantined,
                });
                Publish(acked, TransportState.Idle);
                if (page.Events.Count < _batch)
                {
                    await Delay(_o.PollInterval, ct);   // caught up; otherwise loop straight away
                }

                return acked;

            case SendOutcome.Rejected when page.Events.Count > 1:
                _batch = Math.Max(1, page.Events.Count / 2);   // find the offending event by halving
                _log.LogWarning("The server rejected a batch of {Count} ({Message}); trying {Next}.", page.Events.Count, r.Message, _batch);
                return acked;

            case SendOutcome.Rejected:
                _log.LogError("The server rejected event {Sequence} ({Message}). It is skipped and stays in the journal.", last, r.Message);
                acked = last;
                Save(acked);
                _status.Update(s => s with { Rejected = s.Rejected + 1, LastError = r.Message });
                return acked;

            case SendOutcome.Refused:
                Fail(r.Message, TransportState.Refused, acked);
                _log.LogError("The server refused this agent ({Message}). Check the certificate, the terminal id and that the ATM is registered. Retrying in {Wait}.", r.Message, _o.RefusedRetryInterval);
                await Delay(_o.RefusedRetryInterval, ct);
                return acked;

            default:
                Fail(r.Message, TransportState.Backoff, acked);
                var wait = r.RetryAfter is { } ra && ra > TimeSpan.Zero ? ra : _backoff.Next();
                _log.LogWarning("Sending failed ({Message}); retrying in {Wait:0.#} s.", r.Message, wait.TotalSeconds);
                await Delay(wait, ct);
                return acked;
        }
    }

    private void Save(long sequence)
    {
        try
        {
            _checkpoint.Save(sequence);
        }
        catch (IOException ex)
        {
            // Not fatal: after a restart some events are sent again and the server absorbs them.
            _log.LogWarning(ex, "Could not save the transport checkpoint.");
        }
    }

    private void Fail(string? message, TransportState state, long acked) =>
        _status.Update(s => s with
        {
            State = state,
            LastError = message,
            ConsecutiveFailures = s.ConsecutiveFailures + 1,
            AcknowledgedSequence = acked,
            Backlog = Math.Max(0, _journal.LastSequence - acked),
        });

    private void Publish(long acked, TransportState state) =>
        _status.Update(s => s with { State = state, AcknowledgedSequence = acked, Backlog = Math.Max(0, _journal.LastSequence - acked) });

    private async Task Delay(TimeSpan span, CancellationToken ct) => await Task.Delay(span, _time, ct);
}
