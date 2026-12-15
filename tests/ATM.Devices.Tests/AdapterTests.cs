using Atm360.Devices;
using Atm360.Devices.Vendors;
using Atm360.Devices.Xfs;
using Atm360.Xfs;
using Atm360.Xfs.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DeviceTests;

public class AdapterFactoryTests
{
    internal static IVendorAdapterFactory Factory(Action<VendorAdapterOptions>? configure = null)
    {
        var services = new ServiceCollection().AddAtm360DeviceAdapters(configure);
        return services.BuildServiceProvider().GetRequiredService<IVendorAdapterFactory>();
    }

    private static XfsVersionInfo Info(string description) => new(new XfsVersion(3, 30), new XfsVersion(2, 0), new XfsVersion(3, 50), description, "OK");

    [Fact]
    public void All_five_vendors_and_the_generic_adapter_are_registered_with_the_right_types()
    {
        var f = Factory();
        Assert.Equal(6, f.Adapters.Count);
        Assert.IsType<DNAdapter>(f.Get(VendorType.DieboldNixdorf));
        Assert.IsType<NCRAdapter>(f.Get(VendorType.NCR));
        Assert.IsType<HyosungAdapter>(f.Get(VendorType.Hyosung));
        Assert.IsType<GRGAdapter>(f.Get(VendorType.GRG));
        Assert.IsType<OKIAdapter>(f.Get(VendorType.OKI));
        Assert.IsType<GenericXfsAdapter>(f.Get(VendorType.GenericXfs));
        Assert.IsType<GenericXfsAdapter>(f.Get(VendorType.Unknown));
    }

    [Theory]
    [InlineData("Wincor Nixdorf CDM Service Provider", VendorType.DieboldNixdorf)]
    [InlineData("Diebold Nixdorf Vynamic XFS", VendorType.DieboldNixdorf)]
    [InlineData("NCR APTRA XFS CDM", VendorType.NCR)]
    [InlineData("ncr aptra", VendorType.NCR)]
    [InlineData("Nautilus Hyosung MoniPlus", VendorType.Hyosung)]
    [InlineData("HYOSUNG SP v1", VendorType.Hyosung)]
    [InlineData("GRG Banking CRS", VendorType.GRG)]
    [InlineData("OKI Electric ATM", VendorType.OKI)]
    [InlineData("Some Unknown Vendor SP", VendorType.GenericXfs)]
    [InlineData("", VendorType.GenericXfs)]
    [InlineData("Tokio Marine Terminal", VendorType.GenericXfs)] // "oki" inside a word must not match
    [InlineData("Concrete CDM", VendorType.GenericXfs)] // "ncr" inside a word must not match
    [InlineData("NCR and OKI shared stack", VendorType.GenericXfs)] // ambiguous: refuse to guess
    public void Vendor_is_detected_from_whole_word_tokens_and_ambiguity_falls_back_to_generic(string description, VendorType expected) =>
        Assert.Equal(expected, Factory().Detect(Info(description), null).Vendor);

    [Fact]
    public void Detection_considers_both_the_service_and_the_spi_descriptions_and_tolerates_nulls()
    {
        var f = Factory();
        Assert.Equal(VendorType.GRG, f.Detect(Info("generic"), Info("GRG SPI")).Vendor);
        Assert.Equal(VendorType.GenericXfs, f.Detect(null, null).Vendor);
    }

    [Fact]
    public void Detection_tokens_are_configuration()
    {
        var f = Factory(o => o.Profiles[VendorType.OKI].DetectionTokens.Add("Contoso"));
        Assert.Equal(VendorType.OKI, f.Detect(Info("Contoso ATM stack"), null).Vendor);
    }

    [Fact]
    public void Factory_requires_the_generic_fallback()
    {
        var options = Options.Create(new VendorAdapterOptions());
        Assert.Throws<InvalidOperationException>(() => new VendorAdapterFactory([new NCRAdapter(options)]));
    }

    [Fact]
    public void An_adapter_without_a_profile_fails_fast()
    {
        var options = new VendorAdapterOptions();
        options.Profiles.Remove(VendorType.GRG);
        Assert.Throws<InvalidOperationException>(() => new GRGAdapter(Options.Create(options)));
    }

