using Atm360.AssetManagement;
using Atm360.CertificateManagement;
using Atm360.FirmwareManagement;
using Atm360.Inventory;

namespace Atm360.Compliance;

/// <summary>The controls and how each is judged. Pure: no I/O, no clock except the one passed in.</summary>
public static class ComplianceEngine
{
    public const string Linked = "ASSET-001";
    public const string Warranty = "ASSET-002";
    public const string Lease = "ASSET-003";
    public const string InventoryFresh = "INV-001";
    public const string FirmwareRevoked = "FW-001";
    public const string FirmwareCurrent = "FW-002";
    public const string BaselineDrift = "CFG-001";
    public const string Certificates = "CERT-001";
    public const string VendorSupport = "VEND-001";

    public static IReadOnlyList<ControlDefinition> Controls { get; } =
    [
        new(Linked, "Active asset is linked to a monitored terminal", FindingSeverity.Major, "An Active asset must have a terminal id so it can be monitored."),
        new(Warranty, "Warranty is current", FindingSeverity.Warning, "An operational asset's warranty has not ended and does not end soon."),
        new(Lease, "Lease is current", FindingSeverity.Warning, "A leased asset's lease has not ended and does not end soon."),
        new(InventoryFresh, "Inventory is recent", FindingSeverity.Major, "An operational asset has reported its hardware and software recently."),
        new(FirmwareRevoked, "No revoked firmware in use", FindingSeverity.Critical, "No part runs a firmware release that has been revoked."),
        new(FirmwareCurrent, "Firmware is current", FindingSeverity.Warning, "No part is behind the newest approved firmware release."),
        new(BaselineDrift, "Matches approved baselines", FindingSeverity.Major, "Software and firmware versions match every approved baseline that covers the asset."),
        new(Certificates, "Certificates are healthy", FindingSeverity.Major, "The asset's certificates are not expired, expiring, weak or revoked."),
        new(VendorSupport, "Model is still supported by the vendor", FindingSeverity.Major, "The model has not passed its vendor end-of-support date."),
    ];

