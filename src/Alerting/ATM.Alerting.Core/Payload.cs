using System.Text;
using System.Text.Json;

namespace Atm360.Alerting;

/// <summary>What a notification says. Identifiers, state and times only: no cardholder data, no free text from devices.</summary>
public sealed record NotificationPayload(
    string Kind,
    byte Level,
    Guid AlertUid,
    string TerminalId,
    string Region,
    string AlertType,
    string Title,
    string Severity,
    string State,
    int OccurrenceCount,
    DateTime FirstSeenUtc,
    DateTime LastSeenUtc,
    string? Note);

public static class PayloadCodec
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Serialize(NotificationPayload p) => JsonSerializer.Serialize(p, Json);

    public static NotificationPayload? Deserialize(string json) => JsonSerializer.Deserialize<NotificationPayload>(json, Json);

    public static string Subject(NotificationPayload p)
    {
        var verb = p.Kind switch
        {
            NotificationKinds.Resolved => "Resolved",
            NotificationKinds.Escalated => $"ESCALATED (level {p.Level})",
            NotificationKinds.Released => "Active again",
            _ => p.Severity,
        };
        return $"[ATM360] {verb}: {p.Title} - {p.TerminalId}";
    }

    public static string Body(NotificationPayload p)
    {
        var b = new StringBuilder();
        b.AppendLine(Subject(p));
        b.AppendLine();
        b.AppendLine($"ATM:         {p.TerminalId} ({p.Region})");
        b.AppendLine($"Alert:       {p.AlertType}, {p.Severity}, {p.State}");
        b.AppendLine($"First seen:  {p.FirstSeenUtc:yyyy-MM-dd HH:mm:ss} UTC");
        b.AppendLine($"Last seen:   {p.LastSeenUtc:yyyy-MM-dd HH:mm:ss} UTC");
        b.AppendLine($"Occurrences: {p.OccurrenceCount}");
        if (!string.IsNullOrWhiteSpace(p.Note))
        {
            b.AppendLine($"Note:        {p.Note}");
        }

        b.AppendLine();
        b.AppendLine($"Alert id: {p.AlertUid}");
        return b.ToString();
    }
}
