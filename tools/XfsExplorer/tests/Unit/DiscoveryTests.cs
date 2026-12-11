using Atm360.Xfs.Platform.Registry;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics;

namespace Atm360.XfsExplorer.Tests;

public class DiscoveryTests
{
    private static InMemoryXfsRegistry Dn()
    {
        var r = new InMemoryXfsRegistry();
        const string root = @"SOFTWARE\XFS";
        r.Set(XfsRegistryViewKind.Wow6432, root + @"\LOGICAL_SERVICES\CurrencyDispenser1", new Dictionary<string, string> { ["class"] = "CDM", ["provider"] = "DN_CDM" });
        r.Set(XfsRegistryViewKind.Wow6432, root + @"\LOGICAL_SERVICES\IDCardUnit1", new Dictionary<string, string> { ["class"] = "IDC", ["provider"] = "DN_IDC" });
        r.Set(XfsRegistryViewKind.Wow6432, root + @"\LOGICAL_SERVICES\Weird1", new Dictionary<string, string> { ["class"] = "ZZZ", ["provider"] = "DN_CDM" });
        r.Set(XfsRegistryViewKind.Wow6432, root + @"\SERVICE_PROVIDERS\DN_CDM", new Dictionary<string, string> { ["dllname"] = "dn_cdm.dll", ["vendor_name"] = "Diebold Nixdorf", ["version"] = "3.30" });
        r.Set(XfsRegistryViewKind.Wow6432, root + @"\SERVICE_PROVIDERS\DN_IDC", new Dictionary<string, string> { ["dllname"] = "missing_idc.dll", ["vendor_name"] = "Diebold Nixdorf" });
        return r;
    }

    private sealed class Files(params string[] present) : IFileProbe
    {
        public string? Resolve(string nameOrPath, IReadOnlyList<string> extraDirectories) =>
            present.FirstOrDefault(p => p.EndsWith(nameOrPath, StringComparison.OrdinalIgnoreCase));

        public FileFacts? Describe(string path) => new(path, "3.30.0.1", "Diebold Nixdorf");
    }

    private sealed class NoModules : IModuleLister
    {
        public IReadOnlyList<LoadedModule> List() => [new LoadedModule("msxfs.dll", @"C:\Windows\SysWOW64\msxfs.dll", "3.30", null), new LoadedModule("kernel32.dll", "k", null, null)];
    }

    private static readonly MachineFacts Machine = new("ATM-0042", "Microsoft Windows 10 IoT", "10.0.19044", true, false, @"C:\Windows\System32", @"C:\Windows\SysWOW64");

    [Fact]
    public void Locator_FindsMsxfsInProBaseBin_WhenNotInSystemFolders()
    {
        var found = XfsManagerLocator.Find(new Files(@"C:\ProBase\bin\msxfs.dll"), null, @"C:\Windows\System32", @"C:\Windows\SysWOW64");

        Assert.Equal(@"C:\ProBase\bin\msxfs.dll", found);
    }

    [Fact]
    public void Locator_PrefersExplicitPathOverOtherLocations()
    {
        var found = XfsManagerLocator.Find(new Files(@"D:\lab\msxfs.dll", @"C:\Windows\SysWOW64\msxfs.dll"), @"D:\lab\msxfs.dll", @"C:\Windows\System32", @"C:\Windows\SysWOW64");

        Assert.Equal(@"D:\lab\msxfs.dll", found);
    }

    [Fact]
    public void Scanner_FindsLogicalServicesUnderHkuDefault_AndLinksProvidersFromHklm()
    {
        var r = new InMemoryXfsRegistry();
        r.Set(XfsRegistryViewKind.UsersDefault, @"XFS\LOGICAL_SERVICES\DN_CdmRm4V", new Dictionary<string, string> { ["class"] = "CDM", ["provider"] = "DN_CdmRm4V" });
        r.Set(XfsRegistryViewKind.Wow6432, @"SOFTWARE\XFS\SERVICE_PROVIDERS\DN_CdmRm4V", new Dictionary<string, string> { ["dllname"] = "dbdspi.dll", ["version"] = "1.29.0.9" });

        var views = new XfsRegistryScanner(r, new Files("dbdspi.dll")).Scan();

        var svc = Assert.Single(views.SelectMany(v => v.LogicalServices));
        Assert.Equal("DN_CdmRm4V", svc.LogicalName);
        Assert.Equal(DeviceClassId.Cdm, svc.DeviceClass);
        Assert.Equal("1.29.0.9", svc.ProviderVersion);
        Assert.Contains(views, v => v.View == "HKU .DEFAULT" && v.KeyPresent);
    }

