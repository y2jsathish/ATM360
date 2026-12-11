using System.Text.RegularExpressions;
using Atm360.AssetManagement;

namespace Atm360.CertificateManagement;

public enum CertStoreOutcome
{
    Ok,
    NotFound,
    VersionConflict,
    Duplicate,
}

/// <summary>Everything one observation changes, applied together: a new certificate or an update to a known one, certificates it supersedes, and renewals it completes.</summary>
public sealed record ObservationWrite(CertificateRecord? Add, (CertificateRecord Rec, long ExpectedRevision)? Update, IReadOnlyList<(CertificateRecord Rec, long ExpectedRevision)> Others, IReadOnlyList<(RenewalRequest Rec, long ExpectedRevision)> Renewals);

public interface ICertificateStore
{
    Task<CertificateRecord?> GetAsync(Guid id, CancellationToken ct);

    Task<CertificateRecord?> FindByThumbprintAsync(string thumbprint, CancellationToken ct);

    /// <summary>Active certificates for one terminal and purpose.</summary>
    Task<IReadOnlyList<CertificateRecord>> ActiveForAsync(string terminalId, CertificatePurpose purpose, CancellationToken ct);

    Task<CertStoreOutcome> ApplyAsync(ObservationWrite write, CancellationToken ct);

    Task<CertStoreOutcome> ReplaceAsync(CertificateRecord rec, long expectedRevision, CancellationToken ct);

    Task<IReadOnlyList<CertificateRecord>> QueryAsync(CertificateQuery q, FleetScope scope, int limit, CancellationToken ct);

    Task<RenewalRequest?> GetRenewalAsync(Guid id, CancellationToken ct);

    Task<IReadOnlyList<RenewalRequest>> OpenRenewalsForAsync(string? terminalId, CertificatePurpose purpose, CancellationToken ct);

    Task<IReadOnlyList<RenewalRequest>> ListRenewalsAsync(RenewalState? state, int limit, CancellationToken ct);

    Task<CertStoreOutcome> AddRenewalAsync(RenewalRequest r, CancellationToken ct);

    Task<CertStoreOutcome> ReplaceRenewalAsync(RenewalRequest r, long expectedRevision, CancellationToken ct);
}

