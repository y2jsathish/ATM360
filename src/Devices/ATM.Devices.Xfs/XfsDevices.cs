using Atm360.Xfs;
using Atm360.Xfs.Events;

namespace Atm360.Devices.Xfs;

/// <summary>Everything a device needs from its surroundings. Built by the adapter, never by callers.</summary>
public sealed record XfsDeviceDependencies(
    DeviceDescriptor Descriptor,
    VendorType Vendor,
    IXfsSession Session,
    IXfsEventSource Events,
    TranslationContext Translation,
    TimeSpan? CallTimeout = null,
    IXfsSession? CashInSession = null,
    bool OwnsSessions = false);

/// <summary>Template for all XFS-backed devices: owns the notification stream and (optionally) the sessions.</summary>
public abstract class XfsDevice<TStatus> : IATMDevice<TStatus>
    where TStatus : DeviceStatusSnapshot
{
    private readonly DeviceNotificationSource _notifications;
    private int _disposed;

    protected XfsDevice(XfsDeviceDependencies deps, DeviceClass expectedClass)
    {
        ArgumentNullException.ThrowIfNull(deps);
        if (deps.Descriptor.DeviceClass != expectedClass)
        {
            throw new ArgumentException($"Descriptor '{deps.Descriptor.DeviceId}' is a {deps.Descriptor.DeviceClass}, expected {expectedClass}.", nameof(deps));
        }

        Deps = deps;
        var handles = new List<ushort> { deps.Session.ServiceHandle };
        if (deps.CashInSession is not null)
        {
            handles.Add(deps.CashInSession.ServiceHandle);
        }

        _notifications = new DeviceNotificationSource(deps.Descriptor, deps.Vendor, deps.Events, handles);
    }

    protected XfsDeviceDependencies Deps { get; }

    protected IXfsSession Session => Deps.Session;

    protected TranslationContext Context => Deps.Translation;

    public DeviceDescriptor Descriptor => Deps.Descriptor;

    public DeviceClass DeviceClass => Deps.Descriptor.DeviceClass;

    public VendorType Vendor => Deps.Vendor;

    public IObservable<DeviceNotification> Notifications => _notifications;

    public abstract Task<TStatus> ReadStatusAsync(CancellationToken cancellationToken = default);

    public async Task<DeviceStatusSnapshot> GetStatusAsync(CancellationToken cancellationToken = default) =>
        await ReadStatusAsync(cancellationToken).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _notifications.Dispose();
        if (Deps.OwnsSessions)
        {
            await Deps.Session.CloseAsync().ConfigureAwait(false);
            if (Deps.CashInSession is not null)
            {
                await Deps.CashInSession.CloseAsync().ConfigureAwait(false);
            }
        }
    }
}

public sealed class XfsCardReader(XfsDeviceDependencies deps) : XfsDevice<CardReaderStatus>(deps, DeviceClass.CardReader), ICardReader
{
    public override Task<CardReaderStatus> ReadStatusAsync(CancellationToken cancellationToken = default) =>
        Session.GetInfoAsync(XfsCategories.Status(XfsServiceClass.Idc), null,
            (scoped in XfsResultView v) => CardReaderTranslator.Translate(v, Context), Deps.CallTimeout, cancellationToken);
}

public sealed class XfsPrinter(XfsDeviceDependencies deps) : XfsDevice<PrinterStatus>(deps, DeviceClass.ReceiptPrinter), IPrinter
{
    public override Task<PrinterStatus> ReadStatusAsync(CancellationToken cancellationToken = default) =>
        Session.GetInfoAsync(XfsCategories.Status(XfsServiceClass.Ptr), null,
            (scoped in XfsResultView v) => PrinterTranslator.Translate(v, Context), Deps.CallTimeout, cancellationToken);
}

public sealed class XfsPinPad(XfsDeviceDependencies deps) : XfsDevice<PinPadStatus>(deps, DeviceClass.PinPad), IPINPad
{
    public override Task<PinPadStatus> ReadStatusAsync(CancellationToken cancellationToken = default) =>
        Session.GetInfoAsync(XfsCategories.Status(XfsServiceClass.Pin), null,
            (scoped in XfsResultView v) => PinPadTranslator.Translate(v, Context), Deps.CallTimeout, cancellationToken);
}

public sealed class XfsSiuDevice(XfsDeviceDependencies deps) : XfsDevice<SiuStatus>(deps, DeviceClass.Siu), ISIUDevice
{
    public override Task<SiuStatus> ReadStatusAsync(CancellationToken cancellationToken = default) =>
        Session.GetInfoAsync(XfsCategories.Status(XfsServiceClass.Siu), null,
            (scoped in XfsResultView v) => SiuTranslator.Translate(v, Context), Deps.CallTimeout, cancellationToken);
}

