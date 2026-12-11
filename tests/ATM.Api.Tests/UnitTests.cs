using System.Security.Claims;
using Atm360.Api;
using Atm360.Api.Contracts;
using Atm360.Api.Endpoints;
using Atm360.Api.Security;
using Atm360.Api.Services;
using Atm360.Server.Data;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Tests;

public class AlertTransitionTests
{
    [Theory]
    [InlineData(AlertCommandKind.Acknowledge, Ref.AlertState.Open, true, false, Ref.AlertState.Acknowledged)]
    [InlineData(AlertCommandKind.Acknowledge, Ref.AlertState.Acknowledged, true, true, Ref.AlertState.Acknowledged)]
    [InlineData(AlertCommandKind.Acknowledge, Ref.AlertState.Suppressed, false, false, 0)]
    [InlineData(AlertCommandKind.Acknowledge, Ref.AlertState.Resolved, false, false, 0)]
    [InlineData(AlertCommandKind.Suppress, Ref.AlertState.Open, true, false, Ref.AlertState.Suppressed)]
    [InlineData(AlertCommandKind.Suppress, Ref.AlertState.Acknowledged, true, false, Ref.AlertState.Suppressed)]
    [InlineData(AlertCommandKind.Suppress, Ref.AlertState.Suppressed, true, false, Ref.AlertState.Suppressed)]
    [InlineData(AlertCommandKind.Suppress, Ref.AlertState.Resolved, false, false, 0)]
    [InlineData(AlertCommandKind.Unsuppress, Ref.AlertState.Suppressed, true, false, Ref.AlertState.Open)]
    [InlineData(AlertCommandKind.Unsuppress, Ref.AlertState.Open, false, false, 0)]
    [InlineData(AlertCommandKind.Resolve, Ref.AlertState.Open, true, false, Ref.AlertState.Resolved)]
    [InlineData(AlertCommandKind.Resolve, Ref.AlertState.Acknowledged, true, false, Ref.AlertState.Resolved)]
    [InlineData(AlertCommandKind.Resolve, Ref.AlertState.Suppressed, true, false, Ref.AlertState.Resolved)]
    [InlineData(AlertCommandKind.Resolve, Ref.AlertState.Resolved, true, true, Ref.AlertState.Resolved)]
    [InlineData(AlertCommandKind.Resolve, Ref.AlertState.Closed, false, false, 0)]
    [InlineData(AlertCommandKind.Reopen, Ref.AlertState.Resolved, true, false, Ref.AlertState.Open)]
    [InlineData(AlertCommandKind.Reopen, Ref.AlertState.Open, false, false, 0)]
    [InlineData(AlertCommandKind.Reopen, Ref.AlertState.Closed, false, false, 0)]
    public void Matrix(AlertCommandKind cmd, byte from, bool allowed, bool noChange, byte to)
    {
        var t = AlertTransitions.Evaluate(cmd, from);
        Assert.Equal(allowed, t.Allowed);
        Assert.Equal(noChange, t.NoChange);
        if (allowed)
        {
            Assert.Equal(to, t.NewState);
            Assert.Null(t.Error);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Error));
        }
    }

    [Fact]
    public void Closed_is_terminal_for_every_command()
    {
        foreach (var k in Enum.GetValues<AlertCommandKind>())
        {
            Assert.False(AlertTransitions.Evaluate(k, Ref.AlertState.Closed).Allowed, k.ToString());
        }
    }
}

public class ScopeTests
{
    private static readonly AuthOptions Auth = new();