public sealed class InMemoryCertificateStore : ICertificateStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, CertificateRecord> _certs = [];
    private readonly Dictionary<Guid, RenewalRequest> _renewals = [];
    private long _seq;

    public Task<CertificateRecord?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_certs.GetValueOrDefault(id));
        }
    }

    public Task<CertificateRecord?> FindByThumbprintAsync(string thumbprint, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_certs.Values.FirstOrDefault(c => string.Equals(c.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public Task<IReadOnlyList<CertificateRecord>> ActiveForAsync(string terminalId, CertificatePurpose purpose, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<CertificateRecord> r = [.. _certs.Values.Where(c => c.State == CertificateState.Active && c.Purpose == purpose && string.Equals(c.TerminalId, terminalId, StringComparison.Ordinal))];
            return Task.FromResult(r);
        }
    }

    public Task<CertStoreOutcome> ApplyAsync(ObservationWrite w, CancellationToken ct)
    {
        lock (_gate)
        {
            // Check everything first so a conflict changes nothing.
            if (w.Add is not null && _certs.Values.Any(c => string.Equals(c.Thumbprint, w.Add.Thumbprint, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(CertStoreOutcome.Duplicate);
            }

            var certWrites = new List<(CertificateRecord Rec, long Rev)>();
            if (w.Update is { } u)
            {
                certWrites.Add((u.Rec, u.ExpectedRevision));
            }

            certWrites.AddRange(w.Others.Select(x => (x.Rec, x.ExpectedRevision)));
            foreach (var (rec, rev) in certWrites)
            {
                if (!_certs.TryGetValue(rec.Id, out var cur) || cur.Revision != rev)
                {
                    return Task.FromResult(CertStoreOutcome.VersionConflict);
                }
            }

            foreach (var (rec, rev) in w.Renewals)
            {
                if (!_renewals.TryGetValue(rec.Id, out var cur) || cur.Revision != rev)
                {
                    return Task.FromResult(CertStoreOutcome.VersionConflict);
                }
            }

            if (w.Add is not null)
            {
                _certs[w.Add.Id] = w.Add with { Seq = ++_seq };
            }

            foreach (var (rec, _) in certWrites)
            {
                _certs[rec.Id] = rec with { Seq = _certs[rec.Id].Seq };
            }

            foreach (var (rec, _) in w.Renewals)
            {
                _renewals[rec.Id] = rec;
            }

            return Task.FromResult(CertStoreOutcome.Ok);
        }
    }

    public Task<CertStoreOutcome> ReplaceAsync(CertificateRecord rec, long expectedRevision, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_certs.TryGetValue(rec.Id, out var cur))
            {
                return Task.FromResult(CertStoreOutcome.NotFound);
            }

            if (cur.Revision != expectedRevision)
            {
                return Task.FromResult(CertStoreOutcome.VersionConflict);
            }

            _certs[rec.Id] = rec with { Seq = cur.Seq };
            return Task.FromResult(CertStoreOutcome.Ok);
        }
    }

    public Task<IReadOnlyList<CertificateRecord>> QueryAsync(CertificateQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            IEnumerable<CertificateRecord> rows = _certs.Values.Where(c => c.Seq > q.AfterSeq && scope.Allows(c.BankCode, c.RegionCode, c.Vendor ?? FleetVendor.Unknown));
            if (q.BankCode is not null)
            {
                rows = rows.Where(c => string.Equals(c.BankCode, q.BankCode, StringComparison.OrdinalIgnoreCase));
            }

            if (q.RegionCode is not null)
            {
                rows = rows.Where(c => string.Equals(c.RegionCode, q.RegionCode, StringComparison.OrdinalIgnoreCase));
            }

            if (q.TerminalId is not null)
            {
                rows = rows.Where(c => string.Equals(c.TerminalId, q.TerminalId, StringComparison.Ordinal));
            }

            if (q.Purpose is { } p)
            {
                rows = rows.Where(c => c.Purpose == p);
            }

            if (q.State is { } s)
            {
                rows = rows.Where(c => c.State == s);
            }

            if (q.ExpiresBefore is { } e)
            {
                rows = rows.Where(c => c.NotAfterUtc <= e);
            }

            IReadOnlyList<CertificateRecord> r = [.. rows.OrderBy(c => c.Seq).Take(limit)];
            return Task.FromResult(r);
        }
    }

    public Task<RenewalRequest?> GetRenewalAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_renewals.GetValueOrDefault(id));
        }
    }

    public Task<IReadOnlyList<RenewalRequest>> OpenRenewalsForAsync(string? terminalId, CertificatePurpose purpose, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<RenewalRequest> r = [.. _renewals.Values.Where(x => x.IsOpen && x.Purpose == purpose && string.Equals(x.TerminalId, terminalId, StringComparison.Ordinal))];
            return Task.FromResult(r);
        }
    }

    public Task<IReadOnlyList<RenewalRequest>> ListRenewalsAsync(RenewalState? state, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<RenewalRequest> r = [.. _renewals.Values.Where(x => state is null || x.State == state).OrderByDescending(x => x.CreatedUtc).Take(limit)];
            return Task.FromResult(r);
        }
    }

    public Task<CertStoreOutcome> AddRenewalAsync(RenewalRequest r, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_renewals.Values.Any(x => x.IsOpen && x.CertificateId == r.CertificateId))
            {
                return Task.FromResult(CertStoreOutcome.Duplicate);
            }

            _renewals[r.Id] = r;
            return Task.FromResult(CertStoreOutcome.Ok);
        }
    }

    public Task<CertStoreOutcome> ReplaceRenewalAsync(RenewalRequest r, long expectedRevision, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_renewals.TryGetValue(r.Id, out var cur))
            {
                return Task.FromResult(CertStoreOutcome.NotFound);
            }

            if (cur.Revision != expectedRevision)
            {
                return Task.FromResult(CertStoreOutcome.VersionConflict);
            }

            _renewals[r.Id] = r;
            return Task.FromResult(CertStoreOutcome.Ok);
        }
    }
}

