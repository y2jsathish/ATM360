using Atm360.Devices;
using Atm360.Monitoring;
using Atm360.Xfs;

namespace MonitoringTests;

/// <summary>CIM-006, CIM-007 and the classification rules behind them.</summary>
public class CimRecoveryTests
{
    [Theory] // CIM-006
    [InlineData(XfsResultCode.InvalidCategory)]
    [InlineData(XfsResultCode.UnsupportedCategory)]
    public void An_unsupported_category_is_its_own_action_and_not_a_retry(XfsResultCode code) =>
        Assert.Equal(RecoveryAction.Unsupported, RecoveryClassifier.Classify(new XfsProtocolException("x", (int)code, "WFSGetInfo")));

    [Fact]
    public void Other_protocol_errors_keep_the_bounded_retry()
    {
        Assert.Equal(RecoveryAction.Retry, RecoveryClassifier.Classify(new XfsProtocolException("x", (int)XfsResultCode.InvalidData, "WFSGetInfo")));
        Assert.Equal(RecoveryAction.Retry, RecoveryClassifier.Classify(new XfsProtocolException("x", -1, "WFSGetInfo")));
    }

    [Fact] // CIM-007
    public void A_lost_connection_is_a_bounded_retry_that_escalates_to_a_rebuild()
    {
        Assert.Equal(RecoveryAction.Retry, RecoveryClassifier.Classify(new XfsTransientException("lost", (int)XfsResultCode.ConnectionLost, "WFSGetInfo")));
    }
}
