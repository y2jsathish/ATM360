using System.Text;
using System.Text.Json;

namespace Atm360.EventProcessing;

/// <summary>
/// Last line of defence before anything is stored or published: keys must be allow-listed and not look sensitive, values are cut to length
/// and any run of digits that passes the Luhn check as a card number is replaced, and the whole set must fit the database column.
/// Card, PIN and key data must never reach the event store (Phase 3 comment on Attributes).
/// </summary>
public sealed class EventAttributeSanitizer(EventProcessingOptions options)
{
    public const string RedactedPan = "[redacted-pan]";

    public IReadOnlyDictionary<string, string> Sanitize(IEnumerable<KeyValuePair<string, string>>? attributes)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (attributes is null)
        {
            return result;
        }

        var budget = options.MaxAttributesJsonLength - 2;
        var truncated = false;
        foreach (var (key, raw) in attributes)
        {
            if (!IsAllowed(key))
            {
                continue;
            }

            var value = RedactCardNumbers(raw ?? string.Empty);
            if (value.Length > options.MaxAttributeValueLength)
            {
                value = value[..options.MaxAttributeValueLength];
            }

            var cost = JsonLength(key) + JsonLength(value) + 2;
            if (cost > budget)
            {
                truncated = true;
                continue;
            }

            budget -= cost;
            result[key] = value;
        }

        if (truncated && budget > 25)
        {
            result["truncated"] = "true";
        }

        return result;
    }

    public bool IsAllowed(string key) =>
        !string.IsNullOrWhiteSpace(key)
        && options.AllowedAttributeKeys.Contains(key)
        && !options.DeniedKeyFragments.Any(f => key.Contains(f, StringComparison.OrdinalIgnoreCase));

    /// <summary>Replaces 13 to 19 digit runs (optionally separated by spaces or dashes) that pass the Luhn check.</summary>
    public static string RedactCardNumbers(string text)
    {
        if (text.Length < 13)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (!char.IsAsciiDigit(text[i]))
            {
                sb.Append(text[i++]);
                continue;
            }

            var j = i;
            var digits = new StringBuilder();
            var end = i;
            while (j < text.Length && (char.IsAsciiDigit(text[j]) || ((text[j] is ' ' or '-') && j + 1 < text.Length && char.IsAsciiDigit(text[j + 1]) && digits.Length > 0)))
            {
                if (char.IsAsciiDigit(text[j]))
                {
                    digits.Append(text[j]);
                    end = j + 1;
                }

                j++;
            }

            if (digits.Length is >= 13 and <= 19 && PassesLuhn(digits.ToString()))
            {
                sb.Append(RedactedPan);
            }
            else
            {
                sb.Append(text, i, end - i);
            }

            i = end;
        }

        return sb.ToString();
    }

    internal static bool PassesLuhn(string digits)
    {
        var sum = 0;
        var alt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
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

    public static string ToJson(IReadOnlyDictionary<string, string> attributes) => JsonSerializer.Serialize(attributes);

    private static int JsonLength(string s) => JsonSerializer.Serialize(s).Length;
}
