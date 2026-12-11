namespace Atm360.AssetManagement;

/// <summary>A monitored terminal as the platform sees it (from <c>core.ATM</c> and the agent). The serial number is what the agent reported, when it did.</summary>
public sealed record MonitoredTerminal(string TerminalId, int AtmId, FleetVendor Vendor, string? SerialNumber, string? RegionCode);

public sealed record LinkProposal(Guid AssetId, string TerminalId, int AtmId, string Basis);

public enum ReconciliationIssue
{
    /// <summary>A monitored terminal with no asset record.</summary>
    UnregisteredTerminal,

    /// <summary>An Active or Maintenance asset whose terminal is not being monitored.</summary>
    NotMonitored,

    /// <summary>The linked terminal reports a different vendor.</summary>
    VendorMismatch,

    /// <summary>The linked terminal reports a different serial number.</summary>
    SerialMismatch,

    /// <summary>The terminal is claimed by more than one asset, or the serial matches more than one.</summary>
    Ambiguous,

    /// <summary>A retired, lost or ended asset whose terminal is still reporting.</summary>
    RetiredButReporting,
}

public sealed record ReconciliationFinding(ReconciliationIssue Issue, string TerminalId, Guid? AssetId, string Detail);

public sealed record ReconciliationReport(IReadOnlyList<LinkProposal> NewLinks, IReadOnlyList<ReconciliationFinding> Findings, int AssetsChecked, int TerminalsChecked)
{
    public bool Clean => Findings.Count == 0;
}

/// <summary>
/// Compares the asset repository with the terminals the platform monitors. Pure: it takes both lists and returns a report. It proposes links only when
/// the match is exact (terminal id, or vendor plus serial when the asset has no terminal yet) and unambiguous; everything else is a finding for a person.
/// </summary>
public static class AssetReconciler
{
    public static ReconciliationReport Compare(IReadOnlyList<Asset> assets, IReadOnlyList<MonitoredTerminal> terminals)
    {
        var findings = new List<ReconciliationFinding>();
        var links = new List<LinkProposal>();
        var live = assets.Where(a => !AssetLifecycle.IsEnded(a.State)).ToList();

        var byTerminal = live.Where(a => a.TerminalId is not null).GroupBy(a => a.TerminalId!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var bySerial = live.Where(a => a.TerminalId is null).GroupBy(a => (a.Vendor, Serial: a.SerialNumber.ToUpperInvariant())).ToDictionary(g => g.Key, g => g.ToList());
        var seenTerminals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var claimed = new HashSet<Guid>();

        foreach (var t in terminals)
        {
            seenTerminals.Add(t.TerminalId);
            if (byTerminal.TryGetValue(t.TerminalId, out var owners))
            {
                if (owners.Count > 1)
                {
                    findings.Add(new(ReconciliationIssue.Ambiguous, t.TerminalId, null, $"{owners.Count} assets claim this terminal."));
                    continue;
                }

                var a = owners[0];
                if (a.Vendor != t.Vendor && t.Vendor != FleetVendor.Unknown)
                {
                    findings.Add(new(ReconciliationIssue.VendorMismatch, t.TerminalId, a.Id, $"Asset says {a.Vendor}, terminal reports {t.Vendor}."));
                }

                if (!string.IsNullOrWhiteSpace(t.SerialNumber) && !string.Equals(a.SerialNumber, t.SerialNumber.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    findings.Add(new(ReconciliationIssue.SerialMismatch, t.TerminalId, a.Id, "Asset serial number differs from the one the agent reported."));
                }

                if (a.State is AssetState.Decommissioned or AssetState.Lost or AssetState.Decommissioning)
                {
                    findings.Add(new(ReconciliationIssue.RetiredButReporting, t.TerminalId, a.Id, $"Asset is {a.State} but the terminal is reporting."));
                }

                continue;
            }

            if (!string.IsNullOrWhiteSpace(t.SerialNumber) && bySerial.TryGetValue((t.Vendor, t.SerialNumber.Trim().ToUpperInvariant()), out var candidates))
            {
                if (candidates.Count == 1 && claimed.Add(candidates[0].Id))
                {
                    links.Add(new LinkProposal(candidates[0].Id, t.TerminalId, t.AtmId, "VendorAndSerial"));
                }
                else
                {
                    findings.Add(new(ReconciliationIssue.Ambiguous, t.TerminalId, null, "The serial number matches more than one asset, or the asset is already proposed for another terminal."));
                }

                continue;
            }

            findings.Add(new(ReconciliationIssue.UnregisteredTerminal, t.TerminalId, null, "No asset record for this monitored terminal."));
        }

        foreach (var a in live.Where(a => a.TerminalId is not null && AssetLifecycle.IsOperational(a.State) && !seenTerminals.Contains(a.TerminalId!)))
        {
            findings.Add(new(ReconciliationIssue.NotMonitored, a.TerminalId!, a.Id, $"Asset is {a.State} but its terminal is not being monitored."));
        }

        return new ReconciliationReport(links, findings, live.Count, terminals.Count);
    }
}
