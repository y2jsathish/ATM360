using Atm360.Alerting.Engine;
using Atm360.Health.Engine;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Atm360.Api;
using Atm360.Api.Endpoints;
using Atm360.Api.Hubs;
using Atm360.Api.Live;
using Atm360.Api.Security;
using Atm360.Api.Services;
using Atm360.CommandGateway;
using Atm360.Fleet.Sql;
using Atm360.Integrations;
using Atm360.Server.Data;
using Microsoft.AspNetCore.Authentication.Certificate;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Serilog;

var builder = WebApplication.CreateBuilder(args);
// Lets the same binary run as a Windows service (the DEV server package). Outside the service control manager (IIS, console, tests) this does nothing.
builder.Host.UseWindowsService(o => o.ServiceName = "ATM360 API");
var apiOptions = builder.Configuration.GetSection(ApiOptions.SectionName).Get<ApiOptions>() ?? new ApiOptions();
builder.Services.Configure<ApiOptions>(builder.Configuration.GetSection(ApiOptions.SectionName));
ValidateOptions(apiOptions, builder.Environment);

if (!string.IsNullOrWhiteSpace(apiOptions.LogDirectory))
{
    var logger = new LoggerConfiguration()
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.File(Path.Combine(apiOptions.LogDirectory, "atm360-api-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30)
        .CreateLogger();
    builder.Logging.AddSerilog(logger, dispose: true);
}

var services = builder.Services;
services.AddSingleton(TimeProvider.System);
services.AddMemoryCache();
services.AddDbContext<Atm360DbContext>(o =>
    o.UseSqlServer(builder.Configuration.GetConnectionString("Atm360") ?? throw new InvalidOperationException("ConnectionStrings:Atm360 is not configured.")));
var remoteOps = services.AddAtm360RemoteOperations(builder.Configuration, builder.Environment.IsDevelopment(),
    builder.Configuration.GetConnectionString("Atm360") ?? throw new InvalidOperationException("ConnectionStrings:Atm360 is not configured."));   // Phase 17, off unless RemoteOperations:Enabled
if (remoteOps)
{
    NotifyingCommandStore.Wrap(services);   // Phase 17J: live command updates for the dashboard
}

var ejEnabled = remoteOps && services.AddAtm360Ej(builder.Configuration, builder.Configuration.GetConnectionString("Atm360"), builder.Environment.IsDevelopment());   // Phase 20, off unless Ej:Enabled

var transfersEnabled = remoteOps && services.AddAtm360FileTransfer(builder.Configuration, builder.Configuration.GetConnectionString("Atm360"));   // Phase 20, off unless FileTransfer:Enabled

var fleet = services.AddAtm360Fleet(builder.Configuration,
    builder.Configuration.GetConnectionString("Atm360") ?? throw new InvalidOperationException("ConnectionStrings:Atm360 is not configured."));   // Phase 18, off unless FleetManagement:Enabled

services.AddScoped<AlertService>();
services.AddScoped<AlertWorkflowService>();
services.AddScoped<StatusProjector>();
services.AddScoped<EventIngestService>();
services.AddSingleton<EventValidator>();
services.AddProblemDetails();
// Phase 15A: live delivery. With no backplane (the default) a process delivers to its own clients only. Redis and Azure SignalR make every node's
// clients reachable from every node, including from the agent site, which holds no hub of its own. The RabbitMQ relay does the same with ATM360's own envelope.
var live = builder.Configuration.GetSection(LiveOptions.SectionName).Get<LiveOptions>() ?? new LiveOptions();
var liveErrors = live.Validate();
if (liveErrors.Count > 0)
{
    throw new InvalidOperationException("Live configuration is invalid: " + string.Join(" ", liveErrors));
}

services.AddSingleton(Microsoft.Extensions.Options.Options.Create(live));
services.AddSingleton<ConnectionRegistry>();
var signalr = services.AddSignalR();
switch (live.Backplane)
{
    case Backplane.Redis:
        signalr.AddStackExchangeRedis(live.Redis.ConnectionString, o => o.Configuration.ChannelPrefix = StackExchange.Redis.RedisChannel.Literal(live.Redis.ChannelPrefix));
        break;
    case Backplane.AzureSignalR:
        signalr.AddAzureSignalR(o => o.ConnectionString = live.Azure.ConnectionString);
        break;
}

services.AddSingleton<HubDelivery>();
if (live.Backplane == Backplane.RabbitMq)
{
    services.AddSingleton(sp => new RabbitMqRelay(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<LiveOptions>>(), sp.GetRequiredService<HubDelivery>(), apiOptions.Features.DashboardHub,
        sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<RabbitMqRelay>>()));
    services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<RabbitMqRelay>());
    services.AddSingleton<IHubDelivery>(sp => new RelayingDelivery(sp.GetRequiredService<HubDelivery>(), sp.GetRequiredService<RabbitMqRelay>()));
}
else
{
    services.AddSingleton<IHubDelivery>(sp => sp.GetRequiredService<HubDelivery>());
}

if (apiOptions.Features.DashboardHub || live.Backplane != Backplane.None)
{
    services.AddSingleton<IDashboardNotifier, HubDashboardNotifier>();
}
else
{
    services.AddSingleton<IDashboardNotifier, NullDashboardNotifier>();
}

if (apiOptions.Features.DashboardHub)
{
    var presenceConnection = builder.Configuration.GetConnectionString("Atm360") ?? throw new InvalidOperationException("ConnectionStrings:Atm360 is not configured.");
    services.AddSingleton<IHostedService>(sp => new PresenceReporter(presenceConnection, sp.GetRequiredService<ConnectionRegistry>(), sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<LiveOptions>>(),
        sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<PresenceReporter>>()));
}

services.AddSingleton<IAuthorizationHandler, MinimumRoleHandler>();
services.AddSingleton<IAuthorizationHandler, ExactRoleHandler>();
// The alert engine runs inside the API process when Alerting:Enabled (leader-elected, so extra API nodes stand by). Its live-feed pushes need the hub.
services.AddAtm360Alerting<IntegrationAlertSink>(builder.Configuration);
// Phase 17N: outbound enterprise integrations (Teams, ServiceNow, Remedy, Splunk, Azure Monitor, Syslog, Email, Webhook), off unless RemoteOperations:Integrations:Enabled.
var integrations = services.AddAtm360Integrations(builder.Configuration);
if (integrations)
{
    IntegrationFeeders.WrapAuditSink(services);
}
// The ATM health scoring service runs the same way when HealthScoring:Enabled.
services.AddAtm360HealthScoring(builder.Configuration);
services.AddAtm360StatusDerivation(builder.Configuration);
// Phase 9C: the status projection engine replaces the Phase 16 sweep. Enabling both is refused at startup.
services.AddSingleton<Atm360.StatusProjection.IStatusChangeSink, HubStatusSink>();
services.AddSingleton<Atm360.Health.Engine.IHealthChangeSink, HubHealthSink>();
Atm360.StatusProjection.ServiceCollectionExtensions.AddAtm360StatusProjection(services, builder.Configuration);

// Phase 14 analytics settings (thresholds for forecasts, failures and capacity); invalid values stop the API at startup.
services.AddOptions<Atm360.Analytics.AnalyticsOptions>().Bind(builder.Configuration.GetSection(Atm360.Analytics.AnalyticsOptions.SectionName))
    .Validate(o => o.Validate().Count == 0, "Analytics configuration is invalid.").ValidateOnStart();
services.AddAuthentication(Policies.UserScheme)
    .AddJwtBearer(Policies.UserScheme, o =>
    {
        o.MapInboundClaims = false;
        o.RequireHttpsMetadata = apiOptions.Auth.RequireHttpsMetadata;
        o.TokenValidationParameters.NameClaimType = apiOptions.Auth.UserNameClaim;
        o.TokenValidationParameters.ClockSkew = TimeSpan.FromMinutes(1);
        if (!string.IsNullOrWhiteSpace(apiOptions.Auth.DevelopmentSigningKey))
        {
            o.TokenValidationParameters.IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(apiOptions.Auth.DevelopmentSigningKey));
            o.TokenValidationParameters.ValidateIssuer = false;
            o.TokenValidationParameters.ValidateAudience = false;
        }
        else
        {
            o.Authority = apiOptions.Auth.Authority;
            o.Audience = apiOptions.Auth.Audience;
        }

        // Browsers cannot set headers on a WebSocket, so SignalR sends the token in the query string. Accept it on the hub path only.
        o.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                var token = ctx.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(token) && ctx.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                {
                    ctx.Token = token;
                }

                return Task.CompletedTask;
            },
        };
    })
    .AddCertificate(Policies.AgentScheme, o =>
    {
        o.AllowedCertificateTypes = CertificateTypes.Chained;
        AuthOptions.TryParseRevocationMode(apiOptions.Auth.AgentRevocationMode, out var revocation);   // validated at startup
        o.RevocationMode = revocation;
        o.Events = new CertificateAuthenticationEvents
        {
            OnCertificateValidated = ctx =>
            {
                var auth = ctx.HttpContext.RequestServices.GetRequiredService<IOptions<ApiOptions>>().Value.Auth;
                var m = Regex.Match(ctx.ClientCertificate.Subject, auth.AgentSubjectPattern, RegexOptions.None, TimeSpan.FromMilliseconds(100));
                if (!m.Success || m.Groups.Count < 2 || string.IsNullOrWhiteSpace(m.Groups[1].Value))
                {
                    ctx.Fail("The certificate subject does not name a terminal.");
                    return Task.CompletedTask;
                }

                ctx.Principal = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(IngestEndpoints.TerminalClaim, m.Groups[1].Value.Trim()), new Claim(ClaimTypes.Name, m.Groups[1].Value.Trim())], Policies.AgentScheme));
                ctx.Success();
                return Task.CompletedTask;
            },
        };
    });

