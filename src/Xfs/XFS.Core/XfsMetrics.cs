namespace Atm360.Xfs.Core;

internal sealed class XfsMetrics
{
    private long _started;
    private long _failed;
    private long _watchdog;

    public long CallsStarted => Interlocked.Read(ref _started);

    public long CallsFailed => Interlocked.Read(ref _failed);

    public long WatchdogTrips => Interlocked.Read(ref _watchdog);

    public void CallStarted() => Interlocked.Increment(ref _started);

    public void CallFailed() => Interlocked.Increment(ref _failed);

    public void WatchdogTrip() => Interlocked.Increment(ref _watchdog);
}
