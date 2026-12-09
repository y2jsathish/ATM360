using System.Globalization;
using Atm360.Api.Contracts;
using Atm360.Server.Data;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

internal static class Mapping
{
    public static DateTimeOffset Utc(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    public static DateTimeOffset? Utc(DateTime? d) => d is null ? null : Utc(d.Value);

    public static AtmSummaryDto ToSummary(AtmCurrentState s) => new(
        s.TerminalId, RefNames.VendorType.Name(s.VendorType), s.Model, s.Branch, s.City, s.Region,
        RefNames.SiteCriticality.Name(s.SiteCriticality), RefNames.ConnectivityState.Name(s.Connectivity), RefNames.OperationalState.Name(s.Operational),
        Utc(s.StatusSinceUtc), s.InMaintenance, s.OverallScore, RefNames.HealthState.Name(s.HealthState), Utc(s.LastSeenUtc), s.BufferedEventCount);

    public static CassetteDto ToDto(CashCassette c) => new(
        c.UnitNumber, RefNames.CassetteType.Name(c.CassetteType), c.CurrencyCode, c.FaceValue, c.NoteCount, c.Capacity, c.LowThreshold, c.HighThreshold,
        c.PercentFull, RefNames.CashState.Name(c.CashState), c.DataQualityFlag, Utc(c.ObservedUtc));

    public static DeviceDto ToDto(AtmDevice d) => new(
        d.LogicalName, RefNames.DeviceClass.Name(d.DeviceClass), d.Manufacturer, d.Model, d.SerialNumber, d.FirmwareVersion,
        d.Status is null ? null : new DeviceStatusDto(RefNames.DeviceState.Name(d.Status.State), RefNames.AlarmState.Name(d.Status.Alarm), d.Status.VendorDetail,
            d.Status.RawXfsStatusCode, d.Status.PaperState?.ToString(CultureInfo.InvariantCulture), d.Status.TamperActive, d.Status.AnyDoorOpen, d.Status.SafeOpen, Utc(d.Status.ObservedUtc)),
        d.Cassettes.OrderBy(c => c.UnitNumber).Select(ToDto).ToList());

    public static HealthDto ToDto(AtmHealth h) => new(
        h.OverallScore, RefNames.HealthState.Name(h.HealthState), h.DeviceScore, h.CashScore, h.NetworkScore, h.ServiceScore, h.OsScore, h.SecurityScore,
        h.AlgorithmVersion, Utc(h.CalculatedUtc));

    public static string EncodeCursor(DateTime occurred, long seq) =>
        Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{occurred.Ticks}:{seq}")).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static bool TryDecodeCursor(string? cursor, out DateTime occurred, out long seq)
    {
        occurred = default;
        seq = 0;
        if (string.IsNullOrEmpty(cursor) || cursor.Length > 64)
        {
            return false;
        }

        try
        {
            var b64 = cursor.Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + ((4 - (b64.Length % 4)) % 4), '=');
            var parts = System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(b64)).Split(':');
            if (parts.Length != 2 || !long.TryParse(parts[0], out var ticks) || !long.TryParse(parts[1], out seq) || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            {
                return false;
            }

            occurred = new DateTime(ticks, DateTimeKind.Utc);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static (int Page, int Size) Page(int? page, int? size, PagingOptions o) =>
        (Math.Max(1, page ?? 1), Math.Clamp(size ?? o.DefaultPageSize, 1, o.MaxPageSize));
}
