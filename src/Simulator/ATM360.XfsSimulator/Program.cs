using System.Security.Cryptography.X509Certificates;
using Atm360.Devices;
using Atm360.Monitoring;
using Microsoft.AspNetCore.Mvc;

namespace Atm360.XfsSimulator;

public sealed record FleetRequest(int Count = 100, int Seed = 1, string? Prefix = null);

public sealed record FaultRequest(SimFault Fault, DeviceClass? Device = null);

public sealed record RunRequest(int Rounds = 20, double IntervalSeconds = 5, int Parallelism = 16, double ChaosFaultsPerAtmPerHour = 0);

public sealed record DispenseRequest(int Notes);

#pragma warning disable CA1052 // WebApplicationFactory needs a non-static entry type
public class SimulatorProgram
{
    protected SimulatorProgram()
    {
    }

    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "provision-sql")
        {
            var count = args.Length > 1 ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 100;
            var seed = args.Length > 2 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 1;
            Console.WriteLine(Provisioning.Script(FleetGenerator.Generate(new FleetSpec { Count = count, Seed = seed }, new SystemSimClock())));
            return 0;
        }

        var app = Build(args);
        app.Run();
        return 0;
    }

    public static WebApplication Build(string[] args, Func<string, HttpClient>? clientFor = null, ISimClock? clock = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        var target = builder.Configuration["Simulator:Target"];
        if (clientFor is null && !string.IsNullOrWhiteSpace(target))
        {
            clientFor = CertificateClients(target, builder.Configuration["Simulator:CertificateDirectory"], builder.Configuration["Simulator:CertificatePassword"]);
        }

        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
        builder.Services.AddSingleton(new SimulatorState(clock ?? new SystemSimClock(), clientFor));
        var app = builder.Build();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        Map(app);
        return app;
    }

    /// <summary>
    /// Per-terminal client certificates, read from &lt;dir&gt;/&lt;terminal&gt;.pfx. The password comes from configuration (use an environment variable, never a file).
    /// Not exercised in the build environment: the tests use an injected client instead.
    /// </summary>
    private static Func<string, HttpClient> CertificateClients(string target, string? dir, string? password)
    {
        var cache = new System.Collections.Concurrent.ConcurrentDictionary<string, HttpClient>(StringComparer.OrdinalIgnoreCase);
        return terminal => cache.GetOrAdd(terminal, t =>
        {
            var handler = new HttpClientHandler();
            if (!string.IsNullOrWhiteSpace(dir))
            {
                var pfx = Path.Combine(dir, t + ".pfx");
                if (File.Exists(pfx))
                {
                    handler.ClientCertificates.Add(X509CertificateLoader.LoadPkcs12FromFile(pfx, password));
                }
            }

            return new HttpClient(handler) { BaseAddress = new Uri(target), Timeout = TimeSpan.FromSeconds(30) };
        });
    }

    private static void Map(WebApplication app)
    {
        var g = app.MapGroup("/sim");

        g.MapGet("/status", (SimulatorState s) => new
        {
            fleetSize = s.Fleet.Count,
            running = s.Running,
            dryRun = s.DryRun,
            states = s.StateCounts().ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
            metrics = s.Metrics.Snapshot(),
        });

        g.MapPost("/fleet", (FleetRequest r, SimulatorState s) =>
        {
            try
            {
                var spec = new FleetSpec { Count = r.Count, Seed = r.Seed, Prefix = r.Prefix ?? "SIM" };
                return Results.Ok(new { generated = s.Generate(spec).Count });
            }
            catch (ArgumentException ex)
            {
                return Results.Problem(ex.Message, statusCode: 400);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: 409);
            }
        });

        g.MapGet("/provision.sql", (SimulatorState s) => Results.Text(Provisioning.Script(s.Fleet), "text/plain"));

        g.MapGet("/atms", (SimulatorState s, int? skip, int? take) => s.Fleet.Skip(skip ?? 0).Take(Math.Clamp(take ?? 100, 1, 1000)).Select(Summary));

        g.MapGet("/atms/{terminalId}", (string terminalId, SimulatorState s) => s.Find(terminalId) is { } a ? Results.Ok(Detail(a)) : Results.NotFound());

        g.MapPost("/atms/{terminalId}/faults", (string terminalId, FaultRequest r, SimulatorState s) =>
        {
            if (s.Find(terminalId) is not { } a)
            {
                return Results.NotFound();
            }

            try
            {
                a.Inject(r.Fault, r.Device);
                return Results.Ok(Detail(a));
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: 409);
            }
        });

        g.MapDelete("/atms/{terminalId}/faults/{fault}", (string terminalId, SimFault fault, SimulatorState s) =>
        {
            if (s.Find(terminalId) is not { } a)
            {
                return Results.NotFound();
            }

            a.Clear(fault);
            return Results.Ok(Detail(a));
        });

        g.MapPost("/atms/{terminalId}/dispense", (string terminalId, DispenseRequest r, SimulatorState s) =>
        {
            if (s.Find(terminalId) is not { } a)
            {
                return Results.NotFound();
            }

            return r.Notes is < 1 or > 100_000 ? Results.Problem("Notes must be between 1 and 100000.", statusCode: 400) : Results.Ok(new { dispensed = a.Dispense(r.Notes) });
        });

        g.MapPost("/atms/{terminalId}/replenish", (string terminalId, SimulatorState s) =>
        {
            if (s.Find(terminalId) is not { } a)
            {
                return Results.NotFound();
            }

            a.Replenish();
            return Results.Ok(Detail(a));
        });

        g.MapGet("/scenarios", () => Scenarios.BuiltIn.Select(x => new { x.Name, x.Description, durationMinutes = x.Duration.TotalMinutes }));

        g.MapPost("/scenarios/{name}/run", async (string name, [FromQuery] string terminalId, [FromQuery] double? speed, SimulatorState s, CancellationToken ct) =>
        {
            if (s.Find(terminalId) is not { } a)
            {
                return Results.NotFound();
            }

            Scenario sc;
            try
            {
                sc = Scenarios.Find(name);
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound();
            }

            try
            {
                var report = await ScenarioRunner.RunLiveAsync(a, sc, speed ?? 60, x => AtmPump.PumpAsync(x, s.Transport, s.Metrics, ct: ct), ct);
                return Results.Ok(report);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                return Results.Problem(ex.Message, statusCode: 400);
            }
        });

        g.MapPost("/run", (RunRequest r, SimulatorState s) =>
        {
            try
            {
                var chaos = r.ChaosFaultsPerAtmPerHour > 0 ? new ChaosOptions(r.ChaosFaultsPerAtmPerHour) : null;
                s.Start(new FleetRunOptions(TimeSpan.FromSeconds(Math.Clamp(r.IntervalSeconds, 0.1, 3600)), Math.Clamp(r.Rounds, 1, 100_000), Math.Clamp(r.Parallelism, 1, 256), Chaos: chaos));
                return Results.Accepted("/sim/status");
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: 409);
            }
        });

        g.MapPost("/stop", async (SimulatorState s) =>
        {
            await s.StopAsync();
            return Results.Ok();
        });
    }

    private static object Summary(SimAtm a) => new
    {
        a.TerminalId,
        a.Region,
        vendor = a.Vendor.ToString(),
        operational = a.Operational.ToString(),
        faults = a.ActiveFaults.Select(f => f.ToString()).Order(StringComparer.Ordinal),
        pending = a.PendingCount,
        a.PoweredOff,
        a.NetworkDown,
    };

    private static object Detail(SimAtm a) => new
    {
        a.TerminalId,
        a.Region,
        vendor = a.Vendor.ToString(),
        operational = a.Operational.ToString(),
        a.PoweredOff,
        a.NetworkDown,
        pending = a.PendingCount,
        eventsProduced = a.EventsProduced,
        devices = a.Devices.Select(d => new
        {
            d.DeviceId,
            @class = d.Class.ToString(),
            d.Kind,
            state = d.State.ToString(),
            link = d.Link.ToString(),
            faults = d.Faults.Select(f => f.ToString()).Order(StringComparer.Ordinal),
            cassettes = d.Cassettes.Select(c => new { c.Number, type = c.Type.ToString(), c.FaceValue, c.Count, c.Capacity, state = c.State.ToString() }),
        }),
        expectedConditions = a.ExpectedConditions(),
    };
}
