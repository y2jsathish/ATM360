using Atm360.Alerting.Engine;
using Atm360.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Atm360.Api.Services;

/// <summary>Pushes alerts changed by the alert engine to the dashboard hub, exactly as an operator's change is pushed.</summary>
public sealed class HubAlertSink(IServiceScopeFactory scopes, IDashboardNotifier notifier) : IAlertChangeSink
{
    public async Task ChangedAsync(long alertId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Atm360DbContext>();
        var alert = await db.Alerts.AsNoTracking().Include(a => a.Atm).ThenInclude(a => a.Vendor).Include(a => a.Device).FirstOrDefaultAsync(a => a.AlertId == alertId, ct);
        if (alert is not null)
        {
            await notifier.AlertChangedAsync(alert.Atm.TerminalId, alert.Atm.Region, alert.Atm.Vendor.VendorType, AlertMapper.ToDto(alert), ct);
        }
    }
}
