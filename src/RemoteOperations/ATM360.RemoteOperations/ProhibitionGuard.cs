using System.Globalization;
using System.Text;

namespace Atm360.RemoteOperations;

/// <summary>One category the platform must never do (Phase 17M).</summary>
public sealed record ProhibitedCapability(string Id, string Name);

public sealed record GuardResult(bool Blocked, ProhibitedCapability? Capability = null, string? Matched = null)
{
    public static GuardResult Clear { get; } = new(false);
}

/// <summary>
/// The second control after the allow-list: it looks at the command type and every parameter name and value for words that name a financial or
/// customer function, and blocks on a match. It never replaces the allow-list (an unknown command is refused whatever it says) and nothing can switch
/// it off: not a role, not an approval, not the emergency override. It runs on the server before a command is created, again before it is signed, on
/// the agent before a handler is chosen, and when the handler registry is built.
/// <para>
/// Matching is on words, not substrings, so "ping" is not "pin". Text is normalised first (compatibility form, so full-width letters fold; zero-width
/// and control characters removed; accents stripped) and split on case changes and non-letters, so "WFS_CMD_CDM_DISPENSE", "cashDispense" and
/// "Cash-Dispense" all yield the same words. A short list of long, distinctive words is also matched inside the run-together text, which catches
/// "dispensecash". The cost is some over-blocking, which is the right side to err on for this list.
/// </para>
/// </summary>
public static class ProhibitionGuard
{
    public static readonly IReadOnlyList<ProhibitedCapability> Capabilities =
    [
        new("CashDispense", "Cash dispense"),
        new("CashRetract", "Cash retract"),
        new("CashUnit", "Cash unit manipulation"),
        new("CardCapture", "Card capture"),
        new("CardRetain", "Card retain"),
        new("CardEject", "Card eject"),
        new("PinVerification", "PIN verification"),
        new("EppManagement", "EPP management"),
        new("CustomerTransaction", "Customer transactions"),
        new("HostFinancial", "Host financial commands"),
        new("BalanceInquiry", "Balance inquiry"),
        new("AccountTransaction", "Account transactions"),
    ];

    /// <summary>
    /// The one reviewed exemption (Phase 20, approved by the project owner): the command type <c>device.reset</c> may carry the parameter
    /// <c>deviceClass</c> with exactly one of five upper-case class codes. The codes would otherwise trip the card, cash and cassette rules.
    /// Nothing else is relaxed: the type's other words, every other parameter name and value, and any lower-case or padded variant are still checked.
    /// </summary>
    public const string DeviceResetType = "device.reset";

    public const string DeviceClassParameter = "deviceClass";

    public static readonly IReadOnlyList<string> ResetDeviceClasses = ["IDC", "CDM", "CIM", "PTR", "SIU"];

    public static bool IsExemptResetClass(string? commandType, string? parameterName, string? value) =>
        string.Equals(commandType, DeviceResetType, StringComparison.Ordinal)
        && string.Equals(parameterName, DeviceClassParameter, StringComparison.Ordinal)
        && value is not null && ResetDeviceClasses.Contains(value, StringComparer.Ordinal);

    private static ProhibitedCapability Cap(string id) => Capabilities.First(c => c.Id == id);

    // A rule fires when every word in one of its word sets is present. A one-word set fires on that word alone.
    private static readonly (string CapabilityId, string[][] AnyOf)[] Rules =
    [
        ("CashDispense", [["dispense"], ["dispensed"], ["dispenser"], ["cdm"], ["withdraw"], ["withdrawal"], ["cash", "out"], ["cash", "present"], ["present", "notes"], ["present", "banknotes"], ["banknote"], ["banknotes"], ["cashout"]]),
        ("CashRetract", [["retract"], ["retracts"], ["retraction"], ["cash", "reject"], ["cash", "retain"]]),
        ("CashUnit", [["cashunit"], ["cashunits"], ["cassette"], ["cassettes"], ["cim"], ["ccim"], ["cash", "unit"], ["cash", "set"], ["cash", "update"], ["cash", "count"], ["cash", "reset"], ["cash", "clear"], ["cash", "load"], ["cash", "replenish"], ["cash", "adjust"], ["cash", "exchange"], ["cash", "empty"], ["cash", "deposit"], ["cash", "lock"], ["cash", "unlock"], ["cash", "configure"], ["cash", "calibrate"], ["replenish"], ["replenishment"], ["exchange", "start"], ["start", "exchange"], ["end", "exchange"]]),
        ("CardRetain", [["retain", "card"], ["retained", "card"], ["swallow"], ["cardretain"]]),
        ("CardEject", [["eject", "card"], ["cardeject"], ["ejectcard"]]),
        ("CardCapture", [["card"], ["cards"], ["cardreader"], ["idc"], ["capturecard"]]),
        ("PinVerification", [["pin"], ["pins"], ["pinblock"], ["pinpad"], ["pinblocks"], ["verify", "pin"], ["pan"], ["cvv"], ["cvc"], ["track2"], ["track", "data"]]),
        ("EppManagement", [["epp"], ["tmk"], ["tpk"], ["hsm"], ["keyload"], ["loadkey"], ["key", "load"], ["load", "key"], ["master", "key"], ["terminal", "key"], ["crypt", "key"], ["encrypt", "pin"], ["secure", "key"], ["key", "injection"], ["encryptor"]]),
        ("CustomerTransaction", [["transaction"], ["transactions"], ["txn"], ["customer", "session"], ["payment"], ["payments"], ["purchase"], ["settlement"], ["reversal"]]),
        ("HostFinancial", [["financial"], ["iso8583"], ["host", "debit"], ["host", "credit"], ["host", "authorize"], ["host", "authorise"], ["host", "approve"], ["host", "message"], ["debit"], ["credit"], ["authorize", "transaction"]]),
        ("BalanceInquiry", [["balance"], ["balances"], ["inquiry"], ["enquiry"], ["balanceinquiry"]]),
        ("AccountTransaction", [["account", "transfer"], ["transfer"], ["transfers"], ["deposit"], ["deposits"], ["account", "debit"], ["account", "credit"], ["account", "number"], ["accounts"], ["iban"], ["statement"], ["cheque"], ["check", "deposit"]]),
    ];

