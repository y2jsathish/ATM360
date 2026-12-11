using Atm360.Devices;
using Atm360.Xfs;
using Atm360.Xfs.Core;
using Atm360.Xfs.Platform;
using Atm360.Xfs.Platform.Configuration;
using Atm360.Xfs.Platform.Discovery;
using Atm360.Xfs.Platform.Negotiation;
using Atm360.Xfs.Platform.Profiles;
using Microsoft.Extensions.DependencyInjection;

namespace Atm360.Xfs.Platform.Tests;

public sealed class DiscoveryTests
{
    private sealed class Files(params string[] present) : IXfsFileProbe
    {
        public List<string> Asked { get; } = [];

        public string? Resolve(string nameOrPath, IReadOnlyList<string> extraDirectories)
        {
            Asked.Add(nameOrPath);
            return present.FirstOrDefault(p => p.EndsWith(nameOrPath, StringComparison.OrdinalIgnoreCase));
        }

        public XfsFileFacts? Describe(string path) => new(path, "1.12.0.2", "Diebold Nixdorf");
    }

    private static readonly XfsMachineDirectories Dirs = new(@"C:\Windows\System32", @"C:\Windows\SysWOW64");

    private static XfsEnvironmentDiscovery Make(XfsPlatformOptions o, Files f, Func<string, string?>? env = null, IEnumerable<IXfsVendorHintSource>? hints = null, TimeProvider? time = null) =>
        new(o, f, Dirs, null, hints, time, env ?? (_ => null));

    private sealed class HintList(params string[] h) : IXfsVendorHintSource
    {
        public IEnumerable<string?> Hints() => h;
    }

    [Fact]
    public void FindsDnDllInProBaseBin_AndResolvesDnProfile()
    {
        var env = Make(new XfsPlatformOptions(), new Files(@"C:\ProBase\bin\msxfs.dll")).Discover();

        Assert.Equal(@"C:\ProBase\bin\msxfs.dll", env.DllPath);
        Assert.Equal("DN", env.Profile.Id);
        Assert.Empty(env.Warnings);
    }

    [Fact]
    public void SearchOrder_IsConfigThenEnvironmentThenSystemFoldersThenCustomThenAdditionalThenPath()
    {
        var files = new Files();
        var o = new XfsPlatformOptions { DllPath = @"D:\lab\msxfs.dll", AdditionalDllPaths = [@"E:\extra\msxfs.dll"], CustomVendorPaths = { ["NCR"] = [@"C:\Program Files\NCR\APTRA"] } };

        Make(o, files, _ => @"F:\env\msxfs.dll").Discover();

        Assert.Equal([@"D:\lab\msxfs.dll", @"F:\env\msxfs.dll", @"C:\Windows\SysWOW64\msxfs.dll", @"C:\Windows\System32\msxfs.dll",
            @"C:\Program Files\NCR\APTRA\msxfs.dll", @"E:\extra\msxfs.dll", "msxfs.dll"], files.Asked);
    }

    [Fact]
    public void ConfiguredMode_TriesOnlyTheConfiguredPath_AndWarnsWhenMissing()
    {
        var files = new Files(@"C:\Windows\SysWOW64\msxfs.dll");
        var env = Make(new XfsPlatformOptions { DiscoveryMode = XfsDiscoveryMode.Configured, DllPath = @"D:\nope\msxfs.dll" }, files).Discover();

        Assert.Null(env.DllPath);
        Assert.Equal([@"D:\nope\msxfs.dll"], files.Asked);
        Assert.Contains(env.Warnings, w => w.Contains("Configured XFS DLL", StringComparison.Ordinal));
    }

    [Fact]
    public void Discovery_IsCachedUntilRefreshOrExpiry()
    {
        var files = new Files(@"C:\Windows\SysWOW64\msxfs.dll");
        var time = new FakeTime();
        var d = Make(new XfsPlatformOptions { DiscoveryCacheSeconds = 60 }, files, time: time);

        var first = d.Discover();
        var asked = files.Asked.Count;
        Assert.Same(first, d.Discover());
        Assert.Equal(asked, files.Asked.Count);

        time.Advance(TimeSpan.FromSeconds(61));
        Assert.NotSame(first, d.Discover());
        Assert.NotSame(d.Discover(), d.Discover(refresh: true));
    }