services.AddAuthorizationBuilder()
    .AddPolicy(Policies.Viewer, p => p.AddAuthenticationSchemes(Policies.UserScheme).RequireAuthenticatedUser().AddRequirements(new MinimumRoleRequirement(Roles.Rank(Roles.Viewer))))
    .AddPolicy(Policies.Operator, p => p.AddAuthenticationSchemes(Policies.UserScheme).RequireAuthenticatedUser().AddRequirements(new MinimumRoleRequirement(Roles.Rank(Roles.Operator))))
    .AddPolicy(Policies.Supervisor, p => p.AddAuthenticationSchemes(Policies.UserScheme).RequireAuthenticatedUser().AddRequirements(new MinimumRoleRequirement(Roles.Rank(Roles.Supervisor))))
    .AddPolicy(Policies.FleetAdministrator, p => p.AddAuthenticationSchemes(Policies.UserScheme).RequireAuthenticatedUser().AddRequirements(new MinimumRoleRequirement(Roles.Rank(Roles.Administrator))))
    .AddPolicy(Policies.EjRead, p => p.AddAuthenticationSchemes(Policies.UserScheme).RequireAuthenticatedUser().AddRequirements(new MinimumRoleRequirement(Roles.Rank(Roles.Supervisor)), new ExactRoleRequirement(Roles.EjReader)))
    .AddPolicy(Policies.Agent, p => p.AddAuthenticationSchemes(Policies.AgentScheme).RequireAuthenticatedUser().RequireClaim(IngestEndpoints.TerminalClaim))
    .SetFallbackPolicy(new AuthorizationPolicyBuilder(Policies.UserScheme).RequireAuthenticatedUser().Build());

