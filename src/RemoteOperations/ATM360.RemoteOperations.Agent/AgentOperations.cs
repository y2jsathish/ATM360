using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Atm360.Agent.Transport;
using Atm360.Diagnostics;
using Atm360.AppManagement;
using Atm360.RemoteOperations;
using Atm360.SelfHealing;
using Atm360.ServiceManagement;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.RemoteOperations.Agent;

public sealed class TrustedKey
{
    public string Id { get; set; } = string.Empty;

    /// <summary>Base64 SubjectPublicKeyInfo of the gateway's ECDSA P-256 public key (from GET /api/v1/operations/signing-keys).</summary>
    public string Spki { get; set; } = string.Empty;
}

public sealed class LogSourceOptions
{
    public List<string> Directories { get; set; } = [];

    public List<string> Patterns { get; set; } = ["*.log", "*.txt"];
}

/// <summary>Configuration section "RemoteOperations:Agent". Off by default. Needs Transport enabled, because it reuses the transport's server address, terminal id and client certificate.</summary>
public sealed class AgentOperationsOptions
{
    public const string SectionName = "RemoteOperations:Agent";

    public bool Enabled { get; set; }

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

    public List<TrustedKey> TrustedKeys { get; set; } = [];

    /// <summary>Log sources by name (Atm360, Xfs, Vendor, Service, Network). Only directories named here can ever be read; an operator cannot supply a path.</summary>
    public Dictionary<string, LogSourceOptions> LogSources { get; set; } = [];

    /// <summary>Targets for network diagnostics, "host" or "host:port". An operator cannot supply a target.</summary>
    public List<string> NetworkTargets { get; set; } = [];

    /// <summary>Base64 SubjectPublicKeyInfo of an RSA public key. When set, ZIP bundles are encrypted to it so only the holder of the private key can open them.</summary>
    public string EvidenceEncryptionPublicKey { get; set; } = string.Empty;

    public int MaxBundleMegabytes { get; set; } = 100;

    /// <summary>Folder for the agent's small state files (replay ids, boot identity). Empty keeps replay ids in memory only, which is the pre-Phase 20 behaviour; set it on every ATM so a restart or reboot does not forget what was already run.</summary>
    public string StateDirectory { get; set; } = string.Empty;

    public IReadOnlyList<string> Validate(TransportOptions transport)
    {
        var e = new List<string>();
        if (!Enabled)
        {
            return e;
        }

        if (!transport.Enabled)
        {
            e.Add("RemoteOperations:Agent needs Transport:Enabled, which supplies the server address, terminal id and client certificate.");
        }

        if (TrustedKeys.Count == 0)
        {
            e.Add("RemoteOperations:Agent:TrustedKeys must hold at least one gateway signing key, or no command can be verified.");
        }

        foreach (var k in TrustedKeys)
        {
            try
            {
                using var ec = ECDsa.Create();
                ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(k.Spki), out _);
                if (ec.KeySize != 256 || string.IsNullOrWhiteSpace(k.Id))
                {
                    e.Add($"Trusted key '{k.Id}' must be an ECDSA P-256 key with an id.");
                }
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                e.Add($"Trusted key '{k.Id}' is not a valid base64 ECDSA public key.");
            }
        }

        if (PollInterval < TimeSpan.FromSeconds(2))
        {
            e.Add("RemoteOperations:Agent:PollInterval must be at least 2 seconds.");
        }

        if (MaxBundleMegabytes is < 1 or > 2000)
        {
            e.Add("RemoteOperations:Agent:MaxBundleMegabytes must be between 1 and 2000.");
        }

        if (EvidenceEncryptionPublicKey.Length > 0)
        {
            try
            {
                using var rsa = RSA.Create();
                rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(EvidenceEncryptionPublicKey), out _);
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                e.Add("RemoteOperations:Agent:EvidenceEncryptionPublicKey is not a valid base64 RSA public key.");
            }
        }

        return e;
    }
}

public interface ICommandClient
{
    Task<SignedEnvelope?> PollAsync(CancellationToken ct);

    Task<bool> AcceptAsync(Guid id, CancellationToken ct);