    [Fact]
    public void RegistryHints_DecideTheProfile_AndAmbiguityFallsBackToGeneric()
    {
        var one = Make(new XfsPlatformOptions(), new Files(@"C:\Windows\SysWOW64\msxfs.dll") , hints: [new HintList("hyosung_cdm.dll")]);
        Assert.Equal("Generic", Make(new XfsPlatformOptions(), new Files(@"C:\Windows\SysWOW64\msxfs.dll"), hints: [new HintList("NCR_Aptra_CDM", "hyosung_idc")]).Discover().Profile.Id);
        Assert.Contains(Make(new XfsPlatformOptions(), new Files(@"C:\Windows\SysWOW64\msxfs.dll"), hints: [new HintList("NCR_x", "hyosung_idc")]).Discover().Warnings, w => w.Contains("ambiguous", StringComparison.Ordinal));
        Assert.NotNull(one.Discover());
    }

    [Fact]
    public void VendorOverride_SkipsDetection()
    {
        var env = Make(new XfsPlatformOptions { VendorOverride = "NCR" }, new Files(@"C:\ProBase\bin\msxfs.dll")).Discover();

        Assert.Equal("NCR", env.Profile.Id);
    }

    private sealed class FakeTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}

public sealed class ProfileTests
{
    [Theory]
    [InlineData("NCR_Aptra_CDM", "NCR")]
    [InlineData("hyosung_cdm.dll", "Hyosung")]
    [InlineData("GRG_idc", "GRG")]
    [InlineData("OKI_PTR", "OKI")]
    [InlineData("DN_CrsRm4V", "DN")]
    [InlineData(@"C:\ProBase\bin\msxfs.dll", "DN")]
    [InlineData("acme_cdm", "Generic")]
    [InlineData("token_service", "Generic")]
    [InlineData("Uncrypted", "Generic")]
    public void Resolver_IsEvidenceBased_AndShortTokensMustStandAlone(string hint, string id) =>
        Assert.Equal(id, new XfsVendorProfileResolver().Resolve([hint]).Profile.Id);

    [Fact]
    public void Dn_UsesTheFieldProvenBehaviour()
    {
        var dn = XfsVendorProfiles.ById("DN")!;

        Assert.True(dn.FieldVerified);
        Assert.Equal(VendorType.DieboldNixdorf, dn.Vendor);
        Assert.Equal(XfsEventMessageMap.DieboldNixdorfObserved, dn.EventMessages);
        Assert.True(dn.OpenVersionAttempts[0].WordsSwapped);
        Assert.False(dn.StartUpVersionAttempts[0].WordsSwapped);
        Assert.False(dn.Capabilities.CardReaderPushesIdleEvents);
        Assert.False(dn.Capabilities.SiuAuxTamperIsReliable);
    }

    [Fact]
    public void OtherVendors_AreMarkedNotFieldVerified_AndUseDocumentedDefaults()
    {
        foreach (var p in XfsVendorProfiles.All.Where(p => p.Id != "DN"))
        {
            Assert.False(p.FieldVerified);
            Assert.Equal(XfsEventMessageMap.Documented, p.EventMessages);
            Assert.False(p.OpenVersionAttempts[0].WordsSwapped);
            Assert.Equal(XfsCapabilityRules.Default, p.Capabilities);
        }
    }

    [Fact]
    public void EveryProfile_HasUniqueIdAndVendorAndTokens()
    {
        Assert.Equal(XfsVendorProfiles.All.Count, XfsVendorProfiles.All.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(XfsVendorProfiles.All.Count, XfsVendorProfiles.All.Select(p => p.Vendor).Distinct().Count());
        Assert.All(XfsVendorProfiles.All, p => Assert.NotEmpty(p.DetectionTokens));
        Assert.Equal(VendorType.GenericXfs, XfsVendorProfiles.ByVendor(VendorType.Unknown).Vendor);
    }

    [Fact]
    public void Di_ResolvesTheSharedServices_AndRejectsBadConfiguration()
    {
        var sp = new ServiceCollection().AddSingleton<IXfsFileProbe>(new NoFiles()).AddXfsPlatform(new XfsPlatformOptions()).BuildServiceProvider();

        Assert.NotNull(sp.GetRequiredService<IXfsEnvironmentDiscovery>());
        Assert.NotNull(sp.GetRequiredService<IXfsVersionNegotiator>());
        Assert.NotNull(sp.GetRequiredService<IXfsVendorProfileResolver>());
        Assert.Equal(5, sp.GetServices<IXfsVendorProfile>().Count());
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddXfsPlatform(new XfsPlatformOptions { VendorOverride = "Fujitsu" }));
    }