    [Fact]
    public void Scanner_ReadsLogicalServicesAndProviders_PerRegistryView()
    {
        var views = new XfsRegistryScanner(Dn(), new Files("dn_cdm.dll")).Scan();

        var wow = Assert.Single(views, v => v.View == "32-bit");
        Assert.True(wow.KeyPresent);
        Assert.Equal(3, wow.LogicalServices.Count);
        var cdm = Assert.Single(wow.LogicalServices, s => s.LogicalName == "CurrencyDispenser1");
        Assert.Equal(DeviceClassId.Cdm, cdm.DeviceClass);
        Assert.Equal("dn_cdm.dll", cdm.ProviderDll);
        Assert.Equal("3.30", cdm.ProviderVersion);
        Assert.Equal(DeviceClassId.Unknown, Assert.Single(wow.LogicalServices, s => s.LogicalName == "Weird1").DeviceClass);
        Assert.False(Assert.Single(views, v => v.View == "64-bit").KeyPresent);
    }

    [Fact]
    public void Discovery_FindsVendor_Warnings_AndModules()
    {
        var d = new EnvironmentDiscovery(Dn(), new Files(@"C:\Windows\SysWOW64\msxfs.dll", "dn_cdm.dll"), new NoModules(), Machine, null, () => true);

        var snap = d.Capture(xfsManagerVersion: "3.30");

        Assert.Equal("ATM-0042", snap.MachineName);
        Assert.Equal(@"C:\Windows\SysWOW64\msxfs.dll", snap.XfsManagerDllPath);
        Assert.Equal("3.30.0.1", snap.XfsManagerDllVersion);
        Assert.Equal("Diebold Nixdorf (ProBase)", snap.DetectedVendor);
        Assert.Contains(snap.Warnings, w => w.Contains("missing_idc.dll", StringComparison.Ordinal));
        Assert.Contains(snap.Warnings, w => w.Contains("'ZZZ'", StringComparison.Ordinal));
        Assert.Equal(["msxfs.dll"], snap.XfsModules.Select(m => m.Name));
        Assert.True(snap.XfsManagerLoadable);
    }

    [Fact]
    public void Discovery_WithNothingInstalled_ExplainsWhat_IsMissing()
    {
        var snap = new EnvironmentDiscovery(new InMemoryXfsRegistry(), new Files(), new NoModules(), Machine).Capture();

        Assert.Null(snap.XfsManagerDllPath);
        Assert.Null(snap.DetectedVendor);
        Assert.Contains(snap.Warnings, w => w.Contains("msxfs.dll", StringComparison.Ordinal));
        Assert.Contains(snap.Warnings, w => w.Contains("No XFS configuration key", StringComparison.Ordinal));
    }

    [Fact]
    public void LogicalServices_AreDeduplicated_PreferringThe32BitView()
    {
        var r = Dn();
        r.Set(XfsRegistryViewKind.Native64, @"SOFTWARE\XFS\LOGICAL_SERVICES\CurrencyDispenser1", new Dictionary<string, string> { ["class"] = "CDM", ["provider"] = "OTHER64" });
        var snap = new EnvironmentDiscovery(r, new Files(), new NoModules(), Machine).Capture();

        var all = EnvironmentDiscovery.LogicalServices(snap);

        Assert.Single(all, s => s.LogicalName == "CurrencyDispenser1");
        Assert.Equal("DN_CDM", all.First(s => s.LogicalName == "CurrencyDispenser1").ProviderName);
    }

    [Theory]
    [InlineData("NCR_Aptra_CDM", "NCR (APTRA)")]
    [InlineData("hyosung_cdm.dll", "Hyosung")]
    [InlineData("GRG_idc", "GRG")]
    [InlineData("OKI_PTR", "OKI")]
    [InlineData("acme_cdm", null)]
    public void VendorDetector_IsEvidenceBased(string hint, string? vendor) => Assert.Equal(vendor, VendorDetector.Detect([hint]).Vendor);
}
