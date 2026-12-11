using System.Text.Json;
using Atm360.Devices;
using Atm360.Devices.Xfs;
using Atm360.VendorCertification;
using ClosedXML.Excel;

namespace ATM360.VendorCertification.Tests;

public class CatalogTests
{
    [Fact]
    public void Case_ids_are_unique_across_all_vendors_and_carry_the_vendor_folder()
    {
        var all = Catalog.All();
        Assert.Equal(all.Count, all.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(all, c => Assert.StartsWith(Vendors.Folder(c.Vendor) + "-", c.Id, StringComparison.Ordinal));
    }

    [Fact]
    public void Every_vendor_gets_the_same_cases()
    {
        var shapes = Vendors.All.Select(v => string.Join(",", Catalog.For(v).Select(c => c.Id[(Vendors.Folder(v).Length + 1)..]))).Distinct().ToList();
        Assert.Single(shapes);
    }

    [Fact]
    public void All_nine_device_types_and_the_vendor_level_are_covered()
    {
        var cases = Catalog.For(VendorType.NCR);
        foreach (var d in Enum.GetValues<CertDevice>())
        {
            Assert.Contains(cases, c => c.Device == d);
        }

        Assert.Contains(cases, Catalog.IsVendorLevel);
    }

    [Fact]
    public void Every_case_is_complete_enough_to_execute_and_judge()
    {
        Assert.All(Catalog.All(), c =>
        {
            Assert.False(string.IsNullOrWhiteSpace(c.Title));
            Assert.NotEmpty(c.Steps);
            Assert.NotEmpty(c.Preconditions);
            Assert.False(string.IsNullOrWhiteSpace(c.Expected));
            Assert.False(string.IsNullOrWhiteSpace(c.PassCriteria));
            Assert.NotEmpty(c.Evidence);
        });
    }

    [Fact]
    public void Every_monitored_device_has_mandatory_cases_and_unmonitored_ones_only_test_non_interference()
    {
        var cases = Catalog.For(VendorType.GRG);
        foreach (var d in new[] { CertDevice.CardReader, CertDevice.CashDispenser, CertDevice.Recycler, CertDevice.Printer, CertDevice.PinPad, CertDevice.Siu, CertDevice.Deposit })
        {
            Assert.Contains(cases, c => c.Device == d && c.Mandatory);
        }

        foreach (var d in new[] { CertDevice.BarcodeReader, CertDevice.Camera })
        {
            Assert.All(cases.Where(c => c.Device == d), c => Assert.Equal(MonitorSupport.NotMonitored, c.Support));
            Assert.Single(cases, c => c.Device == d && c.Mandatory && c.Category == "Interference");
        }

        Assert.All(cases.Where(c => c.Device == CertDevice.Deposit), c => Assert.Equal(MonitorSupport.Partial, c.Support));
    }

    [Fact]
    public void The_pin_security_case_is_mandatory_and_critical()
    {
        var c = Assert.Single(Catalog.For(VendorType.OKI), x => x.Id == "OKI-PN-004");
        Assert.True(c.Mandatory);
        Assert.Equal(Severity.Critical, c.Severity);
    }

    [Fact]
    public void The_xfs_constants_check_is_the_first_vendor_level_case()
    {
        var c = Assert.Single(Catalog.For(VendorType.Hyosung), x => x.Id == "Hyosung-GEN-001");
        Assert.True(c.Mandatory);
        Assert.Null(c.Device);
    }
}

public class MatrixTests
{
    private static string Mapped(string mapper, ushort raw)
    {
        var s = new SignalSink();
        return mapper switch
        {
            "DeviceState" => StatusMapping.DeviceState(raw, s).ToString(),
            "CashUnitStatus" => StatusMapping.CashUnitStatus(raw, s).ToString(),
            "CdmDoor" => StatusMapping.CdmDoor(raw, s).ToString(),
            "CdmDispenser" => StatusMapping.CdmDispenser(raw, s).ToString(),
            "CimAcceptor" => StatusMapping.CimAcceptor(raw, s).ToString(),
            "IdcMedia" => StatusMapping.IdcMedia(raw, s).ToString(),
            "RetainBin" => StatusMapping.RetainBin(raw, s).ToString(),
            "PtrMedia" => StatusMapping.PtrMedia(raw, s).ToString(),
            "Paper" => StatusMapping.Paper(raw, s).ToString(),
            "Toner" => StatusMapping.Toner(raw, s).ToString(),
            "Encryptor" => StatusMapping.Encryptor(raw, s).ToString(),
            "SiuDoor" => StatusMapping.SiuDoor(raw, s).ToString(),
            "SiuSensor" => StatusMapping.SiuSensor(raw, s).ToString(),
            _ => throw new InvalidOperationException("Matrix names a mapper the test does not know: " + mapper),
        };
    }

