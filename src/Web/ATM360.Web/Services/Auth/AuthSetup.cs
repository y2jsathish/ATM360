using System.Security.Claims;
using Atm360.Web.Configuration;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Atm360.Web.Services.Auth;

public static class AuthSetup
{
    public const string SessionClaim = "atm360_sid";
    private const string TokenItem = "atm360.tokens";

    public static void AddPortalAuthentication(this WebApplicationBuilder builder, PortalOptions o)
    {
        var services = builder.Services;
        services.AddSingleton<ServerSessionCache>();
        var auth = services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(c =>
            {
                c.Cookie.Name = "__Host-atm360.web";
                c.Cookie.HttpOnly = true;
                c.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                c.Cookie.SameSite = SameSiteMode.Lax;
                c.ExpireTimeSpan = TimeSpan.FromHours(8);
                c.SlidingExpiration = false;
                c.LoginPath = "/auth/login";
                c.AccessDeniedPath = "/auth/denied";
                c.Events.OnValidatePrincipal = ctx =>
                {
                    // A cookie whose server-side session is gone (restart, sign-out elsewhere) is not a session any more.
                    var cache = ctx.HttpContext.RequestServices.GetRequiredService<ServerSessionCache>();
                    if (!cache.TryGet(ctx.Principal?.FindFirstValue(SessionClaim), out _, out _))
                    {
                        ctx.RejectPrincipal();
                        return ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    }

                    return Task.CompletedTask;
                };
            });

        if (o.Auth.Mode == AuthMode.Entra)
        {
            auth.AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, oidc =>
            {
                oidc.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                oidc.Authority = o.Auth.Entra.Authority;
                oidc.ClientId = o.Auth.Entra.ClientId;
                oidc.ClientSecret = o.Auth.Entra.ClientSecret;
                oidc.ResponseType = OpenIdConnectResponseType.Code;
                oidc.UsePkce = true;
                oidc.SaveTokens = false;
                oidc.GetClaimsFromUserInfoEndpoint = false;
                oidc.MapInboundClaims = false;
                oidc.RequireHttpsMetadata = true;
                oidc.CallbackPath = "/signin-oidc";
                oidc.SignedOutCallbackPath = "/signout-callback-oidc";
                oidc.Scope.Clear();
                oidc.Scope.Add("openid");
                oidc.Scope.Add("profile");
                oidc.Scope.Add(o.Auth.Entra.ApiScope);
                oidc.TokenValidationParameters.NameClaimType = "preferred_username";
                oidc.TokenValidationParameters.RoleClaimType = PortalRoles.RoleClaim;
                oidc.Events.OnTokenResponseReceived = ctx =>
                {
                    ctx.HttpContext.Items[TokenItem] = (ctx.TokenEndpointResponse.AccessToken, ctx.TokenEndpointResponse.ExpiresIn);
                    return Task.CompletedTask;
                };
                oidc.Events.OnTokenValidated = ctx =>
                {
                    if (ctx.HttpContext.Items[TokenItem] is not (string at, string expiresIn) || string.IsNullOrEmpty(at))
                    {
                        ctx.Fail("No API access token was issued. Check the ApiScope and the app registration.");
                        return Task.CompletedTask;
                    }

                    var exp = int.TryParse(expiresIn, out var s) ? DateTimeOffset.UtcNow.AddSeconds(s) : (DateTimeOffset?)null;
                    var sid = ctx.HttpContext.RequestServices.GetRequiredService<ServerSessionCache>().Put(at, exp);
                    ((ClaimsIdentity)ctx.Principal!.Identity!).AddClaim(new Claim(SessionClaim, sid));
                    ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Audit")
                        .LogInformation("AUDIT sign-in user={User} mode=Entra", ctx.Principal.Identity.Name);
                    return Task.CompletedTask;
                };
                oidc.Events.OnRemoteFailure = ctx =>
                {
                    ctx.Response.Redirect("/auth/denied");
                    ctx.HandleResponse();
                    return Task.CompletedTask;
                };
            });
        }