    private static ClaimsPrincipal User(params (string, string)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Item1, c.Item2)), "test"));

    [Fact]
    public void No_claims_means_no_access()
    {
        var s = ScopeContext.From(User(), Auth);
        Assert.False(s.HasAnyAccess);
        Assert.False(s.Allows("DXB", 1));
    }

    [Fact]
    public void All_claim_allows_everything_and_only_when_exactly_true()
    {
        Assert.True(ScopeContext.From(User(("atm360_scope_all", "true")), Auth).Allows("ANY", 3));
        Assert.False(ScopeContext.From(User(("atm360_scope_all", "yes")), Auth).Allows("ANY", 3));
    }

    [Fact]
    public void Region_and_vendor_must_both_match_when_both_present()
    {
        var s = ScopeContext.From(User(("atm360_region", "DXB"), ("atm360_vendor", "NCR")), Auth);
        Assert.True(s.Allows("dxb", 2));
        Assert.False(s.Allows("DXB", 1));
        Assert.False(s.Allows("AUH", 2));
    }

    [Fact]
    public void Region_only_allows_any_vendor_and_vendor_only_allows_any_region()
    {
        Assert.True(ScopeContext.From(User(("atm360_region", "DXB")), Auth).Allows("DXB", 5));
        Assert.True(ScopeContext.From(User(("atm360_vendor", "OKI")), Auth).Allows("AUH", 5));
        Assert.False(ScopeContext.From(User(("atm360_vendor", "OKI")), Auth).Allows("AUH", 4));
    }

    [Fact]
    public void Vendor_claim_accepts_names_aliases_and_numbers_and_ignores_garbage()
    {
        var s = ScopeContext.From(User(("atm360_vendor", "DN"), ("atm360_vendor", "3"), ("atm360_vendor", "nonsense")), Auth);
        Assert.Equal(new byte[] { 1, 3 }, s.Vendors.Order().ToArray());
    }

    [Fact]
    public void Signature_differs_between_scopes()
    {
        var a = ScopeContext.From(User(("atm360_region", "DXB")), Auth).Signature;
        var b = ScopeContext.From(User(("atm360_region", "AUH")), Auth).Signature;
        Assert.NotEqual(a, b);
        Assert.Equal("*", ScopeContext.From(User(("atm360_scope_all", "true")), Auth).Signature);
    }

    [Theory]
    [InlineData("Viewer", 1)]
    [InlineData("Auditor", 1)]
    [InlineData("Operator", 2)]
    [InlineData("Supervisor", 3)]
    [InlineData("Administrator", 4)]
    [InlineData("Intruder", 0)]
    public void Role_rank(string role, int rank) => Assert.Equal(rank, Roles.Rank(role));
}

public class EventValidatorTests
{
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventValidator Validator() => new(Options.Create(new ApiOptions()), new FixedTime(Now));

    private static IngestEventDto Good() => new() { EventId = Guid.NewGuid(), Sequence = 1, OccurredUtc = Now.AddMinutes(-1), EventType = "CashLow", Severity = 3, EventClass = 3 };

    [Fact]
    public void A_good_event_passes_and_attributes_are_serialised()
    {
        var e = Good();
        e.Attributes = new() { ["unit"] = "1", ["note"] = "ok" };
        Assert.Null(Validator().Validate(e, out var json));
        Assert.Contains("\"unit\":\"1\"", json);
    }

    [Fact]
    public void Empty_event_id_is_rejected() => Assert.Equal("SchemaViolation", Reject(e => e.EventId = Guid.Empty));

    [Fact]
    public void Non_positive_sequence_is_rejected() => Assert.Equal("SchemaViolation", Reject(e => e.Sequence = 0));

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    public void Bad_event_type_is_rejected(string type) => Assert.Equal("SchemaViolation", Reject(e => e.EventType = type));

    [Fact]
    public void Overlong_event_type_is_rejected() => Assert.Equal("SchemaViolation", Reject(e => e.EventType = new string('a', 65)));

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void Severity_out_of_range_is_rejected(int s) => Assert.Equal("SchemaViolation", Reject(e => e.Severity = s));

    [Fact]
    public void Event_class_and_state_out_of_range_are_rejected()
    {
        Assert.Equal("SchemaViolation", Reject(e => e.EventClass = 9));
        Assert.Equal("SchemaViolation", Reject(e => e.DeviceState = 10));
    }

    [Fact]
    public void Too_old_and_too_far_in_the_future_are_outside_the_window()
    {
        Assert.Equal("TimeOutOfWindow", Reject(e => e.OccurredUtc = Now.AddDays(-31)));
        Assert.Equal("TimeOutOfWindow", Reject(e => e.OccurredUtc = Now.AddMinutes(6)));
    }

    [Fact]
    public void Window_edges_are_accepted()
    {
        Assert.Null(Validator().Validate(Edit(e => e.OccurredUtc = Now.AddDays(-29)), out _));
        Assert.Null(Validator().Validate(Edit(e => e.OccurredUtc = Now.AddMinutes(4)), out _));
    }

    [Theory]
    [InlineData("pan")]
    [InlineData("PIN")]
    [InlineData("track2")]
    [InlineData("CardNumber")]
    [InlineData("cvv")]
    [InlineData("api_password")]
    [InlineData("key")]
    [InlineData("card_number")]
    [InlineData("pinBlock")]
    [InlineData("secret-token")]
    public void Sensitive_attribute_names_are_quarantined(string name) =>
        Assert.Equal("ForbiddenField", Reject(e => e.Attributes = new() { [name] = "x" }));

