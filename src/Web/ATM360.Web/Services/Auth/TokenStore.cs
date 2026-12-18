namespace Atm360.Web.Services.Auth;

/// <summary>Per-circuit holder of the user's API access token. It lives only in server memory; it is never rendered or sent to the browser.</summary>
public sealed class TokenStore
{
    public string? AccessToken { get; private set; }

    public DateTimeOffset? ExpiresUtc { get; private set; }

    public bool HasToken => !string.IsNullOrEmpty(AccessToken) && (ExpiresUtc is null || ExpiresUtc > DateTimeOffset.UtcNow);

    public bool Expired => !string.IsNullOrEmpty(AccessToken) && ExpiresUtc is { } e && e <= DateTimeOffset.UtcNow;

    public void Set(string? token, DateTimeOffset? expiresUtc)
    {
        AccessToken = token;
        ExpiresUtc = expiresUtc;
    }
}

/// <summary>Reads the claims of a JWT without validating it. Used for the DEV identity display only; the API validates every token it receives.</summary>
public static class UnvalidatedJwt
{
    public static IReadOnlyList<System.Security.Claims.Claim> ReadClaims(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length < 2)
            {
                return [];
            }

            var b64 = parts[1].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + ((4 - (b64.Length % 4)) % 4), '=');
            using var doc = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(b64));
            var list = new List<System.Security.Claims.Claim>();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    list.AddRange(p.Value.EnumerateArray().Select(v => new System.Security.Claims.Claim(p.Name, v.ToString())));
                }
                else
                {
                    list.Add(new System.Security.Claims.Claim(p.Name, p.Value.ToString()));
                }
            }

            return list;
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    public static DateTimeOffset? Expiry(IEnumerable<System.Security.Claims.Claim> claims) =>
        long.TryParse(claims.FirstOrDefault(c => c.Type == "exp")?.Value, out var s) ? DateTimeOffset.FromUnixTimeSeconds(s) : null;
}
