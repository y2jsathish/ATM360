using Atm360.Xfs;

namespace Atm360.Xfs.Events.Decoding;

/// <summary>
/// System events (WFS_SYSE_*): the ids are the standard ones already used by <see cref="XfsSystemEventIds"/> and are the same for every class and
/// vendor. Payload layouts: WFSDEVSTATUS (physical name, workstation name, state) and WFSHWERROR (logical, physical, workstation, app id, action,
/// size, description pointer), packed, with pointers the size of the running process.
/// </summary>
public sealed class SystemEventDecoder : TableEventDecoder
{
    public SystemEventDecoder()
        : base(null)
    {
        var p = nint.Size;
        Add(XfsEventClass.System, XfsSystemEventIds.DeviceStatus, "System.DeviceStatus", true,
            b => new Dictionary<string, string> { ["physicalName"] = PayloadFields.Ptr(b, 0), ["workstation"] = PayloadFields.Ptr(b, p), ["state"] = PayloadFields.U32(b, 2 * p) });
        foreach (var (id, name) in new[] { (XfsSystemEventIds.HardwareError, "System.HardwareError"), (XfsSystemEventIds.SoftwareError, "System.SoftwareError"), (XfsSystemEventIds.UserError, "System.UserError") })
        {
            Add(XfsEventClass.System, id, name, true, b => new Dictionary<string, string>
            {
                ["logicalName"] = PayloadFields.Ptr(b, 0),
                ["physicalName"] = PayloadFields.Ptr(b, p),
                ["workstation"] = PayloadFields.Ptr(b, 2 * p),
                ["appId"] = PayloadFields.Ptr(b, 3 * p),
                ["action"] = PayloadFields.U32(b, 4 * p),
                ["size"] = PayloadFields.U32(b, (4 * p) + 4),
            });
        }

        Add(XfsEventClass.System, XfsSystemEventIds.UndeliverableMessage, "System.UndeliverableMessage", true);
        Add(XfsEventClass.System, XfsSystemEventIds.VersionError, "System.VersionError", true);
        Add(XfsEventClass.System, XfsSystemEventIds.ApplicationDisconnect, "System.ApplicationDisconnect", true);
        Add(XfsEventClass.System, XfsSystemEventIds.LockRequested, "System.LockRequested", true);
        Add(XfsEventClass.System, XfsSystemEventIds.FraudAttempt, "System.FraudAttempt", true);
    }
}

/// <summary>
/// Class-specific events. The numeric ids below are the CEN/XFS 3.x values as recalled when this was written; they have NOT been checked against
/// the specification header and NOT against a capture from a machine. Every entry is therefore marked unverified, the Agent registers these
/// decoders only when <c>Xfs:Events:ClassDecoders</c> is true, and the certification report lists them. A wrong id costs a wrong label; an
/// id that is simply absent costs an Unknown event. Verify on the lab machine before turning them on.
/// </summary>
public sealed class IdcEventDecoder : TableEventDecoder
{
    public IdcEventDecoder()
        : base(XfsServiceClass.Idc)
    {
        Add(XfsEventClass.Execute, 201, "Idc.InvalidTrackData", false);
        Add(XfsEventClass.Execute, 203, "Idc.MediaInserted", false);
        Add(XfsEventClass.Service, 204, "Idc.MediaRemoved", false);
        Add(XfsEventClass.Service, 205, "Idc.CardAction", false, b => new Dictionary<string, string> { ["action"] = PayloadFields.U16(b, 0) });
        Add(XfsEventClass.User, 206, "Idc.RetainBinThreshold", false, b => new Dictionary<string, string> { ["threshold"] = PayloadFields.U16(b, 0) });
        Add(XfsEventClass.Service, 208, "Idc.MediaDetected", false);
    }
}

