namespace Atm360.Agent.Transport;

/// <summary>
/// Exponential back-off with full jitter: the wait is a random time between zero and the current ceiling, and the ceiling doubles up to a cap.
/// Thousands of ATMs that lose the network together must not all come back at the same instant, so the randomness is the point.
/// </summary>
public sealed class Backoff
{
    private readonly TimeSpan _initial;
    private readonly TimeSpan _max;
    private readonly Func<double> _random;
    private TimeSpan _ceiling;

    public Backoff(TimeSpan initial, TimeSpan max, Func<double>? random = null)
    {
        _initial = initial;
        _max = max;
        _random = random ?? Random.Shared.NextDouble;
        _ceiling = initial;
    }

    public TimeSpan Next()
    {
        var wait = TimeSpan.FromTicks((long)(_ceiling.Ticks * _random()));
        _ceiling = TimeSpan.FromTicks(Math.Min(_max.Ticks, _ceiling.Ticks * 2));
        return wait < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : wait;
    }

    public void Reset() => _ceiling = _initial;

    public TimeSpan Ceiling => _ceiling;
}