    public static TheoryData<VendorType, DeviceClass, Type> AllCombinations()
    {
        var data = new TheoryData<VendorType, DeviceClass, Type>();
        var map = new (DeviceClass Class, Type Type)[]
        {
            (DeviceClass.CardReader, typeof(ICardReader)),
            (DeviceClass.CashDispenser, typeof(ICashDispenser)),
            (DeviceClass.CashRecycler, typeof(ICashRecycler)),
            (DeviceClass.CashAcceptor, typeof(ICashAcceptor)),
            (DeviceClass.ReceiptPrinter, typeof(IPrinter)),
            (DeviceClass.PinPad, typeof(IPINPad)),
            (DeviceClass.Siu, typeof(ISIUDevice)),
        };
        foreach (var v in new[] { VendorType.DieboldNixdorf, VendorType.NCR, VendorType.Hyosung, VendorType.GRG, VendorType.OKI, VendorType.GenericXfs })
        {
            foreach (var (c, t) in map)
            {
                data.Add(v, c, t);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllCombinations))]
    public async Task Every_adapter_builds_every_device_class_and_stamps_its_vendor(VendorType vendor, DeviceClass deviceClass, Type expectedInterface)
    {
        await using var f = new DeviceTestsFixture();
        var session = f.Session(XfsDeviceFactory.PrimaryClass(deviceClass));
        var descriptor = new DeviceDescriptor { DeviceId = "X", DeviceClass = deviceClass, LogicalName = session.LogicalName };

        await using var device = Factory().Get(vendor).CreateDevice(descriptor, session, null, f.Bus, ownsSessions: false);

        Assert.True(expectedInterface.IsInstanceOfType(device));
        Assert.Equal(vendor, device.Vendor);
        Assert.Equal(deviceClass, device.DeviceClass);
    }

    [Fact]
    public async Task Unmonitored_classes_are_refused()
    {
        await using var f = new DeviceTestsFixture();
        var session = f.Session(XfsServiceClass.Chk);
        var descriptor = new DeviceDescriptor { DeviceId = "X", DeviceClass = DeviceClass.Other, LogicalName = "CHK" };
        Assert.Throws<NotSupportedException>(() => Factory().Get(VendorType.NCR).CreateDevice(descriptor, session, null, f.Bus, false));
    }

    [Fact]
    public async Task Vendor_extension_rules_from_the_profile_reach_the_translated_status()
    {
        await using var f = new DeviceTestsFixture();
        var session = f.Session(XfsServiceClass.Idc);
        session.Responses[201] = () => f.Wire.Alloc(Payloads.Idc(0, extra: f.Wire.MultiString("ShutterFault=1", "Serial=S9")).ToArray());
        var factory = Factory(o => o.Profiles[VendorType.Hyosung].ExtraSignalRules.Add(new ExtraSignalRule("ShutterFault", ["1"], DeviceSignal.VendorError)));
        var descriptor = new DeviceDescriptor { DeviceId = "X", DeviceClass = DeviceClass.CardReader, LogicalName = "IDC" };

        var hyosung = (ICardReader)factory.Get(VendorType.Hyosung).CreateDevice(descriptor, session, null, f.Bus, false);
        var ncr = (ICardReader)factory.Get(VendorType.NCR).CreateDevice(descriptor, session, null, f.Bus, false);

        var h = await hyosung.ReadStatusAsync();
        var n = await ncr.ReadStatusAsync();
        Assert.Contains(DeviceSignal.VendorError, h.Signals);
        Assert.DoesNotContain(DeviceSignal.VendorError, n.Signals); // another vendor's rules do not leak
        Assert.Equal("S9", h.VendorExtras["Serial"]);
        Assert.Equal(VendorType.Hyosung, h.Vendor);
        Assert.Equal(VendorType.NCR, n.Vendor);
    }

    [Fact]
    public async Task Configured_call_timeout_reaches_the_session()
    {
        await using var f = new DeviceTestsFixture();
        var session = f.Session(XfsServiceClass.Pin);
        session.Responses[401] = () => f.Wire.Alloc(Payloads.Pin(0).ToArray());
        var factory = Factory(o => o.CallTimeout = TimeSpan.FromSeconds(7));
        var descriptor = new DeviceDescriptor { DeviceId = "X", DeviceClass = DeviceClass.PinPad, LogicalName = "PIN" };
        var pad = (IPINPad)factory.Get(VendorType.GRG).CreateDevice(descriptor, session, null, f.Bus, false);
        await pad.ReadStatusAsync();
        Assert.Equal(TimeSpan.FromSeconds(7), session.LastTimeout);
    }
}

