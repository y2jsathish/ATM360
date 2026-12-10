using System.Security.Cryptography.X509Certificates;
using Atm360.Api;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ATM.Api.Tests;

public sealed class DeploymentConfigTests
{
    [Theory]
    [InlineData(null, X509RevocationMode.Online)]
    [InlineData("", X509RevocationMode.Online)]
    [InlineData("Online", X509RevocationMode.Online)]
    [InlineData("offline", X509RevocationMode.Offline)]
    [InlineData("NoCheck", X509RevocationMode.NoCheck)]
    public void Revocation_mode_parses_known_values(string? text, X509RevocationMode expected)
    {
        Assert.True(AuthOptions.TryParseRevocationMode(text, out var mode));
        Assert.Equal(expected, mode);
    }

    [Theory]
    [InlineData("Never")]
    [InlineData("0")]
    public void Revocation_mode_rejects_unknown_values(string text)
    {
        Assert.False(AuthOptions.TryParseRevocationMode(text, out _));
    }

    [Fact]
    public void Default_revocation_mode_stays_online()
    {
        Assert.Equal("Online", new AuthOptions().AgentRevocationMode);
    }

    private static string RepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ATM360.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, relative);
    }

    private static (ApiOptions Options, IConfigurationRoot Config) Load(string file)
    {
        var config = new ConfigurationBuilder().AddJsonFile(RepoFile(file), optional: false).Build();
        var options = new ApiOptions();
        config.GetSection(ApiOptions.SectionName).Bind(options);
        return (options, config);
    }

    [Fact]
    public void User_site_example_enables_the_user_features_only()
    {
        var (o, c) = Load("deploy/server/appsettings.UserSite.example.json");
        Assert.True(o.Features.Api);
        Assert.False(o.Features.Ingest);
        Assert.True(o.Features.DashboardHub);
        Assert.Equal("true", c["Alerting:Enabled"], ignoreCase: true);
        Assert.Equal("false", c["StatusDerivation:Enabled"], ignoreCase: true);   // the projection engine replaces the sweep; both on is refused at startup
        Assert.Equal("true", c["StatusProjection:Enabled"], ignoreCase: true);
        Assert.False(string.IsNullOrWhiteSpace(o.Auth.Authority));
    }

    [Fact]
    public void Agent_site_example_enables_ingest_only_and_no_background_engines()
    {
        var (o, c) = Load("deploy/server/appsettings.AgentSite.example.json");
        Assert.False(o.Features.Api);
        Assert.True(o.Features.Ingest);
        Assert.False(o.Features.DashboardHub);
        Assert.Equal("false", c["Alerting:Enabled"], ignoreCase: true);
        Assert.Equal("false", c["HealthScoring:Enabled"], ignoreCase: true);
        Assert.Equal("false", c["StatusDerivation:Enabled"], ignoreCase: true);
        Assert.Equal("false", c["StatusProjection:Enabled"], ignoreCase: true);
        Assert.True(AuthOptions.TryParseRevocationMode(o.Auth.AgentRevocationMode, out _));
    }

    [Theory]
    [InlineData("deploy/server/appsettings.UserSite.example.json")]
    [InlineData("deploy/server/appsettings.AgentSite.example.json")]
    public void Examples_carry_no_credentials(string file)
    {
        var text = File.ReadAllText(RepoFile(file));
        Assert.DoesNotContain("Password", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("User Id", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Integrated Security=SSPI", text, StringComparison.Ordinal);
    }
}
