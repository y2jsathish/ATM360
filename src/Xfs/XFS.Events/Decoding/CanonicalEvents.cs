using System.Text.Json;
using Atm360.Xfs;

namespace Atm360.Xfs.Events.Decoding;

/// <summary>An XFS event in its vendor-neutral, serialisable form: what monitors, replay and certification all read.</summary>
public sealed record CanonicalEvent(
    string Name,
    XfsServiceClass ServiceClass,
    XfsEventClass EventClass,
    uint EventId,
    DateTimeOffset ReceivedUtc,
    int ResultCode,
    bool Decoded,
    IReadOnlyDictionary<string, string> Fields)
{
    /// <summary>Builds the canonical form. An event without a decoded payload (or with an Unknown one) is kept, flagged as not decoded.</summary>
    public static CanonicalEvent From(XfsEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.Payload is CanonicalPayload p && p.Name != "Unknown")
        {
            return new CanonicalEvent(p.Name, e.ServiceClass, e.EventClass, e.EventId, e.ReceivedUtc, e.ResultCode, true, p.Fields);
        }

        var name = $"{e.ServiceClass}.{e.EventClass}.{e.EventId}";
        var fields = e.Payload is CanonicalPayload u ? u.Fields : new Dictionary<string, string>();
        return new CanonicalEvent(name, e.ServiceClass, e.EventClass, e.EventId, e.ReceivedUtc, e.ResultCode, false, fields);
    }
}

/// <summary>
/// Replay support: canonical events are written one JSON object per line and read back in order, so a capture from a machine can be fed into the
/// monitoring pipeline or a certification run without hardware. A damaged line is reported and skipped, never fatal.
/// </summary>
public static class CanonicalEventLog
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public static string ToLine(CanonicalEvent e) => JsonSerializer.Serialize(e, Options);

    public static async Task WriteAsync(TextWriter writer, IEnumerable<CanonicalEvent> events)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(events);
        foreach (var e in events)
        {
            await writer.WriteLineAsync(ToLine(e)).ConfigureAwait(false);
        }
    }

    /// <summary>Reads a capture. <paramref name="onBadLine"/> receives the 1-based line number of each line that could not be read.</summary>
    public static IEnumerable<CanonicalEvent> Read(TextReader reader, Action<int>? onBadLine = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var number = 0;
        while (reader.ReadLine() is { } line)
        {
            number++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            CanonicalEvent? e = null;
            try
            {
                e = JsonSerializer.Deserialize<CanonicalEvent>(line, Options);
            }
            catch (JsonException)
            {
                // reported below
            }

            if (e is null)
            {
                onBadLine?.Invoke(number);
                continue;
            }

            yield return e;
        }
    }
}
