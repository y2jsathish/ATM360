using Atm360.Xfs.Platform.Registry;
using System.Text;
using Atm360.Xfs;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics.Certification;
using Atm360.XfsExplorer.Reporting;
using Atm360.XfsExplorer.Storage;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Diagnostics;

public sealed record ExportedFile(string Path, string Kind);

/// <summary>
/// The application service behind every tab. Owns the XFS host, connectivity, event monitor, trace and storage for one visit to an ATM,
/// so the WPF layer is only bindings and the whole workflow can be tested without a UI.
/// </summary>
public sealed class ExplorerSession : IAsyncDisposable
{
    public const string ToolVersion = "1.3.0";

    private readonly IXfsRegistryReader _registry;
    private readonly IFileProbe _files;
    private readonly IModuleLister _modules;
    private readonly MachineFacts _machine;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly List<StatusCapture> _statuses = [];
    private readonly List<LogicalServiceInfo> _services = [];

    public ExplorerSession(ExplorerXfsHost host, IXfsRegistryReader registry, IFileProbe files, IModuleLister modules, ExplorerStore store,
        MachineFacts? machine = null, TimeProvider? time = null, IMemoryProbe? probe = null)
    {
        Host = host;
        _registry = registry;
        _files = files;
        _modules = modules;
        Store = store;
        _machine = machine ?? MachineFacts.Current();
        _time = time ?? TimeProvider.System;
        Connectivity = new ConnectivityService(host, _time);
        Trace = new TraceRecorder(_time);
        Reader = new StatusReader(probe, null, _time);
        Events = new EventMonitor(host.Dispatcher, ResolveHandle, _time);
        SessionId = store.StartSession(_machine.MachineName, ToolVersion, _time.GetUtcNow());
        Trace.Attach(Connectivity);
        Trace.Attach(Events);
        Connectivity.StateChanged += (_, c) =>
        {
            if (c.State != ConnectionState.Busy)
            {
                Store.SaveConnection(SessionId, c);
            }
        };
        Trace.EntryRecorded += t => Store.SaveTrace(SessionId, t);
        Events.EventReceived += e => Store.SaveEvent(SessionId, e);
        Events.Start();
    }

    public ExplorerXfsHost Host { get; }

    public ExplorerStore Store { get; }

    public ConnectivityService Connectivity { get; }

    public TraceRecorder Trace { get; }

    public StatusReader Reader { get; }

    public EventMonitor Events { get; }

    public long SessionId { get; }

    public EnvironmentSnapshot? Environment { get; private set; }

    public LabEnvironmentInput Lab { get; set; } = new(null, null, null, null);

    public string Tester { get; set; } = System.Environment.UserName;

    /// <summary>The vendor profile resolved by the last environment capture (Generic before the first one).</summary>
    public Atm360.Xfs.Platform.Profiles.IXfsVendorProfile Profile { get; private set; } = Atm360.Xfs.Platform.Profiles.XfsVendorProfiles.Generic;

    public EnvironmentDiscoveryOptions DiscoveryOptions { get; } = new();

    public CertificationRun? LastCertification { get; private set; }

    public IReadOnlyList<LogicalServiceInfo> Services
    {
        get
        {
            lock (_gate)
            {
                return [.. _services];
            }
        }
    }

    private readonly List<LogicalServiceInfo> _manualServices = [];

    /// <summary>
    /// Adds a logical service name typed by the operator, for machines (some ProBase images) where the names are not
    /// under LOGICAL_SERVICES. It is only a name to pass to WFSOpen; the read-only guard applies to it like any other.
    /// </summary>
    public LogicalServiceInfo AddManualService(string logicalName, DeviceClassId deviceClass)
    {
        var name = (logicalName ?? string.Empty).Trim();
        if (name.Length == 0 || name.Length > 64 || name.Any(char.IsControl))
        {
            throw new ArgumentException("Enter a logical service name (1 to 64 characters).", nameof(logicalName));
        }

        var info = new LogicalServiceInfo(name, deviceClass, DeviceClasses.ShortName(deviceClass), string.Empty, null, null, "manual");
        lock (_gate)
        {
            _services.RemoveAll(s => string.Equals(s.LogicalName, name, StringComparison.OrdinalIgnoreCase));
            _manualServices.RemoveAll(s => string.Equals(s.LogicalName, name, StringComparison.OrdinalIgnoreCase));
            _services.Add(info);
            _manualServices.Add(info);
        }

        Trace.Record(TraceKind.Note, null, $"Manual logical service added: {name} ({DeviceClasses.ShortName(deviceClass)}).");
        return info;
    }

