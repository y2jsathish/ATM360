namespace Atm360.Xfs.Core;

/// <summary>
/// Error translation layer: turns raw XFS result codes into the exception taxonomy that monitors act on
/// (transient, device fault, configuration, protocol, fatal, cancelled).
/// </summary>
public static class XfsErrorTranslator
{
    public static XfsErrorKind Classify(int code)
    {
        if (XfsResultCodes.IsSuccess(code))
        {
            throw new ArgumentException("Success is not an error.", nameof(code));
        }

        if (XfsResultCodes.TryGetClassError(code, out _, out _))
        {
            return XfsErrorKind.DeviceFault;
        }

        return (XfsResultCode)code switch
        {
            XfsResultCode.Canceled => XfsErrorKind.Cancelled,

            XfsResultCode.Timeout or XfsResultCode.DeviceNotReady or XfsResultCode.OperationInProgress
                or XfsResultCode.ConnectionLost or XfsResultCode.Locked => XfsErrorKind.Transient,

            XfsResultCode.HardwareError or XfsResultCode.UserError => XfsErrorKind.DeviceFault,

            XfsResultCode.ConfigInvalidHKey or XfsResultCode.ConfigInvalidName or XfsResultCode.ConfigInvalidSubKey
                or XfsResultCode.ConfigInvalidValue or XfsResultCode.ConfigKeyNotEmpty or XfsResultCode.ConfigNameTooLong
                or XfsResultCode.ConfigNoMoreItems or XfsResultCode.ConfigValueTooLong or XfsResultCode.ServiceNotFound
                or XfsResultCode.NoServiceProvider or XfsResultCode.InvalidServiceProvider or XfsResultCode.InvalidHProvider
                or XfsResultCode.InvalidTraceLevel or XfsResultCode.ApiVersionTooHigh or XfsResultCode.ApiVersionTooLow
                or XfsResultCode.ServiceVersionTooHigh or XfsResultCode.ServiceVersionTooLow or XfsResultCode.SpiVersionTooHigh
                or XfsResultCode.SpiVersionTooLow or XfsResultCode.VersionErrorInService or XfsResultCode.NotOkToUnload
                => XfsErrorKind.Configuration,

            XfsResultCode.InvalidAddress or XfsResultCode.InvalidBuffer or XfsResultCode.InvalidCategory
                or XfsResultCode.InvalidCommand or XfsResultCode.InvalidEventClass or XfsResultCode.InvalidHWnd
                or XfsResultCode.InvalidHWndReg or XfsResultCode.InvalidPointer or XfsResultCode.InvalidRequestId
                or XfsResultCode.InvalidResult or XfsResultCode.UnsupportedCategory or XfsResultCode.UnsupportedCommand
                or XfsResultCode.InvalidData or XfsResultCode.UnsupportedData or XfsResultCode.NotRegistered
                or XfsResultCode.NotLocked => XfsErrorKind.Protocol,

            // everything else (internal/software error, out of memory, not started, invalid handles, timers, unknown codes)
            _ => XfsErrorKind.Fatal,
        };
    }

    public static XfsException Translate(int code, string operation, ushort? serviceHandle = null)
    {
        var kind = Classify(code);
        var message = $"XFS {operation} failed: {XfsResultCodes.Describe(code)} ({code}).";
        return kind switch
        {
            XfsErrorKind.Transient => new XfsTransientException(message, code, operation, serviceHandle),
            XfsErrorKind.DeviceFault => new XfsDeviceFaultException(message, code, operation, serviceHandle),
            XfsErrorKind.Configuration => new XfsConfigurationException(message, code, operation, serviceHandle),
            XfsErrorKind.Protocol => new XfsProtocolException(message, code, operation, serviceHandle),
            XfsErrorKind.Cancelled => new XfsCancelledException(message, operation, serviceHandle),
            _ => new XfsFatalException(message, code, operation, serviceHandle),
        };
    }

    public static void ThrowIfFailed(int code, string operation, ushort? serviceHandle = null)
    {
        if (!XfsResultCodes.IsSuccess(code))
        {
            throw Translate(code, operation, serviceHandle);
        }
    }
}
