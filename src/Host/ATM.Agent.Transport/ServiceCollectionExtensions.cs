using Atm360.EventProcessing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Agent.Transport;

public static class TransportServiceCollectionExtensions
{
    /// <summary>Registers the sender and heartbeat when <c>Transport:Enabled</c> is true. Returns whether it did.</summary>
    public static bool AddAtm360Transport(this IServiceCollection services, IConfiguration configuration, string dataDirectory)
    {
        var o = new TransportOptions();
        configuration.GetSection(TransportOptions.SectionName).Bind(o);
        if (!o.Enabled)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(o.CheckpointFile))
        {
            o.CheckpointFile = Path.Combine(dataDirectory, "transport.checkpoint");
        }

        services.AddSingleton(Options.Create(o));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<TransportStatus>();
        services.AddSingleton<ITransportStatus>(sp => sp.GetRequiredService<TransportStatus>());
        services.AddSingleton<ICheckpointStore>(sp => new FileCheckpointStore(o.CheckpointFile, sp.GetRequiredService<ILoggerFactory>().CreateLogger("Atm360.Agent.Transport.Checkpoint")));
        services.AddSingleton<ClientHolder>();
        services.AddSingleton<IHostedService>(sp => new OutboxService(
            sp.GetRequiredService<IEventJournal>(), sp.GetRequiredService<ICheckpointStore>(), sp.GetRequiredService<ClientHolder>().Get,
            sp.GetRequiredService<IOptions<TransportOptions>>(), sp.GetRequiredService<TransportStatus>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<OutboxService>>()));
        services.AddSingleton<IHostedService>(sp => new HeartbeatSender(
            sp.GetRequiredService<ClientHolder>().Get, sp.GetRequiredService<IEventJournal>(), sp.GetRequiredService<IOptions<TransportOptions>>(),
            sp.GetRequiredService<TransportStatus>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<HeartbeatSender>>()));
        // Host snapshots (Phase 13) are sent only when something supplies them; without a host monitor this does nothing.
        services.AddSingleton<IHostedService>(sp => new HostSnapshotSender(
            sp.GetRequiredService<ClientHolder>().Get, sp.GetService<IHostSnapshotSource>() ?? NoHostSnapshots.Instance, sp.GetRequiredService<IOptions<TransportOptions>>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<HostSnapshotSender>>()));
        // Cash levels (Phase 14) go the same way, when the agent host can see cash units.
        services.AddSingleton<IHostedService>(sp => new CashLevelSender(
            sp.GetRequiredService<ClientHolder>().Get, sp.GetService<ICashLevelSource>() ?? NoCashLevels.Instance, sp.GetRequiredService<IOptions<TransportOptions>>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<CashLevelSender>>()));
        // CIM cash units (G-08 follow-up): sent only when Transport:PublishCashAcceptorUnits is on and the host supplies them.
        services.AddSingleton<IHostedService>(sp => new CashAcceptorSender(
            sp.GetRequiredService<ClientHolder>().Get, sp.GetService<ICashAcceptorSource>() ?? NoCashAcceptor.Instance, sp.GetRequiredService<IOptions<TransportOptions>>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<CashAcceptorSender>>()));
        services.AddHealthChecks().AddCheck<TransportHealthCheck>("transport", tags: ["agent"]);
        return true;
    }

    private sealed class NoCashAcceptor : ICashAcceptorSource
    {
        public static readonly NoCashAcceptor Instance = new();

        public CashAcceptorReport? NextReport(DateTimeOffset now) => null;

        public void Delivered(CashAcceptorReport report)
        {
        }
    }

    private sealed class NoCashLevels : ICashLevelSource
    {
        public static readonly NoCashLevels Instance = new();

        public CashLevelReport? NextReport(DateTimeOffset now) => null;

        public void Delivered(CashLevelReport report)
        {
        }
    }

    private sealed class NoHostSnapshots : IHostSnapshotSource
    {
        public static readonly NoHostSnapshots Instance = new();

        public HostReport? NextReport(DateTimeOffset now) => null;

        public void Delivered(HostReport report)
        {
        }
    }

    /// <summary>
    /// Creates the HTTP client on first use and again after a failure, so an agent that starts before its certificate is installed (or whose
    /// certificate is replaced) recovers without a restart, and a bad certificate never stops the rest of the agent from running.
    /// </summary>
    internal sealed class ClientHolder(IOptions<TransportOptions> options, TransportStatus status, TimeProvider time, ILogger<ClientHolder> log) : IDisposable
    {
        private IIngestClient? _client;
        private HttpClient? _http;
        private DateTimeOffset _retryAt = DateTimeOffset.MinValue;

        public IIngestClient? Get()
        {
            if (_client is not null)
            {
                return _client;
            }

            if (time.GetUtcNow() < _retryAt)
            {
                return null;
            }

            try
            {
                var cert = ClientCertificate.Load(options.Value, time);
                _http = ClientCertificate.CreateHttpClient(options.Value, cert);
                _client = new HttpIngestClient(_http);
                status.Update(s => s with { CertificateExpiresUtc = cert.NotAfter.ToUniversalTime(), LastError = null });
                return _client;
            }
            catch (Exception ex) when (ex is CertificateProblem or System.Security.Cryptography.CryptographicException or ArgumentException)
            {
                log.LogError("The client certificate cannot be used: {Message}", ex.Message);
                status.Update(s => s with { State = TransportState.CertificateProblem, LastError = ex.Message, ConsecutiveFailures = s.ConsecutiveFailures + 1 });
                _retryAt = time.GetUtcNow().AddMinutes(1);
                return null;
            }
        }

        public void Dispose() => _http?.Dispose();
    }
}
