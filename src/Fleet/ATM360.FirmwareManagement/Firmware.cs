using System.Text.RegularExpressions;
using Atm360.AssetManagement;
using Atm360.Inventory;

namespace Atm360.FirmwareManagement;

/// <summary>Options under <c>FleetManagement:Firmware</c>.</summary>
public sealed class FirmwareManagementOptions
{
    public bool Enabled { get; set; }
}

/// <summary>Same values as the <c>Status</c> column of <c>fleet.FirmwareImage</c> and <c>fleet.ConfigBaseline</c>.</summary>
public enum ReleaseStatus : byte
{
    Draft = 1,
    Approved = 2,
    Deprecated = 3,
    Revoked = 4,
}

/// <summary>
/// A firmware release the bank has recorded. This is metadata only: the file is kept in the bank's own secure store and <see cref="StorageRef"/> says where; its SHA-256
/// is recorded so whoever deploys it can check it. Nothing here pushes a file to a terminal.
/// </summary>
public sealed record FirmwareImage
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public required FleetVendor Vendor { get; init; }

    public required ComponentClass Class { get; init; }

    /// <summary>Part maker as the terminal reports it; null matches any.</summary>
    public string? Manufacturer { get; init; }

    /// <summary>Model name with <c>*</c> as the only wildcard, e.g. <c>SelfServ*</c>.</summary>
    public required string ModelPattern { get; init; }

    public required string FirmwareVersion { get; init; }

    public required string Sha256 { get; init; }

    public required long SizeBytes { get; init; }

    public required string StorageRef { get; init; }

    public string? ReleaseNotesRef { get; init; }

    /// <summary>The oldest firmware this image can be installed over. A component below it needs an intermediate release first.</summary>
    public string? MinCurrentVersion { get; init; }

    public ReleaseStatus Status { get; init; } = ReleaseStatus.Draft;

    public string? StatusReason { get; init; }

    public required string CreatedBy { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public string? ApprovedBy { get; init; }

    public DateTimeOffset? ApprovedUtc { get; init; }

    public long Revision { get; init; } = 1;

    public bool Matches(FleetVendor vendor, HardwareComponentRecord c) =>
        Vendor == vendor && Class == c.Class
        && (Manufacturer is null || string.Equals(Manufacturer, c.Manufacturer?.Trim(), StringComparison.OrdinalIgnoreCase))
        && Patterns.IsMatch(ModelPattern, c.Model);
}