public sealed class CdmEventDecoder : TableEventDecoder
{
    public CdmEventDecoder()
        : base(XfsServiceClass.Cdm)
    {
        Add(XfsEventClass.User, 301, "Cdm.CashUnitThreshold", false, b => new Dictionary<string, string> { ["unitNumber"] = PayloadFields.U16(b, 0) });
        Add(XfsEventClass.Service, 302, "Cdm.CashUnitInfoChanged", false);
        Add(XfsEventClass.Service, 303, "Cdm.TellerInfoChanged", false);
        Add(XfsEventClass.Service, 305, "Cdm.ItemsTaken", false);
        Add(XfsEventClass.Service, 306, "Cdm.CountsChanged", false);
        Add(XfsEventClass.Service, 307, "Cdm.ItemsPresented", false);
        Add(XfsEventClass.Service, 308, "Cdm.ItemsInserted", false);
    }
}

public sealed class PtrEventDecoder : TableEventDecoder
{
    public PtrEventDecoder()
        : base(XfsServiceClass.Ptr)
    {
        Add(XfsEventClass.Service, 101, "Ptr.NoMedia", false);
        Add(XfsEventClass.Service, 102, "Ptr.MediaTaken", false);
        Add(XfsEventClass.User, 103, "Ptr.TonerThreshold", false, b => new Dictionary<string, string> { ["level"] = PayloadFields.U16(b, 0) });
        Add(XfsEventClass.User, 105, "Ptr.PaperThreshold", false, b => new Dictionary<string, string> { ["level"] = PayloadFields.U16(b, 0) });
    }
}

public sealed class PinEventDecoder : TableEventDecoder
{
    public PinEventDecoder()
        : base(XfsServiceClass.Pin)
    {
        // The key event carries the pressed key; the digit is read but the event is never logged with it by the Agent (PIN entry must not be recorded).
        Add(XfsEventClass.Execute, 401, "Pin.Key", false, b => new Dictionary<string, string> { ["completion"] = PayloadFields.I32(b, 4) });
        Add(XfsEventClass.Service, 402, "Pin.IllegalKeyAccess", false);
    }
}

public sealed class SiuEventDecoder : TableEventDecoder
{
    public SiuEventDecoder()
        : base(XfsServiceClass.Siu)
    {
        Add(XfsEventClass.Service, 801, "Siu.PortStatus", false, b => new Dictionary<string, string>
        {
            ["portType"] = PayloadFields.U16(b, 0),
            ["portIndex"] = PayloadFields.U16(b, 2),
            ["portStatus"] = PayloadFields.U16(b, 4),
        });
    }
}

/// <summary>The decoder set the platform offers. System and unknown handling are safe to enable everywhere; class decoders are opt in (see <see cref="IdcEventDecoder"/>).</summary>
public static class StandardEventDecoders
{
    public static IReadOnlyList<IEventDecoder> SystemDecoders { get; } = [new SystemEventDecoder()];

    public static IReadOnlyList<IEventDecoder> ClassDecoders { get; } = [new IdcEventDecoder(), new CdmEventDecoder(), new PtrEventDecoder(), new PinEventDecoder(), new SiuEventDecoder()];

    public static void RegisterSystemAndUnknown(XfsEventDecoderRegistry registry)
    {
        foreach (var d in SystemDecoders)
        {
            registry.Register(d);
        }

        registry.RegisterUnknownEventHandler();
    }

    public static void RegisterClassDecoders(XfsEventDecoderRegistry registry)
    {
        foreach (var d in ClassDecoders)
        {
            registry.Register(d);
        }
    }

    /// <summary>Every decoder entry that has not been verified against the specification and a capture: input for the certification report.</summary>
    public static IReadOnlyList<(string Decoder, XfsEventDescriptor Event)> Unverified() =>
        [.. SystemDecoders.Concat(ClassDecoders).SelectMany(d => d.Events.Where(e => !e.VerifiedAgainstSpec).Select(e => (d.GetType().Name, e)))];
}
