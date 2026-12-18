using System.Net;
using System.Text;
using Atm360.Ej;
using Atm360.RemoteOperations.Agent;
using Xunit;

namespace Atm360.Ej.Tests;

public class EjAgentOptionsTests
{
    private static EjAgentOptions Good() => new() { Enabled = true, Roots = [new() { RootId = "EJ1", Path = OperatingSystem.IsWindows() ? @"C:\ej" : "/ej", Pattern = "*.jrn" }] };

    private static AgentOperationsOptions Agent(string state = "x") => new() { StateDirectory = state };

    [Fact]
    public void Disabled_is_always_valid() => Assert.Empty(new EjAgentOptions().Validate(new AgentOperationsOptions()));

    [Fact]
    public void A_complete_policy_is_valid() => Assert.Empty(Good().Validate(Agent()));

    [Fact]
    public void A_state_directory_is_required_because_the_spool_must_be_durable() => Assert.NotEmpty(Good().Validate(Agent("")));

    [Fact]
    public void Roots_must_exist_and_be_absolute_local_unique_and_patterns_must_not_be_paths()
    {
        var o = Good();
        o.Roots.Clear();
        Assert.NotEmpty(o.Validate(Agent()));
        foreach (var bad in new[] { "ej", @"\\server\share", "..\\ej" })
        {
            var x = Good();
            x.Roots[0].Path = bad;
            Assert.NotEmpty(x.Validate(Agent()));
        }

        var p = Good();
        p.Roots[0].Pattern = @"..\*.jrn";
        Assert.NotEmpty(p.Validate(Agent()));
        var d = Good();
        d.Roots.Add(new() { RootId = "ej1", Path = d.Roots[0].Path, Pattern = "*.x" });
        Assert.NotEmpty(d.Validate(Agent()));
        var id = Good();
        id.Roots[0].RootId = "a/b";
        Assert.NotEmpty(id.Validate(Agent()));
    }

    [Fact]
    public void The_marker_boundary_needs_a_marker_and_pan_masking_is_on_by_default()
    {
        var o = Good();
        o.Boundary = RecordBoundary.Marker;
        Assert.NotEmpty(o.Validate(Agent()));
        Assert.True(new EjAgentOptions().MaskPan);
    }
}

public class HttpEjChannelTests
{
    private sealed class H(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        public string? Path { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Path = r.RequestUri!.AbsolutePath;
            Body = r.Content is null ? null : await r.Content.ReadAsStringAsync(ct);
            return f(r);
        }
    }

    private static EjBatch B()
    {
        var d = Encoding.UTF8.GetBytes("line\n");
        return new EjBatch(new EjSource("EJ1", "a.jrn"), 1, 1, 0, 5, d, Hashing.Sha256(d), true, false);
    }

    private static HttpEjChannel Chan(H h) => new(() => new HttpClient(h) { BaseAddress = new Uri("https://server/") });

    [Fact]
    public async Task A_batch_is_posted_to_the_ingest_path_without_a_terminal_id_and_the_ack_is_read()
    {
        var h = new H(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"outcome":0,"confirmedSequence":1,"slowDown":"00:00:00","gapBefore":false}""", Encoding.UTF8, "application/json") });
        var ack = await Chan(h).SendAsync(B(), default);
        Assert.Equal("/api/v1/ingest/ej/batches", h.Path);
        Assert.Equal(EjAckOutcome.Accepted, ack.Outcome);
        Assert.DoesNotContain("terminal", h.Body!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_422_means_the_server_saw_damage_and_other_failures_throw_so_the_batch_stays_spooled()
    {
        Assert.Equal(EjAckOutcome.Corrupt, (await Chan(new H(_ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity))).SendAsync(B(), default)).Outcome);
        await Assert.ThrowsAsync<HttpRequestException>(() => Chan(new H(_ => new HttpResponseMessage(HttpStatusCode.Forbidden))).SendAsync(B(), default));
        await Assert.ThrowsAsync<HttpRequestException>(() => new HttpEjChannel(() => null).SendAsync(B(), default));
    }
}
