using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.Ej;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.RemoteOperations.Agent;

public sealed class EjRootOptions
{
    public string RootId { get; set; } = string.Empty;

    /// <summary>Absolute folder holding the journal. Set by the site; no operator or server request can supply it.</summary>
    public string Path { get; set; } = string.Empty;

    public string Pattern { get; set; } = "*.jrn";
}

/// <summary>Configuration section "RemoteOperations:Agent:Ej". Off by default. Journals are read only; source files are never changed or deleted.</summary>
public sealed class EjAgentOptions
{
    public const string SectionName = "RemoteOperations:Agent:Ej";

    public bool Enabled { get; set; }

    public List<EjRootOptions> Roots { get; set; } = [];

    public RecordBoundary Boundary { get; set; } = RecordBoundary.Line;

    public string? RecordMarker { get; set; }

    /// <summary>Card numbers are masked on the ATM before anything is spooled or sent. Turn off only on a compliance owner's written decision.</summary>
    public bool MaskPan { get; set; } = true;

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(10);

    public int MaxSpoolMegabytes { get; set; } = 200;

    public long BytesPerSecond { get; set; }

    public IReadOnlyList<string> Validate(AgentOperationsOptions agent)
    {
        var e = new List<string>();
        if (!Enabled) { return e; }
        if (string.IsNullOrWhiteSpace(agent.StateDirectory)) { e.Add("RemoteOperations:Agent:StateDirectory is required: the EJ spool and checkpoints live there."); }
        if (Roots.Count == 0) { e.Add("RemoteOperations:Agent:Ej:Roots must name at least one approved journal folder."); }
        foreach (var r in Roots)
        {
            if (string.IsNullOrWhiteSpace(r.RootId) || r.RootId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')) { e.Add($"EJ root id '{r.RootId}' may contain only letters, digits, '-' and '_'."); }
            if (!System.IO.Path.IsPathRooted(r.Path) || r.Path.StartsWith(@"\\", StringComparison.Ordinal)) { e.Add($"EJ root '{r.RootId}' needs an absolute local path."); }
            if (r.Pattern.Contains('/') || r.Pattern.Contains('\\') || r.Pattern.Contains("..", StringComparison.Ordinal)) { e.Add($"EJ root '{r.RootId}' pattern must be a file pattern, not a path."); }
        }

        if (Roots.Select(r => r.RootId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Roots.Count) { e.Add("EJ root ids must be unique."); }
        if (Boundary == RecordBoundary.Marker && string.IsNullOrWhiteSpace(RecordMarker)) { e.Add("RemoteOperations:Agent:Ej:RecordMarker is required for the Marker boundary."); }
        if (Interval < TimeSpan.FromSeconds(2)) { e.Add("RemoteOperations:Agent:Ej:Interval must be at least 2 seconds."); }
        if (MaxSpoolMegabytes is < 1 or > 10_000) { e.Add("RemoteOperations:Agent:Ej:MaxSpoolMegabytes must be between 1 and 10000."); }
        return e;
    }
}

/// <summary>Sends one batch over the agent's mutual-TLS connection. The server takes the terminal from the certificate, so none is sent.</summary>
public sealed class HttpEjChannel(Func<HttpClient?> http) : IEjChannel
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<EjAck> SendAsync(EjBatch batch, CancellationToken ct)
    {
        var client = http() ?? throw new HttpRequestException("The server connection is not available.");
        using var res = await client.PostAsJsonAsync("api/v1/ingest/ej/batches", batch, Json, ct);
        if (res.StatusCode == HttpStatusCode.UnprocessableEntity) { return new EjAck(EjAckOutcome.Corrupt, 0); }
        if (!res.IsSuccessStatusCode) { throw new HttpRequestException($"The server refused the EJ batch: {(int)res.StatusCode}."); }
        return await res.Content.ReadFromJsonAsync<EjAck>(Json, ct) ?? throw new HttpRequestException("The server sent no acknowledgement.");
    }
}

/// <summary>Collects, then sends, on a timer. A failure never stops collection: batches wait in the durable spool. Content is never logged.</summary>
public sealed class EjCollectorService(EjCollector collector, EjUploader uploader, IOptions<EjAgentOptions> options, ILogger<EjCollectorService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(1, 10)), stoppingToken).ConfigureAwait(false);
        var backoff = TimeSpan.Zero;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var c = collector.CollectOnce();
                var u = await uploader.PumpAsync(stoppingToken);
                if (u.Error is not null)
                {
                    backoff = TimeSpan.FromSeconds(Math.Min(300, Math.Max(10, backoff.TotalSeconds * 2)));
                    log.LogWarning("EJ upload paused: {Error} ({Remaining} batches waiting).", u.Error, u.Remaining);
                }
                else
                {
                    backoff = TimeSpan.Zero;
                }

                if (c.Batches > 0 || u.Sent > 0) { log.LogInformation("EJ: {Collected} batches collected, {Sent} sent, {Remaining} waiting.", c.Batches, u.Sent, u.Remaining); }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                backoff = TimeSpan.FromSeconds(Math.Min(300, Math.Max(10, backoff.TotalSeconds * 2)));
                log.LogError("EJ collection pass failed: {Type}.", ex.GetType().Name);   // the message could echo journal text, so only the type is logged
            }

            try { await Task.Delay(options.Value.Interval + backoff, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }
}

public static class EjAgentRegistration
{
    internal static bool Add(IServiceCollection services, IConfiguration configuration, AgentOperationsOptions agent)
    {
        var o = new EjAgentOptions();
        configuration.GetSection(EjAgentOptions.SectionName).Bind(o);
        if (!o.Enabled) { return false; }
        var errors = o.Validate(agent);
        if (errors.Count > 0) { throw new InvalidOperationException("Invalid RemoteOperations:Agent:Ej configuration: " + string.Join(" ", errors)); }

        var dir = Path.Combine(agent.StateDirectory, "ej");
        services.AddSingleton(Options.Create(o));
        services.AddSingleton(new EjProfile
        {
            Roots = [.. o.Roots.Select(r => new EjRoot(r.RootId, r.Path, r.Pattern))],
            Boundary = o.Boundary,
            RecordMarker = o.RecordMarker,
            MaskPan = o.MaskPan,
        });
        services.AddSingleton<ICheckpointStore>(new FileCheckpointStore(Path.Combine(dir, "checkpoints.json")));
        services.AddSingleton(new FileBatchSpool(Path.Combine(dir, "spool"), o.MaxSpoolMegabytes * 1024L * 1024));
        services.AddSingleton(sp => new EjCollector(sp.GetRequiredService<EjProfile>(), sp.GetRequiredService<ICheckpointStore>(), sp.GetRequiredService<FileBatchSpool>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IEjChannel>(sp => new HttpEjChannel(() => sp.GetRequiredService<AgentConnection>().Http));
        services.AddSingleton(sp => new EjUploader(sp.GetRequiredService<FileBatchSpool>(), sp.GetRequiredService<IEjChannel>(), new EjOptions { BytesPerSecond = o.BytesPerSecond, Time = sp.GetRequiredService<TimeProvider>() }));
        services.AddSingleton<IHostedService, EjCollectorService>();
        return true;
    }
}
