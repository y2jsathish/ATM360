using System.Text;
using System.Text.Json;

namespace Atm360.Dashboard.Core.Auth;

/// <summary>Supplies the bearer token for each request. Implementations cache and refresh; the dashboard never stores credentials.</summary>
public interface ITokenProvider
{
    Task<string?> GetTokenAsync(CancellationToken ct);
}

public sealed class StaticTokenProvider(string? token) : ITokenProvider
{
    public Task<string?> GetTokenAsync(CancellationToken ct) => Task.FromResult(token);
}

/// <summary>
/// What the signed-in user may do, read from the token's claims for display only. The server validates the token and enforces every rule; hiding a
/// button here is a convenience and not a control.
/// </summary>
public sealed record UserInfo(string Name, IReadOnlySet<string> Roles, bool IsExpired)
{
    public static readonly UserInfo Anonymous = new("(not signed in)", new HashSet<string>(), false);

    public int Rank => Roles.Select(RoleRank).DefaultIfEmpty(0).Max();

    public bool CanOperate => Rank >= 2;

    public bool CanSupervise => Rank >= 3;

    private static int RoleRank(string role) => role switch
    {
        "Viewer" or "Auditor" => 1,
        "Operator" => 2,
        "Supervisor" => 3,
        "Administrator" => 4,
        _ => 0,
    };

    public static UserInfo FromToken(string? jwt, TimeProvider time, string roleClaim = "roles", string nameClaim = "preferred_username")
    {
        if (string.IsNullOrWhiteSpace(jwt))
        {
            return Anonymous;
        }

        var parts = jwt.Split('.');
        if (parts.Length < 2)
        {
            return Anonymous;
        }

        try
        {
            var b64 = parts[1].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + ((4 - (b64.Length % 4)) % 4), '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
            var root = doc.RootElement;
            var roles = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty(roleClaim, out var r))
            {
                if (r.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in r.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String))
                    {
                        roles.Add(e.GetString()!);
                    }
                }
                else if (r.ValueKind == JsonValueKind.String)
                {
                    roles.Add(r.GetString()!);
                }
            }

            var name = root.TryGetProperty(nameClaim, out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "unknown";
            var expired = root.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var secs) && DateTimeOffset.FromUnixTimeSeconds(secs) <= time.GetUtcNow();
            return new UserInfo(name, roles, expired);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return Anonymous;
        }
    }
}