public class DeviceFactoryTests
{
    private static (DeviceTestsFixture F, FakeManager M, IDeviceFactory Factory) Build()
    {
        var f = new DeviceTestsFixture();
        var manager = new FakeManager(f.Wire, f.Bus);
        var services = new ServiceCollection()
            .AddSingleton<IXfsManager>(manager)
            .AddAtm360DeviceAdapters();
        return (f, manager, services.BuildServiceProvider().GetRequiredService<IDeviceFactory>());
    }

    [Fact]
    public async Task Factory_starts_the_manager_opens_registers_and_detects_the_vendor_from_the_provider()
    {
        var (f, manager, factory) = Build();
        await using var _ = f;
        manager.Descriptions["CDM30"] = "NCR APTRA CDM Service Provider";

        await using var device = await factory.CreateAsync(new DeviceDescriptor { DeviceId = "A", DeviceClass = DeviceClass.CashDispenser, LogicalName = "CDM30" });

        Assert.True(manager.IsStarted);
        Assert.Equal(VendorType.NCR, device.Vendor);
        Assert.IsAssignableFrom<ICashDispenser>(device);
        var session = Assert.Single(manager.Opened);
        Assert.Equal(XfsServiceClass.Cdm, session.ServiceClass);
        Assert.Equal(XfsEventClass.System | XfsEventClass.Service | XfsEventClass.User, session.Registered);
    }

    [Fact]
    public async Task An_explicit_vendor_overrides_detection()
    {
        var (f, manager, factory) = Build();
        await using var _ = f;
        manager.Descriptions["IDC"] = "NCR APTRA";
        await using var device = await factory.CreateAsync(new DeviceDescriptor { DeviceId = "A", DeviceClass = DeviceClass.CardReader, LogicalName = "IDC", Vendor = VendorType.OKI });
        Assert.Equal(VendorType.OKI, device.Vendor);
    }

    [Fact]
    public async Task Unknown_providers_get_the_generic_adapter()
    {
        var (f, _, factory) = Build();
        await using var _ = f;
        await using var device = await factory.CreateAsync(new DeviceDescriptor { DeviceId = "A", DeviceClass = DeviceClass.Siu, LogicalName = "SIU" });
        Assert.Equal(VendorType.GenericXfs, device.Vendor);
    }

    [Fact]
    public async Task Recycler_opens_the_cash_in_service_too_and_disposing_closes_both()
    {
        var (f, manager, factory) = Build();
        await using var _ = f;
        var device = await factory.CreateAsync(new DeviceDescriptor { DeviceId = "R", DeviceClass = DeviceClass.CashRecycler, LogicalName = "CDM30", CashInLogicalName = "CIM30" });

        Assert.Equal([XfsServiceClass.Cdm, XfsServiceClass.Cim], manager.Opened.Select(s => s.ServiceClass));
        await device.DisposeAsync();
        Assert.All(manager.Opened, s => Assert.Equal(1, s.CloseCount));
    }

    [Fact]
    public async Task A_failure_opening_the_second_service_closes_the_first_and_rethrows()
    {
        var (f, manager, factory) = Build();
        await using var _ = f;
        manager.FailOpen.Add("CIM30");

        await Assert.ThrowsAsync<XfsConfigurationException>(() => factory.CreateAsync(
            new DeviceDescriptor { DeviceId = "R", DeviceClass = DeviceClass.CashRecycler, LogicalName = "CDM30", CashInLogicalName = "CIM30" }));

        var opened = Assert.Single(manager.Opened);
        Assert.Equal(1, opened.CloseCount);
    }

    [Fact]
    public async Task Unmonitored_device_classes_are_rejected_before_anything_is_opened()
    {
        var (f, manager, factory) = Build();
        await using var _ = f;
        await Assert.ThrowsAsync<NotSupportedException>(() => factory.CreateAsync(
            new DeviceDescriptor { DeviceId = "X", DeviceClass = DeviceClass.Other, LogicalName = "CHK" }));
        Assert.Empty(manager.Opened);
    }

