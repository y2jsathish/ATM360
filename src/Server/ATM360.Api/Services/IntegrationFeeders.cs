using System.Collections.Concurrent;
using Atm360.Alerting;
using Atm360.Alerting.Engine;
using Atm360.Integrations;
using Atm360.RemoteOperations;
using Atm360.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Atm360.Api.Services;

/// <summary>
/// The alert engine's change hook: pushes to the dashboard hub as before, then, when integrations are on, publishes a small typed event. Raised when an alert opens or reopens,
/// escalated when its severity goes up, resolved when it resolves. Occurrence-count changes and acknowledgements are not sent. A failure here never affects the alert or the hub.
/// What it remembers is in memory, so after a restart an alert that is still open and changes again is sent once more as a raise; the ticket systems tolerate that.
/// </summary>
public sealed class IntegrationAlertSink(IServiceScopeFactory scopes, IDashboardNotifier notifier, IIntegrationPublisher publisher, TimeProvider time, ILogger<IntegrationAlertSink> log) : IAlertChangeSink
{
    private readonly HubAlertSink _hub = new(scopes, notifier);
    private readonly ConcurrentDictionary<long, (byte State, byte Severity)> _last = new();

    public async Task ChangedAsync(long alertId, CancellationToken ct)
    {
        await _hub.ChangedAsync(alertId, ct);
        if (publisher is NullIntegrationPublisher)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<Atm360DbContext>();
            var a = await db.Alerts.AsNoTracking().Include(x => x.Atm).FirstOrDefaultAsync(x => x.AlertId == alertId, ct);
            if (a is null)
            {
                return;
            }

            var active = AlertStates.IsActive(a.State);
            _last.TryGetValue(alertId, out var before);
            var seen = _last.ContainsKey(alertId);
            IntegrationKind? kind = null;
            if (active && (!seen || !AlertStates.IsActive(before.State)))
            {
                kind = IntegrationKind.AlertRaised;
            }
            else if (active && a.Severity > before.Severity)
            {
                kind = IntegrationKind.AlertEscalated;
            }
            else if (!active && seen && AlertStates.IsActive(before.State))
            {
                kind = IntegrationKind.AlertResolved;
            }

            if (_last.Count > 20_000)
            {
                _last.Clear();
            }

            _last[alertId] = (a.State, a.Severity);
            if (kind is { } k)
            {
                var summary = $"{a.Title}. Occurrences: {a.OccurrenceCount}. State: {AlertStates.Name(a.State)}." + (a.ResolutionReason is { Length: > 0 } r ? " " + r : string.Empty);
                publisher.Publish(IntegrationEvent.Create(k, time.GetUtcNow(), a.Atm.TerminalId, a.Atm.Region, Sev.Name(a.Severity), a.AlertType, a.Title, summary, id: DeterministicId(a.AlertUid, k, a.State, a.Severity)));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Alert {AlertId} could not be offered to the integrations.", alertId);
        }
    }

    /// <summary>The same alert change published twice (a retry of the hook) has the same id, so the dispatcher sends it once.</summary>
    internal static Guid DeterministicId(Guid alert, IntegrationKind kind, byte state, byte severity)
    {
        Span<byte> b = stackalloc byte[16];
        alert.TryWriteBytes(b);
        b[0] ^= (byte)kind;
        b[1] ^= state;
        b[2] ^= severity;
        return new Guid(b);
    }
}

/// <summary>Publishes the security-relevant and failed outcomes of remote commands as they are written to the audit trail. The audit write is never affected by what happens here.</summary>
public sealed class IntegrationAuditSink(IAuditSink inner, IIntegrationPublisher publisher, TimeProvider time) : IAuditSink
{
    private static readonly HashSet<string> Outcomes = new(StringComparer.Ordinal) { "CommandFailed", "CommandTimedOut", "CommandRejectedByAgent", "CommandRefusedAtSigning" };
    private static readonly HashSet<string> Security = new(StringComparer.Ordinal) { "ProhibitedCommandBlocked", "EmergencyOverride", "EmergencyOverrideDenied" };

    public Task<AuditRow?> HeadAsync(CancellationToken ct) => inner.HeadAsync(ct);

    public Task<IReadOnlyList<AuditRow>> ReadAllAsync(CancellationToken ct) => inner.ReadAllAsync(ct);

    public async Task<bool> TryAppendAsync(AuditRow row, CancellationToken ct)
    {
        var ok = await inner.TryAppendAsync(row, ct);
        if (ok)
        {
            Offer(row.Entry);
        }

        return ok;
    }

    private void Offer(AuditEntry e)
    {
        try
        {
            var security = Security.Contains(e.Action);
            if (!security && !Outcomes.Contains(e.Action))
            {
                return;
            }

            publisher.Publish(IntegrationEvent.Create(security ? IntegrationKind.SecurityBlock : IntegrationKind.CommandOutcome, time.GetUtcNow(), e.TerminalId ?? "unknown", null,
                security ? "Major" : "Minor", e.Action, security ? "Remote operations security event" : "Remote command did not complete", e.Detail ?? e.Action, e.CorrelationId));
        }
        catch (Exception)
        {
            // an integration problem must never fail the audit write
        }
    }
}

public static class IntegrationFeeders
{
    /// <summary>Wraps the registered audit sink, if any. Called only when integrations are on, after the gateway was registered.</summary>
    public static void WrapAuditSink(IServiceCollection services)
    {
        var d = services.LastOrDefault(s => s.ServiceType == typeof(IAuditSink));
        if (d is null)
        {
            return;
        }

        services.Remove(d);
        services.Add(new ServiceDescriptor(typeof(IAuditSink), sp =>
        {
            var inner = d.ImplementationInstance as IAuditSink
                ?? (d.ImplementationFactory is { } f ? (IAuditSink)f(sp) : (IAuditSink)ActivatorUtilities.CreateInstance(sp, d.ImplementationType!));
            return new IntegrationAuditSink(inner, sp.GetRequiredService<IIntegrationPublisher>(), sp.GetRequiredService<TimeProvider>());
        }, ServiceLifetime.Singleton));
    }
}