/// <summary>
/// The certificate register. It records public facts that an administrator or an automated feed (a CA export, a certificate scan) supplies. It does not read a certificate from a terminal,
/// issue one, install one or remove one, and it refuses anything that looks like private key material.
/// </summary>
public sealed class CertificateService(ICertificateStore store, IAssetStore assets, CertificateOptions options, TimeProvider time)
{
    private static readonly Regex Hex = new("^([0-9A-F]{40}|[0-9A-F]{64})$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    private static readonly Regex Serial = new("^[0-9A-F]{1,80}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    public static string NormaliseHex(string s) => new string(s.Where(c => !char.IsWhiteSpace(c) && c != ':').ToArray()).ToUpperInvariant();

    private static bool LooksLikeSecret(string? s) => s is not null && (s.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase) || s.Contains("BEGIN ", StringComparison.OrdinalIgnoreCase) || s.Contains("-----", StringComparison.Ordinal));

    /// <summary>Records one certificate seen by a feed or an administrator. A thumbprint already known only has its last-seen time refreshed (its facts never change).</summary>
    public async Task<FleetResult<CertificateRecord>> ObserveAsync(CertificateObservation o, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<CertificateRecord>.Fail(FleetError.Disabled, "Certificate management is not enabled.");
        }

        var errors = new List<string?>
        {
            AssetValidation.CheckText(actor, "actor", 128, true),
            AssetValidation.CheckText(o.Subject, "Subject", 500, true),
            AssetValidation.CheckText(o.Issuer, "Issuer", 500, true),
            AssetValidation.CheckText(o.KeyAlgorithm, "KeyAlgorithm", 20, true),
            AssetValidation.CheckText(o.Source, "Source", 100, true),
            AssetValidation.CheckText(o.TerminalId, "TerminalId", 32, false),
            AssetValidation.CheckText(o.BankCode, "BankCode", 20, false),
            AssetValidation.CheckText(o.RegionCode, "RegionCode", 50, false),
        }.OfType<string>().ToList();
        var thumb = NormaliseHex(o.Thumbprint ?? string.Empty);
        var serial = NormaliseHex(o.SerialNumber ?? string.Empty);
        if (!Hex.IsMatch(thumb))
        {
            errors.Add("Thumbprint must be 40 or 64 hexadecimal characters.");
        }

        if (!Serial.IsMatch(serial))
        {
            errors.Add("SerialNumber must be hexadecimal.");
        }

        if (!Enum.IsDefined(o.Purpose))
        {
            errors.Add("Purpose is not recognised.");
        }

        if (o.NotAfterUtc <= o.NotBeforeUtc)
        {
            errors.Add("NotAfterUtc must be after NotBeforeUtc.");
        }

        if (o.KeySizeBits is < 128 or > 16384)
        {
            errors.Add("KeySizeBits is out of range.");
        }

        if (new[] { o.Subject, o.Issuer, o.Source, o.KeyAlgorithm }.Any(LooksLikeSecret))
        {
            errors.Add("A field looks like certificate or key material. Only public facts are accepted.");
        }

        if (errors.Count > 0)
        {
            return FleetResult<CertificateRecord>.Fail(FleetError.Invalid, string.Join(" ", errors));
        }

        var now = time.GetUtcNow();
        string bank, region;
        FleetVendor? vendor = null;
        Guid? assetId = null;
        string? terminal = string.IsNullOrWhiteSpace(o.TerminalId) ? null : o.TerminalId.Trim();
        if (terminal is not null)
        {
            var asset = await assets.FindByTerminalAsync(terminal, ct);
            if (asset is null || !scope.Allows(asset))
            {
                return FleetResult<CertificateRecord>.Fail(FleetError.NotFound, "No asset is registered for that terminal.");
            }

            (bank, region, vendor, assetId) = (asset.BankCode, asset.RegionCode, asset.Vendor, asset.Id);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(o.BankCode) || string.IsNullOrWhiteSpace(o.RegionCode))
            {
                return FleetResult<CertificateRecord>.Fail(FleetError.Invalid, "A certificate with no terminal needs a bank and a region.");
            }

