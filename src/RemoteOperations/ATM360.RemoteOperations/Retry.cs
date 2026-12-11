namespace Atm360.RemoteOperations;

/// <summary>Exponential back-off with a cap and optional jitter. Pure, so it is easy to test; the caller supplies the random fraction.</summary>
public static class RetryPolicy
{
    /// <summary>Delay before delivery attempt <paramref name="attempt"/> + 1, where attempt is how many have been made (1 for the first).</summary>
    public static TimeSpan Delay(int attempt, TimeSpan baseDelay, TimeSpan maxDelay, double jitterFraction = 0)
    {
        var exp = Math.Min(Math.Max(attempt - 1, 0), 20);
        var ticks = Math.Min(baseDelay.Ticks * Math.Pow(2, exp), maxDelay.Ticks);
        var jitter = Math.Clamp(jitterFraction, 0, 1);
        return TimeSpan.FromTicks((long)(ticks * (1 - (0.2 * jitter))));   // up to 20% shorter, never longer than the cap
    }
}
