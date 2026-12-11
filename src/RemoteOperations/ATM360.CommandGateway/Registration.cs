using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Atm360.RemoteOperations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.CommandGateway;

public static class RemoteOperationsRegistration
{
    /// <summary>
    /// Registers the operations gateway when <c>RemoteOperations:Enabled</c> is true; otherwise registers only the options (so endpoints can see it is off) and returns false.
    /// Outside Development the signing certificate, the audit key file and the evidence folder are required, so a production site cannot start with throw-away keys.
    /// </summary>
    public static bool AddAtm360RemoteOperations(this IServiceCollection services, IConfiguration configuration, bool isDevelopment, string connectionString)
    {
        var o = new RemoteOperationsOptions();
        configuration.GetSection(RemoteOperationsOptions.SectionName).Bind(o);
        services.AddSingleton(o);
        if (!o.Enabled)
        {
            return false;
        }

        var errors = o.Validate().ToList();
        if (!isDevelopment)
        {
            if (string.IsNullOrWhiteSpace(o.SigningCertificateThumbprint))
            {
                errors.Add("RemoteOperations:SigningCertificateThumbprint is required.");
            }

            if (string.IsNullOrWhiteSpace(o.AuditKeyFile))
            {
                errors.Add("RemoteOperations:AuditKeyFile is required.");
            }
        }

        if (string.IsNullOrWhiteSpace(o.EvidenceDirectory))
        {
            errors.Add("RemoteOperations:EvidenceDirectory is required.");
        }

        var unknown = o.EnabledCommandTypes.Where(t => CommandCatalogue.Default.Find(t) is null).ToList();
        if (unknown.Count > 0)
        {
            errors.Add("RemoteOperations:EnabledCommandTypes names commands that are not in the catalogue: " + string.Join(", ", unknown.Select(u => u.Length > 40 ? u[..40] : u)));
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid RemoteOperations configuration: " + string.Join(" ", errors));
        }

        services.TryAddTimeProvider();
        services.AddSingleton(CommandCatalogue.Default);
        services.AddSingleton<ICommandStore>(new SqlCommandStore(connectionString));
        services.AddSingleton<IAuditSink>(new SqlAuditSink(connectionString));
        services.AddSingleton<IDeviceDirectory>(sp => new SqlDeviceDirectory(connectionString, sp.GetRequiredService<TimeProvider>()));
        var auditKey = LoadAuditKey(o, isDevelopment);
        services.AddSingleton<ICommandAuditService>(sp => new HashChainAuditService(sp.GetRequiredService<IAuditSink>(), auditKey, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => sp.GetRequiredService<ICommandAuditService>() as HashChainAuditService ?? throw new InvalidOperationException("The audit service has been replaced."));
        services.AddSingleton<ICommandValidator>(sp => new CommandValidator(sp.GetRequiredService<CommandCatalogue>(), o));
        services.AddSingleton<ICommandAuthorizer, CommandAuthorizer>();
        services.AddSingleton<ICommandDispatcher>(sp => new CommandDispatcher(sp.GetRequiredService<CommandCatalogue>(), o, sp.GetRequiredService<ICommandValidator>(), sp.GetRequiredService<ICommandAuthorizer>(),
            sp.GetRequiredService<ICommandStore>(), sp.GetRequiredService<IDeviceDirectory>(), sp.GetRequiredService<ICommandAuditService>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(LoadSigningKeys(o, isDevelopment));
        services.AddSingleton(sp => new AgentGateway(sp.GetRequiredService<CommandCatalogue>(), o, sp.GetRequiredService<ICommandStore>(), sp.GetRequiredService<SigningKeyRing>(),
            sp.GetRequiredService<ICommandAuditService>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new FileEvidenceStore(o.EvidenceDirectory, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new EvidenceIntake(sp.GetRequiredService<FileEvidenceStore>(), sp.GetRequiredService<ICommandStore>(), o, sp.GetRequiredService<ICommandAuditService>()));
        services.AddSingleton<IHostedService>(sp => new RemoteOperationsSweeper(sp.GetRequiredService<AgentGateway>(), sp.GetRequiredService<FileEvidenceStore>(), o,
            sp.GetRequiredService<ICommandAuditService>(), sp.GetRequiredService<ILogger<RemoteOperationsSweeper>>()));
        return true;
    }

    private static void TryAddTimeProvider(this IServiceCollection services) =>
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, TimeProvider.System);

    private static byte[] LoadAuditKey(RemoteOperationsOptions o, bool isDevelopment)
    {
        if (string.IsNullOrWhiteSpace(o.AuditKeyFile))
        {
            return isDevelopment ? RandomNumberGenerator.GetBytes(32) : throw new InvalidOperationException("RemoteOperations:AuditKeyFile is required.");
        }

        var raw = File.ReadAllBytes(o.AuditKeyFile);
        var text = System.Text.Encoding.ASCII.GetString(raw).Trim();
        byte[] key;
        try
        {
            key = Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            key = raw;
        }

        return key.Length >= 32 ? key : throw new InvalidOperationException("The audit key must be at least 32 bytes.");
    }

    private static SigningKeyRing LoadSigningKeys(RemoteOperationsOptions o, bool isDevelopment)
    {
        if (string.IsNullOrWhiteSpace(o.SigningCertificateThumbprint))
        {
            return isDevelopment ? SigningKeyRing.ForGateway("dev", ECDsa.Create(ECCurve.NamedCurves.nistP256)) : throw new InvalidOperationException("RemoteOperations:SigningCertificateThumbprint is required.");
        }

        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var cert = store.Certificates.Find(X509FindType.FindByThumbprint, o.SigningCertificateThumbprint.Replace(" ", string.Empty), validOnly: false).OfType<X509Certificate2>().FirstOrDefault()
            ?? throw new InvalidOperationException("The command signing certificate was not found in LocalMachine\\My.");
        var key = cert.GetECDsaPrivateKey() ?? throw new InvalidOperationException("The command signing certificate must have an ECDSA P-256 private key.");
        if (key.KeySize != 256)
        {
            throw new InvalidOperationException("The command signing certificate must use ECDSA P-256.");
        }

        return SigningKeyRing.ForGateway(cert.Thumbprint[..16].ToLowerInvariant(), key);
    }
}

/// <summary>Every 30 seconds: time out and fail stale commands. Hourly: apply the evidence retention policy and audit each deletion.</summary>
public sealed class RemoteOperationsSweeper(AgentGateway gateway, FileEvidenceStore evidence, RemoteOperationsOptions options, ICommandAuditService audit, ILogger<RemoteOperationsSweeper> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextPurge = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await gateway.SweepAsync(stoppingToken);
                if (DateTimeOffset.UtcNow >= nextPurge)
                {
                    nextPurge = DateTimeOffset.UtcNow.AddHours(1);
                    var policy = new Atm360.Diagnostics.RetentionPolicy(TimeSpan.FromDays(options.EvidenceRetentionDays), options.MaxBundlesPerAtm, options.MaxEvidenceTotalGigabytes * 1024L * 1024 * 1024);
                    foreach (var b in await evidence.PurgeAsync(policy, stoppingToken))
                    {
                        await audit.AppendAsync(new AuditEntry("EvidenceDeleted", "retention", "System", b.CorrelationId, b.CommandId, b.TerminalId, $"bundle={b.Id}; sha256={b.Sha256}; reason=retention"), stoppingToken);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Remote operations housekeeping failed; it will try again.");
            }
        }
    }
}
