namespace Atm360.Xfs;

/// <summary>Base of the XFS exception framework. Always carries the operation, result code and error kind.</summary>
public class XfsException : Exception
{
    public XfsException(string message, int resultCode, string operation, XfsErrorKind kind, ushort? serviceHandle = null, Exception? inner = null)
        : base(message, inner)
    {
        ResultCode = resultCode;
        Operation = operation;
        Kind = kind;
        ServiceHandle = serviceHandle;
    }

    public int ResultCode { get; }

    public string Operation { get; }

    public XfsErrorKind Kind { get; }

    public ushort? ServiceHandle { get; }

    public bool IsTransient => Kind == XfsErrorKind.Transient;
}

public sealed class XfsTransientException(string message, int resultCode, string operation, ushort? serviceHandle = null)
    : XfsException(message, resultCode, operation, XfsErrorKind.Transient, serviceHandle);

public sealed class XfsDeviceFaultException(string message, int resultCode, string operation, ushort? serviceHandle = null)
    : XfsException(message, resultCode, operation, XfsErrorKind.DeviceFault, serviceHandle);

public sealed class XfsConfigurationException(string message, int resultCode, string operation, ushort? serviceHandle = null)
    : XfsException(message, resultCode, operation, XfsErrorKind.Configuration, serviceHandle);

public sealed class XfsProtocolException(string message, int resultCode, string operation, ushort? serviceHandle = null)
    : XfsException(message, resultCode, operation, XfsErrorKind.Protocol, serviceHandle);

public sealed class XfsFatalException(string message, int resultCode, string operation, ushort? serviceHandle = null, Exception? inner = null)
    : XfsException(message, resultCode, operation, XfsErrorKind.Fatal, serviceHandle, inner);

public sealed class XfsCancelledException(string message, string operation, ushort? serviceHandle = null)
    : XfsException(message, (int)XfsResultCode.Canceled, operation, XfsErrorKind.Cancelled, serviceHandle);

/// <summary>A native call did not return within its time limit even after cancellation. The session is faulted and must be recycled.</summary>
public sealed class XfsServiceHungException(string operation, ushort? serviceHandle, TimeSpan waited)
    : XfsException($"XFS call '{operation}' did not return within {waited.TotalSeconds:0.#} s; the session is faulted.",
        (int)XfsResultCode.Timeout, operation, XfsErrorKind.Fatal, serviceHandle)
{
    public TimeSpan Waited { get; } = waited;
}

/// <summary>An execute command was refused by policy (monitoring is read-only, Phase 1 decision D7).</summary>
public sealed class XfsCommandNotAllowedException(XfsServiceClass serviceClass, uint command, string reason)
    : XfsException($"XFS execute command {command} on class {serviceClass} refused: {reason}", 0, "Execute", XfsErrorKind.Configuration)
{
    public XfsServiceClass ServiceClass { get; } = serviceClass;

    public uint Command { get; } = command;
}
