using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace Atm360.RemoteOperations;

public enum CertificateStatus
{
    Good,
    RenewSoon,
    Expired,
    NotYetValid,
    Revoked,
    WrongSubject,
    WeakKey,
}

/// <summary>
/// Policy checks on an agent's client certificate, on top of the TLS chain validation the API already does (mutual TLS). They add what the chain cannot say:
/// which terminal the certificate names, whether it is on the site's revocation list, how close it is to expiry, and a minimum key strength.
/// </summary>
public sealed class AgentCertificatePolicy(string subjectPattern, IReadOnlySet<string> revokedThumbprints, TimeSpan renewWarning, TimeProvider time)
{
    public (CertificateStatus Status, string? TerminalId) Evaluate(X509Certificate2 cert)
    {
        var now = time.GetUtcNow();
        if (revokedThumbprints.Contains(cert.Thumbprint, StringComparer.OrdinalIgnoreCase))
        {
            return (CertificateStatus.Revoked, null);
        }

        if (now < cert.NotBefore)
        {
            return (CertificateStatus.NotYetValid, null);
        }

        if (now > cert.NotAfter)
        {
            return (CertificateStatus.Expired, null);
        }

        var m = Regex.Match(cert.Subject, subjectPattern, RegexOptions.None, TimeSpan.FromMilliseconds(100));
        if (!m.Success || m.Groups.Count < 2 || string.IsNullOrWhiteSpace(m.Groups[1].Value))
        {
            return (CertificateStatus.WrongSubject, null);
        }

        var terminal = m.Groups[1].Value.Trim();
        var strong = cert.GetRSAPublicKey() is { KeySize: >= 2048 } || cert.GetECDsaPublicKey() is { KeySize: >= 256 };
        if (!strong)
        {
            return (CertificateStatus.WeakKey, terminal);
        }

        return (cert.NotAfter - now <= renewWarning ? CertificateStatus.RenewSoon : CertificateStatus.Good, terminal);
    }

    /// <summary>The terminal named by the certificate must be the terminal the request is about. Compared exactly; case matters.</summary>
    public static bool MatchesTerminal(string? certificateTerminal, string requestedTerminal) =>
        certificateTerminal is not null && string.Equals(certificateTerminal, requestedTerminal, StringComparison.Ordinal);
}
