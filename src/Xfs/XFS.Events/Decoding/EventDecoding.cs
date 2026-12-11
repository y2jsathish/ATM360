using Atm360.Xfs;

namespace Atm360.Xfs.Events.Decoding;

/// <summary>
/// The vendor-neutral form of a decoded XFS event payload: a stable event name and flat string fields. Flat on purpose: it is easy to log,
/// replay from a file and compare with a capture in certification, and it never holds native memory.
/// </summary>
public sealed record CanonicalPayload(string Name, IReadOnlyDictionary<string, string> Fields);

/// <summary>
/// One event a decoder knows. <see cref="VerifiedAgainstSpec"/> is false until the numeric id has been checked against the CEN/XFS header
/// of the release the machine runs and against a capture from a real machine; the certification report lists every entry that is still false.
/// </summary>
public sealed record XfsEventDescriptor(XfsEventClass EventClass, uint EventId, string Name, bool VerifiedAgainstSpec);

/// <summary>
/// Raw event, then decoder, then canonical payload. A decoder knows one service class (or every class, for system events), lists the events it
/// decodes and turns the native payload into a <see cref="CanonicalPayload"/> while the native result is still alive. It must not block or throw
/// for a short payload: the dispatcher counts a thrown decoder as a failure and delivers the event without a payload.
/// </summary>
public interface IEventDecoder
{
    /// <summary>The service class this decoder is for, or null when it applies to every class (system events).</summary>
    XfsServiceClass? ServiceClass { get; }

    IReadOnlyList<XfsEventDescriptor> Events { get; }

    CanonicalPayload Decode(XfsEventDescriptor descriptor, scoped in XfsResultView result);
}

/// <summary>Payload readers: all offsets follow the packed XFS layout and the pointer size of the running process.</summary>
internal static class PayloadFields
{
    public static IReadOnlyDictionary<string, string> None { get; } = new Dictionary<string, string>();

    public static string Ptr(nint buffer, int offset) => XfsResultView.ReadAnsiString(XfsResultView.ReadPointer(buffer + offset)) ?? string.Empty;

    public static string U16(nint buffer, int offset) => XfsResultView.ReadUInt16(buffer + offset).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string U32(nint buffer, int offset) => XfsResultView.ReadUInt32(buffer + offset).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string I32(nint buffer, int offset) => XfsResultView.ReadInt32(buffer + offset).ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>A decoder defined by a table: each entry names the event and says how to read its fields (or none).</summary>
public abstract class TableEventDecoder : IEventDecoder
{
    private readonly Dictionary<(XfsEventClass, uint), Func<nint, IReadOnlyDictionary<string, string>>?> _readers = [];
    private readonly List<XfsEventDescriptor> _events = [];

    protected TableEventDecoder(XfsServiceClass? serviceClass) => ServiceClass = serviceClass;

    public XfsServiceClass? ServiceClass { get; }

    public IReadOnlyList<XfsEventDescriptor> Events => _events;

    public CanonicalPayload Decode(XfsEventDescriptor descriptor, scoped in XfsResultView result)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var buffer = result.Buffer;
        var reader = _readers.GetValueOrDefault((descriptor.EventClass, descriptor.EventId));
        var fields = reader is null || buffer == 0 ? PayloadFields.None : reader(buffer);
        return new CanonicalPayload(descriptor.Name, fields);
    }

    protected void Add(XfsEventClass eventClass, uint eventId, string name, bool verified, Func<nint, IReadOnlyDictionary<string, string>>? reader = null)
    {
        _events.Add(new XfsEventDescriptor(eventClass, eventId, name, verified));
        _readers[(eventClass, eventId)] = reader;
    }
}

/// <summary>Registers decoders in the shared registry, and turns anything nobody decodes into an explicit Unknown payload.</summary>
public static class EventDecoderRegistration
{
    private static readonly XfsServiceClass[] AllClasses = [.. Enum.GetValues<XfsServiceClass>().Where(c => c != XfsServiceClass.Unknown)];

    public static void Register(this XfsEventDecoderRegistry registry, IEventDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(decoder);
        foreach (var descriptor in decoder.Events)
        {
            var d = descriptor;
            foreach (var cls in decoder.ServiceClass is { } one ? new[] { one } : AllClasses)
            {
                registry.Register(cls, d.EventClass, d.EventId, (scoped in XfsResultView v) => decoder.Decode(d, in v));
            }
        }
    }

    /// <summary>
    /// Events with no decoder get a payload named "Unknown" carrying the numbers that identify them, so they stay visible and countable instead of
    /// disappearing. The native buffer is not interpreted (its layout is not known).
    /// </summary>
    public static void RegisterUnknownEventHandler(this XfsEventDecoderRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.SetFallback((scoped in XfsResultView v) => new CanonicalPayload(
            "Unknown",
            new Dictionary<string, string>
            {
                ["eventId"] = v.CommandOrEventId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["resultCode"] = v.ResultCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["hasBuffer"] = v.Buffer != 0 ? "true" : "false",
            }));
    }
}
