using System.Security.Cryptography;
using Atm360.RemoteOperations;

namespace Atm360.RemoteOperations.Tests;

public sealed class FakeTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed class FakeDirectory : IDeviceDirectory
{
    public Dictionary<string, AtmTarget> Atms { get; } = new()
    {
        ["ATM001"] = new(1, "ATM001", "Dubai", VendorFamily.Ncr, true, false, true),
        ["ATM002"] = new(2, "ATM002", "AbuDhabi", VendorFamily.Hyosung, true, false, true),
        ["FROZEN"] = new(3, "FROZEN", "Dubai", VendorFamily.Ncr, true, true, true),
    };

    public Task<AtmTarget?> FindByTerminalAsync(string terminalId, CancellationToken ct) => Task.FromResult(Atms.GetValueOrDefault(terminalId));
}

public sealed class EchoHandler(string type, Func<int, HandlerResult>? behaviour = null) : ICommandHandler
{
    public int Calls { get; private set; }

    public string CommandType => type;

    public Task<HandlerResult> HandleAsync(HandlerContext context, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(behaviour?.Invoke(Calls) ?? new HandlerResult(true, "ok"));
    }
}

public sealed class Rig
{
    public static readonly byte[] AuditKey = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];

    public FakeTime Time { get; } = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

    public RemoteOperationsOptions Options { get; } = new()
    {
        Enabled = true,
        EnabledCommandTypes = new(StringComparer.Ordinal) { "logs.collect", "health.snapshot", "services.restart", "apps.restart", "middleware.restart", "atmapp.restart" },
        EmergencyOverrideEnabled = false,
    };

    public CommandCatalogue Catalogue { get; } = CommandCatalogue.Default;

    public FakeDirectory Directory { get; } = new();

    public InMemoryCommandStore Store { get; } = new();

    public InMemoryAuditSink Sink { get; } = new();

    public HashChainAuditService Audit { get; }

    public ECDsa GatewayKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public SigningKeyRing GatewayKeys { get; }

    public CommandDispatcher Dispatcher { get; }

    public AgentGateway Gateway { get; }

    public Rig()
    {
        Audit = new HashChainAuditService(Sink, AuditKey, Time);
        GatewayKeys = SigningKeyRing.ForGateway("k1", GatewayKey);
        Dispatcher = new CommandDispatcher(Catalogue, Options, new CommandValidator(Catalogue, Options), new CommandAuthorizer(), Store, Directory, Audit, Time);
        Gateway = new AgentGateway(Catalogue, Options, Store, GatewayKeys, Audit, Time, () => 0);
    }

    public static OperatorIdentity Op(string name, string role, bool all = true, string[]? regions = null, VendorFamily[]? vendors = null) =>
        new(name, new HashSet<string> { role }, all, new HashSet<string>(regions ?? []), new HashSet<VendorFamily>(vendors ?? []), "10.0.0.5");

    public static readonly OperatorIdentity Alice = Op("alice", OpsRoles.Operator);
    public static readonly OperatorIdentity Bob = Op("bob", OpsRoles.Supervisor);
    public static readonly OperatorIdentity Carol = Op("carol", OpsRoles.Supervisor);
    public static readonly OperatorIdentity Root = Op("root", OpsRoles.Administrator);

    public static CommandRequest Req(string type, string terminal = "ATM001", string? key = null, params (string, string)[] p) =>
        new(terminal, type, p.ToDictionary(x => x.Item1, x => x.Item2), "Investigating a fault", key ?? Guid.NewGuid().ToString());

    public async Task<CommandRecord> Submit(string type, OperatorIdentity? who = null, params (string, string)[] p)
    {
        var r = await Dispatcher.SubmitAsync(Req(type, "ATM001", null, p), who ?? Alice, CancellationToken.None);
        Assert.True(r.Ok, r.Message);
        return r.Command!;
    }
}
