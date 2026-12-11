using Microsoft.AspNetCore.Builder;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Atm360.Api.Endpoints;
using Atm360.Api.Security;
using Microsoft.AspNetCore.Authentication.Certificate;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Atm360.Api.Tests;

/// <summary>Set ATM360_TEST_SQL to a connection string for a database deployed from db/*.sql to run the integration tests; without it they skip.</summary>
public static class TestDb
{
    public static readonly string? ConnectionString = Environment.GetEnvironmentVariable("ATM360_TEST_SQL");
}

public sealed class SqlFactAttribute : FactAttribute
{
    public SqlFactAttribute()
    {
        if (TestDb.ConnectionString is null)
        {
            Skip = "ATM360_TEST_SQL is not set.";
        }
    }
}

public sealed class SqlTheoryAttribute : TheoryAttribute
{
    public SqlTheoryAttribute()
    {
        if (TestDb.ConnectionString is null)
        {
            Skip = "ATM360_TEST_SQL is not set.";
        }
    }
}

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string SigningKey = "unit-test-signing-key-0123456789-abcdef";

    public ApiFactory()
    {
        // The certificate handler skips non-HTTPS requests, as it should; TestServer needs an https base address to exercise it.
        ClientOptions.BaseAddress = new Uri("https://localhost");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        // ATM360_TEST_APP_SQL lets the app under test connect as a least-privilege login (a member of atm360_api or atm360_ingest) while the tests seed as an owner.
        builder.UseSetting("ConnectionStrings:Atm360", Environment.GetEnvironmentVariable("ATM360_TEST_APP_SQL") ?? TestDb.ConnectionString ?? "Server=localhost;Database=none;Encrypt=False");
        builder.UseSetting("Api:Features:Ingest", "true");
        builder.UseSetting("Api:Features:DashboardHub", "true");
        builder.UseSetting("Api:Features:OpenApi", "true");
        builder.UseSetting("Api:Auth:DevelopmentSigningKey", SigningKey);
        builder.UseSetting("Api:Auth:RequireHttpsMetadata", "false");
        builder.UseSetting("Api:FleetSummaryCacheSeconds", "0");
        builder.UseSetting("Api:Ingest:MaxBatchSize", "50");
        builder.UseSetting("Api:RequestsPerMinutePerUser", "100000");
        builder.ConfigureServices(s =>
        {
            s.PostConfigure<CertificateAuthenticationOptions>(Policies.AgentScheme, o =>
            {
                // The tests present self-signed certificates; production keeps chain validation and revocation checking.
                o.AllowedCertificateTypes = CertificateTypes.All;
                o.RevocationMode = X509RevocationMode.NoCheck;
                o.ValidateCertificateUse = false;
            });
            s.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, CertificateInjector>();
        });
    }

    public HttpClient ClientFor(string user, string[] roles, string[]? regions = null, string[]? vendors = null, bool all = false, string[]? banks = null)
    {
        var c = CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(user, roles, regions, vendors, all, banks));
        return c;
    }

    public HttpClient AgentClient(string terminalId)
    {
        var c = CreateClient();
        c.DefaultRequestHeaders.Add(CertificateInjector.Header, terminalId);
        return c;
    }

    public static string Token(string user, string[] roles, string[]? regions = null, string[]? vendors = null, bool all = false, string[]? banks = null)
    {
        var claims = new Dictionary<string, object> { ["preferred_username"] = user, ["roles"] = roles };
        if (regions is not null)
        {
            claims["atm360_region"] = regions;
        }

        if (vendors is not null)
        {
            claims["atm360_vendor"] = vendors;
        }

        if (banks is not null)
        {
            claims["atm360_bank"] = banks;
        }

        if (all)
        {
            claims["atm360_scope_all"] = "true";
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims,
            Expires = DateTime.UtcNow.AddMinutes(30),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256),
        });
    }
}

/// <summary>TestServer has no TLS, so a request header chooses which self-signed client certificate the connection presents.</summary>
public sealed class CertificateInjector : IStartupFilter
{
    public const string Header = "X-Test-Cert-CN";

    private static readonly Dictionary<string, X509Certificate2> Cache = [];

    public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
    {
        app.Use(async (ctx, n) =>
        {
            if (ctx.Request.Headers.TryGetValue(Header, out var cn))
            {
                ctx.Connection.ClientCertificate = For(cn!);
            }

            await n();
        });
        next(app);
    };

