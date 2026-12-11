namespace Atm360.Inventory;

/// <summary>Same values as <c>ref.DeviceClass</c>. Names describe the part, not what it handles.</summary>
public enum ComponentClass : byte
{
    CardUnit = 1,
    NoteUnit = 2,
    NoteRecycler = 3,
    ReceiptPrinter = 4,
    EntryDevice = 5,
    SensorsUnit = 6,
    Other = 7,
}

/// <summary>Same values as the <c>Kind</c> column of <c>fleet.SoftwareItem</c>.</summary>
public enum SoftwareKind : byte
{
    OperatingSystem = 1,
    Bios = 2,
    XfsManager = 3,
    ManagementEngine = 4,
    Agent = 5,
    Other = 6,
}

/// <summary>Same values as the <c>ChangeType</c> column of <c>fleet.InventoryChange</c>.</summary>
public enum InventoryChangeType : byte
{
    ComponentAdded = 1,
    ComponentRemoved = 2,
    SerialChanged = 3,
    FirmwareChanged = 4,
    SoftwareAdded = 5,
    SoftwareRemoved = 6,
    VersionChanged = 7,
}

/// <summary>A part as the platform reports it. There is deliberately nothing here about what the part holds or handles.</summary>
public sealed record ReportedComponent(ComponentClass Class, string LogicalName, string? Manufacturer, string? Model, string? SerialNumber, string? FirmwareVersion);

public sealed record ReportedSoftware(SoftwareKind Kind, string Name, string? Version);

/// <summary>Everything reported for one asset at one time.</summary>
public sealed record InventoryReport(Guid AssetId, DateTimeOffset CapturedUtc, IReadOnlyList<ReportedComponent> Components, IReadOnlyList<ReportedSoftware> Software);

public sealed record HardwareComponentRecord(Guid AssetId, ComponentClass Class, string LogicalName, string? Manufacturer, string? Model, string? SerialNumber, string? FirmwareVersion,
    DateTimeOffset FirstSeenUtc, DateTimeOffset LastSeenUtc, DateTimeOffset? RemovedUtc)
{
    public bool IsCurrent => RemovedUtc is null;
}

public sealed record SoftwareRecord(Guid AssetId, SoftwareKind Kind, string Name, string? Version, DateTimeOffset FirstSeenUtc, DateTimeOffset LastSeenUtc, DateTimeOffset? RemovedUtc)
{
    public bool IsCurrent => RemovedUtc is null;
}

public sealed record InventoryChange(Guid AssetId, DateTimeOffset AtUtc, InventoryChangeType Type, string Subject, string? OldValue, string? NewValue);

/// <summary>The new full state for one asset plus the changes that produced it.</summary>
public sealed record InventoryDiff(IReadOnlyList<HardwareComponentRecord> Hardware, IReadOnlyList<SoftwareRecord> Software, IReadOnlyList<InventoryChange> Changes);
