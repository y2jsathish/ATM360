using System.IO;
using System.Text.Json;
using Atm360.Dashboard.Core.ViewModels;

namespace Atm360.Dashboard.Services;

public sealed class AuthSettings
{
    /// <summary>Msal (interactive sign-in through the system browser) or Token (a token taken from the ATM360_TOKEN environment variable, for labs).</summary>
    public string Mode { get; set; } = "Msal";

    public string Authority { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    public string[] Scopes { get; set; } = [];

    public string RedirectUri { get; set; } = "http://localhost";
}

public sealed class DashboardSettings
{
    public DashboardOptions Dashboard { get; set; } = new();

    public int RequestTimeoutSeconds { get; set; } = 15;

    public AuthSettings Auth { get; set; } = new();

    /// <summary>Reads appsettings.json next to the executable, then appsettings.Local.json if present. Returns the problems found instead of throwing.</summary>
    public static (DashboardSettings Settings, List<string> Problems) Load(string directory)
    {
        var s = new DashboardSettings();
        var problems = new List<string>();
        foreach (var file in new[] { "appsettings.json", "appsettings.Local.json" })
        {
            var path = Path.Combine(directory, file);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
                var o = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                if (doc.RootElement.TryGetProperty("Dashboard", out var d))
                {
                    Merge(d, s.Dashboard);
                    if (d.TryGetProperty("RequestTimeoutSeconds", out var t) && t.TryGetInt32(out var ts))
                    {
                        s.RequestTimeoutSeconds = ts;
                    }
                }

                if (doc.RootElement.TryGetProperty("Auth", out var a))
                {
                    s.Auth = JsonSerializer.Deserialize<AuthSettings>(a.GetRawText(), o) ?? s.Auth;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                problems.Add($"{file}: {ex.Message}");
            }
        }

        if (!s.Dashboard.ApiBaseUrl.IsAbsoluteUri || s.Dashboard.ApiBaseUrl.Host.EndsWith("example.bank", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("Dashboard:ApiBaseUrl is not set. Copy appsettings.json to appsettings.Local.json and set the address of the ATM360 server.");
        }

        if (s.Dashboard.RefreshSeconds < 5)
        {
            problems.Add("Dashboard:RefreshSeconds must be at least 5.");
        }

        if (s.Auth.Mode.Equals("Msal", StringComparison.OrdinalIgnoreCase) && (string.IsNullOrWhiteSpace(s.Auth.ClientId) || s.Auth.ClientId.StartsWith('<') || s.Auth.Authority.Contains('<')))
        {
            problems.Add("Auth:Authority and Auth:ClientId are not set.");
        }

        return (s, problems);
    }

    private static void Merge(JsonElement e, DashboardOptions o)
    {
        if (e.TryGetProperty("ApiBaseUrl", out var u) && u.ValueKind == JsonValueKind.String && Uri.TryCreate(u.GetString(), UriKind.Absolute, out var uri))
        {
            o.ApiBaseUrl = uri;
        }

        if (e.TryGetProperty("RefreshSeconds", out var r) && r.TryGetInt32(out var rs))
        {
            o.RefreshSeconds = rs;
        }

        if (e.TryGetProperty("PageSize", out var p) && p.TryGetInt32(out var ps))
        {
            o.PageSize = Math.Clamp(ps, 10, 200);
        }
    }
}