    [Fact]
    public void Every_row_of_the_mapping_matrix_is_what_the_real_status_mapping_returns()
    {
        Assert.NotEmpty(Matrices.Mapping);
        foreach (var row in Matrices.Mapping)
        {
            Assert.True(Mapped(row.Mapper, row.Raw) == row.Atm360Value, $"{row.Mapper} {row.Raw} ({row.XfsName}): matrix says {row.Atm360Value}, code says {Mapped(row.Mapper, row.Raw)}");
        }
    }

    [Fact]
    public void Fraud_rows_carry_the_fraud_signal_and_the_code_raises_it()
    {
        foreach (var row in Matrices.Mapping.Where(r => r.Mapper == "DeviceState"))
        {
            var sink = new SignalSink();
            StatusMapping.DeviceState(row.Raw, sink);
            Assert.Equal(row.Signal is not null, sink.Signals.Contains(DeviceSignal.FraudSuspected));
        }
    }

    [Fact]
    public void The_matrix_covers_every_value_the_device_state_and_cash_state_mappers_can_produce()
    {
        var device = Matrices.Mapping.Where(r => r.Mapper == "DeviceState").Select(r => r.Atm360Value).ToHashSet();
        foreach (var s in Enum.GetValues<DeviceState>().Where(x => x != DeviceState.Unknown))
        {
            Assert.Contains(s.ToString(), device);
        }

        var cash = Matrices.Mapping.Where(r => r.Mapper == "CashUnitStatus").Select(r => r.Atm360Value).ToHashSet();
        foreach (var s in Enum.GetValues<CashState>().Where(x => x is not (CashState.Unknown or CashState.NotConfigured)))
        {
            Assert.Contains(s.ToString(), cash);
        }
    }

    [Fact]
    public void An_unlisted_raw_code_maps_to_unknown_with_a_trace_not_to_fine()
    {
        var sink = new SignalSink();
        Assert.Equal(DeviceState.Unknown, StatusMapping.DeviceState(999, sink));
        Assert.Contains(DeviceSignal.UnrecognizedStatusCode, sink.Signals);
    }

    [Fact]
    public void The_capability_matrix_lists_every_device_and_marks_the_unmonitored_ones()
    {
        foreach (var d in Enum.GetValues<CertDevice>())
        {
            Assert.Contains(Matrices.Capability, c => c.Device == d);
        }

        Assert.All(Matrices.Capability.Where(c => c.Device is CertDevice.BarcodeReader or CertDevice.Camera), c => Assert.Equal(MonitorSupport.NotMonitored, c.Support));
    }
}

public sealed class TempLab : IDisposable
{
    public TempLab()
    {
        Root = Path.Combine(Path.GetTempPath(), "atm360-cert-" + Guid.NewGuid().ToString("N"));
        Lab = new Lab(Root);
        Lab.Scaffold();
    }

    public string Root { get; }

    public Lab Lab { get; }

    public void Dispose() => Directory.Delete(Root, recursive: true);

    /// <summary>Records every applicable case as Pass with the evidence kinds it requires (real files, real hashes).</summary>
    public void PassEverything(VendorType v, IReadOnlyList<CertDevice>? scope = null, int? failCount = null)
    {
        var dir = Lab.VendorDir(v);
        var cases = Catalog.For(v);
        var failed = 0;
        var results = new List<CaseResult>();
        foreach (var c in cases)
        {
            var ev = new List<EvidenceRef>();
            foreach (var k in c.Evidence)
            {
                var rel = $"evidence/{c.Id}-{k}.txt";
                File.WriteAllText(Path.Combine(dir, rel), $"{c.Id} {k}");
                ev.Add(new EvidenceRef(k, rel, Evidence.Hash(Path.Combine(dir, rel))));
            }

            var fail = failCount is { } n && !c.Mandatory && failed < n;
            if (fail)
            {
                failed++;
            }

            results.Add(new CaseResult(c.Id, fail ? Outcome.Fail : Outcome.Pass, "lab tester", DateTimeOffset.UtcNow, null, fail ? "DEF-1" : null, ev));
        }

        Lab.SaveResults(new VendorResults(
            v,
            new LabEnvironment("ATM-X", "1.2.3", "3.30", "SP 9.1", "Windows 10 IoT", "build 100"),
            scope ?? Enum.GetValues<CertDevice>(),
            results,
            []));
    }

