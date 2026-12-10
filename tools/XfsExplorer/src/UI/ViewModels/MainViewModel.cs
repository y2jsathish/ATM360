using System.Collections.ObjectModel;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Atm360.XfsExplorer.UI.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel(ExplorerSession session, ExplorerPaths paths)
    {
        Session = session;
        void Status(string s) => Ui.Post(() => StatusLine = s);
        Tabs =
        [
            new EnvironmentViewModel(session, Status),
            new LogicalServicesViewModel(session, Status),
            new DeviceStatusViewModel("Device Status", session, Status),
            new DeviceStatusViewModel("Cash Dispenser", session, Status, DeviceClassId.Cdm),
            new DeviceStatusViewModel("Card Reader", session, Status, DeviceClassId.Idc),
            new DeviceStatusViewModel("Printer", session, Status, DeviceClassId.Ptr),
            new DeviceStatusViewModel("PIN Pad", session, Status, DeviceClassId.Pin),
            new DeviceStatusViewModel("SIU", session, Status, DeviceClassId.Siu),
            new EventsViewModel(session, Status),
            new TraceViewModel(session, Status),
            new CertificationViewModel(session, Status),
            new ReportsViewModel(session, Status),
            new ToolsViewModel(),
            new SettingsViewModel(session, paths, Status),
        ];
        Selected = Tabs[0];
    }

    public ExplorerSession Session { get; }

    public IReadOnlyList<TabViewModel> Tabs { get; }

    [ObservableProperty]
    private TabViewModel _selected;

    [ObservableProperty]
    private string _statusLine = "Ready. Read-only mode: execute commands are blocked.";

    public string ReadOnlyBanner => "READ-ONLY  |  WFSGetInfo, WFSRegister, discovery and diagnostics only  |  Dispense, retract, capture, eject, PIN and financial operations are blocked";
}