        services.AddAuthorizationBuilder()
            .AddPolicy(PortalPolicies.Viewer, p => p.RequireAuthenticatedUser().RequireAssertion(c => PortalRoles.BestRank(c.User) >= 1))
            .AddPolicy(PortalPolicies.Operator, p => p.RequireAuthenticatedUser().RequireAssertion(c => PortalRoles.BestRank(c.User) >= 2))
            .AddPolicy(PortalPolicies.Supervisor, p => p.RequireAuthenticatedUser().RequireAssertion(c => PortalRoles.BestRank(c.User) >= 3))
            .AddPolicy(PortalPolicies.Administrator, p => p.RequireAuthenticatedUser().RequireAssertion(c => PortalRoles.BestRank(c.User) >= 4))
            .AddPolicy(PortalPolicies.EjRead, p => p.RequireAuthenticatedUser().RequireAssertion(c => PortalRoles.BestRank(c.User) >= 3 && PortalRoles.HoldsEjReader(c.User)))
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
    }

    public static void MapAuthEndpoints(this WebApplication app, PortalOptions o)
    {
        var g = app.MapGroup("/auth").AllowAnonymous();
        g.MapGet("/login", async (HttpContext http, string? returnUrl) =>
        {
            var target = SafeLocal(returnUrl);
            if (o.Auth.Mode == AuthMode.Entra)
            {
                return Results.Challenge(new AuthenticationProperties { RedirectUri = target }, [OpenIdConnectDefaults.AuthenticationScheme]);
            }

            // DevToken: explicit, Development-only. If the token is missing this fails; it never signs in anonymously and never tries Entra.
            var token = Environment.GetEnvironmentVariable(o.Auth.Dev.TokenEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(token))
            {
                return Results.Problem($"DevToken mode is on but environment variable {o.Auth.Dev.TokenEnvironmentVariable} is empty.", statusCode: 500);
            }

            var claims = UnvalidatedJwt.ReadClaims(token);
            var exp = UnvalidatedJwt.Expiry(claims);
            if (exp is { } e && e <= DateTimeOffset.UtcNow)
            {
                return Results.Problem("The DEV token has expired. Mint a new one.", statusCode: 401);
            }

            var sid = http.RequestServices.GetRequiredService<ServerSessionCache>().Put(token, exp);
            var identity = new ClaimsIdentity(claims.Where(c => c.Type != SessionClaim), CookieAuthenticationDefaults.AuthenticationScheme, "preferred_username", PortalRoles.RoleClaim);
            identity.AddClaim(new Claim(SessionClaim, sid));
            identity.AddClaim(new Claim("atm360_dev", "true"));
            await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Audit").LogWarning("AUDIT sign-in user={User} mode=DevToken", identity.Name);
            return Results.LocalRedirect(target);
        });
        g.MapGet("/denied", () => Results.Content("<h1>Sign-in failed or access denied</h1><p><a href=\"/auth/login\">Try again</a></p>", "text/html"));
        g.MapPost("/logout", async (HttpContext http, IAntiforgery af) =>
        {
            await af.ValidateRequestAsync(http);
            var sid = http.User.FindFirstValue(SessionClaim);
            http.RequestServices.GetRequiredService<ServerSessionCache>().Remove(sid);
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Audit").LogInformation("AUDIT sign-out user={User}", http.User.Identity?.Name);
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return o.Auth.Mode == AuthMode.Entra
                ? Results.SignOut(new AuthenticationProperties { RedirectUri = "/auth/denied" }, [OpenIdConnectDefaults.AuthenticationScheme])
                : Results.LocalRedirect("/auth/denied");
        }).RequireAuthorization();
    }

    /// <summary>Only local paths are accepted as a post-login target, so the sign-in cannot be used as an open redirect.</summary>
    public static string SafeLocal(string? url) =>
        !string.IsNullOrEmpty(url) && url[0] == '/' && (url.Length == 1 || (url[1] != '/' && url[1] != '\\')) ? url : "/";
}
