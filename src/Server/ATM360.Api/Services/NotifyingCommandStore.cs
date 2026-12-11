using Atm360.Api.Endpoints;
using Atm360.RemoteOperations;

namespace Atm360.Api.Services;

/// <summary>
/// Wraps the command store so a created or changed command is pushed to the dashboard hub (Phase 17J). Delivery is best effort and runs after the store has accepted the change: a push
/// problem never fails or delays a command, and a client that misses a push catches up on its next refresh or reconnect.
/// </summary>
public sealed class NotifyingCommandStore(ICommandStore inner, IDashboardNotifier notifier, ILogger<NotifyingCommandStore> log) : ICommandStore
{
    public Task<CommandRecord?> GetAsync(Guid id, CancellationToken ct) => inner.GetAsync(id, ct);

    public Task<CommandRecord?> FindByIdempotencyAsync(string requestedBy, string idempotencyKey, CancellationToken ct) => inner.FindByIdempotencyAsync(requestedBy, idempotencyKey, ct);

    public async Task<bool> TryAddAsync(CommandRecord record, CancellationToken ct)
    {
        var ok = await inner.TryAddAsync(record, ct);
        if (ok)
        {
            await PushAsync(record, ct);
        }

        return ok;
    }

    public async Task<bool> TryUpdateAsync(CommandRecord updated, int expectedVersion, CancellationToken ct)
    {
        var ok = await inner.TryUpdateAsync(updated, expectedVersion, ct);
        if (ok)
        {
            await PushAsync(updated, ct);
        }

        return ok;
    }

    public Task<IReadOnlyList<CommandRecord>> ListOpenForTerminalAsync(string terminalId, CancellationToken ct) => inner.ListOpenForTerminalAsync(terminalId, ct);

    public Task<IReadOnlyList<CommandRecord>> ListOpenAsync(CancellationToken ct) => inner.ListOpenAsync(ct);

    public Task<int> CountOpenForAtmAsync(int atmId, CancellationToken ct) => inner.CountOpenForAtmAsync(atmId, ct);

    public Task<IReadOnlyList<CommandRecord>> ListAsync(string? terminalId, CommandState? state, int take, CancellationToken ct) => inner.ListAsync(terminalId, state, take, ct);

    private async Task PushAsync(CommandRecord r, CancellationToken ct)
    {
        try
        {
            await notifier.CommandChangedAsync(r.TerminalId, r.Region, (byte)r.Vendor, OperationsEndpoints.ToDto(r), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "A command change could not be pushed to the dashboard.");
        }
    }

    /// <summary>Wraps the registered command store, if any. Called when the operations gateway is on.</summary>
    public static void Wrap(IServiceCollection services)
    {
        var d = services.LastOrDefault(s => s.ServiceType == typeof(ICommandStore));
        if (d is null)
        {
            return;
        }

        services.Remove(d);
        services.Add(new ServiceDescriptor(typeof(ICommandStore), sp =>
        {
            var inner = d.ImplementationInstance as ICommandStore
                ?? (d.ImplementationFactory is { } f ? (ICommandStore)f(sp) : (ICommandStore)ActivatorUtilities.CreateInstance(sp, d.ImplementationType!));
            return new NotifyingCommandStore(inner, sp.GetRequiredService<IDashboardNotifier>(), sp.GetRequiredService<ILogger<NotifyingCommandStore>>());
        }, ServiceLifetime.Singleton));
    }
}