    public void GoodPilot(VendorType v) => File.WriteAllText(
        Path.Combine(Lab.VendorDir(v), "pilot.json"),
        JsonSerializer.Serialize(new PilotResult(6, DateTimeOffset.UtcNow.AddDays(-20), DateTimeOffset.UtcNow, 0, 1, 0, "ok"), Json.Options));
}

public class EvaluatorTests
{
    private static VendorVerdict Judge(TempLab t, VendorType v)
    {
        var results = t.Lab.LoadResults(v)!;
        return Evaluator.Evaluate(v, Catalog.For(v), results, t.Lab.LoadPilot(v), t.Lab.LoadCriteria(), Evidence.Verify(t.Lab.VendorDir(v), results));
    }

    [Fact]
    public void A_blank_lab_is_not_certified_and_lists_what_is_missing()
    {
        using var t = new TempLab();
        var v = Judge(t, VendorType.NCR);
        Assert.Equal(Verdict.NotCertified, v.Verdict);
        Assert.True(v.MandatoryOpen > 0);
        Assert.Contains(v.Blockers, b => b.StartsWith("Lab environment incomplete", StringComparison.Ordinal));
    }

    [Fact]
    public void Everything_passing_with_evidence_and_a_good_pilot_is_certified()
    {
        using var t = new TempLab();
        t.PassEverything(VendorType.DieboldNixdorf);
        t.GoodPilot(VendorType.DieboldNixdorf);
        var v = Judge(t, VendorType.DieboldNixdorf);
        Assert.Equal(Verdict.Certified, v.Verdict);
        Assert.Empty(v.DataIssues);
        Assert.Equal(1.0, v.PassRate);
    }

    [Fact]
    public void Without_a_pilot_the_best_possible_verdict_is_conditional()
    {
        using var t = new TempLab();
        t.PassEverything(VendorType.GRG);
        var v = Judge(t, VendorType.GRG);
        Assert.Equal(Verdict.Conditional, v.Verdict);
        Assert.Contains(v.Conditions, c => c.Contains("No pilot", StringComparison.Ordinal));
    }

