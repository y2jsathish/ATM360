using Atm360.Xfs;
using Atm360.Xfs.Core;
using Atm360.Xfs.Events;
using Atm360.Xfs.Native;
using Atm360.Xfs.Platform.Negotiation;
using Atm360.Xfs.Platform.Profiles;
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

    public ExplorerXfsHost(IXfsNativeApi native, IXfsMessagePump pump, SafetyAuditLog? audit = null, TimeProvider? time = null, ILoggerFactory? loggers = null, IMemoryProbe? probe = null, IXfsVendorProfile? startProfile = null)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(pump);
        time ??= TimeProvider.System;
        Audit = audit ?? new SafetyAuditLog(time);
        Native = native as ReadOnlyNativeApi ?? new ReadOnlyNativeApi(native, Audit);
        Options = new XfsOptions { AppId = AppId, EnableExecute = false, ExecutePolicy = DenyAllExecutePolicy.Instance, EventMessages = (startProfile ?? Profile).EventMessages, ManagerVersionAttempts = (startProfile ?? Profile).StartUpVersionAttempts };
        Profile = startProfile ?? Profile;
        Dispatcher = new XfsEventDispatcher(new XfsEventDispatcherOptions(), time, loggers?.CreateLogger<XfsEventDispatcher>());
        Pump = pump;
        var decoders = new XfsEventDecoderRegistry();
        var eventProbe = probe ?? MemoryProbes.CreateDefault();
        decoders.SetFallback((scoped in XfsResultView v) => RawEventDecoder.Decode(in v, eventProbe));
        Manager = new XfsManager(Native, pump, Dispatcher, decoders, Options, time, loggers?.CreateLogger<XfsManager>());
        var clock = time;
        Manager.UnrecognisedMessage += m => Dispatcher.TryEnqueue(UnrecognisedMessageInspector.Describe(m, eventProbe, clock.GetUtcNow()));
    }

    public IXfsMessagePump Pump { get; }

    public SafetyAuditLog Audit { get; }

    public IXfsNativeApi Native { get; }

    public XfsOptions Options { get; }

    public XfsEventDispatcher Dispatcher { get; }

    public XfsManager Manager { get; }

    /// <summary>Host over the real msxfs.dll. Throws <see cref="PlatformNotSupportedException"/> off Windows.</summary>
    public static ExplorerXfsHost CreateForWindows(string? xfsDllPath = null, SafetyAuditLog? audit = null, ILoggerFactory? loggers = null, bool messageOnlyWindow = true, IXfsVendorProfile? profile = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The CEN/XFS manager (msxfs.dll) is only available on Windows.");
        }

        if (!string.IsNullOrWhiteSpace(xfsDllPath))
        {
            XfsLibraryResolver.Configure(xfsDllPath);
        }

        return new ExplorerXfsHost(new XfsNativeApi(new XfsNativeOptions { LibraryPath = xfsDllPath }), new Win32MessagePump(messageOnlyWindow), audit, null, loggers, null, profile);
    }

    public ValueTask StartAsync(CancellationToken cancellationToken = default) => Manager.StartAsync(cancellationToken);

    /// <summary>Version range that WFSOpen accepted, per logical name (for the report).</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, string> NegotiatedVersions { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Shared negotiator: remembers which version encoding worked for each logical name.</summary>
    public IXfsVersionNegotiator Negotiator { get; } = new XfsVersionNegotiator();

    /// <summary>The vendor profile whose WFSOpen attempt order is used. Generic until discovery has identified the vendor.</summary>
    public IXfsVendorProfile Profile { get; set; } = XfsVendorProfiles.Generic;

    public async ValueTask<IXfsSession> OpenAsync(string logicalName, DeviceClassId deviceClass, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var result = await Negotiator.NegotiateAsync(logicalName, Profile.OpenVersionAttempts, async (range, ct) =>
            await Manager.OpenSessionAsync(new XfsOpenOptions
            {
                LogicalName = logicalName,
                ServiceClass = (XfsServiceClass)(int)deviceClass,
                OpenTimeout = timeout ?? TimeSpan.FromSeconds(30),
                ServiceVersions = range,
            }, ct).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        NegotiatedVersions[logicalName] = result.Range.ToString();
        return result.Value;
    }

    public ValueTask DisposeAsync() => Manager.DisposeAsync();
}
