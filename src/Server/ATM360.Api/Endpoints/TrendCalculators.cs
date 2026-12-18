namespace Atm360.Api.Endpoints;

/// <summary>One ATM's connectivity as stored history knows it. State before <see cref="KnownFromUtc"/> is not known and is reported as NoHistory.</summary>
public sealed record ConnectivityTimeline(DateTime KnownFromUtc, byte InitialConnectivity, IReadOnlyList<(DateTime AtUtc, byte Connectivity)> Changes);

/// <summary>
/// Pure calculators for the fleet trend endpoints, so the time and bucket rules are written down once and tested without a database.
/// Samples are instants: from, from+step, ... while strictly before 'to'. The state at an instant is that of the last change at or before it.
/// </summary>
public static class TrendCalculators
{
    public const int MaxPoints = 2000;

    public static bool TryStep(string? bucket, out TimeSpan step) => (step = (bucket ?? "hour").Trim().ToLowerInvariant() switch
    {
        "hour" => TimeSpan.FromHours(1),
        "day" => TimeSpan.FromDays(1),
        _ => TimeSpan.Zero,
    }) > TimeSpan.Zero;

    public static int PointCount(DateTime from, DateTime to, TimeSpan step) => (int)Math.Ceiling((to - from).TotalSeconds / step.TotalSeconds);

    /// <summary>Connectivity values follow ref.ConnectivityState: 0 Unknown, 1 Connected, 2 Silent, 3 Disconnected.</summary>
    public static IReadOnlyList<(DateTime At, int Connected, int Silent, int Disconnected, int Unknown, int NoHistory)> Connectivity(
        IReadOnlyCollection<ConnectivityTimeline> timelines, DateTime from, DateTime to, TimeSpan step)
    {
        var points = new List<(DateTime, int, int, int, int, int)>();
        var ordered = timelines.Select(t => (t, ch: t.Changes.OrderBy(c => c.AtUtc).ToArray())).ToArray();
        for (var at = from; at < to; at += step)
        {
            int con = 0, sil = 0, dis = 0, unk = 0, none = 0;
            foreach (var (t, ch) in ordered)
            {
                if (at < t.KnownFromUtc)
                {
                    none++;
                    continue;
                }

                var state = t.InitialConnectivity;
                foreach (var c in ch)
                {
                    if (c.AtUtc > at)
                    {
                        break;
                    }

                    state = c.Connectivity;
                }

                switch (state)
                {
                    case 1: con++; break;
                    case 2: sil++; break;
                    case 3: dis++; break;
                    default: unk++; break;
                }
            }

            points.Add((at, con, sil, dis, unk, none));
        }

        return points;
    }

    public static DateTime BucketStart(DateTime t, TimeSpan step, DateTime from) => from + (step * Math.Floor((t - from) / step));
}