services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        RateLimitPartition.GetFixedWindowLimiter(ctx.User.Identity?.Name ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = apiOptions.RequestsPerMinutePerUser, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy("ingest", ctx =>
        RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.ClientCertificate?.Thumbprint ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = apiOptions.Ingest.RequestsPerMinutePerTerminal, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database", tags: ["ready"]);
services.AddOpenApi("v1", o => o.AddDocumentTransformer((doc, _, _) =>
{
    doc.Info.Title = "ATM360 API";
    doc.Info.Version = "v1";
    doc.Components ??= new OpenApiComponents();
    doc.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
    doc.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT" };
    return Task.CompletedTask;
}));

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    h["Cache-Control"] = "no-store";
    await next();
});
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = r => r.Tags.Contains("ready") }).AllowAnonymous();

var v1 = app.MapGroup("/api/v1");
if (apiOptions.Features.Api)
{
    var read = v1.MapGroup(string.Empty).RequireAuthorization(Policies.Viewer);
    read.MapReadEndpoints();
    read.MapFleetMonitoringEndpoints();
    read.MapAlertEndpoints();
    read.MapHostReadEndpoints();
    read.MapAnalyticsReadEndpoints();
    read.MapCashAcceptorReadEndpoints();
    if (remoteOps)
    {
        read.MapOperationsEndpoints();
        read.MapOperationsAnalyticsEndpoints();
        if (ejEnabled)
        {
            read.MapEjReadEndpoints();
        }

        if (transfersEnabled)
        {
            read.MapTransferReadEndpoints();
        }
    }

    if (integrations)
    {
        read.MapIntegrationEndpoints();
    }

    if (fleet)
    {
        read.MapFleetEndpoints();
        if (builder.Configuration.GetValue<bool>("FleetManagement:Firmware:Enabled"))
        {
            read.MapFleetFirmwareEndpoints();   // Phase 18D/18E
        }

        if (builder.Configuration.GetValue<bool>("FleetManagement:Certificates:Enabled"))
        {
            read.MapFleetCertificateEndpoints();   // Phase 18F
        }

        if (builder.Configuration.GetValue<bool>("FleetManagement:Provisioning:Enabled"))
        {
            read.MapFleetCaseEndpoints();   // Phase 18G/18H
            read.MapFleetChangeEndpoints();   // Phase 18I/18N
        }

        if (builder.Configuration.GetValue<bool>("FleetManagement:Compliance:Enabled"))
        {
            read.MapFleetComplianceEndpoints();   // Phase 18J/18M
        }

        if (builder.Configuration.GetValue<bool>("FleetManagement:Capacity:Enabled"))
        {
            read.MapFleetCapacityEndpoints();   // Phase 18K/18L
        }

        if (builder.Configuration.GetValue<bool>("FleetManagement:Reporting:Enabled"))
        {
            read.MapFleetReportEndpoints();   // Phase 18O
        }
    }
}