/// <summary>Shared by dispenser and recycler: the CDM half (status plus cash units).</summary>
internal static class CdmReader
{
    public static async Task<CashDispenserStatus> ReadAsync(IXfsSession session, TranslationContext ctx, TimeSpan? timeout, CancellationToken ct)
    {
        var status = await session.GetInfoAsync(XfsCategories.Status(XfsServiceClass.Cdm), null,
            (scoped in XfsResultView v) => CdmTranslator.TranslateStatus(v, ctx), timeout, ct).ConfigureAwait(false);

        if (!ctx.Layout.DecodeCashUnits)
        {
            return CdmTranslator.WithUnitsUnavailable(status);
        }

        try
        {
            var units = await session.GetInfoAsync(XfsCategories.CdmCashUnitInfo, null,
                (scoped in XfsResultView v) => CdmTranslator.TranslateUnits(v, ctx), timeout, ct).ConfigureAwait(false);
            return CdmTranslator.WithUnits(status, units);
        }
        catch (XfsException ex) when (ex.Kind is XfsErrorKind.Protocol or XfsErrorKind.DeviceFault or XfsErrorKind.Transient)
        {
            // The status itself is good; only the cash list failed. Report that cash is unknown rather than failing the whole read.
            return CdmTranslator.WithUnitsUnavailable(status);
        }
        catch (InvalidDataException)
        {
            return CdmTranslator.WithUnitsUnavailable(status);
        }
    }
}

public sealed class XfsCashDispenser(XfsDeviceDependencies deps) : XfsDevice<CashDispenserStatus>(deps, DeviceClass.CashDispenser), ICashDispenser
{
    public override Task<CashDispenserStatus> ReadStatusAsync(CancellationToken cancellationToken = default) =>
        CdmReader.ReadAsync(Session, Context, Deps.CallTimeout, cancellationToken);

    public async Task<IReadOnlyList<CashUnitSnapshot>> GetCashUnitsAsync(CancellationToken cancellationToken = default) =>
        (await ReadStatusAsync(cancellationToken).ConfigureAwait(false)).Units;
}

/// <summary>
/// A cash-in module (XFS class CIM) on its own logical service. It never sends a CDM category: a CIM service answers InvalidCategory (-19)
/// to the CDM status query, which is exactly the DN200V defect this class exists to prevent.
/// </summary>
public sealed class XfsCashAcceptor(XfsDeviceDependencies deps) : XfsDevice<CashAcceptorStatus>(deps, DeviceClass.CashAcceptor), ICashAcceptor
{
    private readonly CimUnitsReader _units = new();

    public override async Task<CashAcceptorStatus> ReadStatusAsync(CancellationToken cancellationToken = default)
    {
        var status = await Session.GetInfoAsync(XfsCategories.Status(XfsServiceClass.Cim), null,
            (scoped in XfsResultView v) => CimTranslator.TranslateStatus(v, Context), Deps.CallTimeout, cancellationToken).ConfigureAwait(false);
        if (!Context.Policy.Cim.ReadCashUnits)
        {
            return status;
        }

        // The status is good whatever happens next: a failed or refused cash-unit read leaves the units "not reported" (never zero) and keeps the status.
        var read = await _units.ReadAsync(Session, Context, Deps.CallTimeout, cancellationToken).ConfigureAwait(false);
        return status with { CashUnitsReported = read.Reported, Units = read.Units, CashUnitDiagnostics = read.Diagnostics };
    }
}

public sealed class XfsCashRecycler(XfsDeviceDependencies deps) : XfsDevice<CashRecyclerStatus>(deps, DeviceClass.CashRecycler), ICashRecycler
{
    public override async Task<CashRecyclerStatus> ReadStatusAsync(CancellationToken cancellationToken = default)
    {
        var cdm = await CdmReader.ReadAsync(Session, Context, Deps.CallTimeout, cancellationToken).ConfigureAwait(false);
        CimTranslator.CimPart? cim = null;
        if (Deps.CashInSession is { } cimSession)
        {
            try
            {
                cim = await cimSession.GetInfoAsync(XfsCategories.Status(XfsServiceClass.Cim), null,
                    (scoped in XfsResultView v) => CimTranslator.Translate(v, Context), Deps.CallTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (XfsProtocolException ex) when (ex.ResultCode is (int)XfsResultCode.InvalidCategory or (int)XfsResultCode.UnsupportedCategory)
            {
                // The dispense half is good; the accept half does not answer the CIM status category. Say "not reported" (AcceptorReported = false,
                // Acceptor Unknown) instead of failing the dispenser too.
                cim = null;
            }
        }

        return CimTranslator.Compose(cdm, cim);
    }

    public async Task<IReadOnlyList<CashUnitSnapshot>> GetCashUnitsAsync(CancellationToken cancellationToken = default) =>
        (await ReadStatusAsync(cancellationToken).ConfigureAwait(false)).Units;
}
