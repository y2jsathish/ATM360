using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.Diagnostics.Certification;

public enum CheckOutcome
{
    Pass,
    Fail,
    /// <summary>The Explorer cannot decide this case (it needs a physical action, a long run, or a vendor document).</summary>
    Manual,
    NotApplicable,
}

/// <summary>Result of one automated check. The IDs follow the ATM360 vendor-lab catalogue (GEN-001, CR-001, CD-001 ...).</summary>
public sealed record CheckResult(string CaseId, string Title, string Category, CheckOutcome Outcome, string Detail, IReadOnlyList<string> EvidenceFiles);

/// <summary>Facts only a person can supply. All six are required by GEN-003.</summary>
public sealed record LabEnvironmentInput(string? AtmModel, string? Firmware, string? Atm360Build, string? ExpectedVendor);

public sealed record CertificationInput(
    EnvironmentSnapshot Environment,
    IReadOnlyList<ConnectionInfo> Connections,
    IReadOnlyList<StatusCapture> Statuses,
    LabEnvironmentInput Lab,
    string Tester);

public sealed record CertificationRun(DateTimeOffset At, string Tester, IReadOnlyList<CheckResult> Results)
{
    public int Passed => Results.Count(r => r.Outcome == CheckOutcome.Pass);

    public int Failed => Results.Count(r => r.Outcome == CheckOutcome.Fail);

    public int Manual => Results.Count(r => r.Outcome == CheckOutcome.Manual);

    /// <summary>The Explorer never issues a verdict. It reports whether any automated check failed.</summary>
    public bool AnyFailure => Failed > 0;
}