    Task<bool> StartAsync(Guid id, CancellationToken ct);

    Task<bool> RejectAsync(Guid id, string reason, CancellationToken ct);

    Task<bool> CompleteAsync(Guid id, bool success, string? summary, string? error, CancellationToken ct);

    Task UploadAsync(OutboundBundle bundle, CancellationToken ct);
}

public sealed class HttpCommandClient(HttpClient http) : ICommandClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<SignedEnvelope?> PollAsync(CancellationToken ct)
    {
        using var res = await http.PostAsync("api/v1/ingest/commands/next", null, ct);
        if (res.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<SignedEnvelope>(Json, ct);
    }

    public Task<bool> AcceptAsync(Guid id, CancellationToken ct) => PostAsync($"api/v1/ingest/commands/{id}/accept", null, ct);

    public Task<bool> StartAsync(Guid id, CancellationToken ct) => PostAsync($"api/v1/ingest/commands/{id}/start", null, ct);

    public Task<bool> RejectAsync(Guid id, string reason, CancellationToken ct) => PostAsync($"api/v1/ingest/commands/{id}/reject", new { reason }, ct);

    public Task<bool> CompleteAsync(Guid id, bool success, string? summary, string? error, CancellationToken ct) =>
        PostAsync($"api/v1/ingest/commands/{id}/complete", new { success, summary, error }, ct);

    public async Task UploadAsync(OutboundBundle b, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "api/v1/ingest/evidence") { Content = new ByteArrayContent(b.Content) };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(b.ContentType);
        req.Headers.Add("X-Command-Id", b.CommandId.ToString());
        req.Headers.Add("X-Bundle-Kind", b.Kind);
        req.Headers.Add("X-Bundle-Format", b.Format);
        req.Headers.Add("X-File-Name", b.FileName);
        req.Headers.Add("X-Sha256", b.Sha256);
        req.Headers.Add("X-Encrypted", b.Encrypted ? "true" : "false");
        if (b.Signature is not null)
        {
            req.Headers.Add("X-Signature", Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(b.Signature, BundleBuilder.Json)));
        }

        req.Headers.Add("X-Custody", Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(b.Custody, BundleBuilder.Json)));
        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"The server refused the bundle: {(int)res.StatusCode} {await Truncated(res, ct)}");
        }
    }

    private async Task<bool> PostAsync(string url, object? body, CancellationToken ct)
    {
        using var res = body is null ? await http.PostAsync(url, null, ct) : await http.PostAsJsonAsync(url, body, Json, ct);
        return res.IsSuccessStatusCode;
    }

    private static async Task<string> Truncated(HttpResponseMessage r, CancellationToken ct)
    {
        var s = await r.Content.ReadAsStringAsync(ct);
        return s.Length > 200 ? s[..200] : s;
    }
}

/// <summary>Uploads finished bundles. A failed upload fails the command, so the operator sees it instead of a silent gap.</summary>
public sealed class HttpBundleSink(Func<ICommandClient?> client) : IBundleSink
{
    public async Task PublishAsync(OutboundBundle bundle, CancellationToken ct)
    {
        var c = client() ?? throw new HttpRequestException("The server connection is not available.");
        await c.UploadAsync(bundle, ct);
    }
}

/// <summary>Creates the HTTP client on first use and again after a failure, as the transport does, so a certificate installed later or renewed is picked up without a restart.</summary>
public sealed class AgentConnection(IOptions<TransportOptions> transport, TimeProvider time, ILogger<AgentConnection> log) : IDisposable
{
    private HttpClient? _http;
    private HttpCommandClient? _client;
    private X509Certificate2? _cert;
    private DateTimeOffset _retryAt = DateTimeOffset.MinValue;

    public ICommandClient? Client => Ensure() ? _client : null;

    public HttpClient? Http => Ensure() ? _http : null;

    public X509Certificate2? Certificate => Ensure() ? _cert : null;

    public void Reset()
    {
        _http?.Dispose();
        _http = null;
        _client = null;
        _cert = null;
    }

