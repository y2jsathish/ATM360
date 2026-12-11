using Atm360.AssetManagement;
using Atm360.CertificateManagement;
using Atm360.FirmwareManagement;
using Atm360.Inventory;
using Atm360.Provisioning;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Fleet.Sql;

public static class FleetRegistration
{
    /// <summary>
    /// Registers fleet management when <c>FleetManagement:Enabled</c> is true. Otherwise only the options are registered (so the API can see it is off) and false is returned.
    /// The inventory sync job runs only when <c>FleetManagement:Inventory:Enabled</c> is also true. Invalid options stop startup with all the problems listed.
    /// </summary>
    public static bool AddAtm360Fleet(this IServiceCollection services, IConfiguration configuration, string connectionString)
    {
        var fleet = new FleetManagementOptions();
        configuration.GetSection(FleetManagementOptions.SectionName).Bind(fleet);
        var inv = new InventoryOptions();
        configuration.GetSection($"{FleetManagementOptions.SectionName}:Inventory").Bind(inv);
        var fw = new FirmwareManagementOptions();
        configuration.GetSection($"{FleetManagementOptions.SectionName}:Firmware").Bind(fw);
        var cert = new CertificateOptions();
        configuration.GetSection($"{FleetManagementOptions.SectionName}:Certificates").Bind(cert);
        var prov = new ProvisioningOptions();
        configuration.GetSection($"{FleetManagementOptions.SectionName}:Provisioning").Bind(prov);
        services.AddSingleton(fleet);
        services.AddSingleton(prov);
        services.AddSingleton(cert);
        services.AddSingleton(inv);
        services.AddSingleton(fw);
        if (!fleet.Enabled)
        {
            return false;
        }

        var errors = fleet.Assets.Validate().Concat(inv.Validate()).Concat(cert.Enabled ? cert.Validate() : []).ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Fleet management configuration is invalid: " + string.Join(" ", errors));
        }

        services.AddSingleton<IAssetStore>(new SqlAssetStore(connectionString));
        services.AddSingleton<ILocationStore>(new SqlLocationStore(connectionString));
        services.AddSingleton<IInventoryStore>(new SqlInventoryStore(connectionString));
        services.AddSingleton<AssetService>();
        services.AddSingleton<InventoryService>();
        if (fw.Enabled)
        {
            services.AddSingleton<IFirmwareStore>(new SqlFirmwareStore(connectionString));
            services.AddSingleton<IBaselineStore>(new SqlBaselineStore(connectionString));
            services.AddSingleton<FirmwareCatalogue>();
            services.AddSingleton<BaselineService>();
        }

        if (cert.Enabled)
        {
            services.AddSingleton<ICertificateStore>(new SqlCertificateStore(connectionString));
            services.AddSingleton<CertificateService>();
        }

        if (prov.Enabled)
        {
            services.AddSingleton<ICaseStore>(new SqlCaseStore(connectionString));
            services.AddSingleton<CaseService>();
            services.AddSingleton<IChangeStore>(new SqlChangeStore(connectionString));
            services.AddSingleton<IReleaseStore>(new SqlReleaseStore(connectionString));
            services.AddSingleton<IReleaseItemVerifier>(sp => new CatalogueItemVerifier(sp.GetService<FirmwareCatalogue>(), sp.GetService<BaselineService>()));
            services.AddSingleton<ChangeService>();
            services.AddSingleton<ReleaseService>();
        }

        if (inv.Enabled)
        {
            services.AddSingleton<IInventorySource>(sp => new SqlInventorySource(connectionString, sp.GetRequiredService<TimeProvider>()));
            services.AddHostedService<InventorySyncJob>();
        }

        return true;
    }
}

/// <summary>Reads the platform's own device and host data in bounded batches and updates the inventory. Never contacts a terminal.</summary>
public sealed class InventorySyncJob(InventoryService service, IInventorySource source, InventoryOptions options, ILogger<InventorySyncJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Interval);
        do
        {
            try
            {
                long last = 0;
                var total = 0;
                while (!stoppingToken.IsCancellationRequested)
                {
                    var (next, applied) = await service.SyncBatchAsync(source, last, options.BatchSize, stoppingToken);
                    total += applied;
                    if (next <= last)
                    {
                        break;
                    }

                    last = next;
                }

                log.LogInformation("Inventory sync applied {Count} reports.", total);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Inventory sync failed; it will try again at the next interval.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