/// <summary>
/// Automates the cases of the ATM360 vendor certification catalogue (Phase 15B) that can be decided from read-only observation, and
/// marks every other case Manual. A Pass here is an observation on this machine at this time; the lab lead still records the case
/// result, with the evidence the case requires, in vendor-lab/&lt;vendor&gt;/results.json.
/// </summary>
public sealed class CertificationEngine(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private static readonly (string Code, DeviceClassId Class, string Title)[] Baselines =
    [
        ("CR-001", DeviceClassId.Idc, "Healthy reader with no card"),
        ("CD-001", DeviceClassId.Cdm, "Baseline cassettes"),
        ("PR-001", DeviceClassId.Ptr, "Baseline with paper"),
        ("PN-001", DeviceClassId.Pin, "Encryptor ready"),
        ("SI-001", DeviceClassId.Siu, "Baseline sensors and doors"),
        ("DP-001", DeviceClassId.Dep, "Baseline acceptor"),
        ("BC-001", DeviceClassId.Bcr, "Agent runs with the barcode reader present"),
        ("CM-001", DeviceClassId.Cam, "Agent runs with the camera present"),
    ];

    private static readonly (string Id, string Title, string Why)[] ManualGeneral =
    [
        ("GEN-001", "XFS constants match the vendor's SDK headers", "Needs the vendor's xfs*.h headers to compare with XfsStatusCodes.cs. Attach the raw captures as supporting evidence."),
        ("GEN-004", "XFS manager stopped and restarted", "Needs the XFS manager service to be stopped on the ATM (an operational action this tool never takes)."),
        ("GEN-005", "24-hour soak with the ATM application running", "Needs a 24-hour run alongside the ATM application."),
        ("GEN-006", "Monitoring does not disturb transactions", "Needs 200 transactions run by the ATM application. The Explorer takes no part in transactions."),
    ];

    public CertificationRun Run(CertificationInput input)
    {
        var results = new List<CheckResult>
        {
            ManualCase(ManualGeneral[0]),
            Gen002(input),
            Gen003(input),
            ManualCase(ManualGeneral[1]),
            ManualCase(ManualGeneral[2]),
            ManualCase(ManualGeneral[3]),
            Gen007(input),
        };
        foreach (var (code, cls, title) in Baselines)
        {
            results.Add(Baseline(code, cls, title, input));
        }

        return new CertificationRun(_time.GetUtcNow(), input.Tester, results);
    }

    private static CheckResult ManualCase((string Id, string Title, string Why) c) => new(c.Id, c.Title, "General", CheckOutcome.Manual, c.Why, []);

    private static CheckResult Gen002(CertificationInput i)
    {
        var detected = i.Environment.DetectedVendor;
        var expected = i.Lab.ExpectedVendor;
        if (string.IsNullOrWhiteSpace(expected))
        {
            return new("GEN-002", "Vendor is recognised from the service provider description", "Detection", CheckOutcome.Manual,
                $"No expected vendor was entered. Detected: {detected ?? "none"}.", []);
        }

        var ok = detected is not null && SameVendor(detected, expected);
        return new("GEN-002", "Vendor is recognised from the service provider description", "Detection", ok ? CheckOutcome.Pass : CheckOutcome.Fail,
            $"Expected '{expected}', detected '{detected ?? "none"}'. (This is the Explorer's own detection, not the Agent's; confirm against the Agent API.)", []);
    }

    /// <summary>Tolerant comparison: ignores case, spaces and punctuation, and accepts the lab folder codes (DN, NCR, Hyosung, GRG, OKI).</summary>
    internal static bool SameVendor(string detected, string expected)
    {
        static string Norm(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var d = Norm(detected);
        var e = Norm(expected);
        if (e is "dn" or "wincor" or "diebold")
        {
            e = "dieboldnixdorf";
        }

        return d.Contains(e, StringComparison.Ordinal);
    }

    private static CheckResult Gen003(CertificationInput i)
    {
        var providers = i.Environment.Registry.SelectMany(v => v.Providers).Select(p => p.Version).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().ToList();
        var fields = new (string Name, string? Value)[]
        {
            ("ATM model", i.Lab.AtmModel ?? i.Environment.DetectedModel),
            ("Firmware", i.Lab.Firmware),
            ("XFS manager version", i.Environment.XfsManagerVersion ?? i.Environment.XfsManagerDllVersion),
            ("Service provider version", providers.Count == 0 ? null : string.Join(", ", providers)),
            ("Windows version", i.Environment.OsVersion),
            ("ATM360 build", i.Lab.Atm360Build),
        };
        var blank = fields.Where(f => string.IsNullOrWhiteSpace(f.Value)).Select(f => f.Name).ToList();
        var detail = string.Join("; ", fields.Select(f => $"{f.Name}: {(string.IsNullOrWhiteSpace(f.Value) ? "(blank)" : f.Value)}"));
        return new("GEN-003", "Software versions are recorded", "Environment", blank.Count == 0 ? CheckOutcome.Pass : CheckOutcome.Fail,
            blank.Count == 0 ? detail : $"Blank: {string.Join(", ", blank)}. {detail}", []);
    }

    private static CheckResult Gen007(CertificationInput i)
    {
        var withExtras = i.Statuses.Where(s => s.Fields.Keys.Any(k => k.StartsWith("extra.", StringComparison.Ordinal))).Select(s => s.LogicalName).Distinct().ToList();
        return withExtras.Count > 0
            ? new("GEN-007", "Vendor extra status (lpszExtra) captured", "Mapping", CheckOutcome.Pass, $"Extra keys seen on: {string.Join(", ", withExtras)}.", [])
            : new("GEN-007", "Vendor extra status (lpszExtra) captured", "Mapping", CheckOutcome.Manual,
                "No lpszExtra data was decoded. Either the devices report none, or the extra pointer offset for the class is not confirmed (it is left unread on purpose).", []);
    }

    private static CheckResult Baseline(string code, DeviceClassId cls, string title, CertificationInput i)
    {
        var conns = i.Connections.Where(c => c.DeviceClass == cls).ToList();
        if (conns.Count == 0)
        {
            return new(code, title, "Status", CheckOutcome.NotApplicable, $"No {DeviceClasses.ShortName(cls)} logical service was opened.", []);
        }

        var statuses = i.Statuses.Where(s => s.DeviceClass == cls && s.Category == DeviceClasses.StatusCategory(cls)).ToList();
        var untouched = cls is DeviceClassId.Bcr or DeviceClassId.Cam;
        if (untouched)
        {
            var ok = conns.All(c => c.State == ConnectionState.Connected);
            return new(code, title, "Status", ok ? CheckOutcome.Pass : CheckOutcome.Fail,
                ok ? "Opened without error. (Whether the Agent keeps running with the device present is confirmed by the Agent log.)" : string.Join("; ", conns.Where(c => c.State != ConnectionState.Connected).Select(c => $"{c.LogicalName}: {c.LastError}")), []);
        }

        if (statuses.Count == 0)
        {
            return new(code, title, "Status", CheckOutcome.Fail, "Opened, but no status was read.", []);
        }

        var last = statuses[^1];
        if (!last.Success)
        {
            return new(code, title, "Status", CheckOutcome.Fail, last.ErrorText ?? "Status read failed.", []);
        }

        if (last.ParsedJson is null)
        {
            return new(code, title, "Status", CheckOutcome.Manual, "Status was read and the raw bytes captured, but the Explorer has no decoder for this class.", []);
        }

        var state = last.Fields.GetValueOrDefault("deviceState");
        var signals = last.Fields.GetValueOrDefault("signals") ?? "(none)";
        var healthy = state == "Online" && signals == "(none)";
        return new(code, title, "Status", healthy ? CheckOutcome.Pass : CheckOutcome.Fail,
            $"{last.LogicalName}: state {state}, signals {signals}. The case also needs the physical state to match what was reported; confirm by eye.", []);
    }

    // -------- artifacts --------

    public static string ReportMarkdown(CertificationRun run, CertificationInput input)
    {
        var sb = new StringBuilder("# Certification report\n\n");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Machine **{input.Environment.MachineName}**, tester **{run.Tester}**, {run.At.UtcDateTime:yyyy-MM-dd HH:mm 'UTC'}.").AppendLine();
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"**{run.Passed} pass, {run.Failed} fail, {run.Manual} manual, {run.Results.Count(r => r.Outcome == CheckOutcome.NotApplicable)} not applicable.**").AppendLine();
        _ = sb.AppendLine("These are observations from a read-only tool. They are not a certification verdict: the lab lead records each case in `vendor-lab/<vendor>/results.json` with the evidence the case requires, and `validate` and `report` produce the verdict.").AppendLine();
        _ = sb.Append(Reporting.Md.Table(["Case", "Title", "Outcome", "Detail"], run.Results.Select(r => new string?[] { r.CaseId, r.Title, r.Outcome.ToString(), r.Detail })));
        return sb.ToString();
    }

    public static string ReportCsv(CertificationRun run) =>
        Reporting.Csv.Build(["caseId", "title", "category", "outcome", "detail"], run.Results.Select(r => new string?[] { r.CaseId, r.Title, r.Category, r.Outcome.ToString(), r.Detail }));

    public static string ReportJson(CertificationRun run, CertificationInput input) => Reporting.Json.Serialize(new
    {
        tool = "ATM360.XfsExplorer",
        machine = input.Environment.MachineName,
        run.Tester,
        run.At,
        summary = new { run.Passed, run.Failed, run.Manual },
        verdictIssued = false,
        results = run.Results,
    });

    /// <summary>
    /// Evidence fragment for the vendor lab. Deliberately carries no Outcome: Pass or Fail needs a tester, a time and every evidence kind
    /// the case lists (including Agent log and API capture, which the Explorer cannot provide). Files listed here can be added with the lab's
    /// <c>add-evidence</c> command, which records their SHA-256.
    /// </summary>
    public static string LabFragmentJson(CertificationRun run, string vendorFolder, IReadOnlyList<EvidenceFile> evidence) => Reporting.Json.Serialize(new
    {
        vendorFolder,
        generatedBy = "ATM360.XfsExplorer",
        cases = run.Results.Where(r => r.Outcome != CheckOutcome.NotApplicable).Select(r => new
        {
            caseId = $"{vendorFolder}-{r.CaseId}",
            explorerObservation = r.Outcome.ToString(),
            notes = r.Detail,
            evidence = evidence.Select(e => new { kind = e.Kind, file = e.File, sha256 = e.Sha256 }),
        }),
    });

    public static EvidenceFile Hash(string file, string kind, byte[] content) => new(file, kind, Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant());

    /// <summary>Case-by-device results matrix.</summary>
    public static string ResultsMatrixCsv(CertificationRun run) =>
        Reporting.Csv.Build(["caseId", "category", "Pass", "Fail", "Manual", "NotApplicable"],
            run.Results.Select(r => new string?[] { r.CaseId, r.Category, Mark(r, CheckOutcome.Pass), Mark(r, CheckOutcome.Fail), Mark(r, CheckOutcome.Manual), Mark(r, CheckOutcome.NotApplicable) }));

    private static string Mark(CheckResult r, CheckOutcome o) => r.Outcome == o ? "x" : string.Empty;
}

