using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Atm360.RemoteOperations;

namespace Atm360.Diagnostics;

public sealed record OutboundBundle(
    Guid CommandId,
    Guid CorrelationId,
    string TerminalId,
    string Kind,
    string Format,
    string ContentType,
    string FileName,
    byte[] Content,
    string Sha256,
    PackageSigner.Signature? Signature,
    bool Encrypted,
    IReadOnlyList<CustodyEntry> Custody);

/// <summary>Where a finished bundle goes. The agent's implementation uploads it to the server over mutual TLS.</summary>
public interface IBundleSink
{
    Task PublishAsync(OutboundBundle bundle, CancellationToken ct);
}

public interface ISnapshotSource
{
    /// <summary>A read-only snapshot. <paramref name="kind"/> is "health", "hardware" or "cash". Nothing here may call a device command.</summary>
    Task<ReportSection> CaptureAsync(string kind, CancellationToken ct);
}

/// <summary>Optional vendor-specific diagnostics (read-only). Implementations live with the vendor adapters.</summary>
public interface IVendorDiagnostics
{
    Task<IReadOnlyList<BundleFile>> CollectAsync(LogQuery query, CancellationToken ct);
}

public sealed class UnavailableSnapshotSource : ISnapshotSource
{
    public Task<ReportSection> CaptureAsync(string kind, CancellationToken ct) =>
        Task.FromResult(new ReportSection($"{kind} snapshot", [new("status", "Not available on this agent.")]));
}

public sealed class DiagnosticsContext
{
    public required string TerminalId { get; init; }

    public required IBundleSink Sink { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;

    public ISystemProbe System { get; init; } = new LocalSystemProbe();

    public INetworkProbe Network { get; init; } = new NetworkProbe(TimeSpan.FromSeconds(3));

    /// <summary>Targets for network diagnostics as "host" or "host:port", from the agent's configuration only.</summary>
    public IReadOnlyList<string> NetworkTargets { get; init; } = [];

    /// <summary>Runs the fixed OS commands (hostname, ipconfig and so on). Replaced by a fake in tests.</summary>
    public IProcessRunner Runner { get; init; } = new SystemProcessRunner();

    public string SystemDirectory { get; init; } = Environment.SystemDirectory;

    public IReadOnlyList<ILogSource> LogSources { get; init; } = [];

    public ISnapshotSource Snapshots { get; init; } = new UnavailableSnapshotSource();

    public IVendorDiagnostics? Vendor { get; init; }

    /// <summary>The agent's client certificate, used to sign bundles. Null means unsigned (refused by a server that requires signatures).</summary>
    public Func<X509Certificate2?> Certificate { get; init; } = () => null;

    /// <summary>When set, ZIP bundles are encrypted to this public key (the server's evidence key).</summary>
    public RSA? RecipientKey { get; init; }

    public long MaxBundleBytes { get; init; } = 100L * 1024 * 1024;

    public string AgentName { get; init; } = "ATM360 agent";
}

public static class OutputPackager
{
    public static Task<OutboundBundle> PackageAsync(DiagnosticsContext ctx, HandlerContext h, string kind, string format, DiagnosticReport report, IEnumerable<BundleFile> extra,
        int redactions, IEnumerable<string> notes, bool withPdf, CancellationToken ct)
    {
        var now = ctx.Time.GetUtcNow();
        byte[] content;
        string contentType;
        string fileName;
        var encrypted = false;
        var stamp = now.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        switch (format)
        {
            case "json":
                content = ReportWriter.ToJson(report);
                contentType = "application/json";
                fileName = $"{ctx.TerminalId}-{kind}-{stamp}.json";
                break;
            case "html":
                content = ReportWriter.ToHtml(report);
                contentType = "text/html";
                fileName = $"{ctx.TerminalId}-{kind}-{stamp}.html";
                break;
            default:
                var files = new List<BundleFile> { new("report.json", ReportWriter.ToJson(report), "report"), new("report.html", ReportWriter.ToHtml(report), "report") };
                if (withPdf)
                {
                    files.Add(new BundleFile("summary.pdf", ReportWriter.ToPdf(report), "report"));
                }

                files.AddRange(extra);
                var built = BundleBuilder.Build(ctx.TerminalId, h.CommandId, h.CorrelationId, kind, now, files, redactions, ctx.MaxBundleBytes, notes);
                content = built.Zip;
                contentType = "application/zip";
                fileName = $"{ctx.TerminalId}-{kind}-{stamp}.zip";
                if (ctx.RecipientKey is not null)
                {
                    content = BundleProtector.Protect(content, ctx.RecipientKey);
                    contentType = "application/octet-stream";
                    fileName += ".enc";
                    encrypted = true;
                }

                break;
        }

        var sha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        IReadOnlyList<CustodyEntry> chain = CustodyChain.Append([], now, CustodyEvent.Collected, ctx.AgentName + ":" + ctx.TerminalId, sha, $"kind={kind}; command={h.CommandId:N}");
        PackageSigner.Signature? sig = null;
        var cert = ctx.Certificate();
        if (cert is not null)
        {
            sig = PackageSigner.Sign(sha, cert);
            chain = CustodyChain.Append(chain, now, CustodyEvent.Signed, ctx.AgentName + ":" + ctx.TerminalId, sha, sig.Algorithm);
        }

        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new OutboundBundle(h.CommandId, h.CorrelationId, ctx.TerminalId, kind, format, contentType, fileName, content, sha, sig, encrypted, chain));
    }
}

