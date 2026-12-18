using Atm360.Api.Contracts;
using Atm360.Health.Engine;
using Atm360.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Atm360.Api.Services;

/// <summary>Pushes stored health changes to the same hub groups as status changes. The score and state are exactly what the scorer stored; nothing is recalculated here.</summary>
public sealed class HubHealthSink(IServiceScopeFactory scopes, IDashboardNotifier notifier) : IHealthChangeSink
{
    public async Task PublishAsync(IReadOnlyList<HealthChange> changes, CancellationToken ct)
    {
        var ids = changes.Select(c => c.AtmId).Distinct().ToList();
        Dictionary<int, (string Terminal, string Region, byte Vendor)> atms;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Atm360DbContext>();
            atms = await db.AtmCurrentStates.AsNoTracking().Where(s => ids.Contains(s.AtmId))
                .Select(s => new { s.AtmId, s.TerminalId, s.Region, s.VendorType }).ToDictionaryAsync(s => s.AtmId, s => (s.TerminalId, s.Region, s.VendorType), ct);
        }

        foreach (var c in changes)
        {
            if (!atms.TryGetValue(c.AtmId, out var a))
            {
                continue;
            }

            var dto = new HealthChangedDto(a.Terminal, a.Region, c.Overall, RefNames.HealthState.Name((byte)c.State), c.PreviousState is { } p ? RefNames.HealthState.Name((byte)p) : null,
                c.AlgorithmVersion, new DateTimeOffset(DateTime.SpecifyKind(c.CalculatedUtc, DateTimeKind.Utc)));
            await notifier.HealthChangedAsync(a.Terminal, a.Region, a.Vendor, dto, ct);
        }
    }
}