public sealed record EvidenceFile(string File, string Kind, string Sha256);

public enum WizardStepState
{
    Pending,
    Done,
    Blocked,
}

public sealed record WizardStep(string Id, string Title, string Instruction, WizardStepState State);

/// <summary>Step lists for the vendor certification wizard and the device validation wizard. State is derived from what has actually been done.</summary>
public static class Wizards
{
    public static IReadOnlyList<WizardStep> VendorCertification(CertificationInput? i, bool ranChecks, bool exported)
    {
        var env = i?.Environment;
        var connected = i?.Connections.Count(c => c.State == ConnectionState.Connected) ?? 0;
        return
        [
            Step("env", "Capture the environment", "Open the Environment tab and press Capture.", env is not null, false),
            Step("lab", "Enter model, firmware, ATM360 build and expected vendor", "Settings tab; GEN-003 needs all six version fields.", !string.IsNullOrWhiteSpace(i?.Lab.AtmModel) && !string.IsNullOrWhiteSpace(i?.Lab.Atm360Build), false),
            Step("connect", "Open the logical services", "Logical Services tab: connect every device fitted to this ATM.", connected > 0, env is not null && env.Registry.All(v => v.LogicalServices.Count == 0)),
            Step("status", "Read status for each opened service", "Device Status tab: read status; raw bytes are kept.", i?.Statuses.Count > 0, connected == 0),
            Step("run", "Run the automated checks", "Certification tab: Run checks.", ranChecks, i?.Statuses.Count is null or 0),
            Step("export", "Export the report and evidence", "Reports tab: export the package, then add the files to vendor-lab with add-evidence.", exported, !ranChecks),
        ];
    }

    public static IReadOnlyList<WizardStep> DeviceValidation(DeviceClassId cls, IReadOnlyList<ConnectionInfo> connections, IReadOnlyList<StatusCapture> statuses)
    {
        var conn = connections.FirstOrDefault(c => c.DeviceClass == cls);
        var status = statuses.LastOrDefault(s => s.DeviceClass == cls);
        var name = DeviceClasses.ShortName(cls);
        return
        [
            Step("open", $"Open the {name} service", "Connect from the Logical Services tab.", conn?.State == ConnectionState.Connected, false),
            Step("read", "Read status", "Read the status category and confirm the call returns.", status?.Success == true, conn?.State != ConnectionState.Connected),
            Step("parse", "Confirm the status decodes", "The parsed view should show a device state, not 'Unknown'.", status?.ParsedJson is not null, status?.Success != true),
            Step("compare", "Compare with the physical device", "Look at the machine: does the reported state match what you see?", false, status?.ParsedJson is null),
        ];
    }

    private static WizardStep Step(string id, string title, string instruction, bool done, bool blocked) =>
        new(id, title, instruction, done ? WizardStepState.Done : blocked ? WizardStepState.Blocked : WizardStepState.Pending);
}