    [Fact]
    public void Primary_service_class_per_device_class()
    {
        Assert.Equal(XfsServiceClass.Idc, XfsDeviceFactory.PrimaryClass(DeviceClass.CardReader));
        Assert.Equal(XfsServiceClass.Cdm, XfsDeviceFactory.PrimaryClass(DeviceClass.CashRecycler));
        Assert.Equal(XfsServiceClass.Cdm, XfsDeviceFactory.PrimaryClass(DeviceClass.CashDispenser));
        Assert.Equal(XfsServiceClass.Cim, XfsDeviceFactory.PrimaryClass(DeviceClass.CashAcceptor));
        Assert.Equal(XfsServiceClass.Ptr, XfsDeviceFactory.PrimaryClass(DeviceClass.ReceiptPrinter));
        Assert.Equal(XfsServiceClass.Pin, XfsDeviceFactory.PrimaryClass(DeviceClass.PinPad));
        Assert.Equal(XfsServiceClass.Siu, XfsDeviceFactory.PrimaryClass(DeviceClass.Siu));
    }

    [Fact]
    public void Registration_is_idempotent_and_options_are_applied_once()
    {
        var services = new ServiceCollection().AddAtm360DeviceAdapters().AddAtm360DeviceAdapters(o => o.CallTimeout = TimeSpan.FromSeconds(2));
        using var provider = services.BuildServiceProvider();
        Assert.Equal(6, provider.GetServices<IVendorAdapter>().Count());
        Assert.Equal(TimeSpan.FromSeconds(2), provider.GetRequiredService<IOptions<VendorAdapterOptions>>().Value.CallTimeout);
    }

    private sealed class FixedDiscovery(Atm360.Xfs.Platform.Profiles.IXfsVendorProfile profile) : Atm360.Xfs.Platform.Discovery.IXfsEnvironmentDiscovery
    {
        public Atm360.Xfs.Platform.Discovery.XfsEnvironment Discover(bool refresh = false) =>
            new(DateTimeOffset.UnixEpoch, null, null, null, [], profile, "test", []);
    }

    [Fact]
    public async Task On_a_DN_profile_WFSOpen_uses_the_swapped_words_first_and_the_DN_adapter_is_chosen()
    {
        await using var f = new DeviceTestsFixture();
        var manager = new FakeManager(f.Wire, f.Bus) { RejectUnswappedWords = true };
        var factory = new XfsDeviceFactory(manager, AdapterFactoryTests.Factory(), new FixedDiscovery(Atm360.Xfs.Platform.Profiles.XfsVendorProfiles.ById("DN")!), new Atm360.Xfs.Platform.Negotiation.XfsVersionNegotiator());
        var descriptor = new DeviceDescriptor { DeviceId = "CR", DeviceClass = DeviceClass.CardReader, LogicalName = "IDC30" };

        await using var device = await factory.CreateAsync(descriptor);

        Assert.Single(manager.Attempts);
        Assert.True(manager.Attempts[0].WordsSwapped);
        Assert.Equal(VendorType.DieboldNixdorf, device.Vendor);
    }

    [Fact]
    public async Task On_a_generic_profile_a_version_error_falls_back_to_the_swapped_words()
    {
        await using var f = new DeviceTestsFixture();
        var manager = new FakeManager(f.Wire, f.Bus) { RejectUnswappedWords = true };
        var factory = new XfsDeviceFactory(manager, AdapterFactoryTests.Factory(), new FixedDiscovery(Atm360.Xfs.Platform.Profiles.XfsVendorProfiles.Generic), new Atm360.Xfs.Platform.Negotiation.XfsVersionNegotiator());
        var descriptor = new DeviceDescriptor { DeviceId = "CR", DeviceClass = DeviceClass.CardReader, LogicalName = "IDC30" };

        await using var device = await factory.CreateAsync(descriptor);

        Assert.Equal([false, true], manager.Attempts.Select(a => a.WordsSwapped));
        Assert.NotNull(device);
    }

    [Fact]
    public async Task Without_the_platform_the_factory_opens_once_with_the_default_range()
    {
        await using var f = new DeviceTestsFixture();
        var manager = new FakeManager(f.Wire, f.Bus);
        var factory = new XfsDeviceFactory(manager, AdapterFactoryTests.Factory());
        var descriptor = new DeviceDescriptor { DeviceId = "CR", DeviceClass = DeviceClass.CardReader, LogicalName = "IDC30" };

        await using var device = await factory.CreateAsync(descriptor);

        Assert.Single(manager.Attempts);
        Assert.False(manager.Attempts[0].WordsSwapped);
    }
}
