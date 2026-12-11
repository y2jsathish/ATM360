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

    public ExplorerXfsHost(IXfsNativeApi native, IXfsMessagePump pump, SafetyAuditLog? audit = null, TimeProvider? time = null, ILoggerFactory? loggers = null, IMemoryProbe? probe = null)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(pump);
        time ??= TimeProvider.System;
        Audit = audit ?? new SafetyAuditLog(time);
        Native = native as ReadOnlyNativeApi ?? new ReadOnlyNativeApi(native, Audit);
        Options = new XfsOptions { AppId = AppId, EnableExecute = false, ExecutePolicy = DenyAllExecutePolicy.Instance, EventMessages = XfsEventMessageMap.DieboldNixdorfObserved };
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
    public static ExplorerXfsHost CreateForWindows(string? xfsDllPath = null, SafetyAuditLog? audit = null, ILoggerFactory? loggers = null, bool messageOnlyWindow = true)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The CEN/XFS manager (msxfs.dll) is only available on Windows.");
        }

        if (!string.IsNullOrWhiteSpace(xfsDllPath))
        {
            XfsLibraryResolver.Configure(xfsDllPath);
        }

        return new ExplorerXfsHost(new XfsNativeApi(new XfsNativeOptions { LibraryPath = xfsDllPath }), new Win32MessagePump(messageOnlyWindow), audit, null, loggers);
    }

    public ValueTask StartAsync(CancellationToken cancellationToken = default) => Manager.StartAsync(cancellationToken);

    /// <summary>Version range that WFSOpen accepted, per logical name (for the report).</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, string> NegotiatedVersions { get; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly XfsVersionRange Default = new(new XfsVersion(2, 0), new XfsVersion(3, 50));
    private static readonly XfsVersionRange Wide = new(new XfsVersion(1, 0), new XfsVersion(3, 50));

    /// <summary>Ranges tried in order when WFSOpen answers with a version error.</summary>
    internal static readonly XfsVersionRange[] VersionAttempts =
    [
        Default,
        Default with { WordsSwapped = true },
        Wide,
        Wide with { WordsSwapped = true },
    ];

    private static bool IsVersionError(XfsException ex) => ex.ResultCode is -2 or -3 or -44 or -45 or -46 or -47;

    public async ValueTask<IXfsSession> OpenAsync(string logicalName, DeviceClassId deviceClass, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        XfsException? last = null;
        foreach (var range in VersionAttempts)
        {
            try
            {
                var session = await Manager.OpenSessionAsync(new XfsOpenOptions
                {
                    LogicalName = logicalName,
                    ServiceClass = (XfsServiceClass)(int)deviceClass,
                    OpenTimeout = timeout ?? TimeSpan.FromSeconds(30),
                    ServiceVersions = range,
                }, cancellationToken).ConfigureAwait(false);
                NegotiatedVersions[logicalName] = range.ToString();
                return session;
            }
            catch (XfsException ex) when (IsVersionError(ex))
            {
                last = ex;
            }
        }

        throw last!;
    }

    public ValueTask DisposeAsync() => Manager.DisposeAsync();
}
