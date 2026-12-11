using System.Text;
using System.Text.RegularExpressions;

namespace Atm360.Diagnostics;

/// <summary>
/// Removes what must not leave the ATM from text that is collected: card numbers (13 to 19 digits that pass the Luhn check, with or without spaces or
/// dashes), and values next to words such as password, secret, token, PIN, key and connection-string passwords. It is a safety net, not a licence to
/// collect cardholder data: electronic journals and card-related files are not collected at all (see <see cref="LogFileGuard"/>).
/// </summary>
public static partial class Redactor
{
    public const string Mask = "[REDACTED]";

    [GeneratedRegex(@"(?<![\dA-Za-z])(?:\d[ \-]?){12,18}\d(?![\dA-Za-z])", RegexOptions.None, 200)]
    private static partial Regex CardNumber();

    [GeneratedRegex(@"(?i)\b(password|passwd|pwd|secret|api[_\-]?key|apikey|token|bearer|pin|pinblock|cvv|cvc|authorization|client[_\-]?secret|private[_\-]?key)\b([""']?\s*[:=]\s*|\s+)(""[^""\r\n]{0,200}""|'[^'\r\n]{0,200}'|[^\s;,&""']{1,200})", RegexOptions.None, 200)]
    private static partial Regex NamedSecret();

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9\-_\.=]{10,}", RegexOptions.None, 200)]
    private static partial Regex BearerToken();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----.*?-----END [A-Z ]*PRIVATE KEY-----", RegexOptions.Singleline, 500)]
    private static partial Regex PemKey();

    public static string Scrub(string text, out int redactions)
    {
        var n = 0;
        var s = PemKey().Replace(text, _ => { n++; return Mask; });
        s = BearerToken().Replace(s, _ => { n++; return "Bearer " + Mask; });
        s = NamedSecret().Replace(s, m => { n++; return m.Groups[1].Value + m.Groups[2].Value + Mask; });
        s = CardNumber().Replace(s, m =>
        {
            if (!LuhnValid(m.Value))
            {
                return m.Value;
            }

            n++;
            return Mask;
        });
        redactions = n;
        return s;
    }

    public static string Scrub(string text) => Scrub(text, out _);

    public static bool LuhnValid(string candidate)
    {
        var digits = candidate.Where(char.IsDigit).Select(c => c - '0').ToArray();
        if (digits.Length is < 13 or > 19)
        {
            return false;
        }

        var sum = 0;
        var alt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i];
            if (alt)
            {
                d *= 2;
                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
            alt = !alt;
        }

        return sum % 10 == 0;
    }

    /// <summary>Scrubs bytes that are text. Binary content is returned unchanged only if the caller has already decided to collect it; log collection passes text only.</summary>
    public static byte[] ScrubUtf8(byte[] content, out int redactions)
    {
        var s = Scrub(Encoding.UTF8.GetString(content), out redactions);
        return redactions == 0 ? content : Encoding.UTF8.GetBytes(s);
    }
}

/// <summary>Files that are never collected, whatever the source configuration says: electronic journals and anything that names cards, PINs, keys or transactions.</summary>
public static class LogFileGuard
{
    private static readonly string[] BlockedWords =
    [
        "journal", "jrn", "ej", "card", "pin", "epp", "track", "pan", "cvv", "key", "keys", "transaction", "transactions", "txn", "receipt", "cash", "dispense",
        "cdm", "idc", "balance", "account", "password", "secret", "credential", "credentials", "dump", "hive", "sam",
    ];

    private static readonly string[] BlockedExtensions = [".pfx", ".p12", ".key", ".pem", ".kdb", ".jrn", ".dmp", ".hdmp", ".mdmp"];

    /// <summary>True when the file may be collected. Judged by words in the file name and extension, not by content.</summary>
    public static bool IsCollectable(string fileName)
    {
        var name = Path.GetFileName(fileName);
        if (BlockedExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var words = Atm360.RemoteOperations.ProhibitionGuard.Words(Path.GetFileNameWithoutExtension(name));
        if (words.Any(w => BlockedWords.Contains(w, StringComparer.Ordinal)))
        {
            return false;
        }

        return !Atm360.RemoteOperations.ProhibitionGuard.CheckText(name).Blocked;
    }
}
