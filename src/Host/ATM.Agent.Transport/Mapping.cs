using Atm360.Api.Contracts;
using Atm360.EventProcessing;

namespace Atm360.Agent.Transport;

public static class EventMapper
{
    /// <summary>
    /// The journal's numbers for class, severity (1 to 5) and device state already equal the server's reference tables (a server test compares
    /// the names), so they are sent as they are. Vendor is not sent: the server stamps the vendor it holds for the terminal.
    /// </summary>
    public static IngestEventDto ToDto(AtmEvent e) => new()
    {
        EventId = e.EventId,
        Sequence = e.Sequence,
        OccurredUtc = e.OccurredUtc,
        DeviceId = e.DeviceId,
        DeviceClass = e.DeviceClass?.ToString(),
        EventClass = (int)e.EventClass,
        EventType = e.EventType,
        Severity = e.SeverityValue,
        DeviceState = e.DeviceState is null ? null : (int)e.DeviceState.Value,
        DeviceTimeUtc = null,   // the device reports local time without a zone; converting it needs the ATM's time zone, so it is not guessed
        IsReplay = e.IsReplay,
        CorrelationKey = e.CorrelationKey,
        Attributes = e.Attributes.Count == 0 ? null : new Dictionary<string, string>(e.Attributes),
    };
}
