using System.Text.Json;
using System.Text.Json.Serialization;
using Atm360.Devices;

namespace Atm360.VendorCertification;

public enum CertDevice
{
    CardReader,
    CashDispenser,
    Recycler,
    Printer,
    PinPad,
    Siu,
    BarcodeReader,
    Camera,
    Deposit,
}

public enum Outcome
{
    NotRun,
    Pass,
    Fail,
    Blocked,
    NotApplicable,
}

/// <summary>How much of the device ATM360 monitors today. Barcode reader and camera are not monitored: their cases certify only that the agent is not disturbed.</summary>
public enum MonitorSupport
{
    Full,
    Partial,
    NotMonitored,
}

public enum Severity
{
    Critical,
    Major,
    Minor,
}

public enum EvidenceKind
{
    XfsTrace,
    AgentLog,
    ApiCapture,
    Screenshot,
    DeviceSnapshot,
}

public enum CapabilityState
{
    Unconfirmed,
    Confirmed,
    NotSupported,
}

public enum Verdict
{
    NotCertified,
    Conditional,
    Certified,
}

public sealed record TestCase(
    string Id,
    VendorType Vendor,
    CertDevice? Device,
    string Category,
    string Title,
    bool Mandatory,
    Severity Severity,
    MonitorSupport Support,
    IReadOnlyList<string> Preconditions,
    IReadOnlyList<string> Steps,
    string Expected,
    string PassCriteria,
    IReadOnlyList<EvidenceKind> Evidence);

public sealed record EvidenceRef(EvidenceKind Kind, string Path, string Sha256);

public sealed record CaseResult(
    string CaseId,
    Outcome Outcome,
    string? Tester,
    DateTimeOffset? ExecutedUtc,
    string? Notes,
    string? DefectRef,
    IReadOnlyList<EvidenceRef> Evidence);

public sealed record CapabilityRecord(CertDevice Device, string Capability, CapabilityState State, string? Note);

/// <summary>Versions of the software under test. Required: a result without them cannot be reproduced.</summary>
public sealed record LabEnvironment(string? AtmModel, string? Firmware, string? XfsManagerVersion, string? ServiceProviderVersion, string? WindowsVersion, string? Atm360Build);

public sealed record VendorResults(
    VendorType Vendor,
    LabEnvironment Environment,
    IReadOnlyList<CertDevice> DevicesInScope,
    IReadOnlyList<CaseResult> Results,
    IReadOnlyList<CapabilityRecord> Capabilities);

public sealed record PilotResult(int AtmCount, DateTimeOffset? StartUtc, DateTimeOffset? EndUtc, int StatusMismatches, int FalseAlerts, int MissedFaults, string? Notes)
{
    public double Days => StartUtc is null || EndUtc is null ? 0 : Math.Max(0, (EndUtc.Value - StartUtc.Value).TotalDays);

    public double AtmDays => AtmCount * Days;
}

public sealed record AcceptanceCriteria
{
    /// <summary>Share of applicable cases that must pass for a plain Certified verdict. Mandatory cases must all pass regardless.</summary>
    public double MinPassRate { get; init; } = 0.95;

    public int PilotMinAtms { get; init; } = 5;

    public double PilotMinDays { get; init; } = 14;

    /// <summary>Status mismatches (ATM360 differs from what the ATM physically shows) per ATM-day.</summary>
    public double PilotMaxMismatchesPerAtmDay { get; init; } = 0.01;

    public double PilotMaxFalseAlertsPerAtmDay { get; init; } = 0.05;

    public int PilotMaxMissedFaults { get; init; }

    public int MinNotesLengthForNotApplicable { get; init; } = 10;
}

public static class Vendors
{
    public static readonly IReadOnlyList<VendorType> All = [VendorType.DieboldNixdorf, VendorType.NCR, VendorType.Hyosung, VendorType.GRG, VendorType.OKI];

    public static string Folder(VendorType v) => v switch
    {
        VendorType.DieboldNixdorf => "DN",
        VendorType.NCR => "NCR",
        VendorType.Hyosung => "Hyosung",
        VendorType.GRG => "GRG",
        VendorType.OKI => "OKI",
        _ => throw new ArgumentOutOfRangeException(nameof(v), v, "Not a certifiable vendor."),
    };

    public static string Display(VendorType v) => v == VendorType.DieboldNixdorf ? "Diebold Nixdorf" : v.ToString();

    public static VendorType FromFolder(string folder)
    {
        foreach (var v in All)
        {
            if (string.Equals(Folder(v), folder, StringComparison.OrdinalIgnoreCase))
            {
                return v;
            }
        }

        throw new ArgumentException($"Unknown vendor '{folder}'. Use DN, NCR, Hyosung, GRG or OKI.", nameof(folder));
    }
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }
}
