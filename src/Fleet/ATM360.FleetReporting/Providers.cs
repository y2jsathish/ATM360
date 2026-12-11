using Atm360.AssetManagement;
using Atm360.CapacityPlanning;
using Atm360.Compliance;

namespace Atm360.FleetReporting;

/// <summary>One report. A provider reads through the fleet services, which apply the caller's scope, so a report can never show more than its caller may see.</summary>
public interface IReportProvider
{
    ReportDefinition Definition { get; }

    Task<ReportTable> RunAsync(ReportRequest request, FleetScope scope, int maxRows, CancellationToken ct);
}

internal static class Tbl
{
    internal static (IReadOnlyList<IReadOnlyList<string>> Rows, bool Truncated) Cut(IEnumerable<IReadOnlyList<string>> rows, int max, bool alreadyTruncated)
    {
        var list = rows.Take(max + 1).ToList();
        var cut = list.Count > max;
        return ([.. list.Take(max)], cut || alreadyTruncated);
    }

    internal static IReadOnlyList<string> R(params string[] cells) => cells;
}

/// <summary>Every asset in scope with its state, location and dates. Serial numbers and tags are business identifiers, not secrets.</summary>
public sealed class AssetRegisterReport(AssetService assets, TimeProvider time) : IReportProvider
{
    public ReportDefinition Definition { get; } = new("asset-register", "Asset register", "Every asset that is not disposed or cancelled, with its bank, region, vendor, model, state and key dates.", ["bank", "region", "vendor"]);

    public async Task<ReportTable> RunAsync(ReportRequest r, FleetScope scope, int maxRows, CancellationToken ct)
    {
        var (items, truncated) = await AssetLoader.LoadAsync(assets, scope, r.Bank?.ToUpperInvariant(), r.Region, r.Vendor, maxRows, false, ct);
        var rows = items.OrderBy(a => a.BankCode, StringComparer.Ordinal).ThenBy(a => a.AssetTag, StringComparer.Ordinal).Select(a => Tbl.R(
            a.AssetTag, a.BankCode, a.RegionCode, a.SiteCode ?? string.Empty, a.Vendor.ToString(), a.Model, a.SerialNumber, a.TerminalId ?? string.Empty, a.State.ToString(), a.Ownership.ToString(),
            ReportRenderer.Cell(a.CommissionedUtc), ReportRenderer.Cell(a.WarrantyEndUtc), ReportRenderer.Cell(a.LeaseEndUtc)));
        var (list, cut) = Tbl.Cut(rows, maxRows, truncated);
        return new ReportTable(Definition.Id, Definition.Title, time.GetUtcNow(), ["AssetTag", "Bank", "Region", "Site", "Vendor", "Model", "SerialNumber", "TerminalId", "State", "Ownership", "CommissionedUtc", "WarrantyEndUtc", "LeaseEndUtc"], list, cut, []);
    }
}

/// <summary>Availability and counts per bank from the stored live status.</summary>
public sealed class FleetHealthReportProvider(FleetHealthService health, TimeProvider time) : IReportProvider
{
    public ReportDefinition Definition { get; } = new("fleet-health", "Fleet health by bank", "Operational assets and their stored live status per bank, with availability. Missing, unknown and unlinked assets are counted apart.", ["bank", "region", "vendor"]);

    public async Task<ReportTable> RunAsync(ReportRequest r, FleetScope scope, int maxRows, CancellationToken ct)
    {
        var rep = await health.ReportAsync(scope, r.Bank, r.Region, r.Vendor, ct);
        var rows = rep.ByBank.Select(g => Tbl.R(g.Key, ReportRenderer.Cell(g.Counts.Assets), ReportRenderer.Cell(g.Counts.InService), ReportRenderer.Cell(g.Counts.Degraded), ReportRenderer.Cell(g.Counts.OutOfService),
            ReportRenderer.Cell(g.Counts.Disconnected), ReportRenderer.Cell(g.Counts.Silent), ReportRenderer.Cell(g.Counts.Maintenance), ReportRenderer.Cell(g.Counts.Unknown), ReportRenderer.Cell(g.Counts.NoStatus),
            ReportRenderer.Cell(g.Counts.Unlinked), ReportRenderer.Cell(g.Counts.Availability)));
        var (list, cut) = Tbl.Cut(rows, maxRows, rep.Truncated);
        return new ReportTable(Definition.Id, Definition.Title, time.GetUtcNow(), ["Bank", "Assets", "InService", "Degraded", "OutOfService", "Disconnected", "Silent", "Maintenance", "Unknown", "NoStatus", "Unlinked", "AvailabilityPercent"], list, cut,
            [$"Fleet availability: {ReportRenderer.Cell(rep.Total.Availability)} percent. Availability leaves out maintenance, unknown, no-status and unlinked assets."]);
    }
}

