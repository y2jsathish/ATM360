namespace Atm360.FileTransfer;

/// <summary>Limits average throughput. <see cref="Reserve"/> says how long to wait before sending the given number of bytes; the caller does the waiting, so tests need no clock.</summary>
public sealed class Throttle(long bytesPerSecond)
{
    private DateTimeOffset _next = DateTimeOffset.MinValue;

    public bool Unlimited => bytesPerSecond <= 0;

    public TimeSpan Reserve(int bytes, DateTimeOffset now)
    {
        if (Unlimited)
        {
            return TimeSpan.Zero;
        }

        var start = _next > now ? _next : now;
        _next = start + TimeSpan.FromSeconds((double)bytes / bytesPerSecond);
        return start - now;
    }
}