    [Fact]
    public void A_short_or_noisy_pilot_is_conditional_and_says_why()
    {
        using var t = new TempLab();
        t.PassEverything(VendorType.OKI);
        File.WriteAllText(Path.Combine(t.Lab.VendorDir(VendorType.OKI), "pilot.json"), JsonSerializer.Serialize(new PilotResult(3, DateTimeOffset.UtcNow.AddDays(-5), DateTimeOffset.UtcNow, 2, 5, 1, null), Json.Options));
        var v = Judge(t, VendorType.OKI);
        Assert.Equal(Verdict.Conditional, v.Verdict);
        Assert.Contains(v.Conditions, c => c.Contains("3 ATMs", StringComparison.Ordinal));
        Assert.Contains(v.Conditions, c => c.Contains("days", StringComparison.Ordinal));
        Assert.Contains(v.Conditions, c => c.Contains("mismatches", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(v.Conditions, c => c.Contains("False alerts", StringComparison.Ordinal));
        Assert.Contains(v.Conditions, c => c.Contains("missed", StringComparison.Ordinal));
    }

    [Fact]
    public void One_failed_mandatory_case_blocks_certification()
    {
        using var t = new TempLab();
        t.PassEverything(VendorType.NCR);
        t.GoodPilot(VendorType.NCR);
        var r = t.Lab.LoadResults(VendorType.NCR)!;
        t.Lab.SaveResults(r with { Results = r.Results.Select(x => x.CaseId == "NCR-CR-003" ? x with { Outcome = Outcome.Fail, DefectRef = "DEF-9" } : x).ToList() });
        var v = Judge(t, VendorType.NCR);
        Assert.Equal(Verdict.NotCertified, v.Verdict);
        Assert.Contains(v.Blockers, b => b.StartsWith("NCR-CR-003", StringComparison.Ordinal));
    }

    [Fact]
    public void Failing_enough_recommended_cases_drops_to_conditional_but_not_below()
    {
        using var t = new TempLab();
        var recommended = Catalog.For(VendorType.Hyosung).Count(c => !c.Mandatory && c.Severity != Severity.Critical);
        Assert.True(recommended >= 5);
        t.PassEverything(VendorType.Hyosung, failCount: recommended);
        t.GoodPilot(VendorType.Hyosung);
        var v = Judge(t, VendorType.Hyosung);
        Assert.True(v.PassRate < 0.95, v.PassRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(Verdict.Conditional, v.Verdict);
    }

    [Fact]
    public void Devices_not_fitted_are_not_applicable_and_do_not_count()
    {
        using var t = new TempLab();
        var scope = new[] { CertDevice.CardReader, CertDevice.CashDispenser };
        t.PassEverything(VendorType.NCR, scope);
        t.GoodPilot(VendorType.NCR);
        var r = t.Lab.LoadResults(VendorType.NCR)!;
        t.Lab.SaveResults(r with { Results = r.Results.Where(x => !x.CaseId.Contains("-PR-", StringComparison.Ordinal)).ToList() });
        var v = Judge(t, VendorType.NCR);
        Assert.Equal(Verdict.Certified, v.Verdict);
        Assert.Equal(Catalog.For(VendorType.NCR).Count(c => c.Device is null || scope.Contains(c.Device.Value)), v.Applicable);
    }

    [Fact]
    public void A_pass_without_the_required_evidence_kinds_is_a_data_issue()
    {
        using var t = new TempLab();
        t.PassEverything(VendorType.GRG);
        var r = t.Lab.LoadResults(VendorType.GRG)!;
        t.Lab.SaveResults(r with { Results = r.Results.Select(x => x.CaseId == "GRG-CD-002" ? x with { Evidence = [] } : x).ToList() });
        var v = Judge(t, VendorType.GRG);
        Assert.Contains(v.DataIssues, i => i.StartsWith("GRG-CD-002", StringComparison.Ordinal) && i.Contains("evidence missing", StringComparison.Ordinal));
        Assert.Equal(Verdict.NotCertified, v.Verdict);
    }

    [Fact]
    public void Editing_an_evidence_file_after_recording_is_caught_by_the_hash()
    {
        using var t = new TempLab();
        t.PassEverything(VendorType.OKI);
        File.AppendAllText(Path.Combine(t.Lab.VendorDir(VendorType.OKI), "evidence", "OKI-CD-002-XfsTrace.txt"), "tampered");
        var v = Judge(t, VendorType.OKI);
        Assert.Contains(v.DataIssues, i => i.Contains("hash mismatch", StringComparison.Ordinal));
        Assert.Equal(Verdict.NotCertified, v.Verdict);
    }

    [Fact]
    public void Evidence_pointing_outside_the_evidence_folder_is_refused()
    {
        using var t = new TempLab();
        t.PassEverything(VendorType.DieboldNixdorf);
        var r = t.Lab.LoadResults(VendorType.DieboldNixdorf)!;
        var first = r.Results[0];
        t.Lab.SaveResults(r with { Results = r.Results.Select(x => x == first ? x with { Evidence = [new EvidenceRef(EvidenceKind.AgentLog, "../results.json", "00")] } : x).ToList() });
        var issues = Evidence.Verify(t.Lab.VendorDir(VendorType.DieboldNixdorf), t.Lab.LoadResults(VendorType.DieboldNixdorf)!).ToList();
        Assert.Contains(issues, i => i.Contains("outside the evidence folder", StringComparison.Ordinal));
    }

    [Fact]
    public void Fail_needs_a_defect_and_not_applicable_needs_a_reason()
    {
        using var t = new TempLab();
        t.PassEverything(VendorType.NCR);
        var r = t.Lab.LoadResults(VendorType.NCR)!;
        t.Lab.SaveResults(r with
        {
            Results = r.Results.Select(x => x.CaseId switch
            {
                "NCR-PR-005" => x with { Outcome = Outcome.Fail, DefectRef = null },
                "NCR-SI-007" => x with { Outcome = Outcome.NotApplicable, Notes = "n/a" },
                _ => x,
            }).ToList(),
        });
        var v = Judge(t, VendorType.NCR);
        Assert.Contains(v.DataIssues, i => i.StartsWith("NCR-PR-005", StringComparison.Ordinal) && i.Contains("defect", StringComparison.Ordinal));
        Assert.Contains(v.DataIssues, i => i.StartsWith("NCR-SI-007", StringComparison.Ordinal) && i.Contains("reason", StringComparison.Ordinal));
    }

    [Fact]
    public void Unknown_and_duplicate_results_are_reported()
    {
        using var t = new TempLab();
        t.PassEverything(VendorType.GRG);
        var r = t.Lab.LoadResults(VendorType.GRG)!;
        t.Lab.SaveResults(r with { Results = [.. r.Results, r.Results[0], new CaseResult("GRG-XX-999", Outcome.Pass, "t", DateTimeOffset.UtcNow, null, null, [])] });
        var v = Judge(t, VendorType.GRG);
        Assert.Contains(v.DataIssues, i => i.Contains("unknown case", StringComparison.Ordinal));
        Assert.Contains(v.DataIssues, i => i.Contains("Duplicate", StringComparison.Ordinal));
    }
}

public class LabAndCliTests
{
    [Fact]
    public void Init_creates_the_documented_folders_and_never_overwrites_recorded_results()
    {
        using var t = new TempLab();
        foreach (var v in Vendors.All)
        {
            var d = t.Lab.VendorDir(v);
            foreach (var f in new[] { "README.md", "procedure.md", "testcases.json", "results.json", "pilot.json", "evidence/.gitkeep" })
            {
                Assert.True(File.Exists(Path.Combine(d, f)), $"{Vendors.Folder(v)}/{f}");
            }
        }

        t.PassEverything(VendorType.OKI);
        var before = File.ReadAllText(Path.Combine(t.Lab.VendorDir(VendorType.OKI), "results.json"));
        t.Lab.Scaffold();
        Assert.Equal(before, File.ReadAllText(Path.Combine(t.Lab.VendorDir(VendorType.OKI), "results.json")));
    }

    [Fact]
    public void The_committed_vendor_lab_matches_what_the_catalogue_generates()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "ATM360.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        var committed = Path.Combine(dir, "vendor-lab");
        using var t = new TempLab();
        foreach (var v in Vendors.All)
        {
            foreach (var f in new[] { "testcases.json", "procedure.md", "README.md" })
            {
                Assert.True(File.Exists(Path.Combine(committed, Vendors.Folder(v), f)), $"vendor-lab/{Vendors.Folder(v)}/{f} is missing. Run: ATM360.VendorCertification init --root vendor-lab");
                Assert.Equal(
                    File.ReadAllText(Path.Combine(t.Root, Vendors.Folder(v), f)).ReplaceLineEndings("\n"),
                    File.ReadAllText(Path.Combine(committed, Vendors.Folder(v), f)).ReplaceLineEndings("\n"));
            }
        }
    }

    [Fact]
    public void Add_evidence_copies_the_file_records_its_hash_and_validate_then_accepts_it()
    {
        using var t = new TempLab();
        var src = Path.Combine(t.Root, "trace.txt");
        File.WriteAllText(src, "xfs trace");
        var o = new StringWriter();
        var e = new StringWriter();
        Assert.Equal(0, Program.Run(["add-evidence", "--root", t.Root, "--vendor", "DN", "--case", "DN-CR-003", "--kind", "XfsTrace", "--file", src], o, e));
        var r = t.Lab.LoadResults(VendorType.DieboldNixdorf)!.Results.Single(x => x.CaseId == "DN-CR-003");
        var ev = Assert.Single(r.Evidence);
        Assert.Equal(Evidence.Hash(src), ev.Sha256);
        Assert.Empty(Evidence.Verify(t.Lab.VendorDir(VendorType.DieboldNixdorf), t.Lab.LoadResults(VendorType.DieboldNixdorf)!));
    }

    [Fact]
    public void Add_evidence_rejects_an_unknown_case_and_an_unknown_kind()
    {
        using var t = new TempLab();
        var src = Path.Combine(t.Root, "x.txt");
        File.WriteAllText(src, "x");
        Assert.Throws<ArgumentException>(() => Program.Run(["add-evidence", "--root", t.Root, "--vendor", "DN", "--case", "DN-ZZ-001", "--kind", "XfsTrace", "--file", src], new StringWriter(), new StringWriter()));
        Assert.Equal(2, Program.Run(["add-evidence", "--root", t.Root, "--vendor", "DN", "--case", "DN-CR-003", "--kind", "Nope", "--file", src], new StringWriter(), new StringWriter()));
    }

    [Fact]
    public void Validate_uses_exit_codes_a_pipeline_can_act_on()
    {
        using var t = new TempLab();
        Assert.Equal(0, Program.Run(["validate", "--root", t.Root], new StringWriter(), new StringWriter()));                         // blank: not certified, but nothing malformed
        Assert.Equal(1, Program.Run(["validate", "--root", t.Root, "--require", "conditional"], new StringWriter(), new StringWriter()));
        t.PassEverything(VendorType.NCR);
        t.GoodPilot(VendorType.NCR);
        Assert.Equal(0, Program.Run(["validate", "--root", t.Root, "--vendor", "NCR", "--require", "certified"], new StringWriter(), new StringWriter()));
        File.AppendAllText(Path.Combine(t.Lab.VendorDir(VendorType.NCR), "evidence", "NCR-CD-002-XfsTrace.txt"), "x");
        Assert.Equal(2, Program.Run(["validate", "--root", t.Root, "--vendor", "NCR"], new StringWriter(), new StringWriter()));
    }

    [Fact]
    public void Report_writes_a_workbook_with_every_sheet_a_dashboard_without_scripts_and_a_summary()
    {
        using var t = new TempLab();
        t.PassEverything(VendorType.DieboldNixdorf);
        t.GoodPilot(VendorType.DieboldNixdorf);
        var env = Path.Combine(t.Root, "DN", "Environment");
        Directory.CreateDirectory(env);
        File.WriteAllText(Path.Combine(env, "environment.md"), "field capture");
        Assert.Equal(0, Program.Run(["report", "--root", t.Root], new StringWriter(), new StringWriter()));
        using (var wb = new XLWorkbook(Path.Combine(t.Root, "VendorCertificationReport.xlsx")))
        {
            foreach (var name in new[] { "Summary", "Capability matrix", "Mapping matrix", "XFS compatibility", "Test cases", "Pilot", "Acceptance criteria", "Open items" })
            {
                Assert.True(wb.Worksheets.Contains(name), name);
            }

            Assert.Equal("Certified", wb.Worksheet("Summary").Cell(4, 2).GetString());
            Assert.Equal("NotCertified", wb.Worksheet("Summary").Cell(5, 2).GetString());
            Assert.Equal(Catalog.All().Count + 1, wb.Worksheet("Test cases").LastRowUsed()!.RowNumber());
            Assert.Equal(Matrices.Mapping.Count + 1, wb.Worksheet("Mapping matrix").LastRowUsed()!.RowNumber());
        }

        var html = File.ReadAllText(Path.Combine(t.Root, "dashboard", "index.html"));
        Assert.Contains("Diebold Nixdorf", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(t.Root, "summary.json"))).RootElement;
        Assert.Equal(5, summary.GetArrayLength());
        Assert.Equal("Certified", summary[0].GetProperty("verdict").GetString());
    }

    [Fact]
    public void A_field_verified_profile_without_captures_stops_certification()
    {
        using var t = new TempLab();
        t.PassEverything(VendorType.DieboldNixdorf);
        t.GoodPilot(VendorType.DieboldNixdorf);
        var state = Reports.Load(new Lab(t.Root)).Single(x => x.Vendor == VendorType.DieboldNixdorf);
        Assert.Equal(Verdict.NotCertified, state.Verdict.Verdict);
        Assert.Contains(state.Verdict.Blockers, b => b.StartsWith("PROFILE-EVIDENCE", StringComparison.Ordinal));
    }

    [Fact]
    public void The_blank_workbook_ignores_recorded_results()
    {
        using var t = new TempLab();
        t.PassEverything(VendorType.DieboldNixdorf);
        Assert.Equal(0, Program.Run(["workbook", "--root", t.Root], new StringWriter(), new StringWriter()));
        using var wb = new XLWorkbook(Path.Combine(t.Root, "VendorCertificationWorkbook.xlsx"));
        Assert.Equal("NotCertified", wb.Worksheet("Summary").Cell(4, 2).GetString());
    }

    [Fact]
    public void Commands_without_a_root_or_with_no_arguments_print_usage_and_fail()
    {
        Assert.Equal(2, Program.Run([], new StringWriter(), new StringWriter()));
        Assert.Equal(2, Program.Run(["report"], new StringWriter(), new StringWriter()));
        Assert.Equal(2, Program.Run(["bogus", "--root", "x"], new StringWriter(), new StringWriter()));
    }
}
