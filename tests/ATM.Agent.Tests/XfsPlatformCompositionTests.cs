using Atm360.Xfs.Platform.Configuration;
using Microsoft.Extensions.Configuration;

namespace Atm360.Agent.Tests;

public sealed class XfsPlatformCompositionTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void Defaults_keep_the_ProBase_location()
    {
        var o = AgentComposition.BindXfsPlatform(Config());

        Assert.Contains(@"C:\ProBase\bin\msxfs.dll", o.AdditionalDllPaths);
        Assert.Empty(XfsPlatformOptionsValidator.Validate(o));
    }

    [Fact]
    public void The_old_LibraryPath_key_is_still_read_and_DllPath_wins_when_both_are_set()
    {
        Assert.Equal(@"D:\old\msxfs.dll", AgentComposition.BindXfsPlatform(Config(("Xfs:LibraryPath", @"D:\old\msxfs.dll"))).DllPath);
        Assert.Equal(@"D:\new\msxfs.dll", AgentComposition.BindXfsPlatform(Config(("Xfs:LibraryPath", @"D:\old\msxfs.dll"), ("Xfs:DllPath", @"D:\new\msxfs.dll"))).DllPath);
    }

    [Fact]
    public void A_configured_list_replaces_the_default_list()
    {
        var o = AgentComposition.BindXfsPlatform(Config(("Xfs:AdditionalDllPaths:0", @"E:\x\msxfs.dll")));

        Assert.Equal([@"E:\x\msxfs.dll"], o.AdditionalDllPaths);
    }

    [Fact]
    public void Bad_xfs_settings_are_reported_by_the_configuration_validator()
    {
        var errors = ConfigurationValidator.Validate(Config(("Xfs:VendorOverride", "Fujitsu"), ("Xfs:DiscoveryMode", "Configured")));

        Assert.Contains(errors, e => e.Contains("VendorOverride", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("DllPath is required", StringComparison.Ordinal));
    }
}
