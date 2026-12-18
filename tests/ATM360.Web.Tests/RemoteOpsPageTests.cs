using Atm360.Web.Services.Auth;
using Atm360.Api.Contracts;
using Atm360.Web.Components.Pages;
using Atm360.Web.Services.Api;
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

public class EjStatusPageTests : PortalTestBase
{
    [Fact]
    public void Collected_sources_show_counts_and_gaps_and_state_that_content_is_not_shown()
    {
        Api.EjSources = [new("DN200V-LAB01", "EJ1", "a.jrn", 12, 14, 2_097_152, 2, FakeApi.T0)];
        var page = RenderPage<EjStatus>();
        page.WaitForAssertion(() => Assert.Contains("DN200V-LAB01", page.Markup));
        Assert.Contains("2.0 MB", page.Markup);
        Assert.Contains("dropped", page.Markup);
        Assert.Contains("never shown on this page", page.Markup);
    }

    [Fact]
    public void A_server_without_ej_says_so_instead_of_showing_an_empty_list()
    {
        Api.EjFailure = ApiFailure.NotFound;
        var page = RenderPage<EjStatus>();
        page.WaitForAssertion(() => Assert.Contains("not enabled", page.Markup));
        Assert.DoesNotContain("No journal has been collected yet", page.Markup);
    }

    private readonly Bunit.TestDoubles.BunitAuthorizationContext _auth;

    public EjStatusPageTests()
    {
        _auth = AddAuthorization();
        _auth.SetAuthorized("erin");
    }

    private static EjSourceDto Row() => new("DN200V-LAB01", "EJ1", "a.jrn", 12, 14, 2_097_152, 0, FakeApi.T0);

    private IRenderedComponent<EjStatus> RenderAs(params string[] policies)
    {
        Api.EjSources = [Row()];
        _auth.SetPolicies(policies);
        return RenderPage<EjStatus>();
    }

    [Fact]
    public void Without_the_ej_reader_grant_there_is_no_download_button()
    {
        var page = RenderAs(PortalPolicies.Supervisor);
        page.WaitForAssertion(() => Assert.Contains("DN200V-LAB01", page.Markup));
        Assert.DoesNotContain(page.FindAll("button"), b => b.TextContent.Trim() == "Download");
    }

    [Fact]
    public void A_reader_must_give_a_reason_before_anything_is_requested()
    {
        var page = RenderAs(PortalPolicies.Supervisor, PortalPolicies.EjRead);
        page.WaitForAssertion(() => Assert.Contains("DN200V-LAB01", page.Markup));
        page.FindAll("button").First(b => b.TextContent.Trim() == "Download").Click();
        page.WaitForAssertion(() => Assert.Contains("Download journal", page.Markup));
        page.FindAll("button").Last(b => b.TextContent.Trim() == "Download").Click();
        Assert.Contains("Give a reason", page.Markup);
        Assert.Null(Api.LastEjDownload);
    }

    [Fact]
    public void A_reader_with_a_reason_requests_the_range_and_is_told_it_was_recorded()
    {
        var page = RenderAs(PortalPolicies.Supervisor, PortalPolicies.EjRead);
        page.WaitForAssertion(() => Assert.Contains("DN200V-LAB01", page.Markup));
        page.FindAll("button").First(b => b.TextContent.Trim() == "Download").Click();
        page.WaitForAssertion(() => Assert.Contains("Download journal", page.Markup));
        page.FindAll("input[type=text]").Last().Change("Case 4471 disputed withdrawal");
        page.FindAll("button").Last(b => b.TextContent.Trim() == "Download").Click();
        page.WaitForAssertion(() => Assert.Contains("access has been recorded", page.Markup));
        Assert.Equal(("DN200V-LAB01", "EJ1", "a.jrn", 1L, 14L, "Case 4471 disputed withdrawal"), (Api.LastEjDownload!.TerminalId, Api.LastEjDownload.RootId, Api.LastEjDownload.SourceFileName, Api.LastEjDownload.FromSequence, Api.LastEjDownload.ToSequence, Api.LastEjDownload.Reason));
    }

