using System.IO;
using System.Collections.ObjectModel;
using System.Text;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics;
using Atm360.XfsExplorer.Diagnostics.Certification;
using Atm360.XfsExplorer.Diagnostics.Tools;
using Atm360.XfsExplorer.Reporting;
using Atm360.XfsExplorer.XFS;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Atm360.XfsExplorer.UI.ViewModels;

public sealed partial class EventsViewModel : TabViewModel
{
    private readonly ExplorerSession _session;
    private readonly Action<string> _status;

    public EventsViewModel(ExplorerSession session, Action<string> status)
        : base("Events")
    {
        _session = session;
        _status = status;
        session.Events.EventReceived += e => Ui.Post(() =>
        {
            if (Filter().Matches(e))
            {
                Items.Add(e);
            }
        });
    }

    public ObservableCollection<ExplorerEvent> Items { get; } = [];

    [ObservableProperty]
    private string _search = string.Empty;

    [ObservableProperty]
    private bool _errorsOnly;

    [ObservableProperty]
    private bool _paused;

    private EventFilter Filter() => new(null, null, ErrorsOnly ? Severity.Warning : null, string.IsNullOrWhiteSpace(Search) ? null : Search);

    [RelayCommand]
    private void ApplyFilter()
    {
        Items.Clear();
        foreach (var e in _session.Events.Snapshot(Filter()))
        {
            Items.Add(e);
        }
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        foreach (var c in _session.Connectivity.Connections.Where(c => c.State == ConnectionState.Connected))
        {
            await _session.StartEventsAsync(c.LogicalName);
        }

        _status("Registered for events on all connected services.");
    }

    [ObservableProperty]
    private bool _watching;

    [RelayCommand]
    private void ToggleWatch()
    {
        if (_session.Watching)
        {
            _session.StopWatch();
        }
        else
        {
            _session.StartWatch();
        }

        Watching = _session.Watching;
        _status(Watching ? "Watching: status of card reader, dispenser, acceptor, sensors and printer is read every second; changes appear as STATUS_CHANGE." : "Watch stopped.");
    }

    [RelayCommand]
    private void TogglePause()
    {
        if (_session.Events.Paused)
        {
            _session.Events.Resume();
        }
        else
        {
            _session.Events.Pause();
        }

        Paused = _session.Events.Paused;
        _status(Paused ? "Paused: new events are held, not lost." : "Resumed.");
    }

    [RelayCommand]
    private void Clear()
    {
        _session.Events.Clear();
        Items.Clear();
    }
}

public sealed partial class TraceViewModel(ExplorerSession session, Action<string> status) : TabViewModel("Trace Viewer")
{
    public ObservableCollection<TraceEntry> Entries { get; } = [];

    [ObservableProperty]
    private TraceEntry? _selected;

    [RelayCommand]
    private void Refresh()
    {
        Entries.Clear();
        foreach (var e in session.Trace.Snapshot())
        {
            Entries.Add(e);
        }

        status($"{Entries.Count} trace entries ({session.Trace.Discarded} discarded by the size limit).");
    }
}

public sealed partial class CertificationViewModel(ExplorerSession session, Action<string> status) : TabViewModel("Certification")
{
    [ObservableProperty]
    private string _atmModel = string.Empty;

    [ObservableProperty]
    private string _firmware = string.Empty;

    [ObservableProperty]
    private string _atm360Build = string.Empty;

    [ObservableProperty]
    private string _expectedVendor = "DN";

    [ObservableProperty]
    private string _tester = System.Environment.UserName;

    [ObservableProperty]
    private string _summary = "Not run yet. These are observations, not a certification verdict.";

    [ObservableProperty]
    private string _compatibility = string.Empty;

    public ObservableCollection<CheckResult> Results { get; } = [];

    public ObservableCollection<ChecklistItem> DnChecklist { get; } = [];

    public ObservableCollection<WizardStep> Steps { get; } = [];

    [RelayCommand]
    private void Run()
    {
        session.Tester = Tester;
        session.Lab = new LabEnvironmentInput(Nullable(AtmModel), Nullable(Firmware), Nullable(Atm360Build), Nullable(ExpectedVendor));
        var run = session.RunCertification();
        Results.Clear();
        foreach (var r in run.Results)
        {
            Results.Add(r);
        }

        DnChecklist.Clear();
        foreach (var i in session.RunDnChecklist())
        {
            DnChecklist.Add(i);
        }

        Compatibility = CompatibilityChecker.Markdown(session.CheckCompatibility());
        Steps.Clear();
        foreach (var s in Wizards.VendorCertification(session.BuildCertificationInput(), true, false))
        {
            Steps.Add(s);
        }

        Summary = $"{run.Passed} pass, {run.Failed} fail, {run.Manual} manual. Observations only; the lab lead records the case results.";
        status(Summary);
    }

