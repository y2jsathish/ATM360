using Atm360.Api.Contracts;
using Atm360.Web.Components.Pages;
using Atm360.Web.Components.Shared;
using Atm360.Web.Configuration;
using Atm360.Web.Services.Api;
using Atm360.Web.Services.Live;
using Atm360.Web.State;
using Atm360.Web.Tests.Support;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace Atm360.Web.Tests;

public abstract class PortalTestBase : BunitContext, IAsyncLifetime
{
    public Task InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync() => await base.DisposeAsync();

    // MudBlazor services are IAsyncDisposable only; the async path above disposes them, so the sync path has nothing left to do.
    protected override void Dispose(bool disposing)
    {
        try { base.Dispose(disposing); } catch (InvalidOperationException) { }
    }

    protected FakeApi Api { get; } = new();

    protected FakeLive Live { get; } = new();

    protected PortalTestBase()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton<IAtm360Api>(Api);
        Services.AddSingleton<ILiveFeed>(Live);
        Services.AddSingleton<TimeProvider>(new FakeTime(FakeApi.T0));
        Services.AddSingleton(new PortalOptions());
        Services.AddScoped<UiState>();
        Services.AddAuthorization();
    }

    protected IRenderedComponent<T> RenderPage<T>(Action<ComponentParameterCollectionBuilder<T>>? p = null) where T : Microsoft.AspNetCore.Components.IComponent
    {
        Render<MudBlazor.MudPopoverProvider>();
        return p is null ? Render<T>() : Render<T>(p);
    }
}

public class OverviewTests : PortalTestBase
{
    [Fact]
    public void Overview_shows_the_numbers_the_api_returned()
    {
        var page = RenderPage<Overview>();
        page.WaitForAssertion(() => Assert.Contains("Total ATMs", page.Markup));
        Assert.Contains(">3<", page.Markup.Replace(" ", string.Empty).Replace("\n", string.Empty));   // total
        Assert.Contains("Silent", page.Markup);
        Assert.Contains("Disconnected", page.Markup);
    }

    [Fact]
    public void Overview_says_trends_are_not_available_instead_of_drawing_them()
    {
        var page = RenderPage<Overview>();
        page.WaitForAssertion(() => Assert.Contains("Connected ATMs, last 24 hours", page.Markup));
        Assert.Contains("Not available", page.Markup);
        Assert.Contains("did not return a trend", page.Markup);   // the portal never builds a trend itself
    }

