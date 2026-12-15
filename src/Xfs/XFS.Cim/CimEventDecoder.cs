using System.Globalization;
using Atm360.Xfs.Events;
using Atm360.Xfs.Events.Decoding;

namespace Atm360.Xfs.Cim;

/// <summary>
/// Decodes the CIM events whose id AND payload layout were read from CWA 16926-15:2022 (section 7 and the header listing). Events not listed here are
/// not guessed at: they reach the pipeline as "Unknown" with their raw ids, the readable payload size and a short hex prefix, so nothing is lost.
/// Classes follow the event names: SRVE = service, USRE = user, EXEE = execute.
/// <list type="bullet">
/// <item>1301 WFS_SRVE_CIM_SAFEDOOROPEN and 1302 WFS_SRVE_CIM_SAFEDOORCLOSED: no payload.</item>
/// <item>1303 WFS_USRE_CIM_CASHUNITTHRESHOLD and 1304 WFS_SRVE_CIM_CASHUNITINFOCHANGED: LPWFSCIMCASHIN (lpBuffer is the WFSCIMCASHIN).</item>
/// <item>1308 WFS_SRVE_CIM_COUNTS_CHANGED: LPWFSCIMCOUNTSCHANGED {USHORT usCount; LPUSHORT lpusCUNumList}.</item>
/// <item>1318 WFS_SRVE_CIM_DEVICEPOSITION: LPWFSCIMDEVICEPOSITION {WORD wPosition}. Marked NOT verified: the one 1318 event seen on a DN200V had a 3240-byte payload that this layout does not explain.</item>
/// </list>
/// The decoder reads native memory only through <see cref="INativeMemory"/> and only as far as it is confirmed readable.
/// </summary>
public sealed class CimEventDecoder : IEventDecoder
{
    public const int RawPrefixBytes = 32;

    private readonly INativeMemory _memory;
    private readonly CimCashUnitDecoder _units;
    private readonly List<XfsEventDescriptor> _events =
    [
        new(XfsEventClass.Service, CimIds.SrveSafeDoorOpen, "Cim.SafeDoorOpen", true),
        new(XfsEventClass.Service, CimIds.SrveSafeDoorClosed, "Cim.SafeDoorClosed", true),
        new(XfsEventClass.User, CimIds.UsreCashUnitThreshold, "Cim.CashUnitThreshold", true),
        new(XfsEventClass.Service, CimIds.SrveCashUnitInfoChanged, "Cim.CashUnitInfoChanged", true),
        new(XfsEventClass.Service, CimIds.SrveCountsChanged, "Cim.CountsChanged", true),
        new(XfsEventClass.Service, CimIds.SrveDevicePosition, "Cim.DevicePosition", false),
    ];

    public CimEventDecoder(INativeMemory memory)
    {
        ArgumentNullException.ThrowIfNull(memory);
        _memory = memory;
        _units = new CimCashUnitDecoder(memory);
    }

    public XfsServiceClass? ServiceClass => XfsServiceClass.Cim;

    public IReadOnlyList<XfsEventDescriptor> Events => _events;

    public CanonicalPayload Decode(XfsEventDescriptor descriptor, scoped in XfsResultView result)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var buffer = result.Buffer;
        var eventId = result.CommandOrEventId;
        try
        {
            return descriptor.EventId switch
            {
                CimIds.SrveSafeDoorOpen or CimIds.SrveSafeDoorClosed => new CanonicalPayload(descriptor.Name, new Dictionary<string, string>()),
                CimIds.UsreCashUnitThreshold or CimIds.SrveCashUnitInfoChanged => DecodeCashUnit(descriptor, buffer, eventId, result.ResultCode),
                CimIds.SrveCountsChanged => DecodeCountsChanged(descriptor, buffer, eventId, result.ResultCode),
                CimIds.SrveDevicePosition => DecodeDevicePosition(descriptor, buffer, eventId, result.ResultCode),
                _ => Unknown(eventId, result.ResultCode, buffer, "no decoder for this event id"),
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OverflowException)
        {
            return Unknown(eventId, result.ResultCode, buffer, $"decoder error: {ex.GetType().Name}");
        }
    }

    /// <summary>The payload used for any CIM event this decoder does not decode, or cannot decode safely: raw ids and a bounded readable prefix.</summary>
    public CanonicalPayload Unknown(uint eventId, int resultCode, nint buffer, string reason)
    {
        var fields = new Dictionary<string, string>
        {
            ["eventId"] = eventId.ToString(CultureInfo.InvariantCulture),
            ["resultCode"] = resultCode.ToString(CultureInfo.InvariantCulture),
            ["hasBuffer"] = buffer != 0 ? "true" : "false",
            ["reason"] = reason,
        };
        if (buffer != 0)
        {
            var readable = _memory.ReadableBytes(buffer, 4096);
            fields["readableBytes"] = readable.ToString(CultureInfo.InvariantCulture);
            var take = Math.Min(readable, RawPrefixBytes);
            if (take > 0)
            {
                var bytes = new byte[take];
                _memory.Copy(buffer, bytes, take);
                fields["rawPrefixHex"] = Convert.ToHexString(bytes);
            }
        }

        return new CanonicalPayload("Unknown", fields);
    }