    [Theory]
    [InlineData("keyboard")]
    [InlineData("monkey")]
    [InlineData("mapping")]
    [InlineData("company")]
    [InlineData("tracking")]
    [InlineData("spinner")]
    [InlineData("unit")]
    public void Harmless_names_that_contain_a_forbidden_word_inside_another_word_are_accepted(string name) =>
        Assert.Null(Reject(e => e.Attributes = new() { [name] = "x" }));

    [Fact]
    public void Oversized_attributes_are_rejected() =>
        Assert.Equal("SchemaViolation", Reject(e => e.Attributes = new() { ["note"] = new string('x', 2100) }));

    private static IngestEventDto Edit(Action<IngestEventDto> change)
    {
        var e = Good();
        change(e);
        return e;
    }

    private static string? Reject(Action<IngestEventDto> change) => Validator().Validate(Edit(change), out _)?.ReasonCode;
}

public class ContractTests
{
    [Fact]
    public void RefNames_name_and_parse_round_trip()
    {
        foreach (var (_, map) in RefNames.All)
        {
            foreach (var (value, name) in map)
            {
                Assert.Equal(name, map.Name(value));
                Assert.True(map.TryParse(name.ToLowerInvariant(), out var v));
                Assert.Equal(value, v);
                Assert.True(map.TryParse(value.ToString(), out v));
                Assert.Equal(value, v);
            }
        }
    }

    [Fact]
    public void Unknown_names_do_not_parse_and_unknown_values_print_as_numbers()
    {
        Assert.False(RefNames.SeverityLevel.TryParse("Catastrophic", out _));
        Assert.False(RefNames.SeverityLevel.TryParse(null, out _));
        Assert.Equal("99", RefNames.SeverityLevel.Name((byte)99));
        Assert.Null(RefNames.SeverityLevel.Name((byte?)null));
    }

    [Fact]
    public void Cursor_round_trips_and_rejects_garbage()
    {
        var at = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var c = Mapping.EncodeCursor(at, 42);
        Assert.True(Mapping.TryDecodeCursor(c, out var a, out var s));
        Assert.Equal(at, a);
        Assert.Equal(42, s);
        Assert.False(Mapping.TryDecodeCursor("!!!", out _, out _));
        Assert.False(Mapping.TryDecodeCursor(Convert.ToBase64String("1:2:3"u8.ToArray()), out _, out _));
        Assert.False(Mapping.TryDecodeCursor(new string('A', 200), out _, out _));
        Assert.False(Mapping.TryDecodeCursor(null, out _, out _));
        Assert.False(Mapping.TryDecodeCursor(Convert.ToBase64String("99999999999999999999:1"u8.ToArray()), out _, out _));
    }

    [Fact]
    public void Paging_is_clamped()
    {
        var o = new PagingOptions { DefaultPageSize = 20, MaxPageSize = 100 };
        Assert.Equal((1, 20), Mapping.Page(null, null, o));
        Assert.Equal((1, 100), Mapping.Page(-5, 5000, o));
        Assert.Equal((3, 1), Mapping.Page(3, 0, o));
    }
}

public class IngestKeyTests
{
    [Fact]
    public void Timestamps_are_truncated_to_the_millisecond_so_the_idempotency_key_is_stable()
    {
        var t = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc).AddTicks(6_659_999);   // .6659999 s
        var m = EventIngestService.ToMillis(t);
        Assert.Equal(new DateTime(2026, 5, 1, 10, 0, 0, 665, DateTimeKind.Utc), m);
        Assert.Equal(m, EventIngestService.ToMillis(m));
        Assert.Equal(DateTimeKind.Utc, m.Kind);
    }
}

public class OpenApiContractTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static string SnapshotPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ATM360.sln")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("ATM360.sln not found above the test binaries."), "docs", "api", "openapi.v1.json");
    }

    /// <summary>
    /// The published contract is committed. A change to an endpoint or DTO changes this document, so the change shows up in review. After an
    /// intended change regenerate it with ATM360_UPDATE_OPENAPI=1.
    /// </summary>
    [Fact]
    public async Task The_published_openapi_document_matches_the_committed_snapshot()
    {
        var live = System.Text.Json.JsonSerializer.Serialize(
            System.Text.Json.JsonDocument.Parse(await f.CreateClient().GetStringAsync("/openapi/v1.json")).RootElement,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n").Replace("\\r\\n", "\\n", StringComparison.Ordinal) + "\n"; // XML doc text carries the checkout's line endings, escaped inside JSON strings
        var path = SnapshotPath();
        if (Environment.GetEnvironmentVariable("ATM360_UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, live);
        }

        Assert.True(File.Exists(path), "docs/api/openapi.v1.json is missing; run once with ATM360_UPDATE_OPENAPI=1.");
        Assert.Equal((await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n"), live);
    }
}