    private static string? Nullable(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public sealed partial class ReportsViewModel(ExplorerSession session, Action<string> status) : TabViewModel("Reports")
{
    [ObservableProperty]
    private string _folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ATM360", "XfsExplorer", "exports");

    [ObservableProperty]
    private string _vendorFolder = "DN";

    public ObservableCollection<ExportedFile> Files { get; } = [];

    [RelayCommand]
    private void Export()
    {
        var target = Path.Combine(Folder, $"{session.Environment?.MachineName ?? "atm"}-{DateTime.Now:yyyyMMdd-HHmmss}");
        Files.Clear();
        foreach (var f in session.Export(target, VendorFolder))
        {
            Files.Add(f);
        }

        status($"Exported {Files.Count} files to {target}");
    }
}

public sealed partial class SettingsViewModel(ExplorerSession session, ExplorerPaths paths, Action<string> status) : TabViewModel("Settings")
{
    [ObservableProperty]
    private string _xfsDllOverride = string.Empty;

    [ObservableProperty]
    private int _retentionDays = 90;

    public string DatabasePath => paths.Database;

    public string LogFolder => paths.Logs;

    public string Safety => "READ-ONLY. Allowed: " + string.Join(", ", ReadOnlyPolicy.AllowedOperations.Select(o => o.ToString())) + ". All command (execute) operations are blocked.";

    [RelayCommand]
    private void ApplyDllOverride()
    {
        session.DiscoveryOptions.XfsDllOverride = string.IsNullOrWhiteSpace(XfsDllOverride) ? null : XfsDllOverride.Trim();
        status("XFS DLL path updated for discovery. Restart the Explorer to load a different msxfs.dll.");
    }

    [RelayCommand]
    private void ApplyRetention()
    {
        var removed = session.Store.ApplyRetention(new Atm360.XfsExplorer.Storage.RetentionPolicy(RetentionDays), DateTimeOffset.UtcNow);
        status($"Retention applied: {removed} old session(s) removed.");
    }
}

public sealed partial class ToolsViewModel : TabViewModel
{
    private readonly MemoryInspector _memory = new(MemoryProbes.CreateDefault());

    public ToolsViewModel()
        : base("Tools")
    {
        Layout = StructureInspector.WfsResultLayout;
    }

    [ObservableProperty]
    private string _errorCode = "-43";

    [ObservableProperty]
    private string _errorResult = string.Empty;

    [ObservableProperty]
    private string _hexInput = string.Empty;

    [ObservableProperty]
    private string _layout = string.Empty;

    [ObservableProperty]
    private string _inspectResult = string.Empty;

    [ObservableProperty]
    private string _address = string.Empty;

    [ObservableProperty]
    private string _memoryResult = string.Empty;

    [RelayCommand]
    private void DecodeError()
    {
        if (!int.TryParse(ErrorCode.Trim(), out var code))
        {
            ErrorResult = "Enter an integer XFS result code, for example -43.";
            return;
        }

        var d = XfsErrorDecoder.Decode(code);
        ErrorResult = $"{d.Code}: {d.Name}\n{d.Description}\nKind: {d.Kind}";
    }

    [RelayCommand]
    private void Inspect()
    {
        try
        {
            var bytes = HexParser.Parse(HexInput);
            var sb = new StringBuilder($"{bytes.Length} bytes\n");
            foreach (var f in StructureInspector.Decode(bytes, StructureInspector.ParseLayout(Layout)))
            {
                _ = sb.AppendLine($"@{f.Offset,4}  {f.Name,-20} {f.Type,-8} {f.Value}   [{f.Hex}]");
            }

            if (bytes.Length > 0)
            {
                var v = BufferInspector.At(bytes, 0);
                _ = sb.AppendLine($"\nAt offset 0: u8 {v.U8}, u16 {v.U16}, u32 {v.U32}, ascii \"{v.Ascii}\"");
            }

            InspectResult = sb.ToString();
        }
        catch (FormatException ex)
        {
            InspectResult = ex.Message;
        }
    }

    [RelayCommand]
    private void ReadMemory()
    {
        var text = Address.Trim();
        var parsed = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber, null, out var a) ? (ulong?)a : null
            : ulong.TryParse(text, out var b) ? b : null;
        if (parsed is null)
        {
            MemoryResult = "Enter an address such as 0x7FF61234.";
            return;
        }

        var info = _memory.Inspect(parsed.Value);
        var bytes = _memory.Read(parsed.Value, 256);
        MemoryResult = $"{info.Class}: {info.Note}\n" + (bytes is null ? string.Empty : Hex.Format(bytes));
    }
}

/// <summary>Where the Explorer keeps its files.</summary>
public sealed record ExplorerPaths(string Root, string Database, string Logs);
