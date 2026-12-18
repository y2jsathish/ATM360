namespace Atm360.Web.Configuration;

public enum AuthMode
{
    /// <summary>Microsoft Entra ID, OpenID Connect authorization code flow with PKCE. The only mode allowed outside Development.</summary>
    Entra,

    /// <summary>A pre-minted DEV bearer token for the isolated lab. Refused at startup in any environment but Development.</summary>
    DevToken,
}

public sealed class PortalOptions
{
    public const string SectionName = "Portal";

    public ApiSection Api { get; set; } = new();

    public AuthSection Auth { get; set; } = new();

    public RefreshSection Refresh { get; set; } = new();

    public sealed class ApiSection
    {
        /// <summary>User API base URL (UserSite), for example https://desktop-8fpju0l:5002/.</summary>
        public string BaseUrl { get; set; } = string.Empty;

        public int TimeoutSeconds { get; set; } = 15;

        /// <summary>Optional PEM file of a private CA. When set, the API certificate must chain to it; validation is never switched off.</summary>
        public string? TrustedCaFile { get; set; }
    }

    public sealed class AuthSection
    {
        public AuthMode Mode { get; set; } = AuthMode.Entra;

        public EntraSection Entra { get; set; } = new();

        public DevSection Dev { get; set; } = new();
    }

    public sealed class EntraSection
    {
        public string Authority { get; set; } = string.Empty;

        public string ClientId { get; set; } = string.Empty;

        /// <summary>Confidential client secret. Supply through a secret store or environment variable, never a committed file.</summary>
        public string? ClientSecret { get; set; }

        /// <summary>Scope that yields an access token for the ATM360 API, for example api://atm360-api/.default.</summary>
        public string ApiScope { get; set; } = string.Empty;
    }

    public sealed class DevSection
    {
        /// <summary>Name of the environment variable that holds the DEV bearer token. The token itself is never in configuration.</summary>
        public string TokenEnvironmentVariable { get; set; } = "ATM360_TOKEN";
    }

    public sealed class RefreshSection
    {
        public int DefaultSeconds { get; set; } = 30;

        public int MinSeconds { get; set; } = 5;

        public int StaleAfterSeconds { get; set; } = 90;
    }

    public IReadOnlyList<string> Validate(string environmentName)
    {
        var errors = new List<string>();
        if (!Uri.TryCreate(Api.BaseUrl, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
        {
            errors.Add("Portal:Api:BaseUrl must be an absolute https URL.");
        }

        if (Auth.Mode == AuthMode.DevToken && !string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("Portal:Auth:Mode=DevToken is only allowed when ASPNETCORE_ENVIRONMENT is Development. There is no automatic fallback to it.");
        }

        if (Auth.Mode == AuthMode.Entra)
        {
            if (string.IsNullOrWhiteSpace(Auth.Entra.Authority) || string.IsNullOrWhiteSpace(Auth.Entra.ClientId) || string.IsNullOrWhiteSpace(Auth.Entra.ApiScope))
            {
                errors.Add("Portal:Auth:Entra needs Authority, ClientId and ApiScope.");
            }
        }

        if (Refresh.MinSeconds < 1 || Refresh.DefaultSeconds < Refresh.MinSeconds || Refresh.StaleAfterSeconds < Refresh.DefaultSeconds)
        {
            errors.Add("Portal:Refresh values are inconsistent (Min <= Default <= StaleAfter).");
        }

        return errors;
    }
}
