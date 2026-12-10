using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;

namespace Atm360.LiveLoad;

/// <summary>Percentiles over a sample set. Pure, so it is unit-tested.</summary>
public static class Stats
{
    public static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0)
        {
            return double.NaN;
        }

        var rank = (int)Math.Ceiling(p / 100.0 * sorted.Count) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Count - 1)];
    }

    public static string Summary(IEnumerable<double> samples)
    {
        var s = samples.Order().ToList();
        if (s.Count == 0)
        {
            return "no samples";
        }

        return string.Create(CultureInfo.InvariantCulture, $"n={s.Count} p50={Percentile(s, 50):F0}ms p95={Percentile(s, 95):F0}ms p99={Percentile(s, 99):F0}ms max={s[^1]:F0}ms");
    }
}

public sealed record LoadArgs(Uri Url, string Token, int Connections, int RampPerSecond, TimeSpan Hold, string Group, string? Region, string? Vendor)
{
    public static LoadArgs Parse(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i + 1 < args.Length; i += 2)
        {
            map[args[i].TrimStart('-')] = args[i + 1];
        }

        string Need(string k) => map.TryGetValue(k, out var v) ? v : throw new ArgumentException($"--{k} is required");
        var token = map.TryGetValue("token", out var t) ? t : Environment.GetEnvironmentVariable("ATM360_LOAD_TOKEN") ?? throw new ArgumentException("--token or ATM360_LOAD_TOKEN is required");
        return new LoadArgs(
            new Uri(Need("url")),
            token,
            int.Parse(map.GetValueOrDefault("connections", "1000"), CultureInfo.InvariantCulture),
            int.Parse(map.GetValueOrDefault("ramp", "50"), CultureInfo.InvariantCulture),
            TimeSpan.FromSeconds(int.Parse(map.GetValueOrDefault("hold", "120"), CultureInfo.InvariantCulture)),
            map.GetValueOrDefault("group", "fleet"),
            map.GetValueOrDefault("region"),
            map.GetValueOrDefault("vendor"));
    }
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        LoadArgs a;
        try
        {
            a = LoadArgs.Parse(args);
        }
        catch (ArgumentException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            await Console.Error.WriteLineAsync("usage: ATM360.LiveLoad --url https://host/hubs/dashboard [--token T | env ATM360_LOAD_TOKEN] [--connections 1000] [--ramp 50] [--hold 120] [--group fleet|alerts:fleet|alerts:critical|region|vendor] [--region R] [--vendor V]");
            return 2;
        }

        var connections = new ConcurrentBag<HubConnection>();
        var connectMs = new ConcurrentBag<double>();
        var joinMs = new ConcurrentBag<double>();
        var deliveryMs = new ConcurrentBag<double>();
        var received = 0L;
        var failed = 0;
        var dropped = 0;
        var reconnected = 0;

        async Task OpenOne()
        {
            var hub = new HubConnectionBuilder()
                .WithUrl(a.Url, o => o.AccessTokenProvider = () => Task.FromResult<string?>(a.Token))
                .WithAutomaticReconnect()
                .Build();
            hub.Closed += _ => { Interlocked.Increment(ref dropped); return Task.CompletedTask; };
            hub.Reconnected += async _ => { Interlocked.Increment(ref reconnected); await Join(hub, a, joinMs); };
            void Stamp(JsonElement e)
            {
                Interlocked.Increment(ref received);
                if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("atUtc", out var at) && at.TryGetDateTimeOffset(out var when))
                {
                    deliveryMs.Add((DateTimeOffset.UtcNow - when).TotalMilliseconds);
                }
            }

            hub.On<JsonElement>("AtmStatusChanged", Stamp);
            hub.On<JsonElement>("AlertChanged", Stamp);
            hub.On<JsonElement>("EventsAccepted", _ => Interlocked.Increment(ref received));
            var sw = Stopwatch.StartNew();
            try
            {
                await hub.StartAsync();
                connectMs.Add(sw.Elapsed.TotalMilliseconds);
                await Join(hub, a, joinMs);
                connections.Add(hub);
            }
            catch (Exception ex) when (ex is HttpRequestException or Microsoft.AspNetCore.SignalR.HubException or InvalidOperationException or TaskCanceledException or IOException)
            {
                Interlocked.Increment(ref failed);
            }
        }

        Console.WriteLine($"Ramping to {a.Connections} connections at {a.RampPerSecond}/s against {a.Url}");
        var tasks = new List<Task>();
        for (var i = 0; i < a.Connections; i++)
        {
            tasks.Add(OpenOne());
            if ((i + 1) % Math.Max(1, a.RampPerSecond) == 0)
            {
                await Task.Delay(1000);
            }
        }

        await Task.WhenAll(tasks);
        Console.WriteLine($"Connected {connections.Count}, failed {failed}");
        Console.WriteLine($"connect: {Stats.Summary(connectMs)}");
        Console.WriteLine($"join:    {Stats.Summary(joinMs)}");

        Console.WriteLine($"Holding {a.Hold.TotalSeconds:F0}s, counting deliveries");
        await Task.Delay(a.Hold);
        Console.WriteLine($"delivery (server stamp to client receipt; needs NTP-synced clocks): {Stats.Summary(deliveryMs)}");
        Console.WriteLine($"messages received {Interlocked.Read(ref received)}, connections dropped {dropped}, automatic reconnects {reconnected}");

        await Task.WhenAll(connections.Select(c => c.DisposeAsync().AsTask()));
        return failed > a.Connections / 100 ? 1 : 0;
    }

    private static async Task Join(HubConnection hub, LoadArgs a, ConcurrentBag<double> joinMs)
    {
        var sw = Stopwatch.StartNew();
        switch (a.Group.ToLowerInvariant())
        {
            case "fleet":
                await hub.InvokeAsync("JoinFleet");
                break;
            case "region":
                await hub.InvokeAsync("JoinRegion", a.Region);
                break;
            case "vendor":
                await hub.InvokeAsync("JoinVendor", a.Vendor);
                break;
            default:
                await hub.InvokeAsync("JoinAlertChannel", a.Group.StartsWith("alerts:", StringComparison.OrdinalIgnoreCase) ? a.Group[7..] : a.Group);
                break;
        }

        joinMs.Add(sw.Elapsed.TotalMilliseconds);
    }
}
