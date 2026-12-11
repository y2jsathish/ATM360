namespace Atm360.Xfs;

/// <summary>
/// General XFS result codes (WFS_SUCCESS and WFS_ERR_*). Service-class specific errors are
/// <c>-(serviceClass * 100 + n)</c> and are decoded by <see cref="XfsResultCodes.TryGetClassError"/>.
/// Values are taken from the CEN/XFS API header and are verified by the Phase 5 hardware spike.
/// </summary>
public enum XfsResultCode
{
    Success = 0,
    AlreadyStarted = -1,
    ApiVersionTooHigh = -2,
    ApiVersionTooLow = -3,
    Canceled = -4,
    ConfigInvalidHKey = -5,
    ConfigInvalidName = -6,
    ConfigInvalidSubKey = -7,
    ConfigInvalidValue = -8,
    ConfigKeyNotEmpty = -9,
    ConfigNameTooLong = -10,
    ConfigNoMoreItems = -11,
    ConfigValueTooLong = -12,
    DeviceNotReady = -13,
    HardwareError = -14,
    InternalError = -15,
    InvalidAddress = -16,
    InvalidAppHandle = -17,
    InvalidBuffer = -18,
    InvalidCategory = -19,
    InvalidCommand = -20,
    InvalidEventClass = -21,
    InvalidHService = -22,
    InvalidHProvider = -23,
    InvalidHWnd = -24,
    InvalidHWndReg = -25,
    InvalidPointer = -26,
    InvalidRequestId = -27,
    InvalidResult = -28,
    InvalidServiceProvider = -29,
    InvalidTimer = -30,
    InvalidTraceLevel = -31,
    Locked = -32,
    NoBlockingCall = -33,
    NoServiceProvider = -34,
    NoSuchThread = -35,
    NoTimer = -36,
    NotLocked = -37,
    NotOkToUnload = -38,
    NotStarted = -39,
    NotRegistered = -40,
    OperationInProgress = -41,
    OutOfMemory = -42,
    ServiceNotFound = -43,
    SpiVersionTooHigh = -44,
    SpiVersionTooLow = -45,
    ServiceVersionTooHigh = -46,
    ServiceVersionTooLow = -47,
    Timeout = -48,
    UnsupportedCategory = -49,
    UnsupportedCommand = -50,
    VersionErrorInService = -51,
    InvalidData = -52,
    SoftwareError = -53,
    ConnectionLost = -54,
    UserError = -55,
    UnsupportedData = -56,
}

public static class XfsResultCodes
{
    public static bool IsSuccess(int code) => code >= 0;

    /// <summary>Splits a class-specific error (for example -(300 + 4) for a CDM error 4).</summary>
    public static bool TryGetClassError(int code, out XfsServiceClass serviceClass, out int index)
    {
        serviceClass = XfsServiceClass.Unknown;
        index = 0;
        if (code > -100)
        {
            return false;
        }

        var magnitude = -(long)code;
        var cls = magnitude / 100;
        if (cls is < 1 or > ushort.MaxValue)
        {
            return false;
        }

        serviceClass = (XfsServiceClass)cls;
        index = (int)(magnitude % 100);
        return true;
    }

    /// <summary>
    /// True for the answers a manager gives when it does not accept the version range it was offered (API or SPI too high or too low,
    /// service version too high or too low). -2 and -3 are what some managers return for a version DWORD they cannot read.
    /// </summary>
    public static bool IsVersionError(int code) =>
        code is (int)XfsResultCode.ApiVersionTooHigh or -3 or (int)XfsResultCode.SpiVersionTooHigh or (int)XfsResultCode.SpiVersionTooLow
            or (int)XfsResultCode.ServiceVersionTooHigh or (int)XfsResultCode.ServiceVersionTooLow;

    public static string Describe(int code)
    {
        if (Enum.IsDefined(typeof(XfsResultCode), code))
        {
            return ((XfsResultCode)code).ToString();
        }

        return TryGetClassError(code, out var cls, out var index)
            ? $"ClassError({cls}, {index})"
            : $"Unknown({code})";
    }
}