    private bool Ensure()
    {
        if (_client is not null)
        {
            return true;
        }

        if (time.GetUtcNow() < _retryAt)
        {
            return false;
        }

        try
        {
            _cert = ClientCertificate.Load(transport.Value, time);
            _http = ClientCertificate.CreateHttpClient(transport.Value, _cert);
            _client = new HttpCommandClient(_http);
            return true;
        }
        catch (Exception ex) when (ex is CertificateProblem or CryptographicException or ArgumentException)
        {
            log.LogError("Remote operations cannot use the client certificate: {Message}", ex.Message);
            _retryAt = time.GetUtcNow().AddMinutes(1);
            return false;
        }
    }

    public void Dispose() => _http?.Dispose();
}

/// <summary>Polls for commands and runs them one at a time. The agent never listens for a connection; everything starts here.</summary>
public sealed class CommandPollerService(AgentConnection connection, AgentCommandExecutor executor, IOptions<AgentOperationsOptions> options, TimeProvider time, ILogger<CommandPollerService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(1, 10)), time, stoppingToken).ConfigureAwait(false);   // spread a fleet that restarts together
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                var client = connection.Client;
                if (client is null)
                {
                    wait = TimeSpan.FromSeconds(30);
                }
                else
                {
                    var env = await client.PollAsync(stoppingToken);
                    if (env is null)
                    {
                        failures = 0;
                        wait = options.Value.PollInterval + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 3000));
                    }
                    else
                    {
                        failures = 0;
                        await RunAsync(client, env, stoppingToken);
                        wait = TimeSpan.FromSeconds(1);   // look for the next one soon
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException && !stoppingToken.IsCancellationRequested)
            {
                failures++;
                wait = TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(failures, 6))));
                log.LogWarning("Command poll failed ({Message}); retrying in {Seconds:0} s.", ex.GetBaseException().Message, wait.TotalSeconds);
                if (failures % 5 == 0)
                {
                    connection.Reset();   // a renewed certificate or a stale connection
                }
            }

            try
            {
                await Task.Delay(wait, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal async Task RunAsync(ICommandClient client, SignedEnvelope env, CancellationToken ct)
    {
        var id = env.Envelope.CommandId;
        var result = await executor.ExecuteAsync(env, ct, async () => await client.AcceptAsync(id, ct) && await client.StartAsync(id, ct));
        switch (result.Status)
        {
            case ExecutionStatus.Rejected:
                log.LogWarning("Command {Id} ({Type}) was refused by this agent: {Error}", id, env.Envelope.Type, result.Error);
                await client.RejectAsync(id, result.Error ?? "Refused.", ct);
                break;
            case ExecutionStatus.Skipped:
                log.LogWarning("Command {Id} was not confirmed by the server and did not run.", id);
                break;
            case ExecutionStatus.Completed:
                log.LogInformation("Command {Id} ({Type}) completed.", id, env.Envelope.Type);
                await client.CompleteAsync(id, true, result.Summary, null, ct);
                break;
            default:
                log.LogWarning("Command {Id} ({Type}) failed: {Error}", id, env.Envelope.Type, result.Error);
                await client.CompleteAsync(id, false, result.Summary, result.Error, ct);
                break;
        }
    }
}

public static class AgentOperationsRegistration
{
    /// <summary>Registers the poller when <c>RemoteOperations:Agent:Enabled</c>. The snapshot source is supplied by the agent host, which knows its own status. Returns whether it registered.</summary>
    public static bool AddAtm360AgentOperations(this IServiceCollection services, IConfiguration configuration, Func<IServiceProvider, ISnapshotSource> snapshots)
    {
        var o = new AgentOperationsOptions();
        configuration.GetSection(AgentOperationsOptions.SectionName).Bind(o);
        if (!o.Enabled)
        {
            return false;
        }

        var transport = new TransportOptions();
        configuration.GetSection(TransportOptions.SectionName).Bind(transport);
        var errors = o.Validate(transport);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid RemoteOperations:Agent configuration: " + string.Join(" ", errors));
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(o));
        services.AddSingleton<AgentConnection>();
        services.AddSingleton(CommandCatalogue.Default);
        services.AddSingleton(SigningKeyRing.ForAgent(o.TrustedKeys.Select(k =>
        {
            var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(k.Spki), out _);
            return (k.Id, ec);
        })));
        services.AddSingleton(sp =>
        {
            var conn = sp.GetRequiredService<AgentConnection>();
            RSA? recipient = null;
            if (o.EvidenceEncryptionPublicKey.Length > 0)
            {
                recipient = RSA.Create();
                recipient.ImportSubjectPublicKeyInfo(Convert.FromBase64String(o.EvidenceEncryptionPublicKey), out _);
            }

            return new DiagnosticsContext
            {
                TerminalId = transport.TerminalId,
                Sink = new HttpBundleSink(() => conn.Client),
                Time = sp.GetRequiredService<TimeProvider>(),
                NetworkTargets = o.NetworkTargets,
                LogSources = BuildSources(o),
                Snapshots = snapshots(sp),
                Certificate = () => conn.Certificate,
                RecipientKey = recipient,
                MaxBundleBytes = o.MaxBundleMegabytes * 1024L * 1024,
            };
        });
        AddManagement(services, configuration);
        services.AddSingleton(sp => new CommandHandlerRegistry(sp.GetRequiredService<CommandCatalogue>(),
        [
            .. DiagnosticsHandlers.Create(sp.GetRequiredService<DiagnosticsContext>()),
            .. ServiceHandlers.Create(sp.GetRequiredService<ServiceManager>()),
            .. AppHandlers.Create(sp.GetRequiredService<AppManager>()),
            .. sp.GetServices<ICommandHandler>(),
        ]));
        services.AddSingleton<IReplayStore>(sp => o.StateDirectory.Length == 0
            ? new InMemoryReplayStore()
            : new FileReplayStore(Path.Combine(o.StateDirectory, "replay.log"), sp.GetRequiredService<TimeProvider>()));
        if (o.StateDirectory.Length > 0)
        {
            // Resolved now, not on first use, so the boot identity is recorded at every agent start.
            services.AddSingleton(BootTracker.Resolve(Path.Combine(o.StateDirectory, "boot.json"), DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(Environment.TickCount64)));
        }

        services.AddSingleton(sp => new AgentCommandExecutor(transport.TerminalId, sp.GetRequiredService<CommandCatalogue>(), sp.GetRequiredService<CommandHandlerRegistry>(),
            sp.GetRequiredService<SigningKeyRing>(), sp.GetRequiredService<TimeProvider>(), replay: sp.GetRequiredService<IReplayStore>()));
        services.AddSingleton<IHostedService, CommandPollerService>();
        EjAgentRegistration.Add(services, configuration, o);
        FilePullRegistration.Add(services, configuration);
        DeviceResetRegistration.Add(services, configuration);
        RebootSimulationRegistration.Add(services, configuration, o.StateDirectory);
        return true;
    }

    /// <summary>
    /// Service and application management (17F, 17G). The maps are empty by default, so until a site names its services nothing can be restarted even by an approved command.
    /// The host can register its own <see cref="ISelfRestarter"/> before this runs.
    /// </summary>
    private static void AddManagement(IServiceCollection services, IConfiguration configuration)
    {
        var so = new ServiceManagementOptions();
        configuration.GetSection(ServiceManagementOptions.SectionName).Bind(so);
        var ao = new AppManagementOptions();
        configuration.GetSection(AppManagementOptions.SectionName).Bind(ao);
        var errors = so.Validate().Concat(ao.Validate()).ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid RemoteOperations:Agent service or application configuration: " + string.Join(" ", errors));
        }

        services.TryAddSingleton<ISelfRestarter, UnavailableSelfRestarter>();
        services.AddSingleton(so);
        services.AddSingleton(ao);
        services.AddSingleton<IServiceControl>(_ => OperatingSystem.IsWindows() ? new WindowsServiceControl() : new UnsupportedServiceControl());
        services.AddSingleton<IAppProbe, LocalAppProbe>();
        services.AddSingleton(sp => new ServiceManager(sp.GetRequiredService<IServiceControl>(), so, sp.GetRequiredService<ISelfRestarter>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new AppManager(ao, sp.GetRequiredService<IAppProbe>(), sp.GetRequiredService<ServiceManager>()));
    }

    /// <summary>
    /// Self-healing (17E). Off unless <c>RemoteOperations:Agent:SelfHealing:Enabled</c>, and it needs the agent operations (it runs the same allow-listed handlers). The host must register an
    /// <see cref="IHealingSignals"/> and an <see cref="IHealingReporter"/> first; <see cref="IIdleGate"/> defaults to "unknown", so customer-impacting actions never run unless a real gate is supplied.
    /// </summary>
    public static bool AddAtm360SelfHealing(this IServiceCollection services, IConfiguration configuration)
    {
        var o = new SelfHealingOptions();
        configuration.GetSection(SelfHealingOptions.SectionName).Bind(o);
        if (!o.Enabled)
        {
            return false;
        }

        var agentEnabled = configuration.GetSection(AgentOperationsOptions.SectionName).GetValue<bool>("Enabled");
        var errors = o.Validate(CommandCatalogue.Default).ToList();
        if (!agentEnabled)
        {
            errors.Add("SelfHealing needs RemoteOperations:Agent:Enabled, because it runs the same allow-listed handlers.");
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid RemoteOperations:Agent:SelfHealing configuration: " + string.Join(" ", errors));
        }

        services.AddSingleton(o);
        services.TryAddSingleton<IIdleGate, UnknownIdleGate>();
        services.AddSingleton(sp => new SelfHealingEngine(o,
            BuiltInScenarios.Create(o, CommandCatalogue.Default, sp.GetRequiredService<CommandHandlerRegistry>(), sp.GetRequiredService<ServiceManager>(), sp.GetRequiredService<IHealingSignals>(), sp.GetRequiredService<TimeProvider>()),
            sp.GetRequiredService<IIdleGate>(), sp.GetRequiredService<IHealingReporter>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IHostedService, SelfHealingService>();
        return true;
    }

    /// <summary>Vynamic View watcher (17H). Off unless <c>RemoteOperations:Agent:VynamicView:Enabled</c>; needs the agent operations (for the application map) and a host-supplied <see cref="IVynamicViewReporter"/>.</summary>
    public static bool AddAtm360VynamicView(this IServiceCollection services, IConfiguration configuration)
    {
        var o = new VynamicViewOptions();
        configuration.GetSection(VynamicViewOptions.SectionName).Bind(o);
        if (!o.Enabled)
        {
            return false;
        }

        var errors = new List<string>();
        if (!configuration.GetSection(AgentOperationsOptions.SectionName).GetValue<bool>("Enabled"))
        {
            errors.Add("VynamicView needs RemoteOperations:Agent:Enabled.");
        }

        if (!CommandCatalogue.ManagedApplications.Contains(o.Application) || !configuration.GetSection(AppManagementOptions.SectionName).GetSection("Applications").GetSection(o.Application).Exists())
        {
            errors.Add($"VynamicView:Application '{o.Application}' must be a managed application configured under RemoteOperations:Agent:Apps:Applications.");
        }

        if (o.Interval < TimeSpan.FromSeconds(10) || o.RaiseAfter < 1)
        {
            errors.Add("VynamicView:Interval must be at least 10 seconds and RaiseAfter at least 1.");
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid RemoteOperations:Agent:VynamicView configuration: " + string.Join(" ", errors));
        }

        services.AddSingleton(o);
        services.AddSingleton<IHostedService, VynamicViewWatcher>();
        return true;
    }

    internal static IReadOnlyList<ILogSource> BuildSources(AgentOperationsOptions o)
    {
        var list = new List<ILogSource>();
        foreach (var name in CommandCatalogue.LogSources)
        {
            if (name is "WindowsApplication" or "WindowsSystem")
            {
                if (OperatingSystem.IsWindows())
                {
                    list.Add(new WindowsEventLogSource(name, name == "WindowsApplication" ? "Application" : "System"));
                }

                continue;
            }

            if (o.LogSources.TryGetValue(name, out var s) && s.Directories.Count > 0)
            {
                list.Add(new FileLogSource(name, s.Directories, s.Patterns));
            }
        }

        return list;
    }
}
