using System.Text.RegularExpressions;

namespace Atm360.CertificateManagement;

public sealed record CertificateAssessment(CertificateHealth Health, int? DaysToExpiry, string Detail);

public sealed record ExpiryBucket(string Label, int Count);

public sealed record ExpiryReport(DateTimeOffset AtUtc, int Total, IReadOnlyList<ExpiryBucket> Buckets, IReadOnlyDictionary<string, int> ByHealth, IReadOnlyList<CertificateRecord> Soonest);

/// <summary>Policy checks over a certificate's public facts. Pure. Mirrors the agent certificate policy the API already applies, and adds the fleet view (superseded, register-level revocation).</summary>
public static class CertificateAssessor
{
    public static bool IsStrong(string algorithm, int bits, CertificateOptions o) => algorithm.ToUpperInvariant() switch
    {
        "RSA" => bits >= o.MinRsaBits,
        "ECDSA" or "EC" or "ECDH" => bits >= o.MinEcBits,
        _ => false,
    };

    public static CertificateAssessment Assess(CertificateRecord c, DateTimeOffset now, CertificateOptions o)
    {
        int? days = c.State == CertificateState.Active ? (int)Math.Floor((c.NotAfterUtc - now).TotalDays) : null;
        if (c.State == CertificateState.Revoked)
        {
            return new(CertificateHealth.Revoked, null, c.StateReason ?? "Revoked.");
        }

        if (c.State == CertificateState.Superseded)
        {
            return new(CertificateHealth.Superseded, null, "A newer certificate replaced this one.");
        }

        if (now < c.NotBeforeUtc)
        {
            return new(CertificateHealth.NotYetValid, days, $"Valid from {c.NotBeforeUtc:u}.");
        }

        if (now > c.NotAfterUtc)
        {
            return new(CertificateHealth.Expired, days, $"Expired {c.NotAfterUtc:u}.");
        }

        if (c.Purpose == CertificatePurpose.AgentClientAuth && c.TerminalId is not null)
        {
            var m = Regex.Match(c.Subject, o.AgentSubjectPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            if (!m.Success || m.Groups.Count < 2 || !string.Equals(m.Groups[1].Value.Trim(), c.TerminalId, StringComparison.Ordinal))
            {
                return new(CertificateHealth.WrongSubject, days, "The subject does not name this terminal.");
            }
        }

        if (!IsStrong(c.KeyAlgorithm, c.KeySizeBits, o))
        {
            return new(CertificateHealth.WeakKey, days, $"{c.KeyAlgorithm} {c.KeySizeBits} is below the minimum.");
        }

        return days <= o.RenewalWarningDays
            ? new(CertificateHealth.RenewSoon, days, $"Expires in {days} days.")
            : new(CertificateHealth.Good, days, "Valid.");
    }

    /// <summary>Counts of certificates by time to expiry and by health, plus the soonest to expire. Only Active certificates are bucketed by expiry.</summary>
    public static ExpiryReport Report(IEnumerable<CertificateRecord> certs, DateTimeOffset now, CertificateOptions o, int soonest = 20)
    {
        var all = certs.ToList();
        var active = all.Where(c => c.State == CertificateState.Active).ToList();
        // Lower bound inclusive, upper bound exclusive, in days from now.
        (string Label, double Min, double Max)[] edges =
        [
            ("Expired", double.NegativeInfinity, 0),
            ("0-7 days", 0, 7),
            ("7-30 days", 7, 30),
            ("30-60 days", 30, 60),
            ("60-90 days", 60, 90),
            ("90+ days", 90, double.PositiveInfinity),
        ];
        var buckets = edges.Select(e => new ExpiryBucket(e.Label, active.Count(c =>
        {
            var d = (c.NotAfterUtc - now).TotalDays;
            return d >= e.Min && d < e.Max;
        }))).ToList();
        var byHealth = all.GroupBy(c => Assess(c, now, o).Health.ToString()).ToDictionary(g => g.Key, g => g.Count());
        return new ExpiryReport(now, all.Count, buckets, byHealth, [.. active.OrderBy(c => c.NotAfterUtc).Take(soonest)]);
    }
}