/// <summary>Compliance score and the result of each control.</summary>
public sealed class ComplianceReportProvider(ComplianceService compliance, TimeProvider time) : IReportProvider
{
    public ReportDefinition Definition { get; } = new("compliance-summary", "Compliance summary", "Each control with how many assets passed, failed or were waived. A control that could not be checked is marked not assessed.", ["bank", "region", "vendor"]);

    public async Task<ReportTable> RunAsync(ReportRequest r, FleetScope scope, int maxRows, CancellationToken ct)
    {
        var rep = await compliance.EvaluateAsync(scope, r.Bank, r.Region, r.Vendor, null, ct);
        var rows = rep.Controls.Select(c => Tbl.R(c.Control.Id, c.Control.Title, c.Control.Severity.ToString(), c.Assessed ? "Yes" : "No", ReportRenderer.Cell(c.Passed), ReportRenderer.Cell(c.Failed), ReportRenderer.Cell(c.Waived)));
        var (list, cut) = Tbl.Cut(rows, maxRows, rep.Truncated);
        var notes = new List<string> { $"Assets checked: {rep.AssetsChecked}. Score: {ReportRenderer.Cell(rep.Score)} percent." };
        notes.AddRange(rep.ScoreByBank.OrderBy(b => b.Key, StringComparer.Ordinal).Select(b => $"{b.Key}: {ReportRenderer.Cell(b.Value)} percent"));
        return new ReportTable(Definition.Id, Definition.Title, time.GetUtcNow(), ["Control", "Title", "Severity", "Assessed", "Passed", "Failed", "Waived"], list, cut, notes);
    }
}

/// <summary>Which assets fall due for refresh, by quarter, against the plan.</summary>
public sealed class RefreshForecastReportProvider(CapacityService capacity, TimeProvider time) : IReportProvider
{
    public ReportDefinition Definition { get; } = new("refresh-forecast", "Refresh forecast", "Assets falling due for refresh by quarter and bank (the earlier of age and vendor end of support), with planned units and the unplanned gap.", ["bank"]);

    public async Task<ReportTable> RunAsync(ReportRequest r, FleetScope scope, int maxRows, CancellationToken ct)
    {
        var f = await capacity.RefreshAsync(scope, r.Bank, ct);
        var rows = f.Rows.Select(x => Tbl.R(x.Period, x.BankCode, ReportRenderer.Cell(x.Due), ReportRenderer.Cell(x.DueByAge), ReportRenderer.Cell(x.DueByEndOfSupport), ReportRenderer.Cell(x.Planned), ReportRenderer.Cell(x.Gap)));
        var (list, cut) = Tbl.Cut(rows, maxRows, false);
        return new ReportTable(Definition.Id, Definition.Title, time.GetUtcNow(), ["Period", "Bank", "Due", "DueByAge", "DueByEndOfSupport", "Planned", "Gap"], list, cut, [$"Refresh age: {f.RefreshAgeYears} years. Live assets: {f.LiveAssets}. Overdue: {f.Overdue}."]);
    }
}

/// <summary>Vendor support status of the fleet and contracts ending soon.</summary>
public sealed class VendorSupportReportProvider(AssetService assets, VendorService vendors, TimeProvider time) : IReportProvider
{
    public ReportDefinition Definition { get; } = new("vendor-support", "Vendor support", "Per vendor: assets by support status (supported, past end of sale, past end of support, unknown) and support contracts active or ending within 90 days.", ["bank", "region"]);

    public async Task<ReportTable> RunAsync(ReportRequest r, FleetScope scope, int maxRows, CancellationToken ct)
    {
        var (items, truncated) = await AssetLoader.LoadAsync(assets, scope, r.Bank?.ToUpperInvariant(), r.Region, null, 500_000, false, ct);
        var sum = await vendors.SummaryAsync([.. items], scope, ct);
        var rows = sum.Select(s => Tbl.R(s.DisplayName, ReportRenderer.Cell(s.Assets), ReportRenderer.Cell(s.Supported), ReportRenderer.Cell(s.EndOfSale), ReportRenderer.Cell(s.EndOfSupport), ReportRenderer.Cell(s.Unknown), ReportRenderer.Cell(s.ActiveContracts), ReportRenderer.Cell(s.ContractsExpiringSoon)));
        var (list, cut) = Tbl.Cut(rows, maxRows, truncated);
        return new ReportTable(Definition.Id, Definition.Title, time.GetUtcNow(), ["Vendor", "Assets", "Supported", "PastEndOfSale", "PastEndOfSupport", "Unknown", "ActiveContracts", "ContractsEndingSoon"], list, cut, []);
    }
}
