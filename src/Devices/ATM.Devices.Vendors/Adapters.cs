using System.Text.RegularExpressions;
using Atm360.Devices.Xfs;
using Atm360.Xfs;
using Atm360.Xfs.Events;
using Microsoft.Extensions.Options;

namespace Atm360.Devices.Vendors;

/// <summary>
/// One vendor's way of turning XFS into the common device model (Adapter pattern). Everything standard is shared;
/// a vendor contributes its detection rule and its extension-data strategy through its <see cref="VendorProfile"/>.
/// </summary>
public interface IVendorAdapter
{
    VendorType Vendor { get; }

    string DisplayName { get; }

    /// <summary>True when the service provider's version descriptions identify this vendor.</summary>
    bool Matches(XfsVersionInfo? service, XfsVersionInfo? spi);

    /// <summary>Builds the device for an already opened session. <paramref name="cashIn"/> is used by recyclers only.</summary>
    IATMDevice CreateDevice(DeviceDescriptor descriptor, IXfsSession session, IXfsSession? cashIn, IXfsEventSource events, bool ownsSessions);
}

public abstract class VendorAdapterBase : IVendorAdapter
{
    private readonly TranslationContext _context;
    private readonly TimeSpan? _callTimeout;
    private readonly IReadOnlyList<Regex> _tokens;

    protected VendorAdapterBase(VendorType vendor, IOptions<VendorAdapterOptions> options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var o = options.Value;
        if (!o.Profiles.TryGetValue(vendor, out var profile))
        {
            throw new InvalidOperationException($"No vendor profile is configured for {vendor}.");
        }

        Vendor = vendor;
        DisplayName = profile.DisplayName;
        _callTimeout = o.CallTimeout;
        _tokens = [.. profile.DetectionTokens.Select(t => new Regex($@"\b{Regex.Escape(t)}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)))];
        IVendorExtrasStrategy extras = profile.ExtraSignalRules.Count == 0 ? NullVendorExtrasStrategy.Instance : new AliasMapExtrasStrategy(profile.ExtraSignalRules);
        _context = new TranslationContext(vendor, extras, o.Policy, o.Layout, time ?? TimeProvider.System, null, o.NativeMemory);
    }

    public VendorType Vendor { get; }

    public string DisplayName { get; }

    public bool Matches(XfsVersionInfo? service, XfsVersionInfo? spi)
    {
        if (_tokens.Count == 0)
        {
            return false;
        }

        var text = $"{service?.Description} {spi?.Description}";
        return _tokens.Any(t => t.IsMatch(text));
    }

    public IATMDevice CreateDevice(DeviceDescriptor descriptor, IXfsSession session, IXfsSession? cashIn, IXfsEventSource events, bool ownsSessions)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(events);
        var deps = new XfsDeviceDependencies(descriptor, Vendor, session, events, _context, _callTimeout, cashIn, ownsSessions);
        return Build(deps);
    }

    /// <summary>Extension point: a vendor that needs a different device implementation for a class overrides this.</summary>
    protected virtual IATMDevice Build(XfsDeviceDependencies deps) => deps.Descriptor.DeviceClass switch
    {
        DeviceClass.CardReader => new XfsCardReader(deps),
        DeviceClass.CashDispenser => new XfsCashDispenser(deps),
        DeviceClass.CashRecycler => new XfsCashRecycler(deps),
        DeviceClass.CashAcceptor => new XfsCashAcceptor(deps),
        DeviceClass.ReceiptPrinter => new XfsPrinter(deps),
        DeviceClass.PinPad => new XfsPinPad(deps),
        DeviceClass.Siu => new XfsSiuDevice(deps),
        _ => throw new NotSupportedException($"Device class {deps.Descriptor.DeviceClass} is not monitored."),
    };
}

public sealed class DNAdapter(IOptions<VendorAdapterOptions> options, TimeProvider? time = null)
    : VendorAdapterBase(VendorType.DieboldNixdorf, options, time);

public sealed class NCRAdapter(IOptions<VendorAdapterOptions> options, TimeProvider? time = null)
    : VendorAdapterBase(VendorType.NCR, options, time);

public sealed class HyosungAdapter(IOptions<VendorAdapterOptions> options, TimeProvider? time = null)
    : VendorAdapterBase(VendorType.Hyosung, options, time);

public sealed class GRGAdapter(IOptions<VendorAdapterOptions> options, TimeProvider? time = null)
    : VendorAdapterBase(VendorType.GRG, options, time);

public sealed class OKIAdapter(IOptions<VendorAdapterOptions> options, TimeProvider? time = null)
    : VendorAdapterBase(VendorType.OKI, options, time);

/// <summary>Standards-only behaviour, used when the vendor is unknown or ambiguous.</summary>
public sealed class GenericXfsAdapter(IOptions<VendorAdapterOptions> options, TimeProvider? time = null)
    : VendorAdapterBase(VendorType.GenericXfs, options, time);