if (apiOptions.Features.Ingest)
{
    v1.MapIngestEndpoints();
    if (remoteOps)
    {
        v1.MapOperationsAgentEndpoints();
        if (ejEnabled)
        {
            v1.MapEjAgentEndpoints();
        }

        if (transfersEnabled)
        {
            v1.MapTransferAgentEndpoints();
        }
    }
}

if (apiOptions.Features.DashboardHub)
{
    app.MapHub<DashboardHub>("/hubs/dashboard");
}

if (apiOptions.Features.OpenApi || app.Environment.IsDevelopment())
{
    app.MapOpenApi("/openapi/{documentName}.json").AllowAnonymous();
}

app.Run();

static void ValidateOptions(ApiOptions o, IHostEnvironment env)
{
    var errors = new List<string>();
    if (!string.IsNullOrWhiteSpace(o.Auth.DevelopmentSigningKey))
    {
        if (!env.IsDevelopment())
        {
            errors.Add("Api:Auth:DevelopmentSigningKey is only allowed in the Development environment.");
        }
        else if (Encoding.UTF8.GetByteCount(o.Auth.DevelopmentSigningKey) < 32)
        {
            errors.Add("Api:Auth:DevelopmentSigningKey must be at least 32 bytes.");
        }
    }
    else if (o.Features.Api || o.Features.DashboardHub)
    {
        if (string.IsNullOrWhiteSpace(o.Auth.Authority))
        {
            errors.Add("Api:Auth:Authority is required.");
        }

        if (string.IsNullOrWhiteSpace(o.Auth.Audience))
        {
            errors.Add("Api:Auth:Audience is required.");
        }
    }

    if (!AuthOptions.TryParseRevocationMode(o.Auth.AgentRevocationMode, out _))
    {
        errors.Add("Api:Auth:AgentRevocationMode must be Online, Offline or NoCheck.");
    }

    if (o.Paging.MaxPageSize < 1 || o.Paging.DefaultPageSize < 1 || o.Paging.DefaultPageSize > o.Paging.MaxPageSize)
    {
        errors.Add("Api:Paging sizes are invalid.");
    }

    if (o.Ingest.MaxBatchSize is < 1 or > 10000)
    {
        errors.Add("Api:Ingest:MaxBatchSize must be between 1 and 10000.");
    }

    if (errors.Count > 0)
    {
        throw new InvalidOperationException("Invalid API configuration: " + string.Join(" ", errors));
    }
}

/// <summary>Entry point class for the integration tests.</summary>
public partial class Program;

internal sealed class DatabaseHealthCheck(IServiceScopeFactory scopes) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Atm360DbContext>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            return await db.Database.CanConnectAsync(cts.Token) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("The database is not reachable.");
        }
        catch (OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("The database did not answer within 3 seconds.");
        }
    }
}
