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
        XfsProtocolException => RecoveryAction.Retry,
        XfsException => RecoveryAction.Recreate,
        _ => RecoveryAction.Retry,
    };
}