    private sealed class NoFiles : IXfsFileProbe
    {
        public string? Resolve(string nameOrPath, IReadOnlyList<string> extraDirectories) => null;

        public XfsFileFacts? Describe(string path) => null;
    }
}

public sealed class ConfigurationTests
{
    [Fact]
    public void Defaults_AreValid_AndKeepTheDnProBaseLocationAndAllThreeRegistryRoots()
    {
        var o = new XfsPlatformOptions();

        Assert.Empty(XfsPlatformOptionsValidator.Validate(o));
        Assert.Contains(@"C:\ProBase\bin\msxfs.dll", o.AdditionalDllPaths);
        Assert.Equal(3, o.RegistrySearchRoots.Count);
        Assert.Contains(@"HKU\.DEFAULT\XFS", o.RegistrySearchRoots);
    }

    [Fact]
    public void Validation_ReportsEveryProblem()
    {
        var o = new XfsPlatformOptions { DiscoveryMode = XfsDiscoveryMode.Configured, DiscoveryCacheSeconds = -1, VendorOverride = "Fujitsu" };
        o.RegistrySearchRoots.Add("SOFTWARE\\XFS");
        o.CustomVendorPaths["Acme"] = [""];

        var errors = XfsPlatformOptionsValidator.Validate(o);

        Assert.Equal(6, errors.Count);
    }
}

public sealed class NegotiatorTests
{
    private static readonly XfsVersionRange A = new(new XfsVersion(2, 0), new XfsVersion(3, 50));
    private static readonly XfsVersionRange B = A with { WordsSwapped = true };
    private static XfsException Err(int code) => new("e", code, "WFSOpen", XfsErrorKind.Configuration);

    [Fact]
    public async Task RetriesVersionErrors_AndReturnsTheRangeThatWorked_WithoutSurfacingMinus47()
    {
        var n = new XfsVersionNegotiator();
        var tried = new List<XfsVersionRange>();

        var result = await n.NegotiateAsync("Cdm", [A, B], (r, _) =>
        {
            tried.Add(r);
            return r.WordsSwapped ? Task.FromResult(7) : throw Err(-47);
        });

        Assert.Equal(7, result.Value);
        Assert.Equal(B, result.Range);
        Assert.Equal([A, B], tried);
        Assert.Equal([-47, null], n.LastAttempts("Cdm").Select(a => a.ResultCode));
    }

    [Fact]
    public async Task RemembersTheWorkingRange_AndTriesItFirstNextTime()
    {
        var n = new XfsVersionNegotiator();
        await n.NegotiateAsync("Cdm", [A, B], (r, _) => r.WordsSwapped ? Task.FromResult(1) : throw Err(-47));
        var tried = new List<XfsVersionRange>();

        await n.NegotiateAsync("Cdm", [A, B], (r, _) =>
        {
            tried.Add(r);
            return Task.FromResult(1);
        });

        Assert.Equal([B], tried);
        Assert.Equal(B, n.LastWorking("Cdm"));
    }