public abstract class DiagnosticsHandler(DiagnosticsContext ctx, string commandType) : ICommandHandler
{
    protected DiagnosticsContext Ctx => ctx;

    public string CommandType => commandType;

    public async Task<HandlerResult> HandleAsync(HandlerContext context, CancellationToken ct)
    {
        try
        {
            var bundle = await BuildAsync(context, ct);
            await ctx.Sink.PublishAsync(bundle, ct);
            return new HandlerResult(true, $"{bundle.Kind} {bundle.Format}: {bundle.Content.Length / 1024} KB, sha256 {bundle.Sha256[..12]}{(bundle.Signature is null ? ", unsigned" : ", signed")}{(bundle.Encrypted ? ", encrypted" : string.Empty)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or HttpRequestException)
        {
            return new HandlerResult(false, Error: ex.GetType().Name + ": " + ex.Message);
        }
    }

    protected abstract Task<OutboundBundle> BuildAsync(HandlerContext context, CancellationToken ct);

    protected static string Format(HandlerContext c) => c.Parameters.GetValueOrDefault("format", "zip");

    protected DiagnosticReport NewReport(string title, HandlerContext c, IEnumerable<ReportSection> sections, IEnumerable<string>? notes = null) =>
        new(title, ctx.TerminalId, c.CommandId, ctx.Time.GetUtcNow(), [.. sections], [.. notes ?? []]);
}

public sealed class LogsCollectHandler(DiagnosticsContext ctx) : DiagnosticsHandler(ctx, "logs.collect")
{
    protected override async Task<OutboundBundle> BuildAsync(HandlerContext c, CancellationToken ct)
    {
        var name = c.Parameters["source"];
        var source = Ctx.LogSources.FirstOrDefault(s => s.SourceName == name) ?? throw new InvalidOperationException($"No log source '{name}' is configured on this agent.");
        var since = int.Parse(c.Parameters.GetValueOrDefault("sinceMinutes", "60"), CultureInfo.InvariantCulture);
        var mb = int.Parse(c.Parameters.GetValueOrDefault("maxMegabytes", "50"), CultureInfo.InvariantCulture);
        var r = await source.CollectAsync(new LogQuery(Ctx.Time.GetUtcNow().AddMinutes(-since), mb * 1024L * 1024), ct);
        var report = NewReport($"Logs: {name}", c,
            [new ReportSection("Collection", [new("source", name), new("window minutes", since.ToString(CultureInfo.InvariantCulture)), new("files", r.Files.Count.ToString(CultureInfo.InvariantCulture)), new("redactions", r.Redactions.ToString(CultureInfo.InvariantCulture))],
                ["File", "Bytes", "Truncated"], [.. r.Files.Select(f => (IReadOnlyList<string>)[f.Name, f.Content.Length.ToString(CultureInfo.InvariantCulture), f.Truncated ? "yes" : "no"])])], r.Notes);
        return await OutputPackager.PackageAsync(Ctx, c, "logs", "zip", report, r.Files.Select(f => new BundleFile(f.Name, f.Content, "log")), r.Redactions, r.Notes, false, ct);
    }
}

public sealed class SnapshotHandler(DiagnosticsContext ctx, string commandType, string snapshotKind) : DiagnosticsHandler(ctx, commandType)
{
    protected override async Task<OutboundBundle> BuildAsync(HandlerContext c, CancellationToken ct)
    {
        var section = await Ctx.Snapshots.CaptureAsync(snapshotKind, ct);
        var host = new ReportSection("Host", [.. Ctx.System.HostInfo()]);
        return await OutputPackager.PackageAsync(Ctx, c, snapshotKind + "-snapshot", Format(c), NewReport($"{snapshotKind} snapshot", c, [section, host]), [], 0, [], false, ct);
    }
}

public sealed class NetworkDiagnosticsHandler(DiagnosticsContext ctx) : DiagnosticsHandler(ctx, "network.diagnostics")
{
    protected override async Task<OutboundBundle> BuildAsync(HandlerContext c, CancellationToken ct)
    {
        var rows = new List<IReadOnlyList<string>>();
        foreach (var t in Ctx.NetworkTargets)
        {
            var parts = t.Split(':', 2);
            var host = parts[0];
            var results = new List<ProbeResult> { await Ctx.Network.ResolveAsync(host, ct), await Ctx.Network.PingAsync(host, ct) };
            if (parts.Length == 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536)
            {
                results.Add(await Ctx.Network.TcpAsync(host, port, ct));
            }

            rows.AddRange(results.Select(r => (IReadOnlyList<string>)[r.Check, r.Target, r.Ok ? "ok" : "FAILED", r.Milliseconds?.ToString(CultureInfo.InvariantCulture) ?? "-", r.Detail ?? string.Empty]));
        }

        var adapters = Ctx.System.Adapters().Select(a => (IReadOnlyList<string>)[a.Name, a.Type, a.Status, a.Mac, string.Join(' ', a.Addresses), string.Join(' ', a.Gateways), string.Join(' ', a.Dns)]).ToList();
        var report = NewReport("Network diagnostics", c,
        [
            new ReportSection("Checks", [], ["Check", "Target", "Result", "ms", "Detail"], rows),
            new ReportSection("Adapters", [], ["Name", "Type", "Status", "MAC", "Addresses", "Gateways", "DNS"], adapters),
        ], Ctx.NetworkTargets.Count == 0 ? ["No network targets are configured on this agent."] : []);
        return await OutputPackager.PackageAsync(Ctx, c, "network", Format(c), report, [], 0, [], false, ct);
    }
}

public sealed class DeviceInventoryHandler(DiagnosticsContext ctx) : DiagnosticsHandler(ctx, "device.inventory")
{
    protected override async Task<OutboundBundle> BuildAsync(HandlerContext c, CancellationToken ct) =>
        await OutputPackager.PackageAsync(Ctx, c, "inventory", Format(c), NewReport("Device inventory", c, InventorySections(Ctx)), [], 0, [], false, ct);

    internal static IEnumerable<ReportSection> InventorySections(DiagnosticsContext ctx)
    {
        yield return new ReportSection("System", [.. ctx.System.HostInfo()]);
        yield return new ReportSection("Drives", [], ["Drive", "Format", "Total MB", "Free MB"],
            [.. ctx.System.Drives().Select(d => (IReadOnlyList<string>)[d.Name, d.Format, d.TotalMb.ToString(CultureInfo.InvariantCulture), d.FreeMb.ToString(CultureInfo.InvariantCulture)])]);
        yield return new ReportSection("Services", [], ["Name", "Display name", "Status", "Start"], [.. ctx.System.Services().Select(s => (IReadOnlyList<string>)[s.Name, s.DisplayName, s.Status, s.StartType])]);
        yield return new ReportSection("Processes", [], ["Id", "Name", "Memory MB", "Started (UTC)"],
            [.. ctx.System.Processes().Select(p => (IReadOnlyList<string>)[p.Id.ToString(CultureInfo.InvariantCulture), p.Name, p.WorkingSetMb.ToString(CultureInfo.InvariantCulture), p.StartedUtc?.ToString("u", CultureInfo.InvariantCulture) ?? "-"])]);
        yield return new ReportSection("Installed software", [], ["Name and version"], [.. ctx.System.InstalledSoftware().Select(s => (IReadOnlyList<string>)[s])]);
    }
}

/// <summary>One-click diagnostic bundle (17I): system information, software, services, processes, network, event logs, ATM360 and XFS logs, health snapshot and vendor diagnostics.</summary>
public sealed class EvidenceCollectHandler(DiagnosticsContext ctx) : DiagnosticsHandler(ctx, "evidence.collect")
{
    private static readonly string[] Sources = ["WindowsApplication", "WindowsSystem", "Atm360", "Xfs"];

    protected override async Task<OutboundBundle> BuildAsync(HandlerContext c, CancellationToken ct)
    {
        var since = int.Parse(c.Parameters.GetValueOrDefault("sinceMinutes", "240"), CultureInfo.InvariantCulture);
        var query = new LogQuery(Ctx.Time.GetUtcNow().AddMinutes(-since), 20L * 1024 * 1024);
        var files = new List<BundleFile>();
        var notes = new List<string>();
        var redactions = 0;
        foreach (var name in Sources)
        {
            var src = Ctx.LogSources.FirstOrDefault(s => s.SourceName == name);
            if (src is null)
            {
                notes.Add($"Log source {name} is not configured on this agent.");
                continue;
            }

            var r = await src.CollectAsync(query, ct);
            files.AddRange(r.Files.Select(f => new BundleFile("logs/" + f.Name, f.Content, "log")));
            redactions += r.Redactions;
            notes.AddRange(r.Notes);
        }

        if (Ctx.Vendor is not null)
        {
            files.AddRange(await Ctx.Vendor.CollectAsync(query, ct));
        }
        else
        {
            notes.Add("No vendor diagnostics are configured on this agent.");
        }

        var health = await Ctx.Snapshots.CaptureAsync("health", ct);
        var sections = new List<ReportSection> { health };
        sections.AddRange(DeviceInventoryHandler.InventorySections(Ctx));
        var adapters = Ctx.System.Adapters().Select(a => (IReadOnlyList<string>)[a.Name, a.Status, string.Join(' ', a.Addresses), string.Join(' ', a.Gateways), string.Join(' ', a.Dns)]).ToList();
        sections.Add(new ReportSection("Network configuration", [], ["Adapter", "Status", "Addresses", "Gateways", "DNS"], adapters));
        var report = NewReport("ATM diagnostic bundle", c, sections, notes);
        return await OutputPackager.PackageAsync(Ctx, c, "evidence", "zip", report, files, redactions, notes, true, ct);
    }
}

public static class DiagnosticsHandlers
{
    /// <summary>All read-only handlers. Registered in <c>CommandHandlerRegistry</c>, which refuses any whose type is not in the catalogue or trips the prohibition guard.</summary>
    public static IReadOnlyList<ICommandHandler> Create(DiagnosticsContext ctx) =>
    [
        new LogsCollectHandler(ctx),
        new SnapshotHandler(ctx, "health.snapshot", "health"),
        new SnapshotHandler(ctx, "hardware.status.snapshot", "hardware"),
        new SnapshotHandler(ctx, "cash.status.snapshot", "cash"),
        new NetworkDiagnosticsHandler(ctx),
        new DeviceInventoryHandler(ctx),
        new EvidenceCollectHandler(ctx),
        new OsCommandHandler(ctx, "diag.hostname"),
        new OsCommandHandler(ctx, "diag.ipconfig"),
        new OsCommandHandler(ctx, "diag.systeminfo"),
        new OsCommandHandler(ctx, "diag.sc.query"),
        new OsCommandHandler(ctx, "diag.wmi"),
        new ProcessListHandler(ctx),
    ];
}
