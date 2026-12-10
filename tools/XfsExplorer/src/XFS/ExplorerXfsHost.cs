using Atm360.Xfs;
using Atm360.Xfs.Core;
using Atm360.Xfs.Events;
using Atm360.Xfs.Native;
using Atm360.XfsExplorer.Core;
using Microsoft.Extensions.Logging;

namespace Atm360.XfsExplorer.XFS;

/// <summary>
/// Owns the XFS manager for the Explorer. The manager only ever sees the <see cref="ReadOnlyNativeApi"/> decorator, and the
/// execute switches of the shared framework are left off (<c>EnableExecute = false</c>, deny-all policy): two independent gates.
/// </summary>
public sealed class ExplorerXfsHost : IAsyncDisposable
{
    public const string AppId = "ATM360.XfsExplorer";

    public ExplorerXfsHost(IXfsNativeApi native, IXfsMessagePump pump, SafetyAuditLog? audit = null, TimeProvider? time = null, ILoggerFactory? loggers = null)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(pump);
        time ??= TimeProvider.System;
        Audit = audit ?? new SafetyAuditLog(time);
        Native = native as ReadOnlyNativeApi ?? new ReadOnlyNativeApi(native, Audit);
        Options = new XfsOptions { AppId = AppId, EnableExecute = false, ExecutePolicy = DenyAllExecutePolicy.Instance };
        Dispatcher = new XfsEventDispatcher(new XfsEventDispatcherOptions(), time, loggers?.CreateLogger<XfsEventDispatcher>());
        Manager = new XfsManager(Native, pump, Dispatcher, new XfsEventDecoderRegistry(), Options, time, loggers?.CreateLogger<XfsManager>());
    }

    public SafetyAuditLog Audit { get; }

    public IXfsNativeApi Native { get; }

    public XfsOptions Options { get; }

    public XfsEventDispatcher Dispatcher { get; }

    public XfsManager Manager { get; }

    /// <summary>Host over the real msxfs.dll. Throws <see cref="PlatformNotSupportedException"/> off Windows.</summary>
    public static ExplorerXfsHost CreateForWindows(string? xfsDllPath = null, SafetyAuditLog? audit = null, ILoggerFactory? loggers = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The CEN/XFS manager (msxfs.dll) is only available on Windows.");
        }

        if (!string.IsNullOrWhiteSpace(xfsDllPath))
        {
            XfsLibraryResolver.Configure(xfsDllPath);
        }

        return new ExplorerXfsHost(new XfsNativeApi(new XfsNativeOptions { LibraryPath = xfsDllPath }), new Win32MessagePump(), audit, null, loggers);
    }

    public ValueTask StartAsync(CancellationToken cancellationToken = default) => Manager.StartAsync(cancellationToken);

    public ValueTask<IXfsSession> OpenAsync(string logicalName, DeviceClassId deviceClass, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        Manager.OpenSessionAsync(new XfsOpenOptions
        {
            LogicalName = logicalName,
            ServiceClass = (XfsServiceClass)(int)deviceClass,
            OpenTimeout = timeout ?? TimeSpan.FromSeconds(30),
        }, cancellationToken);

    public ValueTask DisposeAsync() => Manager.DisposeAsync();
}