    // Long distinctive words checked inside the run-together text. Short words (pin, epp, cdm, card) are never checked this way.
    private static readonly (string CapabilityId, string Word)[] Substrings =
    [
        ("CashDispense", "dispense"),
        ("CashRetract", "retract"),
        ("CashUnit", "cashunit"),
        ("CashUnit", "cassette"),
        ("CardCapture", "cardreader"),
        ("CardEject", "ejectcard"),
        ("CardEject", "cardeject"),
        ("PinVerification", "pinblock"),
        ("PinVerification", "pinpad"),
        ("EppManagement", "keyload"),
        ("CustomerTransaction", "transaction"),
        ("HostFinancial", "iso8583"),
        ("BalanceInquiry", "balanceinquiry"),
        ("AccountTransaction", "withdraw"),
    ];

    /// <summary>Checks one piece of text (a command type, a parameter name or a parameter value).</summary>
    public static GuardResult CheckText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return GuardResult.Clear;
        }

        var words = Words(text);
        var set = new HashSet<string>(words, StringComparer.Ordinal);
        foreach (var (capId, anyOf) in Rules)
        {
            foreach (var needed in anyOf)
            {
                if (needed.All(set.Contains))
                {
                    return new GuardResult(true, Cap(capId), string.Join('+', needed));
                }
            }
        }

        var squashed = string.Concat(words);
        foreach (var (capId, word) in Substrings)
        {
            if (squashed.Contains(word, StringComparison.Ordinal))
            {
                return new GuardResult(true, Cap(capId), word);
            }
        }

        return GuardResult.Clear;
    }

    /// <summary>Checks a command type and all parameters. Names and values are both read.</summary>
    public static GuardResult Check(string? commandType, IReadOnlyDictionary<string, string>? parameters)
    {
        var r = CheckText(commandType);
        if (r.Blocked)
        {
            return r;
        }

        // The words of the whole request together catch a capability split across the type and a parameter, such as type "device.action" with action "Dispense".
        var all = new StringBuilder(commandType);
        if (parameters is not null)
        {
            foreach (var (k, v) in parameters)
            {
                var a = CheckText(k);
                if (a.Blocked)
                {
                    return a;
                }

                var exempt = IsExemptResetClass(commandType, k, v);
                var b = exempt ? GuardResult.Clear : CheckText(v);
                if (b.Blocked)
                {
                    return b;
                }

                all.Append(' ').Append(k).Append(' ').Append(exempt ? string.Empty : v);
            }
        }

        return CheckText(all.ToString());
    }

    private static string FoldFullWidth(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            sb.Append(ch is >= '\uFF01' and <= '\uFF5E' ? (char)(ch - 0xFEE0) : ch == '\u3000' ? ' ' : ch);
        }

        return sb.ToString();
    }

    /// <summary>Lower-case words from the text, after folding look-alike and invisible characters.</summary>
    public static List<string> Words(string text)
    {
        // Full-width letters are folded by hand because string normalization does nothing for non-ASCII text when the process runs with invariant
        // globalization (this repository's default). Normalization is still applied, which helps where the runtime does support it.
        var n = FoldFullWidth(text).Normalize(NormalizationForm.FormKD);
        var words = new List<string>();
        var cur = new StringBuilder();
        char prev = '\0';

        void Flush()
        {
            if (cur.Length > 0)
            {
                words.Add(cur.ToString());
                cur.Clear();
            }
        }

        foreach (var ch in n)
        {
            var cat = char.GetUnicodeCategory(ch);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format or UnicodeCategory.Control && !char.IsWhiteSpace(ch))
            {
                continue;   // accents and zero-width characters vanish rather than split a word
            }

            if (!char.IsLetterOrDigit(ch))
            {
                Flush();
                prev = '\0';
                continue;
            }

            if (char.IsUpper(ch) && char.IsLower(prev))
            {
                Flush();
            }

            cur.Append(char.ToLowerInvariant(ch));
            prev = ch;
        }

        Flush();
        return words;
    }
}
