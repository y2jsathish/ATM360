using Atm360.Api.Contracts;
using Atm360.Web.Components.Pages;
using Atm360.Web.Tests.Support;
using Bunit;
using Xunit;

namespace Atm360.Web.Tests;

public class RemoteOpsPageTests : PortalTestBase
{
    [Fact]
    public void The_catalogue_shows_risk_class_and_approvals_and_marks_disabled_operations_off()
    {
        var page = RenderPage<RemoteOperations>();
        page.WaitForAssertion(() => Assert.Contains("Restart a managed service", page.Markup));
        Assert.Contains("High", page.Markup);
        Assert.Contains("Off", page.Markup);
        Assert.Contains("no shell", page.Markup);
    }

    [Fact]
    public void Nothing_is_sent_until_the_page_is_asked_to_submit()
    {
        var page = RenderPage<RemoteOperations>();
        page.WaitForAssertion(() => Assert.Contains("Request an operation", page.Markup));
        Assert.Null(Api.LastSubmit);
    }

    [Fact]
    public void A_server_without_remote_operations_is_reported_as_not_enabled()
    {
        Api.Catalogue = [];
        var page = RenderPage<RemoteOperations>();
        page.WaitForAssertion(() => Assert.Contains("Operation catalogue", page.Markup));
        Assert.DoesNotContain("Restart a managed service", page.Markup);
    }
}

public class RemoteOpsHistoryTests : PortalTestBase
{
    private static CommandDto Cmd(string state, string by = "alice") => new(
        Guid.NewGuid(), Guid.NewGuid(), "DN200V-LAB01", "services.restart", "Level2", state, new Dictionary<string, string> { ["service"] = "Spooler" }, "planned maintenance",
        null, by, FakeApi.T0, FakeApi.T0.AddHours(1), FakeApi.T0, 1, [], false, 0, null, null);

    [Fact]
    public void History_lists_operations_with_state_and_requester()
    {
        Api.Commands = [Cmd("Completed"), Cmd("Pending", "bob")];
        var page = RenderPage<RemoteOpsHistory>();
        page.WaitForAssertion(() => Assert.Contains("services.restart", page.Markup));
        Assert.Contains("bob", page.Markup);
        Assert.Contains("DN200V-LAB01", page.Markup);
    }

    [Fact]
    public void An_empty_history_says_so()
    {
        var page = RenderPage<RemoteOpsHistory>();
        page.WaitForAssertion(() => Assert.Contains("No operations match", page.Markup));
    }
}