    private CanonicalPayload DecodeCashUnit(XfsEventDescriptor d, nint buffer, uint eventId, int resultCode)
    {
        // lpBuffer of the event IS the lpCashUnit structure (as lpBuffer of the 1303 result is the WFSCIMCASHINFO), not a pointer to it.
        var diagnostics = new List<string>();
        var unit = _units.DecodeUnit(buffer, "$.lpCashUnit", diagnostics);
        if (unit is null || !unit.Plausible)
        {
            return Unknown(eventId, resultCode, buffer, unit is null ? $"lpCashUnit not decodable: {string.Join(" ", diagnostics)}" : $"lpCashUnit failed plausibility: {string.Join(" ", unit.Diagnostics)}");
        }

        var fields = new Dictionary<string, string>
        {
            ["logicalNumber"] = unit.Number.ToString(CultureInfo.InvariantCulture),
            ["physicalUnitId"] = unit.UnitId,
            ["statusRaw"] = unit.Status.ToString(CultureInfo.InvariantCulture),
            ["typeRaw"] = unit.FwType.ToString(CultureInfo.InvariantCulture),
        };
        if (CimLabels.Status(unit.Status) is { } status)
        {
            fields["status"] = status;
        }

        if (CimLabels.Type(unit.FwType) is { } type)
        {
            fields["type"] = type;
        }

        // the same spec-sourced null rules as the cash-unit reader: no denomination when ulValues is 0, no item count for NOVAL or retract units
        if (unit.CurrencyId.Length == 3)
        {
            fields["currency"] = unit.CurrencyId;
        }

        if (unit.Values > 0)
        {
            fields["denomination"] = unit.Values.ToString(CultureInfo.InvariantCulture);
        }

        if (unit.Status != 7 && unit.FwType != 4)
        {
            fields["noteCount"] = unit.Count.ToString(CultureInfo.InvariantCulture);
        }

        return new CanonicalPayload(d.Name, fields);
    }

    private CanonicalPayload DecodeCountsChanged(XfsEventDescriptor d, nint buffer, uint eventId, int resultCode)
    {
        var p = _memory.PointerSize;
        var size = 2 + p;
        if (_memory.ReadableBytes(buffer, size) < size)
        {
            return Unknown(eventId, resultCode, buffer, "WFSCIMCOUNTSCHANGED is not readable");
        }

        var raw = new byte[size];
        _memory.Copy(buffer, raw, size);
        var count = BitConverter.ToUInt16(raw, 0);
        var listPointer = p == 4 ? (nint)BitConverter.ToUInt32(raw, 2) : (nint)BitConverter.ToInt64(raw, 2);
        var fields = new Dictionary<string, string> { ["count"] = count.ToString(CultureInfo.InvariantCulture) };
        if (count == 0)
        {
            fields["unitNumbers"] = string.Empty;
            return new CanonicalPayload(d.Name, fields);
        }

        const int Max = 64;
        var take = Math.Min((int)count, Max);
        if (listPointer == 0 || _memory.ReadableBytes(listPointer, take * 2) < take * 2)
        {
            return Unknown(eventId, resultCode, buffer, "lpusCUNumList is not readable");
        }

        var list = new byte[take * 2];
        _memory.Copy(listPointer, list, list.Length);
        var numbers = new List<string>(take);
        for (var i = 0; i < take; i++)
        {
            numbers.Add(BitConverter.ToUInt16(list, i * 2).ToString(CultureInfo.InvariantCulture));
        }

        fields["unitNumbers"] = string.Join(',', numbers);
        if (count > Max)
        {
            fields["unitNumbersTruncated"] = "true";
        }

        return new CanonicalPayload(d.Name, fields);
    }

    private CanonicalPayload DecodeDevicePosition(XfsEventDescriptor d, nint buffer, uint eventId, int resultCode)
    {
        if (_memory.ReadableBytes(buffer, 2) < 2)
        {
            return Unknown(eventId, resultCode, buffer, "WFSCIMDEVICEPOSITION is not readable");
        }

        var raw = new byte[2];
        _memory.Copy(buffer, raw, 2);
        var position = BitConverter.ToUInt16(raw, 0);
        var readable = _memory.ReadableBytes(buffer, 4096);

        // WFS_CIM_DEVICEINPOSITION 0, DEVICENOTINPOSITION 1, DEVICEPOSUNKNOWN 2 (header listing). A payload that is much larger than one WORD, or a value outside
        // the three, is not this structure: keep it raw instead of reporting a position the device did not give.
        var label = position switch { 0 => "DEVICEINPOSITION", 1 => "DEVICENOTINPOSITION", 2 => "DEVICEPOSUNKNOWN", _ => null };
        if (label is null || readable > 64)
        {
            return Unknown(eventId, resultCode, buffer, $"payload does not match WFSCIMDEVICEPOSITION (first WORD {position}, {readable} readable bytes)");
        }

        return new CanonicalPayload(d.Name, new Dictionary<string, string> { ["positionRaw"] = position.ToString(CultureInfo.InvariantCulture), ["position"] = label });
    }
}

public static class CimEventRegistration
{
    /// <summary>
    /// Registers the CIM event decoder and wraps the registry's fallback so that any other CIM event id (1300..1399) is delivered "Unknown" with its raw id, its
    /// readable payload size and a short hex prefix instead of only the three bare numbers. Everything else still goes to the previous fallback.
    /// </summary>
    public static CimEventDecoder RegisterCimEvents(this XfsEventDecoderRegistry registry, INativeMemory memory)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(memory);
        var decoder = new CimEventDecoder(memory);
        registry.Register(decoder);
        var previous = registry.Fallback;
        registry.SetFallback((scoped in XfsResultView v) =>
        {
            var id = v.CommandOrEventId;
            if (id is >= 1300 and < 1400)
            {
                return decoder.Unknown(id, v.ResultCode, v.Buffer, "no decoder for this CIM event id");
            }

            return previous is null ? null : previous(in v);
        });
        return decoder;
    }
}
