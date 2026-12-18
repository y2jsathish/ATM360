using Atm360.Web.Components;
using Atm360.Web.Configuration;
using Atm360.Web.Services.Api;
using Atm360.Web.Services.Auth;
using Atm360.Web.Services.Live;
using Atm360.Web.State;
using Microsoft.AspNetCore.HttpOverrides;
using MudBlazor.Services;
using Serilog;

var builder = WebApplication.CreateBuilder(args);
var portal = builder.Configuration.GetSection(PortalOptions.SectionName).Get<PortalOptions>() ?? new PortalOptions();
var problems = portal.Validate(builder.Environment.EnvironmentName);
if (problems.Count > 0)
{
    throw new InvalidOperationException("ATM360.Web configuration is invalid: " + string.Join(" ", problems));
}

var logDir = builder.Configuration["Portal:LogDirectory"];
if (!string.IsNullOrWhiteSpace(logDir))
{
    var logger = new LoggerConfiguration().MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.File(Path.Combine(logDir, "atm360-web-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30)
        .CreateLogger();
    builder.Logging.AddSerilog(logger, dispose: true);
}

builder.Services.AddSingleton(portal);
builder.Services.AddSingleton(TimeProvider.System);
builder.AddPortalAuthentication(portal);
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddHttpContextAccessor();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddMudServices();
builder.Services.AddAntiforgery();

var apiBase = new Uri(portal.Api.BaseUrl.EndsWith('/') ? portal.Api.BaseUrl : portal.Api.BaseUrl + "/");
builder.Services.AddHttpClient("atm360", c =>
{
    c.BaseAddress = apiBase;
    c.Timeout = TimeSpan.FromSeconds(portal.Api.TimeoutSeconds);
}).ConfigurePrimaryHttpMessageHandler(() => ApiTrust.CreateHandler(portal.Api));

// Everything below is per browser circuit: one user's token, one hub connection, one set of preferences.
builder.Services.AddScoped<TokenStore>();
builder.Services.AddScoped<UiState>();
builder.Services.AddScoped<IAtm360Api>(sp => new Atm360ApiClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("atm360"), sp.GetRequiredService<TokenStore>(), sp.GetRequiredService<TimeProvider>()));
builder.Services.AddScoped<ILiveFeed>(sp => new LiveFeed(
    LiveFeedBuilder(sp), new LiveGuard(sp.GetRequiredService<TimeProvider>()), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<LiveFeed>>()));

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.GlobalLimiter = System.Threading.RateLimiting.PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(ctx.User.Identity?.Name ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 600, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
builder.Services.Configure<ForwardedHeadersOptions>(o => o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseHttpsRedirection();
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    h["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; connect-src 'self' wss: ws:; frame-ancestors 'none'; base-uri 'self'; form-action 'self' https://login.microsoftonline.com";
    await next();
});
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapAuthEndpoints(portal);
app.MapGet("/healthz", () => Results.Ok(new { status = "ok", mode = portal.Auth.Mode.ToString() })).AllowAnonymous();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();

static Microsoft.AspNetCore.SignalR.Client.HubConnection LiveFeedBuilder(IServiceProvider sp)
{
    var o = sp.GetRequiredService<PortalOptions>();
    var b = o.Api.BaseUrl.EndsWith('/') ? o.Api.BaseUrl : o.Api.BaseUrl + "/";
    return LiveFeedFactory.Build(new Uri(new Uri(b), "hubs/dashboard"), sp.GetRequiredService<TokenStore>(), ApiTrust.Validator(o.Api));
}

public partial class Program;