    internal static X509Certificate2 For(string cn)
    {
        lock (Cache)
        {
            if (!Cache.TryGetValue(cn, out var cert))
            {
                using var rsa = RSA.Create(2048);
                var req = new CertificateRequest($"CN={cn}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
                Cache[cn] = cert;
            }

            return cert;
        }
    }
}

/// <summary>Creates uniquely named test data directly with SQL so tests do not depend on each other or on sample data.</summary>
public sealed class Db
{
    public static string Unique(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    public static SqlConnection Open()
    {
        var c = new SqlConnection(TestDb.ConnectionString);
        c.Open();
        return c;
    }

    public static T Scalar<T>(string sql, params (string, object?)[] p)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in p)
        {
            cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        }

        var r = cmd.ExecuteScalar();
        return r is null or DBNull ? default! : (T)Convert.ChangeType(r, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    public static void Exec(string sql, params (string, object?)[] p) => Scalar<object>(sql, p);

    public sealed record SeededAtm(int AtmId, string TerminalId, string Region, byte Vendor, int DispenserId, int CassetteId);

    public static SeededAtm SeedAtm(string region, byte vendor = 1, string? terminal = null, byte operational = 1, byte connectivity = 1)
    {
        terminal ??= Unique("T");
        var atmId = Scalar<int>(
            """
            INSERT core.ATM (TerminalId, VendorId, Model, Branch, City, Region, Operational, Connectivity, Country)
            OUTPUT INSERTED.AtmId
            SELECT @t, VendorId, N'TestModel', N'Branch ' + @t, N'Dubai', @r, @o, @c, N'AE' FROM core.ATMVendor WHERE VendorType = @v
            """, ("@t", terminal), ("@r", region), ("@o", operational), ("@c", connectivity), ("@v", vendor));
        var dev = Scalar<int>("INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName, Manufacturer, Model) OUTPUT INSERTED.DeviceId VALUES (@a, 2, N'CashDispenser', N'Acme', N'D1')", ("@a", atmId));
        Exec("INSERT core.DeviceStatus (DeviceId, State, Alarm, ObservedUtc, ReceivedUtc) VALUES (@d, 1, 1, SYSUTCDATETIME(), SYSUTCDATETIME())", ("@d", dev));
        var cass = Scalar<int>("INSERT core.CashCassette (DeviceId, UnitNumber, CassetteType, CurrencyCode, FaceValue, NoteCount, Capacity, LowThreshold, HighThreshold, CashState, ObservedUtc) OUTPUT INSERTED.CassetteId VALUES (@d, 1, 1, N'AED', 100, 200, 2000, 100, 1800, 2, SYSUTCDATETIME())", ("@d", dev));
        Exec("INSERT core.ATMHealth (AtmId, OverallScore, HealthState, AlgorithmVersion, CalculatedUtc) VALUES (@a, 88, 1, N'1.0', SYSUTCDATETIME())", ("@a", atmId));
        Exec("INSERT core.Heartbeat (AtmId, LastSeenUtc, LastAgentSequence, BufferedEventCount) VALUES (@a, SYSUTCDATETIME(), 5, 0)", ("@a", atmId));
        return new SeededAtm(atmId, terminal, region, vendor, dev, cass);
    }

    public static Guid SeedAlert(SeededAtm atm, byte state = 1, byte severity = 4, string type = "CashLow", bool withDevice = true)
    {
        var uid = Scalar<Guid>(
            """
            INSERT alr.Alerts (AtmId, DeviceId, AlertType, Title, Severity, State, FirstSeenUtc, LastSeenUtc, AcknowledgedUtc, AcknowledgedBy, ResolvedUtc, ResolutionReason)
            OUTPUT INSERTED.AlertUid
            VALUES (@a, @d, @t, N'Test alert', @s, @st, SYSUTCDATETIME(), SYSUTCDATETIME(),
                    CASE WHEN @st = 2 THEN SYSUTCDATETIME() END, CASE WHEN @st = 2 THEN N'seed' END,
                    CASE WHEN @st >= 4 THEN SYSUTCDATETIME() END, CASE WHEN @st >= 4 THEN N'seed' END)
            """, ("@a", atm.AtmId), ("@d", withDevice ? atm.DispenserId : null), ("@t", type + Guid.NewGuid().ToString("N")[..6]), ("@s", severity), ("@st", state));
        return uid;
    }
}

public static class Http
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<T> ReadAsync<T>(this HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<T>(Json))!;

    public static Task<HttpResponseMessage> PostJsonAsync(this HttpClient c, string url, object? body, string? ifMatch = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body ?? new { }, options: Json) };
        if (ifMatch is not null)
        {
            req.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return c.SendAsync(req);
    }
}