public static class Patterns
{
    /// <summary>Case-insensitive match where <c>*</c> matches any run of characters. A null model matches only the pattern <c>*</c>.</summary>
    public static bool IsMatch(string pattern, string? text)
    {
        if (pattern == "*")
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var rx = "^" + Regex.Escape(pattern.Trim()).Replace("\\*", ".*", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(text.Trim(), rx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    }

    public static bool IsValid(string? pattern) => !string.IsNullOrWhiteSpace(pattern) && pattern.Length <= 100 && Regex.IsMatch(pattern, "^[A-Za-z0-9 ._\\-*]+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
}

public sealed record RegisterFirmwareRequest
{
    public required FleetVendor Vendor { get; init; }

    public required ComponentClass Class { get; init; }

    public string? Manufacturer { get; init; }

    public required string ModelPattern { get; init; }

    public required string FirmwareVersion { get; init; }

    public required string Sha256 { get; init; }

    public required long SizeBytes { get; init; }

    public required string StorageRef { get; init; }

    public string? ReleaseNotesRef { get; init; }

    public string? MinCurrentVersion { get; init; }
}

public enum FirmwareStoreOutcome
{
    Ok,
    NotFound,
    VersionConflict,
    Duplicate,
}

public interface IFirmwareStore
{
    Task<FirmwareImage?> GetAsync(Guid id, CancellationToken ct);

    Task<FirmwareStoreOutcome> AddAsync(FirmwareImage image, CancellationToken ct);

    Task<FirmwareStoreOutcome> ReplaceAsync(FirmwareImage image, long expectedRevision, CancellationToken ct);

    Task<IReadOnlyList<FirmwareImage>> ListAsync(FleetVendor? vendor, ComponentClass? cls, ReleaseStatus? status, CancellationToken ct);
}

public sealed class InMemoryFirmwareStore : IFirmwareStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, FirmwareImage> _all = [];
    private long _seq;

    public Task<FirmwareImage?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_all.GetValueOrDefault(id));
        }
    }

    public Task<FirmwareStoreOutcome> AddAsync(FirmwareImage i, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_all.Values.Any(o => Same(o, i)))
            {
                return Task.FromResult(FirmwareStoreOutcome.Duplicate);
            }

            _all[i.Id] = i with { Seq = ++_seq };
            return Task.FromResult(FirmwareStoreOutcome.Ok);
        }
    }

    public Task<FirmwareStoreOutcome> ReplaceAsync(FirmwareImage i, long expectedRevision, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_all.TryGetValue(i.Id, out var cur))
            {
                return Task.FromResult(FirmwareStoreOutcome.NotFound);
            }

            if (cur.Revision != expectedRevision)
            {
                return Task.FromResult(FirmwareStoreOutcome.VersionConflict);
            }

            _all[i.Id] = i with { Seq = cur.Seq };
            return Task.FromResult(FirmwareStoreOutcome.Ok);
        }
    }

    public Task<IReadOnlyList<FirmwareImage>> ListAsync(FleetVendor? vendor, ComponentClass? cls, ReleaseStatus? status, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<FirmwareImage> r = [.. _all.Values.Where(i => (vendor is null || i.Vendor == vendor) && (cls is null || i.Class == cls) && (status is null || i.Status == status)).OrderBy(i => i.Seq)];
            return Task.FromResult(r);
        }
    }

    // The same release registered twice: same vendor, class, maker, model pattern and version.
    private static bool Same(FirmwareImage a, FirmwareImage b) =>
        a.Vendor == b.Vendor && a.Class == b.Class && string.Equals(a.Manufacturer, b.Manufacturer, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.ModelPattern, b.ModelPattern, StringComparison.OrdinalIgnoreCase) && string.Equals(a.FirmwareVersion, b.FirmwareVersion, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The firmware catalogue rules. A release starts as a Draft and becomes Approved only when a different person from its creator approves it. Approved releases can be
/// Deprecated (still valid, not recommended) or Revoked (must not be used; anything running it is flagged). Nothing here reaches a terminal.
/// </summary>
public sealed class FirmwareCatalogue(IFirmwareStore store, TimeProvider time)
{
    private static readonly Regex Hex = new("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    public async Task<FleetResult<FirmwareImage>> RegisterAsync(RegisterFirmwareRequest r, string actor, CancellationToken ct)
    {
        var errors = new List<string?>
        {
            AssetValidation.CheckText(actor, "actor", 128, true),
            AssetValidation.CheckText(r.Manufacturer, "Manufacturer", 100, false),
            AssetValidation.CheckText(r.FirmwareVersion, "FirmwareVersion", 64, true),
            AssetValidation.CheckText(r.StorageRef, "StorageRef", 300, true),
            AssetValidation.CheckText(r.ReleaseNotesRef, "ReleaseNotesRef", 300, false),
            AssetValidation.CheckText(r.MinCurrentVersion, "MinCurrentVersion", 64, false),
        }.OfType<string>().ToList();
        if (r.Vendor == FleetVendor.Unknown || !Enum.IsDefined(r.Vendor))
        {
            errors.Add("Vendor must be one of the supported vendors.");
        }

        if (!Enum.IsDefined(r.Class))
        {
            errors.Add("Class is not recognised.");
        }

        if (!Patterns.IsValid(r.ModelPattern))
        {
            errors.Add("ModelPattern may contain letters, digits, space, dot, dash, underscore and * only.");
        }

        if (!Hex.IsMatch(r.Sha256 ?? string.Empty))
        {
            errors.Add("Sha256 must be 64 hexadecimal characters.");
        }

        if (r.SizeBytes <= 0)
        {
            errors.Add("SizeBytes must be greater than zero.");
        }

        if (!InventorySummary.HasNumber(r.FirmwareVersion))
        {
            errors.Add("FirmwareVersion must contain at least one number.");
        }

        if (r.MinCurrentVersion is not null && !InventorySummary.HasNumber(r.MinCurrentVersion))
        {
            errors.Add("MinCurrentVersion must contain at least one number.");
        }

        if (errors.Count > 0)
        {
            return FleetResult<FirmwareImage>.Fail(FleetError.Invalid, string.Join(" ", errors));
        }

        var image = new FirmwareImage
        {
            Id = Guid.NewGuid(),
            Vendor = r.Vendor,
            Class = r.Class,
            Manufacturer = string.IsNullOrWhiteSpace(r.Manufacturer) ? null : r.Manufacturer.Trim(),
            ModelPattern = r.ModelPattern.Trim(),
            FirmwareVersion = r.FirmwareVersion.Trim(),
            Sha256 = (r.Sha256 ?? string.Empty).ToLowerInvariant(),
            SizeBytes = r.SizeBytes,
            StorageRef = r.StorageRef.Trim(),
            ReleaseNotesRef = string.IsNullOrWhiteSpace(r.ReleaseNotesRef) ? null : r.ReleaseNotesRef.Trim(),
            MinCurrentVersion = string.IsNullOrWhiteSpace(r.MinCurrentVersion) ? null : r.MinCurrentVersion.Trim(),
            CreatedBy = actor.Trim(),
            CreatedUtc = time.GetUtcNow(),
        };
        return await store.AddAsync(image, ct) == FirmwareStoreOutcome.Ok
            ? FleetResult<FirmwareImage>.Success(image)
            : FleetResult<FirmwareImage>.Fail(FleetError.Duplicate, "This release is already in the catalogue.");
    }

    /// <summary>Draft to Approved. The approver must be a different person from the creator.</summary>
    public async Task<FleetResult<FirmwareImage>> ApproveAsync(Guid id, long expectedRevision, string approver, CancellationToken ct)
    {
        var cur = await store.GetAsync(id, ct);
        if (cur is null)
        {
            return FleetResult<FirmwareImage>.Fail(FleetError.NotFound, "Firmware release not found.");
        }

        if (AssetValidation.CheckText(approver, "approver", 128, true) is { } e)
        {
            return FleetResult<FirmwareImage>.Fail(FleetError.Invalid, e);
        }

        if (cur.Status != ReleaseStatus.Draft)
        {
            return FleetResult<FirmwareImage>.Fail(FleetError.NotAllowed, $"Only a Draft can be approved; this one is {cur.Status}.");
        }

        if (string.Equals(cur.CreatedBy, approver.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return FleetResult<FirmwareImage>.Fail(FleetError.NeedsApproval, "A release must be approved by someone other than the person who registered it.");
        }

        return await Save(cur with { Status = ReleaseStatus.Approved, ApprovedBy = approver.Trim(), ApprovedUtc = time.GetUtcNow(), Revision = cur.Revision + 1 }, expectedRevision, ct);
    }

    /// <summary>Approved to Deprecated, or Approved/Deprecated to Revoked. A reason is required.</summary>
    public async Task<FleetResult<FirmwareImage>> RetireAsync(Guid id, long expectedRevision, ReleaseStatus to, string reason, string actor, CancellationToken ct)
    {
        var cur = await store.GetAsync(id, ct);
        if (cur is null)
        {
            return FleetResult<FirmwareImage>.Fail(FleetError.NotFound, "Firmware release not found.");
        }

        var text = AssetValidation.CheckText(reason, "reason", 300, true) ?? AssetValidation.CheckText(actor, "actor", 128, true);
        if (text is not null)
        {
            return FleetResult<FirmwareImage>.Fail(FleetError.Invalid, text);
        }

        var ok = (cur.Status, to) is (ReleaseStatus.Approved, ReleaseStatus.Deprecated) or (ReleaseStatus.Approved, ReleaseStatus.Revoked) or (ReleaseStatus.Deprecated, ReleaseStatus.Revoked);
        return ok
            ? await Save(cur with { Status = to, StatusReason = $"{reason.Trim()} ({actor.Trim()})", Revision = cur.Revision + 1 }, expectedRevision, ct)
            : FleetResult<FirmwareImage>.Fail(FleetError.NotAllowed, $"A release cannot move from {cur.Status} to {to}.");
    }

    public Task<FirmwareImage?> GetAsync(Guid id, CancellationToken ct) => store.GetAsync(id, ct);

    public Task<IReadOnlyList<FirmwareImage>> ListAsync(FleetVendor? vendor, ComponentClass? cls, ReleaseStatus? status, CancellationToken ct) => store.ListAsync(vendor, cls, status, ct);

    private async Task<FleetResult<FirmwareImage>> Save(FirmwareImage next, long expectedRevision, CancellationToken ct) => await store.ReplaceAsync(next, expectedRevision, ct) switch
    {
        FirmwareStoreOutcome.Ok => FleetResult<FirmwareImage>.Success(next),
        FirmwareStoreOutcome.NotFound => FleetResult<FirmwareImage>.Fail(FleetError.NotFound, "Firmware release not found."),
        _ => FleetResult<FirmwareImage>.Fail(FleetError.Conflict, "The release was changed by someone else. Reload and try again."),
    };
}
