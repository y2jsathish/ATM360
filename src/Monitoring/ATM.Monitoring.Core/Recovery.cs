using Atm360.Xfs;

namespace Atm360.Monitoring;

public enum RecoveryAction
{
    /// <summary>Try the same session again after the failure interval; escalate to Recreate after enough consecutive failures.</summary>
    Retry,
    /// <summary>The session is unusable: close it and build a new one with back-off.</summary>
    Recreate,
    /// <summary>The XFS setup is wrong for this device. Report it and retry only slowly.</summary>
    Misconfigured,
    /// <summary>
    /// The service answered that it does not support the information category or command that was sent (InvalidCategory, UnsupportedCategory).
    /// The session is healthy, so it is kept: the same query is not repeated in a loop and the session is not rebuilt. The device is reported
    /// Misconfigured with the exact reason and re-tried only at the slow interval.
    /// </summary>
    Unsupported,
}

/// <summary>
/// Decides what to do about a failed read or failed connect. Pure and exhaustive over the Phase 4 exception taxonomy so it can be
/// tested without any device, and so a new exception kind cannot silently fall into the wrong branch.
/// </summary>
public static class RecoveryClassifier
{
    public static RecoveryAction Classify(Exception ex) => ex switch
    {
        XfsConfigurationException => RecoveryAction.Misconfigured,
        NotSupportedException => RecoveryAction.Misconfigured,
        XfsFatalException => RecoveryAction.Recreate,
        XfsCancelledException => RecoveryAction.Recreate,
        XfsServiceHungException => RecoveryAction.Recreate,
        XfsTransientException => RecoveryAction.Retry,
        XfsDeviceFaultException => RecoveryAction.Retry,
        XfsProtocolException { ResultCode: (int)XfsResultCode.InvalidCategory or (int)XfsResultCode.UnsupportedCategory } => RecoveryAction.Unsupported,
        XfsProtocolException => RecoveryAction.Retry,
        XfsException => RecoveryAction.Recreate,
        _ => RecoveryAction.Retry,
    };
}
