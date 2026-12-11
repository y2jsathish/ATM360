using Atm360.AssetManagement;
using Atm360.CapacityPlanning;
using Atm360.CertificateManagement;
using Atm360.FleetReporting;
using Atm360.Compliance;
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
        var comp = new ComplianceOptions();
        configuration.GetSection($"{FleetManagementOptions.SectionName}:Compliance").Bind(comp);
        var cap = new CapacityOptions();
        configuration.GetSection($"{FleetManagementOptions.SectionName}:Capacity").Bind(cap);
        services.AddSingleton(fleet);
        services.AddSingleton(comp);
        services.AddSingleton(cap);
        var rep = new ReportingOptions();
        configuration.GetSection($"{FleetManagementOptions.SectionName}:Reporting").Bind(rep);
        services.AddSingleton(rep);
        services.AddSingleton(prov);
        services.AddSingleton(cert);
        services.AddSingleton(inv);
        services.AddSingleton(fw);
        if (!fleet.Enabled)
        {
            return false;
        }

        var errors = fleet.Assets.Validate().Concat(inv.Validate()).Concat(cert.Enabled ? cert.Validate() : []).Concat(comp.Enabled ? comp.Validate() : []).Concat(cap.Enabled ? cap.Validate() : []).Concat(rep.Enabled ? rep.Validate() : []).ToList();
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

        if (comp.Enabled || cap.Enabled)
        {
            services.AddSingleton<IVendorStore>(new SqlVendorStore(connectionString));   // model support dates feed compliance and refresh forecasts
        }

        if (cap.Enabled)
        {
            services.AddSingleton<IFleetStatusSource>(new SqlFleetStatusSource(connectionString));
            services.AddSingleton<ICapacityStore>(new SqlCapacityStore(connectionString));
            services.AddSingleton<FleetHealthService>();
            services.AddSingleton<CapacityService>();
            if (cap.SnapshotInterval > TimeSpan.Zero)
            {
                services.AddHostedService<HealthSnapshotJob>();
            }
        }

        if (rep.Enabled)
        {
            // Reports exist only for the modules that are switched on.
            services.AddSingleton<IReportStore>(new SqlReportStore(connectionString));
            services.AddSingleton<IReportProvider>(sp => new AssetRegisterReport(sp.GetRequiredService<AssetService>(), sp.GetRequiredService<TimeProvider>()));
            if (cap.Enabled)
            {
                services.AddSingleton<IReportProvider>(sp => new FleetHealthReportProvider(sp.GetRequiredService<FleetHealthService>(), sp.GetRequiredService<TimeProvider>()));
                services.AddSingleton<IReportProvider>(sp => new RefreshForecastReportProvider(sp.GetRequiredService<CapacityService>(), sp.GetRequiredService<TimeProvider>()));
            }

            if (comp.Enabled)
            {
                services.AddSingleton<IReportProvider>(sp => new ComplianceReportProvider(sp.GetRequiredService<ComplianceService>(), sp.GetRequiredService<TimeProvider>()));
                services.AddSingleton<IReportProvider>(sp => new VendorSupportReportProvider(sp.GetRequiredService<AssetService>(), sp.GetRequiredService<VendorService>(), sp.GetRequiredService<TimeProvider>()));
            }

            services.AddSingleton<ReportService>();
            if (rep.SchedulerInterval > TimeSpan.Zero)
            {
                services.AddHostedService<ReportSchedulerJob>();
            }
        }

        if (comp.Enabled)
        {
            services.AddSingleton<IComplianceStore>(new SqlComplianceStore(connectionString));
            services.AddSingleton<IComplianceSource>(sp => new FleetComplianceSource(sp.GetRequiredService<AssetService>(), sp.GetRequiredService<InventoryService>(), sp.GetService<FirmwareCatalogue>(),
                sp.GetService<BaselineService>(), sp.GetService<CertificateService>(), sp.GetRequiredService<IVendorStore>(), sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton<ComplianceService>();
            services.AddSingleton<VendorService>();
            if (comp.SnapshotInterval > TimeSpan.Zero)
            {
                services.AddHostedService<ComplianceSnapshotJob>();
            }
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

/// <summary>Saves a compliance snapshot for every bank at the configured interval. Reads fleet records only; never contacts a terminal.</summary>
public sealed class ComplianceSnapshotJob(ComplianceService service, ComplianceOptions options, ILogger<ComplianceSnapshotJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.SnapshotInterval);
        do
        {
            try
            {
                var taken = await service.TakeSnapshotsAsync("compliance-job", FleetScope.All, stoppingToken);
                log.LogInformation("Compliance snapshots saved for {Count} banks.", taken.Count);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Compliance snapshot failed; it will try again at the next interval.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>Saves a fleet health snapshot for every bank at the configured interval. Reads stored records only; never contacts a terminal.</summary>
public sealed class HealthSnapshotJob(FleetHealthService service, CapacityOptions options, ILogger<HealthSnapshotJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.SnapshotInterval);
        do
        {
            try
            {
                var taken = await service.TakeSnapshotsAsync("health-job", FleetScope.All, stoppingToken);
                log.LogInformation("Health snapshots saved for {Count} banks.", taken.Count);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Health snapshot failed; it will try again at the next interval.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>Runs due report schedules at the configured interval. Each run reads only what its schedule's scope allows and the output is kept in the database; nothing is sent anywhere and no terminal is contacted.</summary>
public sealed class ReportSchedulerJob(ReportService service, ReportingOptions options, ILogger<ReportSchedulerJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.SchedulerInterval);
        do
        {
            try
            {
                var ran = await service.RunDueAsync(stoppingToken);
                if (ran > 0)
                {
                    log.LogInformation("Ran {Count} scheduled fleet reports.", ran);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Scheduled report run failed; it will try again at the next interval.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
