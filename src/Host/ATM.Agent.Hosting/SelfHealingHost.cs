using System.Diagnostics;
using System.Net.NetworkInformation;
using Atm360.Agent.Transport;
using Atm360.Api.Contracts;
using Atm360.EventProcessing;
using Atm360.Monitoring;
using Atm360.SelfHealing;
using Atm360.ServiceManagement;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Atm360.Agent;

/// <summary>
/// Restarts this agent by exiting with a non-zero code after a short delay, so the command that asked for it can report "scheduled" first. Windows then has to start the service again:
/// the service must have a recovery action "restart the service" and "enable actions for stops with errors" set. That setting is documented and checked by the production checklist, and has not been exercised on a real ATM.
/// </summary>
public sealed class HostSelfRestarter(IHostApplicationLifetime lifetime, ILogger<HostSelfRestarter> log) : ISelfRestarter
{
    private int _scheduled;

    public bool IsAvailable => true;

    public void ScheduleRestart(TimeSpan delay)
    {
        if (Interlocked.Exchange(ref _scheduled, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(delay).ConfigureAwait(false);
            log.LogWarning("Stopping the agent with a failure exit code at the request of an approved operations command; the service control manager must restart it.");
            Environment.ExitCode = 1;
            lifetime.StopApplication();
        });
    }
}

/// <summary>Reads only what the agent can see cheaply. A value that cannot be read is null, which the engine never treats as a problem. CPU is left to the host monitor's own CpuHigh condition and is null here.</summary>
public sealed class AgentHealingSignals(IServiceProvider services) : IHealingSignals
{
    public double? OwnMemoryMegabytes()
    {
        using var p = Process.GetCurrentProcess();
        return p.WorkingSet64 / (1024.0 * 1024.0);
    }

    public double? CpuPercent() => null;

    public double? SystemDriveFreePercent()
    {
        try
        {
            var root = Path.GetPathRoot(Environment.SystemDirectory);
            if (string.IsNullOrEmpty(root))
            {
                return null;
            }

            var d = new DriveInfo(root);
            return d.TotalSize <= 0 ? null : d.AvailableFreeSpace * 100.0 / d.TotalSize;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public bool? ServerReachable()
    {
        if (services.GetService(typeof(ITransportStatus)) is not ITransportStatus status)
        {
            return null;
        }

        var s = status.Snapshot();
        return s.State switch
        {
            TransportState.Idle or TransportState.Sending => true,
            TransportState.Backoff when s.ConsecutiveFailures >= 3 => false,
            _ => null,
        };
    }

    public bool? NetworkAdapterUp()
    {
        try
        {
            var real = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)).ToList();
            return real.Count == 0 ? null : real.Any(n => n.OperationalStatus == OperationalStatus.Up);
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }
}

/// <summary>
/// Puts healing activity in the event journal, so it reaches the server through the same authenticated, buffered path as every other event. Escalations and recoveries use the
/// SelfHealingEscalated condition (alert rule in db/19); every step is also recorded as an informational SelfHealingAction condition for the analytics.
/// </summary>
public sealed class JournalHealingReporter(string atmId, AtmEventFactory factory, IEventSubmitter submitter, ILogger<JournalHealingReporter> log) : IHealingReporter
{
    public void Report(HealingEvent e)
    {
        log.LogInformation("Self-healing {Scenario} {Kind}: {Detail}", e.Scenario, e.Kind, e.Detail);
        var text = Truncate($"{e.Scenario} {e.Kind}: {e.Detail}", 400);
        switch (e.Kind)
        {
            case HealingEventKind.Escalated:
                Submit(EventTypes.ConditionRaised, SeverityLevel.Major, "SelfHealingEscalated", text, e.AtUtc);
                break;
            case HealingEventKind.Recovered:
                Submit(EventTypes.ConditionCleared, SeverityLevel.Info, "SelfHealingEscalated", text, e.AtUtc);
                Submit(EventTypes.ConditionRaised, SeverityLevel.Info, "SelfHealingAction", text, e.AtUtc);
                break;
            default:
                Submit(EventTypes.ConditionRaised, SeverityLevel.Info, "SelfHealingAction", text, e.AtUtc);
                break;
        }
    }

    private void Submit(string type, SeverityLevel severity, string condition, string detail, DateTimeOffset at) =>
        submitter.Submit(factory.Create(atmId, EventClass.Agent, type, severity, at, attributes: [new("condition", condition), new("detail", detail)]));

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>Writes Vynamic View conditions to the event journal as ConditionRaised and ConditionCleared, which the server's alert rules (db/20) pick up.</summary>
public sealed class JournalVynamicViewReporter(string atmId, AtmEventFactory factory, IEventSubmitter submitter, TimeProvider time) : Atm360.AppManagement.IVynamicViewReporter
{
    public void Raised(string condition, string detail) => Submit(EventTypes.ConditionRaised, condition == Atm360.AppManagement.VynamicViewConditions.Down ? SeverityLevel.Major : SeverityLevel.Minor, condition, detail);

    public void Cleared(string condition, string detail) => Submit(EventTypes.ConditionCleared, SeverityLevel.Info, condition, detail);

    private void Submit(string type, SeverityLevel severity, string condition, string detail) =>
        submitter.Submit(factory.Create(atmId, EventClass.Agent, type, severity, time.GetUtcNow(), attributes: [new("condition", condition), new("detail", detail.Length > 400 ? detail[..400] : detail)]));
}