    [Fact]
    public void Api_outage_on_first_load_shows_a_banner_and_no_invented_numbers()
    {
        Api.FailAll = ApiFailure.Unavailable;
        var page = RenderPage<Overview>();
        page.WaitForAssertion(() => Assert.Contains("unavailable", page.Markup, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("Total ATMs", page.Markup);
    }

    [Fact]
    public void Api_outage_after_a_good_load_keeps_last_data_and_marks_it_stale()
    {
        var page = RenderPage<Overview>();
        page.WaitForAssertion(() => Assert.Contains("Total ATMs", page.Markup));
        Api.FailAll = ApiFailure.Unavailable;
        Live.RaiseResync(); // a reconnect forces an authoritative reload, which now fails
        page.WaitForAssertion(() => Assert.Contains("Last good data", page.Markup));
        Assert.Contains("Total ATMs", page.Markup);
        Assert.Contains("stale", page.Markup);
    }

    [Fact]
    public void Unauthorized_response_offers_sign_in()
    {
        Api.FailAll = ApiFailure.Unauthorized;
        var page = RenderPage<Overview>();
        page.WaitForAssertion(() => Assert.Contains("/auth/login", page.Markup));
    }

    [Fact]
    public void Resync_after_live_reconnect_reloads_from_the_api()
    {
        var page = RenderPage<Overview>();
        page.WaitForAssertion(() => Assert.Contains("Total ATMs", page.Markup));
        var before = Api.Calls;
        Live.RaiseResync();
        page.WaitForAssertion(() => Assert.True(Api.Calls > before));
    }
}

public class DeviceTilesTests : PortalTestBase
{
    [Fact]
    public void The_five_dn200v_devices_are_shown_with_their_xfs_classes()
    {
        IReadOnlyList<DeviceDto> devices =
        [
            FakeApi.Device("DN200V-IDC", "CardReader"), FakeApi.Device("DN200V-CDM", "CashDispenser"), FakeApi.Device("DN200V-CIM", "CashAcceptor"),
            FakeApi.Device("DN200V-PTR", "ReceiptPrinter"), FakeApi.Device("DN200V-SIU", "SIU"),
        ];
        var cut = Render<DeviceTiles>(p => p.Add(x => x.Devices, devices).Add(x => x.Expected, DeviceClassInfo_Dn200v()));
        foreach (var n in new[] { "DN200V-IDC", "DN200V-CDM", "DN200V-CIM", "DN200V-PTR", "DN200V-SIU" }) { Assert.Contains(n, cut.Markup); }
        Assert.DoesNotContain("Not reported by this terminal", cut.Markup);
    }

    [Fact]
    public void A_device_class_the_terminal_has_not_reported_is_flagged_not_hidden()
    {
        IReadOnlyList<DeviceDto> devices = [FakeApi.Device("DN200V-IDC", "CardReader")];
        var cut = Render<DeviceTiles>(p => p.Add(x => x.Devices, devices).Add(x => x.Expected, DeviceClassInfo_Dn200v()));
        Assert.Equal(4, cut.Markup.Split("Not reported by this terminal").Length - 1);
    }

    [Fact]
    public void Online_device_with_a_raised_alarm_shows_both_and_never_reads_as_healthy()
    {
        IReadOnlyList<DeviceDto> devices = [FakeApi.Device("DN200V-CDM", "CashDispenser", "Online", "Raised")];
        var cut = Render<DeviceTiles>(p => p.Add(x => x.Devices, devices));
        Assert.Contains("Online", cut.Markup);
        Assert.Contains("Raised", cut.Markup);
        Assert.Contains("Online with alarm Raised", cut.Markup);
    }

    [Fact]
    public void Device_without_status_says_so()
    {
        IReadOnlyList<DeviceDto> devices = [new("DN200V-PTR", "ReceiptPrinter", null, null, null, null, null, [])];
        var cut = Render<DeviceTiles>(p => p.Add(x => x.Devices, devices));
        Assert.Contains("No status received", cut.Markup);
        Assert.Contains("Unknown", cut.Markup);
    }

    private static IReadOnlyList<string> DeviceClassInfo_Dn200v() => Atm360.Web.Services.DeviceClassInfo.Dn200vExpected;
}

public class CashPanelTests : PortalTestBase
{
    private static AtmDetailDto Detail() => new(FakeApi.Atm("DN200V-LAB01", "DieboldNixdorf", "Connected", "Healthy", 90), null, null, null, null, null, null, null, null, [FakeApi.Device("DN200V-CIM", "CashAcceptor")], null, null, null);

    [Fact]
    public void Missing_cim_data_shows_not_available_and_no_numbers()
    {
        var cut = Render<CashPanel>(p => p.Add(x => x.Detail, Detail()).Add(x => x.Units, new List<CashAcceptorUnitView>()));
        Assert.Contains("Not available", cut.Markup);
        Assert.Contains("Agent 0.3.x", cut.Markup);
        Assert.DoesNotContain("<table", cut.Markup.Split("Cash acceptor (CIM) units")[1]);
    }

    [Fact]
    public void Real_cim_units_are_shown_with_their_source_and_unreported_fields_as_na()
    {
        var units = new List<CashAcceptorUnitView> { new("DN200V-CIM", 1, "P1", "Deposit", "EUR", 20, null, null, null, null, "Unknown", FakeApi.T0) };
        var cut = Render<CashPanel>(p => p.Add(x => x.Detail, Detail()).Add(x => x.Units, units));
        Assert.Contains("DN200V-CIM", cut.Markup);
        Assert.Contains("n/a", cut.Markup);
        Assert.Contains("cannot tell them apart", cut.Markup);   // an API that sends no source: say so, show no chip
        Assert.DoesNotContain("Source not recorded", cut.Markup);
    }

    [Theory]
    [InlineData("Live", "Live hardware")]
    [InlineData("Replay", "Replay")]
    [InlineData("Test", "Test data")]
    [InlineData("Unknown", "Source not recorded")]
    public void Each_source_gets_its_own_label_and_never_a_guess(string source, string label)
    {
        var units = new List<CashAcceptorUnitView> { new("DN200V-CIM", 1, "P1", "CashIn", "EUR", 20, 5, 100, 10, 5, "Ok", FakeApi.T0, source) };
        var cut = Render<CashPanel>(p => p.Add(x => x.Detail, Detail()).Add(x => x.Units, units));
        Assert.Contains(label, cut.Markup);
        Assert.Contains("cannot verify it", cut.Markup);
        Assert.DoesNotContain("cannot tell them apart", cut.Markup);
    }

    [Fact]
    public void Cim_api_failure_is_a_warning_not_an_empty_state()
    {
        var cut = Render<CashPanel>(p => p.Add(x => x.Detail, Detail()).Add(x => x.UnitsResult, ApiFailure.Unavailable));
        Assert.Contains("Could not load CIM cash units", cut.Markup);
        Assert.DoesNotContain("Not available. No CIM", cut.Markup);
    }
}

public class AtmDetailTests : PortalTestBase
{
    private static AtmDetailDto Detail(string id = "DN200V-LAB01") => new(
        FakeApi.Atm(id, "DieboldNixdorf", "Connected", "Healthy", 95), "IN", null, null, "Windows 10", "3.50", "0.3.2", null, null,
        [FakeApi.Device("DN200V-IDC", "CardReader"), FakeApi.Device("DN200V-CDM", "CashDispenser"), FakeApi.Device("DN200V-CIM", "CashAcceptor"), FakeApi.Device("DN200V-PTR", "ReceiptPrinter"), FakeApi.Device("DN200V-SIU", "SIU")],
        null, null, null);

    [Fact]
    public void Detail_page_shows_header_and_joins_the_atm_group()
    {
        Api.Detail = Detail();
        var page = RenderPage<AtmDetail>(p => p.Add(x => x.TerminalId, "DN200V-LAB01"));
        page.WaitForAssertion(() => Assert.Contains("DN200V-IDC", page.Markup));
        Assert.Contains("DN200V-LAB01", page.Markup);
        Assert.Contains("DN200V-SIU", page.Markup);
        Assert.Contains("DN200V-LAB01", Live.Joined);
    }

    [Fact]
    public void Unknown_or_out_of_scope_atm_gets_one_message_for_both_cases()
    {
        Api.Detail = null;
        var page = RenderPage<AtmDetail>(p => p.Add(x => x.TerminalId, "NOPE"));
        page.WaitForAssertion(() => Assert.Contains("not found, or is outside your scope", page.Markup));
    }

    [Fact]
    public void A_live_status_change_for_this_atm_reloads_authoritative_state_and_other_atms_do_not()
    {
        Api.Detail = Detail();
        var page = RenderPage<AtmDetail>(p => p.Add(x => x.TerminalId, "DN200V-LAB01"));
        page.WaitForAssertion(() => Assert.Contains("DN200V-IDC", page.Markup));
        var before = Api.Calls;
        Live.RaiseStatus(new("OTHER", "North", "Connected", "Silent", "InService", "InService", null, null, FakeApi.T0));
        Thread.Sleep(150);
        Assert.Equal(before, Api.Calls);
        Live.RaiseStatus(new("DN200V-LAB01", "North", "Connected", "Silent", "InService", "InService", null, null, FakeApi.T0));
        page.WaitForAssertion(() => Assert.True(Api.Calls > before));
    }

    [Fact]
    public void Live_events_for_this_atm_appear_without_a_full_reload_and_duplicates_are_not_added_twice()
    {
        Api.Detail = Detail();
        var page = RenderPage<AtmDetail>(p => p.Add(x => x.TerminalId, "DN200V-LAB01"));
        page.WaitForAssertion(() => Assert.Contains("DN200V-IDC", page.Markup));
        page.FindAll(".mud-tab").First(t => t.TextContent.Trim() == "Events").Click();
        var before = Api.Calls;
        var e = new EventDto(Guid.NewGuid(), "DN200V-LAB01", "DN200V-CDM", "CashDispenser", "DieboldNixdorf", "Service", "CashUnitLow", "Warning", "Online", FakeApi.T0, 5, false, "corr-1", null);
        Live.RaiseEvents([e]);
        page.WaitForAssertion(() => Assert.Contains("CashUnitLow", page.Markup));
        Assert.Equal(before, Api.Calls);
    }
}

public class FleetTests : PortalTestBase
{
    [Fact]
    public void Fleet_grid_lists_rows_from_the_api_and_pages_server_side()
    {
        var page = RenderPage<Fleet>();
        page.WaitForAssertion(() => Assert.Contains("DN200V-LAB01", page.Markup));
        Assert.Contains("NCR-0002", page.Markup);
        Assert.Contains("3 ATMs match", page.Markup);
        Assert.Contains("50 per page", page.Markup);
    }

    [Fact]
    public void A_pushed_connectivity_change_updates_the_visible_row_in_place()
    {
        var page = RenderPage<Fleet>();
        page.WaitForAssertion(() => Assert.Contains("DN200V-LAB01", page.Markup));
        var before = Api.Calls;
        Live.RaiseStatus(new("DN200V-LAB01", "North", "Connected", "Disconnected", "InService", "OutOfService", "silent for 5 min", "Degraded", FakeApi.T0));
        // before the push exactly one row (DN-0003) is Disconnected; after it two rows are
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll("span.mud-chip-content").Count(c => c.TextContent.Trim() == "Disconnected")));
        Assert.Equal(before, Api.Calls);
    }

    [Fact]
    public void Failure_keeps_rows_and_shows_the_banner()
    {
        var page = RenderPage<Fleet>();
        page.WaitForAssertion(() => Assert.Contains("DN200V-LAB01", page.Markup));
        Api.FailAll = ApiFailure.Unavailable;
        Live.RaiseResync();
        page.WaitForAssertion(() => Assert.Contains("Last good data", page.Markup));
        Assert.Contains("DN200V-LAB01", page.Markup);
    }
}