    public IReadOnlyList<StatusCapture> Statuses
    {
        get
        {
            lock (_gate)
            {
                return [.. _statuses];
            }
        }
    }

    public EnvironmentSnapshot CaptureEnvironment()
    {
        var snap = new EnvironmentDiscovery(_registry, _files, _modules, _machine, _time, () => Host is not null && XfsLoadable()).Capture(DiscoveryOptions, Host.Manager.ManagerVersion?.Version.ToString());
        Environment = snap;
        lock (_gate)
        {
            _services.Clear();
            _services.AddRange(EnvironmentDiscovery.LogicalServices(snap));
            foreach (var manual in _manualServices.Where(m => _services.All(s => !string.Equals(s.LogicalName, m.LogicalName, StringComparison.OrdinalIgnoreCase))))
            {
                _services.Add(manual);
            }
        }

        Profile = Atm360.Xfs.Platform.Profiles.XfsVendorProfiles.ByDisplayName(snap.DetectedVendor);
        Reader.UseVendor(Profile.Vendor);
        Host.Profile = Profile;

        Store.SaveSnapshot(SessionId, snap);
        Trace.Record(TraceKind.Note, null, $"Environment captured: {snap.Warnings.Count} warning(s), {Services.Count} logical service(s).");
        return snap;
    }

    private static bool XfsLoadable() => OperatingSystem.IsWindows() && Atm360.Xfs.Native.XfsLibraryResolver.IsAvailable();

    public async Task<ConnectionInfo> ConnectAsync(string logicalName, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var info = await Connectivity.ConnectAsync(Find(logicalName), timeout, ct).ConfigureAwait(false);
        NoteNegotiation(info);
        return info;
    }

    private void NoteNegotiation(ConnectionInfo info)
    {
        if (info.State == ConnectionState.Connected && Host.NegotiatedVersions.TryGetValue(info.LogicalName, out var range))
        {
            Trace.Record(TraceKind.Note, info.LogicalName, $"WFSOpen accepted the version range {range}.");
        }
    }

