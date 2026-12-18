using Atm360.RemoteOperations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Atm360.RemoteOperations.Agent;

/// <summary>
/// Section <c>RemoteOperations:Agent:DeviceReset</c>. There is no real mode: the handler always runs the simulated adapter and says so. The facts below stand in for
/// device state in a lab simulation; anything left unset is "unknown", and unknown fails closed, so by default every simulated reset is refused.
/// </summary>
public sealed class DeviceResetAgentOptions
{
    public const string SectionName = "RemoteOperations:Agent:DeviceReset";

    public bool Enabled { get; set; }

    public bool? AtmOutOfService { get; set; }

    public bool? NoActiveTransaction { get; set; }

    public bool? NoCashActivity { get; set; }

    public bool? NoCardHeld { get; set; }

    public bool? NoMaintenanceSession { get; set; }

    public bool? DeviceStateKnown { get; set; }

    public DeviceFacts ToFacts() => new(AtmOutOfService, NoActiveTransaction, NoCashActivity, NoCardHeld, NoMaintenanceSession, DeviceStateKnown);
}

/// <summary>
/// <c>device.reset</c>, simulation only. Checks every precondition (fail closed on unknown), then calls the simulated adapter. A successful result always starts with "SIMULATION" so
/// nobody reads it as a real reset. No hardware, XFS service or device driver is referenced from here.
/// </summary>
public sealed class DeviceResetHandler(DeviceFacts facts, IDeviceResetAdapter? adapter = null) : ICommandHandler
{
    private readonly IDeviceResetAdapter _adapter = adapter ?? new SimulatedResetAdapter();

    public string CommandType => ProhibitionGuard.DeviceResetType;

    public async Task<HandlerResult> HandleAsync(HandlerContext context, CancellationToken ct)
    {
        var deviceClass = context.Parameters.GetValueOrDefault(ProhibitionGuard.DeviceClassParameter) ?? string.Empty;
        var outcome = await DeviceReset.RunAsync(new ResetPlan(deviceClass, Simulation: true, _adapter.Vendor), facts, _adapter, ct);
        return outcome.Verdict == ResetVerdict.Done
            ? new HandlerResult(true, "SIMULATION: " + outcome.Detail)
            : new HandlerResult(false, null, $"SIMULATION refused ({outcome.Verdict}): {outcome.Detail}");
    }
}

public static class DeviceResetRegistration
{
    internal static bool Add(IServiceCollection services, IConfiguration configuration)
    {
        var o = new DeviceResetAgentOptions();
        configuration.GetSection(DeviceResetAgentOptions.SectionName).Bind(o);
        if (!o.Enabled) { return false; }
        services.AddSingleton<ICommandHandler>(new DeviceResetHandler(o.ToFacts()));
        return true;
    }
}
