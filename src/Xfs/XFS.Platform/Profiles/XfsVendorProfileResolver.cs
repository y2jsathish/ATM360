namespace Atm360.Xfs.Platform.Profiles;

/// <summary>Outcome of profile resolution. <see cref="Evidence"/> says why, so a wrong guess can be audited.</summary>
public sealed record XfsProfileResolution(IXfsVendorProfile Profile, string Evidence, bool Ambiguous);

/// <summary>Chooses the profile from environment hints. Conservative: no match or matches for two vendors give Generic, never a guess.</summary>
public interface IXfsVendorProfileResolver
{
    XfsProfileResolution Resolve(IEnumerable<string?> hints, string? vendorOverride = null);
}

public sealed class XfsVendorProfileResolver(IEnumerable<IXfsVendorProfile>? profiles = null) : IXfsVendorProfileResolver
{
    private readonly IReadOnlyList<IXfsVendorProfile> _profiles = profiles?.ToList() ?? [.. XfsVendorProfiles.All];

    public XfsProfileResolution Resolve(IEnumerable<string?> hints, string? vendorOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(vendorOverride))
        {
            var forced = _profiles.FirstOrDefault(p => p.Id.Equals(vendorOverride, StringComparison.OrdinalIgnoreCase))
                ?? (vendorOverride.Equals(XfsVendorProfiles.Generic.Id, StringComparison.OrdinalIgnoreCase) ? XfsVendorProfiles.Generic : null);
            if (forced is not null)
            {
                return new XfsProfileResolution(forced, $"configured override '{vendorOverride}'", false);
            }
        }

        var list = hints.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h!).ToList();
        var matches = new List<(IXfsVendorProfile Profile, string Evidence)>();
        foreach (var profile in _profiles)
        {
            var hit = list.SelectMany(h => profile.DetectionTokens.Where(t => ContainsToken(h, t)).Select(t => $"'{h}' contains '{t}'")).FirstOrDefault();
            if (hit is not null)
            {
                matches.Add((profile, hit));
            }
        }

        return matches.Count switch
        {
            0 => new XfsProfileResolution(XfsVendorProfiles.Generic, "no vendor evidence found", false),
            1 => new XfsProfileResolution(matches[0].Profile, matches[0].Evidence, false),
            _ => new XfsProfileResolution(XfsVendorProfiles.Generic, "evidence for several vendors: " + string.Join("; ", matches.Select(m => $"{m.Profile.Id} ({m.Evidence})")), true),
        };
    }

    /// <summary>
    /// Case-insensitive contains, but a short all-letter token (up to three letters, such as "ncr" or "oki") must stand alone: the characters around
    /// it may not be letters, so "token" does not match "oki" and "Uncrypted" does not match "ncr".
    /// </summary>
    internal static bool ContainsToken(string text, string token)
    {
        var from = 0;
        while (true)
        {
            var i = text.IndexOf(token, from, StringComparison.OrdinalIgnoreCase);
            if (i < 0)
            {
                return false;
            }

            if (token.Length > 3 || !token.All(char.IsLetter))
            {
                return true;
            }

            var before = i == 0 || !char.IsLetter(text[i - 1]);
            var end = i + token.Length;
            var after = end >= text.Length || !char.IsLetter(text[end]);
            if (before && after)
            {
                return true;
            }

            from = i + 1;
        }
    }
}