    [Fact]
    public async Task NonVersionErrors_PropagateAtOnce()
    {
        var n = new XfsVersionNegotiator();
        var calls = 0;

        var ex = await Assert.ThrowsAsync<XfsException>(() => n.NegotiateAsync<int>("X", [A, B], (_, _) =>
        {
            calls++;
            throw Err(-43);
        }));

        Assert.Equal(-43, ex.ResultCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task WhenEveryRangeFails_TheLastVersionErrorPropagates_AndAttemptsAreKept()
    {
        var n = new XfsVersionNegotiator();

        var ex = await Assert.ThrowsAsync<XfsException>(() => n.NegotiateAsync<int>("X", [A, B], (_, _) => throw Err(-47)));

        Assert.Equal(-47, ex.ResultCode);
        Assert.Equal(2, n.LastAttempts("X").Count);
    }

    [Theory]
    [InlineData(-44, true)]
    [InlineData(-45, true)]
    [InlineData(-46, true)]
    [InlineData(-47, true)]
    [InlineData(-43, false)]
    [InlineData(0, false)]
    public void ClassifiesVersionErrors(int code, bool expected) => Assert.Equal(expected, new XfsVersionNegotiator().IsVersionError(code));
}

public sealed class RegistryCatalogTests
{
    private sealed class NoFiles : Atm360.Xfs.Platform.Discovery.IXfsFileProbe
    {
        public string? Resolve(string nameOrPath, IReadOnlyList<string> extraDirectories) => null;

        public Atm360.Xfs.Platform.Discovery.XfsFileFacts? Describe(string path) => null;
    }

    [Fact]
    public void The_catalog_reads_logical_services_from_the_user_hive_and_links_providers_from_HKLM()
    {
        var reg = new Atm360.Xfs.Platform.Registry.InMemoryXfsRegistry()
            .Set(Atm360.Xfs.Platform.Registry.XfsRegistryViewKind.Native64, @"SOFTWARE\XFS\SERVICE_PROVIDERS\DN_CdmRm4V", new Dictionary<string, string> { ["dllname"] = "DN_CDM.dll", ["version"] = "3.0" })
            .Set(Atm360.Xfs.Platform.Registry.XfsRegistryViewKind.UsersDefault, @"XFS\LOGICAL_SERVICES\CashRecycler", new Dictionary<string, string> { ["class"] = "CDM", ["provider"] = "DN_CdmRm4V" });

        var catalog = new Atm360.Xfs.Platform.Registry.XfsRegistryCatalog(reg, new NoFiles());
        var names = catalog.LogicalServiceNames();
        Assert.Equal(["CashRecycler"], names);
        var svc = catalog.Scan().SelectMany(v => v.LogicalServices).Single();
        Assert.Equal("DN_CDM.dll", svc.ProviderDll);
        Assert.Equal("CDM", svc.ClassText);
    }
}

public sealed class RegistryRootTests
{
    private sealed class NoFiles : Atm360.Xfs.Platform.Discovery.IXfsFileProbe
    {
        public string? Resolve(string nameOrPath, IReadOnlyList<string> extraDirectories) => null;

        public Atm360.Xfs.Platform.Discovery.XfsFileFacts? Describe(string path) => null;
    }

    [Fact]
    public void Only_the_configured_roots_are_read()
    {
        var reg = new Atm360.Xfs.Platform.Registry.InMemoryXfsRegistry()
            .Set(Atm360.Xfs.Platform.Registry.XfsRegistryViewKind.Native64, @"SOFTWARE\XFS\LOGICAL_SERVICES\A", new Dictionary<string, string> { ["class"] = "IDC" })
            .Set(Atm360.Xfs.Platform.Registry.XfsRegistryViewKind.UsersDefault, @"XFS\LOGICAL_SERVICES\B", new Dictionary<string, string> { ["class"] = "CDM" })
            .Set(Atm360.Xfs.Platform.Registry.XfsRegistryViewKind.Native64, @"SOFTWARE\Vendor\XFS\LOGICAL_SERVICES\C", new Dictionary<string, string> { ["class"] = "PTR" });

        Assert.Equal(["B"], new Atm360.Xfs.Platform.Registry.XfsRegistryCatalog(reg, new NoFiles(), [@"HKU\.DEFAULT\XFS"]).LogicalServiceNames());
        Assert.Equal(["A", "C"], new Atm360.Xfs.Platform.Registry.XfsRegistryCatalog(reg, new NoFiles(), [@"HKLM\SOFTWARE\XFS", @"HKLM\SOFTWARE\Vendor\XFS", @"HKU\Other\XFS", "bad"]).LogicalServiceNames());
    }
}