    public async Task ConnectAllAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        foreach (var s in Services.Where(s => s.DeviceClass != DeviceClassId.Unknown))
        {
            NoteNegotiation(await Connectivity.ConnectAsync(s, timeout, ct).ConfigureAwait(false));
        }
    }

    public Task<ConnectionInfo> ReconnectAsync(string logicalName, TimeSpan? timeout = null, CancellationToken ct = default) =>
        Connectivity.ReconnectAsync(Find(logicalName), timeout, ct);

    public Task<ConnectionInfo?> DisconnectAsync(string logicalName, CancellationToken ct = default) => Connectivity.DisconnectAsync(logicalName, ct);

    /// <summary>WFSGetInfo status of one connected service (and the cash unit list for a CDM). Stored and traced.</summary>
    public async Task<IReadOnlyList<StatusCapture>> ReadStatusAsync(string logicalName, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var session = Connectivity.GetSession(logicalName) ?? throw new InvalidOperationException($"{logicalName} is not connected.");
        var cls = Find(logicalName).DeviceClass;
        var captures = new List<StatusCapture> { await Reader.ReadStatusAsync(session, cls, timeout, ct).ConfigureAwait(false) };
        if (cls == DeviceClassId.Cdm)
        {
            captures.Add(await Reader.ReadCashUnitsAsync(session, timeout, ct).ConfigureAwait(false));
        }

        foreach (var c in captures)
        {
            lock (_gate)
            {
                _statuses.Add(c);
            }

            Trace.RecordStatus(c);
            _ = Store.SaveStatus(SessionId, c);
        }

        return captures;
    }

    /// <summary>The last CIM cash-unit capture (and its comparison with DN native values), exported with the evidence set.</summary>
    public CimCashUnitCaptureResult? LastCimCashUnits { get; private set; }

    /// <summary>Inventory-only view of the last CIM capture (logical numbers and physical ids, no DN native values needed). Null until <see cref="CaptureCimInventoryAsync"/> runs.</summary>
    public CimInventory? LastCimInventory { get; private set; }

    /// <summary>One read-only WFSGetInfo (WFS_INF_CIM_CASH_UNIT_INFO), then the inventory view. Needs verified definitions; no comparison file.</summary>
    public async Task<CimInventory> CaptureCimInventoryAsync(string logicalName, CimDefinitions definitions, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        var result = await CaptureCimCashUnitsAsync(logicalName, definitions, null, timeout, ct).ConfigureAwait(false);
        LastCimInventory = CimInventoryBuilder.Build(result, definitions, ToolVersion);
        return LastCimInventory;
    }

    public IReadOnlyList<ComparisonRow>? LastCimComparison { get; private set; }

    /// <summary>
    /// Read-only CIM cash-unit information capture on a connected CIM service. <paramref name="definitions"/> is the lab-supplied, source-attributed
    /// definitions file; without it no query is sent. <paramref name="dnNative"/> are the values read from the DN native tool, for the comparison.
    /// </summary>
    public async Task<CimCashUnitCaptureResult> CaptureCimCashUnitsAsync(string logicalName, CimDefinitions? definitions, IReadOnlyList<DnNativeUnit>? dnNative = null,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var session = Connectivity.GetSession(logicalName) ?? throw new InvalidOperationException($"{logicalName} is not connected.");
        var result = await CimCashUnitCapture.CaptureAsync(session, logicalName, definitions, Reader.Probe, timeout, null, ct).ConfigureAwait(false);
        LastCimCashUnits = result;
        LastCimComparison = dnNative is { Count: > 0 } ? DnNativeComparison.Compare(result.Units, dnNative) : null;
        Trace.Record(TraceKind.Note, logicalName, $"CIM cash-unit capture: {result.Status}, {result.Units.Count} unit(s), {result.Diagnostics.Count} diagnostic(s).");
        return result;
    }

    public async Task ReadAllStatusAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        foreach (var c in Connectivity.Connections.Where(c => c.State == ConnectionState.Connected))
        {
            _ = await ReadStatusAsync(c.LogicalName, timeout, ct).ConfigureAwait(false);
        }
    }

    private CancellationTokenSource? _watch;

    public bool Watching => _watch is not null;

    /// <summary>Device classes whose changes matter in the field and that the XFS manager does not push on this DN (card reader) or may not.</summary>
    private static readonly DeviceClassId[] Watched = [DeviceClassId.Idc, DeviceClassId.Cdm, DeviceClassId.Cim, DeviceClassId.Siu, DeviceClassId.Ptr];

    /// <summary>
    /// Polls the status of the connected card reader, dispenser, acceptor, sensors and printer (WFSGetInfo, read-only) and publishes every
    /// change as an event named STATUS_CHANGE. A read that did not change is neither stored nor traced, so a long watch stays small.
    /// </summary>
    public void StartWatch(TimeSpan? interval = null)
    {
        if (_watch is not null)
        {
            return;
        }

        var every = interval ?? TimeSpan.FromSeconds(1);
        var cts = new CancellationTokenSource();
        _watch = cts;
        Trace.Record(TraceKind.Note, null, $"Watch started: polling status every {every.TotalSeconds:0.#} s; changes appear as STATUS_CHANGE events.");
        _ = Task.Run(() => WatchLoopAsync(every, cts.Token));
    }

    public void StopWatch()
    {
        var cts = Interlocked.Exchange(ref _watch, null);
        if (cts is null)
        {
            return;
        }

        cts.Cancel();
        cts.Dispose();
        Trace.Record(TraceKind.Note, null, "Watch stopped.");
    }

    private async Task WatchLoopAsync(TimeSpan every, CancellationToken ct)
    {
        var last = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        while (!ct.IsCancellationRequested)
        {
            foreach (var c in Connectivity.Connections.Where(c => c.State == ConnectionState.Connected && Array.IndexOf(Watched, c.DeviceClass) >= 0))
            {
                try
                {
                    var session = Connectivity.GetSession(c.LogicalName);
                    if (session is null)
                    {
                        continue;
                    }

                    // a CDM also gets its cash unit list read (WFSGetInfo only), so unit counts and states are watched and exported too
                    var captures = new List<(string Key, StatusCapture Capture)> { (c.LogicalName, await Reader.ReadStatusAsync(session, c.DeviceClass, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false)) };
                    if (c.DeviceClass == DeviceClassId.Cdm)
                    {
                        captures.Add((c.LogicalName + "#units", await Reader.ReadCashUnitsAsync(session, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false)));
                    }

                    foreach (var (key, capture) in captures)
                    {
                        var now = StatusChangeDetector.Flatten(capture);
                        var changes = last.TryGetValue(key, out var before) ? StatusChangeDetector.Diff(before, now) : null;
                        last[key] = now;
                        if (changes is { Count: 0 })
                        {
                            continue;
                        }

                        lock (_gate)
                        {
                            _statuses.Add(capture);
                        }

                        Trace.RecordStatus(capture);
                        _ = Store.SaveStatus(SessionId, capture);
                        var name = changes is null ? "STATUS_BASELINE" : "STATUS_CHANGE";
                        var data = changes is null ? string.Join("; ", now.Where(kv => !kv.Key.StartsWith("extra.", StringComparison.Ordinal)).Select(kv => $"{kv.Key}={kv.Value}")) : string.Join("; ", changes);
                        var severity = changes is null ? Severity.Info : capture.Health == HealthColor.Red ? Severity.Error : capture.Health == HealthColor.Amber ? Severity.Warning : Severity.Info;
                        Events.Publish(seq => new ExplorerEvent(seq, _time.GetUtcNow(), c.LogicalName, c.DeviceClass, ExplorerEventClass.Diagnostic, 0, name, data, severity, 0));
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Trace.Record(TraceKind.Note, c.LogicalName, $"Watch read failed: {ex.Message}");
                }
            }

            try
            {
                await Task.Delay(every, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>What the last <see cref="StartEventsAsync"/> established, for the report and the Events tab.</summary>
    public string? EventDiagnostics { get; private set; }

    private readonly HashSet<string> _registered = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Live counters that separate "the manager never posted anything" from "it posted but nothing was delivered".</summary>
    public string EventStatistics()
    {
        var d = Host.Dispatcher.GetStatistics();
        var pumpText = "pump counters unavailable";
        if (OperatingSystem.IsWindows() && Host.Pump is Atm360.Xfs.Native.Win32MessagePump win)
        {
            var counts = win.MessageCounts;
            pumpText = counts.Count == 0
                ? "window received NO XFS messages"
                : "window received " + string.Join(", ", counts.OrderBy(c => c.Key).Select(c => $"WM_USER+{c.Key - 0x400}: {c.Value}"));
        }

        return $"{pumpText}; dispatcher received {d.Received}, delivered {d.Delivered}, decoder failures {d.DecoderFailures}; {Events.Snapshot().Count} events in the list; registered services: {_registered.Count}.";
    }

    /// <summary>
    /// WFSRegister for all event classes on a connected service (read-only). Also proves that the window and message loop work
    /// (a private message posted to our own window) and records the window mode, so a silent Events tab can be told apart from
    /// a broken pump.
    /// </summary>
    public async Task StartEventsAsync(string logicalName, CancellationToken ct = default)
    {
        var session = Connectivity.GetSession(logicalName) ?? throw new InvalidOperationException($"{logicalName} is not connected.");
        if (_registered.Contains(logicalName))
        {
            return; // already registered; a second WFSRegister would only duplicate every event
        }

        var pump = Host.Pump;
        var window = pump.WindowHandle;
        string mode = "unknown";
        string loop = "not checked";
        if (OperatingSystem.IsWindows() && pump is Atm360.Xfs.Native.Win32MessagePump win)
        {
            mode = win.IsMessageOnly ? "message-only" : "hidden top-level";
            loop = win.SelfTest(TimeSpan.FromSeconds(2)) ? "self-test message handled" : "SELF-TEST FAILED (window did not handle a posted message)";
        }

        await EventMonitor.RegisterAsync(session, Atm360.Xfs.XfsEventClass.All, ct).ConfigureAwait(false);
        _ = _registered.Add(logicalName);
        EventDiagnostics = $"WFSRegister ok for {logicalName}; event window 0x{window:X} ({mode}); message loop: {loop}. If no event ever arrives, restart with ATM360_XFS_WINDOW=messageonly to compare.";
        Trace.Record(TraceKind.Note, logicalName, EventDiagnostics);
    }

    public CertificationInput BuildCertificationInput() => new(
        Environment ?? CaptureEnvironment(), Connectivity.Connections, Statuses, Lab, Tester);

    public CertificationRun RunCertification()
    {
        var run = new CertificationEngine(_time).Run(BuildCertificationInput());
        LastCertification = run;
        foreach (var r in run.Results)
        {
            Store.SaveCertResult(SessionId, run.At, r.CaseId, null, r.Outcome.ToString(), r.Detail);
        }

        Trace.Record(TraceKind.Note, null, $"Certification checks: {run.Passed} pass, {run.Failed} fail, {run.Manual} manual.");
        return run;
    }

    public ReportInput BuildReportInput() => new(Environment ?? CaptureEnvironment(), Connectivity.Connections, Statuses, Events.Snapshot(), Host.Audit.Snapshot(), ToolVersion);

    public IReadOnlyList<ChecklistItem> RunDnChecklist() => new DnProBaseValidator(_registry).Validate(Environment ?? CaptureEnvironment(), Connectivity.Connections, Statuses);

    public CompatibilityReport CheckCompatibility() => CompatibilityChecker.Check(Statuses, Events.Snapshot());

    /// <summary>Writes the full evidence set into <paramref name="folder"/> and returns what was written.</summary>
    public IReadOnlyList<ExportedFile> Export(string folder, string vendorFolder = "DN")
    {
        _ = Directory.CreateDirectory(folder);
        Trace.Record(TraceKind.Note, null, "Event statistics at export: " + EventStatistics());
        var written = new List<ExportedFile>();
        var input = BuildReportInput();

        void Put(string name, string kind, string text)
        {
            var path = Path.Combine(folder, name);
            File.WriteAllText(path, text, new UTF8Encoding(false));
            written.Add(new ExportedFile(path, kind));
        }

        var trace = Trace.Snapshot();
        var package = ReportBuilder.Package(input, trace);
        var pkgPath = Path.Combine(folder, "XfsExplorerPackage.zip");
        File.WriteAllBytes(pkgPath, package);
        written.Add(new ExportedFile(pkgPath, "package"));
        var tracePath = Path.Combine(folder, "XfsTrace.zip");
        File.WriteAllBytes(tracePath, TraceExporter.TraceZip(trace, input.Events, input.SafetyAudit));
        written.Add(new ExportedFile(tracePath, "XfsTrace"));

        var run = LastCertification ?? RunCertification();
        var cin = BuildCertificationInput();
        Put("CertificationReport.md", "report", CertificationEngine.ReportMarkdown(run, cin));
        Put("CertificationReport.json", "report", CertificationEngine.ReportJson(run, cin));
        Put("CertificationReport.csv", "report", CertificationEngine.ReportCsv(run));
        Put("ResultsMatrix.csv", "report", CertificationEngine.ResultsMatrixCsv(run));
        Put("DnProBaseChecklist.md", "report", DnProBaseValidator.Markdown(RunDnChecklist()));
        Put("CompatibilityReport.md", "report", CompatibilityChecker.Markdown(CheckCompatibility()));
        Put("CapabilityMatrix.csv", "report", ReportBuilder.CapabilityCsv(input));
        if (LastCimCashUnits is { } cim)
        {
            Put("CimCashUnits.json", "cim", CimCashUnitExport.ToJson(cim, LastCimComparison));
            Put("CimCashUnits.md", "report", CimCashUnitExport.ToMarkdown(cim, LastCimComparison));
            if (LastCimInventory is { } inventory)
            {
                Put("CIMLogicalUnits.json", "cim", CimInventoryExport.ToJson(inventory));
                Put("CIMLogicalUnits.txt", "report", CimInventoryExport.ToText(inventory));
            }
        }

        var evidence = new List<EvidenceFile>
        {
            CertificationEngine.Hash("XfsTrace.zip", "XfsTrace", File.ReadAllBytes(tracePath)),
            CertificationEngine.Hash("XfsExplorerPackage.zip", "DeviceSnapshot", package),
        };
        Put("LabFragment.json", "lab", CertificationEngine.LabFragmentJson(run, vendorFolder, evidence));
        Trace.Record(TraceKind.Note, null, $"Exported {written.Count} file(s) to {folder}.");
        return written;
    }

    public async ValueTask DisposeAsync()
    {
        Events.Dispose();
        await Connectivity.DisposeAsync().ConfigureAwait(false);
        Store.EndSession(SessionId, _time.GetUtcNow());
        await Host.DisposeAsync().ConfigureAwait(false);
    }

    private LogicalServiceInfo Find(string name) =>
        Services.FirstOrDefault(s => string.Equals(s.LogicalName, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"Unknown logical service '{name}'. Capture the environment first.");

    private (string Name, DeviceClassId Class) ResolveHandle(ushort handle)
    {
        foreach (var c in Connectivity.Connections)
        {
            if (c.ServiceHandle == handle)
            {
                return (c.LogicalName, c.DeviceClass);
            }
        }

        return ($"h{handle}", DeviceClassId.Unknown);
    }
}