    [Fact]
    public void A_refused_download_shows_the_servers_reason_and_no_success()
    {
        Api.EjDownloadFailure = ApiFailure.BadRequest;
        var page = RenderAs(PortalPolicies.Supervisor, PortalPolicies.EjRead);
        page.WaitForAssertion(() => Assert.Contains("DN200V-LAB01", page.Markup));
        page.FindAll("button").First(b => b.TextContent.Trim() == "Download").Click();
        page.WaitForAssertion(() => Assert.Contains("Download journal", page.Markup));
        page.FindAll("input[type=text]").Last().Change("Case 4471 disputed withdrawal");
        page.FindAll("button").Last(b => b.TextContent.Trim() == "Download").Click();
        page.WaitForAssertion(() => Assert.Contains("over the 20 MB limit", page.Markup));
        Assert.DoesNotContain("access has been recorded", page.Markup);
    }
}

public class FileTransfersPageTests : PortalTestBase
{
    [Fact]
    public void Transfers_show_direction_progress_state_and_never_a_server_path()
    {
        Api.Transfers = [new(Guid.NewGuid(), Guid.NewGuid(), "DN200V-LAB01", "AtmToServer", "Logs", "app/a.log", 2048, 1024, new string('a', 64), "Running", 2, FakeApi.T0, FakeApi.T0, null, null)];
        var page = RenderPage<FileTransfers>();
        page.WaitForAssertion(() => Assert.Contains("Logs / app/a.log", page.Markup));
        Assert.Contains("ATM to server", page.Markup);
        Assert.Contains("50%", page.Markup);
        Assert.Contains("never shown", page.Markup);
    }

    [Fact]
    public void A_failed_load_is_reported_and_not_shown_as_no_transfers()
    {
        Api.TransferFailure = ApiFailure.NotFound;
        var page = RenderPage<FileTransfers>();
        page.WaitForAssertion(() => Assert.Contains("not enabled", page.Markup));
        Assert.DoesNotContain("No file transfers yet", page.Markup);
    }

    [Fact]
    public void Only_a_completed_atm_to_server_transfer_offers_a_download()
    {
        var done = new TransferDto(Guid.NewGuid(), Guid.NewGuid(), "DN200V-LAB01", "AtmToServer", "Logs", "a.log", 10, 10, new string('a', 64), "Completed", 1, FakeApi.T0, FakeApi.T0, FakeApi.T0, null);
        Api.Transfers = [done, done with { TransferId = Guid.NewGuid(), State = "Running" }, done with { TransferId = Guid.NewGuid(), Direction = "ServerToAtm" }];
        var page = RenderPage<FileTransfers>();
        page.WaitForAssertion(() => Assert.Contains("Logs / a.log", page.Markup));
        Assert.Single(page.FindAll("button"), b => b.TextContent.Trim() == "Download");
    }

    [Fact]
    public void The_push_library_shows_the_hash_an_approver_confirms()
    {
        Api.Library = [new("patch.dat", 2048, new string('c', 64), FakeApi.T0)];
        var page = RenderPage<FileTransfers>();
        page.WaitForAssertion(() => Assert.Contains("patch.dat", page.Markup));
        Assert.Contains(new string('c', 64), page.Markup);
        Assert.Contains("sends nothing to any ATM", page.Markup);
    }

    [Fact]
    public void An_uploaded_file_is_sent_to_the_library_and_its_hash_reported()
    {
        var page = RenderPage<FileTransfers>();
        page.WaitForAssertion(() => Assert.Contains("Push library", page.Markup));
        page.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(Bunit.InputFileContent.CreateFromText("hello", "new.dat"));
        page.WaitForAssertion(() => Assert.Contains("Added new.dat", page.Markup));
        Assert.Equal(("new.dat", 5L), Api.LastUpload);
    }

    [Fact]
    public void A_refused_upload_shows_the_reason_and_no_success()
    {
        Api.UploadFailure = ApiFailure.Conflict;
        var page = RenderPage<FileTransfers>();
        page.WaitForAssertion(() => Assert.Contains("Push library", page.Markup));
        page.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(Bunit.InputFileContent.CreateFromText("hello", "dup.dat"));
        page.WaitForAssertion(() => Assert.Contains("already exists", page.Markup));
        Assert.DoesNotContain("Added dup.dat", page.Markup);
    }
}
