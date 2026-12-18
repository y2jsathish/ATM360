namespace Atm360.RemoteOperations;

public enum ResetVerdict : byte
{
    Done = 1,
    Refused = 2,
    NotApproved = 3,
    Failed = 4,
}

/// <summary>Device state as read by the agent. A null means it could not be established, and the check fails closed on it.</summary>
public sealed record DeviceFacts(
    bool? AtmOutOfService,
    bool? NoActiveTransaction,
    bool? NoCashActivity,
    bool? NoCardHeld,
    bool? NoMaintenanceSession,
    bool? DeviceStateKnown);

public sealed record ResetPlan(string DeviceClass, bool Simulation, string Vendor);

public sealed record ResetOutcome(ResetVerdict Verdict, string Detail);

/// <summary>Performs a reset on one vendor's stack. Real adapters stay <see cref="NotApprovedResetAdapter"/> until the vendor specialist approves the procedure and a lab test passes.</summary>
public interface IDeviceResetAdapter
{
    string Vendor { get; }

    Task<ResetOutcome> ResetAsync(string deviceClass, CancellationToken ct);
}

public sealed class SimulatedResetAdapter : IDeviceResetAdapter
{
    private readonly List<string> _calls = [];

    public string Vendor => "Simulated";

    public IReadOnlyList<string> Calls => _calls;

    public Task<ResetOutcome> ResetAsync(string deviceClass, CancellationToken ct)
    {
        _calls.Add(deviceClass);
        return Task.FromResult(new ResetOutcome(ResetVerdict.Done, $"Simulated reset of {deviceClass}; no hardware was touched."));
    }
}

public sealed class NotApprovedResetAdapter(string vendor) : IDeviceResetAdapter
{
    public string Vendor => vendor;

    public Task<ResetOutcome> ResetAsync(string deviceClass, CancellationToken ct) =>
        Task.FromResult(new ResetOutcome(ResetVerdict.NotApproved, $"{vendor} hardware reset is not approved. It needs specialist sign-off and a controlled lab test."));
}

public static class DeviceReset
{
    /// <summary>Returns the first reason a reset must not run, or null when every precondition is positively established.</summary>
    public static string? Preconditions(string deviceClass, DeviceFacts f)
    {
        if (!ProhibitionGuard.ResetDeviceClasses.Contains(deviceClass, StringComparer.Ordinal)) { return "Device class is not one of the allowed reset classes."; }
        if (f.DeviceStateKnown != true) { return "Device state is unknown."; }
        if (f.AtmOutOfService != true) { return "ATM is not confirmed out of service."; }
        if (f.NoActiveTransaction != true) { return "A transaction may be active."; }
        if (f.NoCashActivity != true) { return "Cash dispensing or acceptance may be active."; }
        if (f.NoCardHeld != true) { return "A card may be held or in handling."; }
        if (f.NoMaintenanceSession != true) { return "A maintenance session may be active."; }
        return null;
    }

    public static async Task<ResetOutcome> RunAsync(ResetPlan plan, DeviceFacts facts, IDeviceResetAdapter adapter, CancellationToken ct)
    {
        var why = Preconditions(plan.DeviceClass, facts);
        if (why is not null) { return new ResetOutcome(ResetVerdict.Refused, why); }
        if (!plan.Simulation && adapter is SimulatedResetAdapter) { return new ResetOutcome(ResetVerdict.Refused, "A simulated adapter cannot serve a real reset."); }
        if (plan.Simulation && adapter is not SimulatedResetAdapter) { return new ResetOutcome(ResetVerdict.Refused, "Simulation runs only on the simulated adapter."); }
        try { return await adapter.ResetAsync(plan.DeviceClass, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { return new ResetOutcome(ResetVerdict.Failed, "Adapter error: " + e.GetType().Name); }
    }
}
