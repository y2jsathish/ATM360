using Atm360.Dashboard.Core.Auth;
using Microsoft.Identity.Client;

namespace Atm360.Dashboard.Services;

/// <summary>
/// Signs the operator in through the identity provider (AD FS or Entra ID) in the system browser and returns an access token for the ATM360 API.
/// MSAL caches and refreshes tokens; this class never sees a password.
/// </summary>
public sealed class MsalTokenProvider : ITokenProvider
{
    private readonly IPublicClientApplication _app;
    private readonly string[] _scopes;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public MsalTokenProvider(AuthSettings s)
    {
        _scopes = s.Scopes;
        _app = PublicClientApplicationBuilder.Create(s.ClientId).WithAuthority(s.Authority).WithRedirectUri(s.RedirectUri).Build();
    }

    public async Task<string?> GetTokenAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);   // one sign-in prompt at a time, however many requests are waiting
        try
        {
            var account = (await _app.GetAccountsAsync()).FirstOrDefault();
            if (account is not null)
            {
                try
                {
                    return (await _app.AcquireTokenSilent(_scopes, account).ExecuteAsync(ct)).AccessToken;
                }
                catch (MsalUiRequiredException)
                {
                    // fall through to interactive sign-in
                }
            }

            return (await _app.AcquireTokenInteractive(_scopes).ExecuteAsync(ct)).AccessToken;
        }
        catch (MsalException)
        {
            return null;   // the next request will be 401 and the page will say "not signed in"
        }
        finally
        {
            _gate.Release();
        }
    }
}
