using Atm360.Devices;
using Atm360.Monitoring;
using Atm360.Xfs;

namespace MonitoringTests;

public class RecoveryClassifierTests
{
    [Fact]
    public void Classification_covers_the_xfs_exception_taxonomy()
    {
        Assert.Equal(RecoveryAction.Misconfigured, RecoveryClassifier.Classify(new XfsConfigurationException("x", -1, "Open")));
        Assert.Equal(RecoveryAction.Misconfigured, RecoveryClassifier.Classify(new NotSupportedException()));
        Assert.Equal(RecoveryAction.Recreate, RecoveryClassifier.Classify(new XfsFatalException("x", -1, "GetInfo")));
        Assert.Equal(RecoveryAction.Recreate, RecoveryClassifier.Classify(new XfsServiceHungException("GetInfo", 1, TimeSpan.FromSeconds(1))));
        Assert.Equal(RecoveryAction.Recreate, RecoveryClassifier.Classify(new XfsCancelledException("x", "GetInfo")));
        Assert.Equal(RecoveryAction.Retry, RecoveryClassifier.Classify(new XfsTransientException("x", -1, "GetInfo")));
        Assert.Equal(RecoveryAction.Retry, RecoveryClassifier.Classify(new XfsDeviceFaultException("x", -1, "GetInfo")));
        Assert.Equal(RecoveryAction.Retry, RecoveryClassifier.Classify(new XfsProtocolException("x", -1, "GetInfo")));
        Assert.Equal(RecoveryAction.Retry, RecoveryClassifier.Classify(new InvalidDataException()));
    }

    [Fact]
    public void Backoff_grows_exponentially_is_capped_and_jitter_stays_inside_its_band()
    {
        var p = new BackoffPolicy(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60), 2, 0.2);
        Assert.Equal(TimeSpan.FromSeconds(2), p.Delay(1, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(4), p.Delay(2, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(16), p.Delay(4, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(60), p.Delay(20, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(1.6), p.Delay(1, 0));
        Assert.Equal(TimeSpan.FromSeconds(2.4), p.Delay(1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => p.Delay(0, 0.5));
    }

    [Fact]
    public void Options_derive_poll_and_stale_intervals_per_class()
    {
        var o = new MonitoringOptions();
        Assert.Equal(TimeSpan.FromSeconds(5), o.PollIntervalFor(DeviceClass.Siu));
        Assert.Equal(TimeSpan.FromSeconds(30), o.PollIntervalFor(DeviceClass.CashDispenser));
        Assert.Equal(TimeSpan.FromSeconds(90), o.StaleAfterFor(DeviceClass.CashDispenser));
        Assert.Equal(TimeSpan.FromSeconds(15), o.StaleAfterFor(DeviceClass.Siu)); // 3 x 5 s hits the 15 s floor exactly
    }
}