    public static ControlDefinition Find(string id) => Controls.First(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

    public static bool IsKnown(string id) => Controls.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The findings for one asset. Only operational assets are judged on most controls; ended assets are not judged at all.</summary>
    public static IReadOnlyList<Finding> Check(ComplianceInput i, DateTimeOffset now, ComplianceOptions o, IReadOnlySet<string> assessable)
    {
        var a = i.Asset;
        var list = new List<Finding>();
        if (AssetLifecycle.IsEnded(a.State) || a.State is AssetState.Decommissioned)
        {
            return list;
        }

        void Add(string id, string detail, FindingSeverity? sev = null) => list.Add(new Finding(a.Id, id, sev ?? Find(id).Severity, detail));
        var operational = AssetLifecycle.IsOperational(a.State);

        if (assessable.Contains(Linked) && a.State == AssetState.Active && string.IsNullOrWhiteSpace(a.TerminalId))
        {
            Add(Linked, "No terminal id.");
        }

        if (operational)
        {
            if (assessable.Contains(Warranty) && a.WarrantyEndUtc is { } w && w < now.AddDays(o.WarrantyWarningDays))
            {
                Add(Warranty, w < now ? $"Warranty ended {w:yyyy-MM-dd}." : $"Warranty ends {w:yyyy-MM-dd}.");
            }

            if (assessable.Contains(Lease) && a.Ownership == OwnershipType.Leased && a.LeaseEndUtc is { } l && l < now.AddDays(o.LeaseWarningDays))
            {
                Add(Lease, l < now ? $"Lease ended {l:yyyy-MM-dd}." : $"Lease ends {l:yyyy-MM-dd}.");
            }

            if (assessable.Contains(InventoryFresh))
            {
                var seen = i.Hardware.Where(h => h.IsCurrent).Select(h => h.LastSeenUtc).Concat(i.Software.Where(s => s.IsCurrent).Select(s => s.LastSeenUtc)).DefaultIfEmpty().Max();
                if (seen == default)
                {
                    Add(InventoryFresh, "No inventory has been reported.");
                }
                else if (seen < now.AddDays(-o.InventoryStaleDays))
                {
                    Add(InventoryFresh, $"Last inventory {seen:yyyy-MM-dd}.");
                }
            }

            foreach (var f in i.Firmware)
            {
                if (f.Kind == FirmwareFindingKind.RunningRevoked && assessable.Contains(FirmwareRevoked))
                {
                    Add(FirmwareRevoked, $"{f.LogicalName} runs revoked firmware {f.Installed}.");
                }
                else if (f.Kind == FirmwareFindingKind.Outdated && assessable.Contains(FirmwareCurrent))
                {
                    Add(FirmwareCurrent, $"{f.LogicalName} runs {f.Installed}; {f.TargetVersion} is approved.");
                }
            }

            if (assessable.Contains(BaselineDrift))
            {
                foreach (var d in i.Drift.Where(d => d.Status == DriftStatus.Drifted))
                {
                    Add(BaselineDrift, $"{d.BaselineName}: {d.Item} is {d.Actual ?? "unknown"}, expected {d.Rule.Op} {d.Rule.Expected}.", d.Rule.Severity switch
                    {
                        Severity.Critical => FindingSeverity.Critical,
                        Severity.Major => FindingSeverity.Major,
                        Severity.Warning => FindingSeverity.Warning,
                        _ => FindingSeverity.Info,
                    });
                }
            }

            if (assessable.Contains(Certificates))
            {
                foreach (var (cert, ass) in i.Certificates.Where(c => c.Assessment.Health is not CertificateHealth.Good and not CertificateHealth.Superseded))
                {
                    Add(Certificates, $"Certificate {cert.Thumbprint[..8]}: {ass.Health} ({ass.Detail})", ass.Health is CertificateHealth.Expired or CertificateHealth.Revoked ? FindingSeverity.Critical : null);
                }
            }

            if (assessable.Contains(VendorSupport) && i.Support == ModelSupport.EndOfSupport)
            {
                Add(VendorSupport, $"{a.Model} is past its vendor end-of-support date.");
            }
        }

        return list;
    }

    /// <summary>Judges a batch. A failure with an approved, unexpired exception counts as waived. The score is passed over passed plus failed, as a percentage, ignoring waived and unassessed controls.</summary>
    public static ComplianceReport Evaluate(ComplianceBatch batch, IReadOnlyCollection<ComplianceException> exceptions, DateTimeOffset now, ComplianceOptions o, int maxFindings = 1000)
    {
        var waivers = exceptions.Where(e => e.Waives(now)).Select(e => (e.AssetId, Control: e.ControlId.ToUpperInvariant())).ToHashSet();
        var judged = batch.Inputs.Where(i => !AssetLifecycle.IsEnded(i.Asset.State) && i.Asset.State != AssetState.Decommissioned).ToList();
        var counts = Controls.ToDictionary(c => c.Id, _ => new int[3]);   // passed, failed, waived
        var all = new List<Finding>();
        var perBank = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in judged)
        {
            var findings = Check(i, now, o, batch.Assessable);
            var failedControls = findings.Select(f => f.ControlId).Distinct().ToList();
            var applicable = ApplicableControls(i.Asset, batch.Assessable);
            var bank = perBank.TryGetValue(i.Asset.BankCode, out var b) ? b : perBank[i.Asset.BankCode] = new int[2];
            foreach (var id in applicable)
            {
                if (!failedControls.Contains(id))
                {
                    counts[id][0]++;
                    bank[0]++;
                }
                else if (waivers.Contains((i.Asset.Id, id)))
                {
                    counts[id][2]++;
                }
                else
                {
                    counts[id][1]++;
                    bank[1]++;
                }
            }

            all.AddRange(findings.Where(f => !waivers.Contains((f.AssetId, f.ControlId))));
        }

        var summaries = Controls.Select(c => new ControlSummary(c, batch.Assessable.Contains(c.Id), counts[c.Id][0], counts[c.Id][1], counts[c.Id][2])).ToList();
        var passed = summaries.Sum(s => s.Passed);
        var failed = summaries.Sum(s => s.Failed);
        return new ComplianceReport(now, judged.Count, batch.Truncated, summaries, Score(passed, failed), [.. all.OrderByDescending(f => f.Severity).ThenBy(f => f.ControlId).Take(maxFindings)],
            perBank.ToDictionary(kv => kv.Key, kv => Score(kv.Value[0], kv.Value[1])));
    }

    public static double? Score(int passed, int failed) => passed + failed == 0 ? null : Math.Round(100.0 * passed / (passed + failed), 1);

    /// <summary>The controls that apply to an asset in its state, so an Ordered asset is not failed for a missing terminal.</summary>
    private static IEnumerable<string> ApplicableControls(Asset a, IReadOnlySet<string> assessable)
    {
        foreach (var c in Controls.Where(c => assessable.Contains(c.Id)))
        {
            var applies = c.Id switch
            {
                Linked => a.State == AssetState.Active,
                Lease => AssetLifecycle.IsOperational(a.State) && a.Ownership == OwnershipType.Leased,
                _ => AssetLifecycle.IsOperational(a.State),
            };
            if (applies)
            {
                yield return c.Id;
            }
        }
    }
}
