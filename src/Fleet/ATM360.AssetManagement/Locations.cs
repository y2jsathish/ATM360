namespace Atm360.AssetManagement;

/// <summary>Banks, regions and sites. Small tables; an administrator defines them before assets can be registered.</summary>
public interface ILocationStore
{
    Task<IReadOnlyList<Bank>> BanksAsync(CancellationToken ct);

    Task<IReadOnlyList<Region>> RegionsAsync(string bankCode, CancellationToken ct);

    Task<IReadOnlyList<Site>> SitesAsync(string bankCode, string? regionCode, CancellationToken ct);

    /// <summary>Returns false when the code already exists (or, for a region or site, when its parent does not).</summary>
    Task<bool> AddBankAsync(Bank bank, CancellationToken ct);

    Task<bool> AddRegionAsync(Region region, CancellationToken ct);

    Task<bool> AddSiteAsync(Site site, CancellationToken ct);
}

public sealed class InMemoryLocationStore : ILocationStore
{
    private readonly object _gate = new();
    private readonly List<Bank> _banks = [];
    private readonly List<Region> _regions = [];
    private readonly List<Site> _sites = [];

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public Task<IReadOnlyList<Bank>> BanksAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<Bank> r = [.. _banks];
            return Task.FromResult(r);
        }
    }

    public Task<IReadOnlyList<Region>> RegionsAsync(string bankCode, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<Region> r = [.. _regions.Where(x => Same(x.BankCode, bankCode))];
            return Task.FromResult(r);
        }
    }

    public Task<IReadOnlyList<Site>> SitesAsync(string bankCode, string? regionCode, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<Site> r = [.. _sites.Where(x => Same(x.BankCode, bankCode) && (regionCode is null || Same(x.RegionCode, regionCode)))];
            return Task.FromResult(r);
        }
    }

    public Task<bool> AddBankAsync(Bank bank, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_banks.Any(b => Same(b.Code, bank.Code)))
            {
                return Task.FromResult(false);
            }

            _banks.Add(bank with { Code = bank.Code.ToUpperInvariant() });
            return Task.FromResult(true);
        }
    }

    public Task<bool> AddRegionAsync(Region region, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_banks.Any(b => Same(b.Code, region.BankCode)) || _regions.Any(x => Same(x.BankCode, region.BankCode) && Same(x.Code, region.Code)))
            {
                return Task.FromResult(false);
            }

            _regions.Add(region with { BankCode = region.BankCode.ToUpperInvariant() });
            return Task.FromResult(true);
        }
    }

    public Task<bool> AddSiteAsync(Site site, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_regions.Any(x => Same(x.BankCode, site.BankCode) && Same(x.Code, site.RegionCode)) || _sites.Any(x => Same(x.BankCode, site.BankCode) && Same(x.Code, site.Code)))
            {
                return Task.FromResult(false);
            }

            _sites.Add(site with { BankCode = site.BankCode.ToUpperInvariant() });
            return Task.FromResult(true);
        }
    }
}