            (bank, region) = (o.BankCode.Trim().ToUpperInvariant(), o.RegionCode.Trim());
            if (!scope.Allows(bank, region, FleetVendor.Unknown))
            {
                return FleetResult<CertificateRecord>.Fail(FleetError.NotAllowed, "The bank or region is outside your scope.");
            }
        }

        var known = await store.FindByThumbprintAsync(thumb, ct);
        if (known is not null)
        {
            if (!scope.Allows(known.BankCode, known.RegionCode, known.Vendor ?? FleetVendor.Unknown))
            {
                return FleetResult<CertificateRecord>.Fail(FleetError.NotFound, "Certificate not found.");
            }

            var seen = known with { LastSeenUtc = now, Revision = known.Revision + 1 };
            return await store.ApplyAsync(new ObservationWrite(null, (seen, known.Revision), [], []), ct) == CertStoreOutcome.Ok
                ? FleetResult<CertificateRecord>.Success(seen)
                : FleetResult<CertificateRecord>.Fail(FleetError.Conflict, "The certificate was changed by someone else. Try again.");
        }

        var rec = new CertificateRecord
        {
            Id = Guid.NewGuid(), BankCode = bank, RegionCode = region, Vendor = vendor, AssetId = assetId, TerminalId = terminal, Purpose = o.Purpose, Thumbprint = thumb, Subject = o.Subject.Trim(),
            Issuer = o.Issuer.Trim(), SerialNumber = serial, NotBeforeUtc = o.NotBeforeUtc, NotAfterUtc = o.NotAfterUtc, KeyAlgorithm = o.KeyAlgorithm.Trim().ToUpperInvariant(), KeySizeBits = o.KeySizeBits,
            FirstSeenUtc = now, LastSeenUtc = now, Source = o.Source.Trim(),
        };

        // A newer certificate for the same terminal and purpose supersedes older active ones, and completes an open renewal for them.
        var others = new List<(CertificateRecord, long)>();
        var renewals = new List<(RenewalRequest, long)>();
        IEnumerable<CertificateRecord> older = terminal is not null
            ? await store.ActiveForAsync(terminal, o.Purpose, ct)
            : (await store.QueryAsync(new CertificateQuery { BankCode = bank, RegionCode = region, Purpose = o.Purpose, State = CertificateState.Active }, FleetScope.All, 1000, ct))
                .Where(c => c.TerminalId is null && string.Equals(c.Subject, rec.Subject, StringComparison.OrdinalIgnoreCase));
        foreach (var old in older.Where(c => c.NotAfterUtc < rec.NotAfterUtc))
        {
            others.Add((old with { State = CertificateState.Superseded, StateReason = $"Replaced by {thumb[..8]}", Revision = old.Revision + 1 }, old.Revision));
        }

        foreach (var r in await store.OpenRenewalsForAsync(terminal, o.Purpose, ct))
        {
            if (others.Any(x => x.Item1.Id == r.CertificateId))
            {
                renewals.Add((r with { State = RenewalState.Completed, CompletedUtc = now, ReplacementThumbprint = thumb, Revision = r.Revision + 1 }, r.Revision));
            }
        }

        return await store.ApplyAsync(new ObservationWrite(rec, null, others, renewals), ct) switch
        {
            CertStoreOutcome.Ok => FleetResult<CertificateRecord>.Success(rec),
            CertStoreOutcome.Duplicate => FleetResult<CertificateRecord>.Fail(FleetError.Duplicate, "That certificate is already registered."),
            _ => FleetResult<CertificateRecord>.Fail(FleetError.Conflict, "The register changed while this was recorded. Try again."),
        };
    }

    /// <summary>Marks a certificate revoked in the register, with a reason. This is a record for tracking and for the advisory list; the API's own revocation list is configured separately.</summary>
    public async Task<FleetResult<CertificateRecord>> RevokeAsync(Guid id, long expectedRevision, string reason, string actor, FleetScope scope, CancellationToken ct)
    {
        var cur = await store.GetAsync(id, ct);
        if (cur is null || !scope.Allows(cur.BankCode, cur.RegionCode, cur.Vendor ?? FleetVendor.Unknown))
        {
            return FleetResult<CertificateRecord>.Fail(FleetError.NotFound, "Certificate not found.");
        }

        var text = AssetValidation.CheckText(reason, "reason", 300, true) ?? AssetValidation.CheckText(actor, "actor", 128, true);
        if (text is not null)
        {
            return FleetResult<CertificateRecord>.Fail(FleetError.Invalid, text);
        }

        if (cur.State == CertificateState.Revoked)
        {
            return FleetResult<CertificateRecord>.Fail(FleetError.NotAllowed, "Already revoked.");
        }

        var next = cur with { State = CertificateState.Revoked, StateReason = $"{reason.Trim()} ({actor.Trim()})", Revision = cur.Revision + 1 };
        return await store.ReplaceAsync(next, expectedRevision, ct) switch
        {
            CertStoreOutcome.Ok => FleetResult<CertificateRecord>.Success(next),
            CertStoreOutcome.NotFound => FleetResult<CertificateRecord>.Fail(FleetError.NotFound, "Certificate not found."),
            _ => FleetResult<CertificateRecord>.Fail(FleetError.Conflict, "The certificate was changed by someone else. Reload and try again."),
        };
    }

    public async Task<FleetResult<CertificateRecord>> GetAsync(Guid id, FleetScope scope, CancellationToken ct)
    {
        var c = await store.GetAsync(id, ct);
        return c is null || !scope.Allows(c.BankCode, c.RegionCode, c.Vendor ?? FleetVendor.Unknown) ? FleetResult<CertificateRecord>.Fail(FleetError.NotFound, "Certificate not found.") : FleetResult<CertificateRecord>.Success(c);
    }

    public async Task<(IReadOnlyList<CertificateRecord> Items, long? Next)> ListAsync(CertificateQuery q, FleetScope scope, CancellationToken ct)
    {
        var size = Math.Clamp(q.PageSize, 1, 500);
        var rows = await store.QueryAsync(q, scope, size + 1, ct);
        var items = rows.Take(size).ToList();
        return (items, rows.Count > size ? items[^1].Seq : null);
    }

    public CertificateAssessment Assess(CertificateRecord c) => CertificateAssessor.Assess(c, time.GetUtcNow(), options);

    public async Task<ExpiryReport> ReportAsync(CertificateQuery q, FleetScope scope, CancellationToken ct)
    {
        var all = new List<CertificateRecord>();
        long after = 0;
        while (all.Count < 50_000)
        {
            var rows = await store.QueryAsync(q with { AfterSeq = after }, scope, 1000, ct);
            all.AddRange(rows);
            if (rows.Count < 1000)
            {
                break;
            }

            after = rows[^1].Seq;
        }

        return CertificateAssessor.Report(all, time.GetUtcNow(), options);
    }

    /// <summary>Active certificates inside the warning window that have no open renewal. A suggestion list only.</summary>
    public async Task<IReadOnlyList<CertificateRecord>> RenewalsDueAsync(FleetScope scope, CancellationToken ct)
    {
        var horizon = time.GetUtcNow().AddDays(options.RenewalWarningDays);
        var due = new List<CertificateRecord>();
        long after = 0;
        while (due.Count < 5000)
        {
            var rows = await store.QueryAsync(new CertificateQuery { State = CertificateState.Active, ExpiresBefore = horizon, AfterSeq = after }, scope, 1000, ct);
            foreach (var c in rows)
            {
                if ((await store.OpenRenewalsForAsync(c.TerminalId, c.Purpose, ct)).All(r => r.CertificateId != c.Id))
                {
                    due.Add(c);
                }
            }

            if (rows.Count < 1000)
            {
                break;
            }

            after = rows[^1].Seq;
        }

        return [.. due.OrderBy(c => c.NotAfterUtc)];
    }

    public async Task<FleetResult<RenewalRequest>> OpenRenewalAsync(Guid certificateId, string? note, string actor, FleetScope scope, CancellationToken ct)
    {
        var c = await store.GetAsync(certificateId, ct);
        if (c is null || !scope.Allows(c.BankCode, c.RegionCode, c.Vendor ?? FleetVendor.Unknown))
        {
            return FleetResult<RenewalRequest>.Fail(FleetError.NotFound, "Certificate not found.");
        }

        var text = AssetValidation.CheckText(note, "note", 300, false) ?? AssetValidation.CheckText(actor, "actor", 128, true);
        if (text is not null)
        {
            return FleetResult<RenewalRequest>.Fail(FleetError.Invalid, text);
        }

        if (c.State != CertificateState.Active)
        {
            return FleetResult<RenewalRequest>.Fail(FleetError.NotAllowed, "Only an active certificate can be renewed.");
        }

        var r = new RenewalRequest { Id = Guid.NewGuid(), CertificateId = c.Id, TerminalId = c.TerminalId, Purpose = c.Purpose, RequestedBy = actor.Trim(), Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(), CreatedUtc = time.GetUtcNow() };
        return await store.AddRenewalAsync(r, ct) == CertStoreOutcome.Ok
            ? FleetResult<RenewalRequest>.Success(r)
            : FleetResult<RenewalRequest>.Fail(FleetError.Duplicate, "This certificate already has an open renewal.");
    }

    /// <summary>Open to InProgress (the CA request has been made) or to Cancelled. Completion happens by itself when the replacement certificate is registered.</summary>
    public async Task<FleetResult<RenewalRequest>> MoveRenewalAsync(Guid id, RenewalState to, long expectedRevision, FleetScope scope, CancellationToken ct)
    {
        var r = await store.GetRenewalAsync(id, ct);
        var c = r is null ? null : await store.GetAsync(r.CertificateId, ct);
        if (r is null || c is null || !scope.Allows(c.BankCode, c.RegionCode, c.Vendor ?? FleetVendor.Unknown))
        {
            return FleetResult<RenewalRequest>.Fail(FleetError.NotFound, "Renewal not found.");
        }

        var ok = (r.State, to) is (RenewalState.Open, RenewalState.InProgress) or (RenewalState.Open, RenewalState.Cancelled) or (RenewalState.InProgress, RenewalState.Cancelled);
        if (!ok)
        {
            return FleetResult<RenewalRequest>.Fail(FleetError.NotAllowed, $"A renewal cannot move from {r.State} to {to}.");
        }

        var next = r with { State = to, Revision = r.Revision + 1 };
        return await store.ReplaceRenewalAsync(next, expectedRevision, ct) == CertStoreOutcome.Ok
            ? FleetResult<RenewalRequest>.Success(next)
            : FleetResult<RenewalRequest>.Fail(FleetError.Conflict, "The renewal was changed by someone else. Reload and try again.");
    }

    public Task<IReadOnlyList<RenewalRequest>> RenewalsAsync(RenewalState? state, CancellationToken ct) => store.ListRenewalsAsync(state, 500, ct);

    /// <summary>Thumbprints of certificates revoked in the register, for an operator to compare with the API's configured revocation list. Advisory: nothing is enforced from here.</summary>
    public async Task<IReadOnlyList<string>> RevokedThumbprintsAsync(FleetScope scope, CancellationToken ct)
    {
        var rows = await store.QueryAsync(new CertificateQuery { State = CertificateState.Revoked }, scope, 5000, ct);
        return [.. rows.Select(c => c.Thumbprint).Order(StringComparer.Ordinal)];
    }
}
