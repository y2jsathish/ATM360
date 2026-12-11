using System.Collections.ObjectModel;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics;
using Atm360.XfsExplorer.Reporting;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Atm360.XfsExplorer.UI.ViewModels;

public sealed partial class EnvironmentViewModel(ExplorerSession session, Action<string> status) : TabViewModel("Environment")
{
    [ObservableProperty]
    private string _summary = "Press Capture to read this machine's XFS environment.";

    public ObservableCollection<string> Warnings { get; } = [];

    public ObservableCollection<XfsRegistryView> Registry { get; } = [];

    [RelayCommand]
    private void Capture()
    {
        var snap = session.CaptureEnvironment();
        var input = session.BuildReportInput();
        Summary = ReportBuilder.EnvironmentMarkdown(input);
        Warnings.Clear();
        foreach (var w in snap.Warnings)
        {
            Warnings.Add(w);
        }

        Registry.Clear();
        foreach (var v in snap.Registry)
        {
            Registry.Add(v);
        }

        status($"Environment captured: {session.Services.Count} logical service(s), {snap.Warnings.Count} warning(s).");
    }
}

public sealed partial class ServiceRowViewModel(LogicalServiceInfo info) : ObservableObject
{
    public LogicalServiceInfo Info { get; } = info;

    public string Name => Info.LogicalName;

    public string Class => Info.DeviceClass == DeviceClassId.Unknown ? $"? ({Info.ClassText})" : DeviceClasses.ShortName(Info.DeviceClass);

    public string Provider => Info.ProviderName;

    [ObservableProperty]
    private ConnectionState _state = ConnectionState.Disconnected;

    [ObservableProperty]
    private string _detail = string.Empty;
}

public sealed partial class LogicalServicesViewModel : TabViewModel
{
    private readonly ExplorerSession _session;
    private readonly Action<string> _status;

    public LogicalServicesViewModel(ExplorerSession session, Action<string> status)
        : base("Logical Services")
    {
        _session = session;
        _status = status;
        session.Connectivity.StateChanged += (_, c) => Ui.Post(() =>
        {
            var row = Rows.FirstOrDefault(r => string.Equals(r.Name, c.LogicalName, StringComparison.OrdinalIgnoreCase));
            if (row is not null)
            {
                row.State = c.State;
                row.Detail = c.State switch
                {
                    ConnectionState.Connected => $"handle {c.ServiceHandle}, service {c.ServiceVersion}, SPI {c.SpiVersion}, opened in {c.OpenElapsedMs} ms",
                    ConnectionState.Error => $"{c.LastError} (result {c.LastResultCode})",
                    _ => string.Empty,
                };
            }
        });
    }

    public ObservableCollection<ServiceRowViewModel> Rows { get; } = [];

    public IReadOnlyList<DeviceClassId> ManualClasses { get; } = [DeviceClassId.Cdm, DeviceClassId.Idc, DeviceClassId.Ptr, DeviceClassId.Pin, DeviceClassId.Siu, DeviceClassId.Cim];

    [ObservableProperty]
    private string _manualName = string.Empty;

    [ObservableProperty]
    private DeviceClassId _manualClass = DeviceClassId.Cdm;

    [RelayCommand]
    private void AddManual()
    {
        try
        {
            _ = _session.AddManualService(ManualName, ManualClass);
            Reload();
            _status($"Added logical service '{ManualName.Trim()}' ({DeviceClasses.ShortName(ManualClass)}). Select it and press Connect.");
            ManualName = string.Empty;
        }
        catch (ArgumentException ex)
        {
            _status(ex.Message);
        }
    }

    [ObservableProperty]
    private ServiceRowViewModel? _selected;

    [RelayCommand]
    private void Reload()
    {
        Rows.Clear();
        foreach (var s in _session.Services)
        {
            Rows.Add(new ServiceRowViewModel(s));
        }
    }

    [RelayCommand]
    private async Task ConnectAllAsync()
    {
        if (Rows.Count == 0)
        {
            Reload();
        }

        await _session.ConnectAllAsync();
        _status($"{_session.Connectivity.Connections.Count(c => c.State == ConnectionState.Connected)} of {Rows.Count} service(s) connected.");
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (Selected is not null)
        {
            _ = await _session.ConnectAsync(Selected.Name);
        }
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        if (Selected is not null)
        {
            _ = await _session.DisconnectAsync(Selected.Name);
        }
    }

    [RelayCommand]
    private async Task ReconnectAsync()
    {
        if (Selected is not null)
        {
            _ = await _session.ReconnectAsync(Selected.Name);
        }
    }
}

public sealed partial class DeviceStatusViewModel(string title, ExplorerSession session, Action<string> status, DeviceClassId? only = null) : TabViewModel(title)
{
    public ObservableCollection<StatusCapture> Captures { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RawView), nameof(ParsedView), nameof(JsonView), nameof(HexView))]
    private StatusCapture? _selected;

    public string RawView => Selected?.Raw is { } r
        ? $"RequestId {r.RequestId}  hService {r.ServiceHandle}  hResult {r.ResultCode}  cmd/event {r.CommandOrEventId}  lpBuffer 0x{r.BufferAddress:X}  captured {r.BufferBytesCaptured} bytes" + (r.BufferNote is null ? string.Empty : "\n" + r.BufferNote)
        : Selected?.ErrorText ?? string.Empty;

    public string ParsedView => Selected is null ? string.Empty : string.Join('\n', Selected.Fields.Select(kv => $"{kv.Key}: {kv.Value}"));

    public string JsonView => Selected?.ParsedJson ?? "(no decoder for this class, or the read failed)";

    public string HexView => Selected?.Raw?.BufferHex ?? string.Empty;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var targets = session.Connectivity.Connections.Where(c => c.State == ConnectionState.Connected && (only is null || c.DeviceClass == only)).ToList();
        if (targets.Count == 0)
        {
            status(only is null ? "No service is connected." : $"No {DeviceClasses.ShortName(only.Value)} service is connected.");
            return;
        }

        foreach (var c in targets)
        {
            foreach (var capture in await session.ReadStatusAsync(c.LogicalName))
            {
                Captures.Add(capture);
                Selected = capture;
            }
        }

        status($"Read status of {targets.Count} service(s).");
    }
}
