using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Atm360.Devices;
using Atm360.Devices.Xfs;
using Atm360.Xfs;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.XFS;

/// <summary>
/// WFSGetInfo status explorer. For each read it keeps the raw WFSRESULT header and payload bytes next to the parsed view, so a vendor
/// dispute can be argued from the bytes. Uses the same translators the ATM360 Agent uses, so what the Explorer shows is what the Agent would see.
/// </summary>
public sealed class StatusReader(IMemoryProbe? probe = null, TranslationContext? context = null, TimeProvider? time = null)
{
    public const uint CdmCashUnitInfoCategory = 303;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IMemoryProbe _probe = probe ?? MemoryProbes.CreateDefault();

    /// <summary>The memory probe raw captures are bounded by; shared with the CIM cash-unit capture.</summary>
    public IMemoryProbe Probe => _probe;
    private TranslationContext _context = context ?? TranslationContext.Generic;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Selects the vendor-specific status decoding (for example Diebold Nixdorf card reader codes). The Agent does the same.</summary>
    public void UseVendor(Atm360.Devices.VendorType vendor) => _context = _context with { Vendor = vendor };

    public Task<StatusCapture> ReadStatusAsync(IXfsSession session, DeviceClassId deviceClass, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        ReadAsync(session, deviceClass, DeviceClasses.StatusCategory(deviceClass), timeout, cancellationToken);

    /// <summary>CDM cash unit list (WFS_INF_CDM_CASH_UNIT_INFO).</summary>
    public Task<StatusCapture> ReadCashUnitsAsync(IXfsSession session, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        ReadAsync(session, DeviceClassId.Cdm, CdmCashUnitInfoCategory, timeout, cancellationToken);

    private async Task<StatusCapture> ReadAsync(IXfsSession session, DeviceClassId deviceClass, uint category, TimeSpan? timeout, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var at = _time.GetUtcNow();
        var probe = _probe;
        var context = _context;
        try
        {
            var captured = await session.GetInfoAsync(category, null, (scoped in XfsResultView v) =>
            {
                var raw = RawCapture.Capture(v, probe);
                object? parsed = null;
                string? parseError = null;
                try
                {
                    parsed = Parse(v, deviceClass, category, context);
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or NotSupportedException or InvalidOperationException)
                {
                    parseError = ex.Message;
                }

                return new Decoded(raw, parsed, parseError);
            }, timeout, ct).ConfigureAwait(false);

            var json = captured.Parsed is null ? null : JsonSerializer.Serialize(captured.Parsed, captured.Parsed.GetType(), JsonOptions);
            var fields = Flatten(captured.Parsed);
            if (captured.ParseError is not null)
            {
                fields["parseError"] = captured.ParseError;
            }

            return new StatusCapture(at, session.LogicalName, deviceClass, category, started.ElapsedMilliseconds, true, captured.Raw.ResultCode,
                captured.ParseError, captured.Raw, json, fields, ColorOf(captured.Parsed, captured.ParseError));
        }
        catch (XfsException ex)
        {
            return Failure(session, deviceClass, category, at, started, ex.ResultCode, $"{ex.Operation}: {ex.Message}");
        }
        catch (TimeoutException ex)
        {
            return Failure(session, deviceClass, category, at, started, null, ex.Message);
        }
    }

    private static StatusCapture Failure(IXfsSession session, DeviceClassId cls, uint category, DateTimeOffset at, Stopwatch sw, int? code, string text) =>
        new(at, session.LogicalName, cls, category, sw.ElapsedMilliseconds, false, code, text, null, null,
            new Dictionary<string, string> { ["error"] = text }, HealthColor.Red);

    private static object? Parse(scoped in XfsResultView v, DeviceClassId cls, uint category, TranslationContext ctx)
    {
        if (category == CdmCashUnitInfoCategory)
        {
            return CdmTranslator.TranslateUnits(v, ctx);
        }

        return cls switch
        {
            DeviceClassId.Cdm => CdmTranslator.TranslateStatus(v, ctx),
            DeviceClassId.Idc => CardReaderTranslator.Translate(v, ctx),
            DeviceClassId.Ptr => PrinterTranslator.Translate(v, ctx),
            DeviceClassId.Pin => PinPadTranslator.Translate(v, ctx),
            DeviceClassId.Siu => SiuTranslator.Translate(v, ctx),
            DeviceClassId.Cim => CimTranslator.Translate(v, ctx),
            _ => null, // no translator for this class: the raw bytes are still captured
        };
    }

    internal static Dictionary<string, string> Flatten(object? parsed)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        switch (parsed)
        {
            case DeviceStatusSnapshot s:
                fields["deviceState"] = s.State.ToString();
                fields["rawDeviceCode"] = s.RawDeviceCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
                fields["signals"] = s.Signals.Count == 0 ? "(none)" : string.Join(", ", s.Signals);
                foreach (var (k, val) in s.VendorExtras)
                {
                    fields["extra." + k] = val;
                }

                break;
            case IReadOnlyList<CashUnitSnapshot> units:
                fields["unitCount"] = units.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                break;
        }

        return fields;
    }

    internal static HealthColor ColorOf(object? parsed, string? parseError)
    {
        if (parsed is null)
        {
            return parseError is null ? HealthColor.Gray : HealthColor.Amber;
        }

        if (parsed is not DeviceStatusSnapshot s)
        {
            return HealthColor.Green;
        }

        return s.State switch
        {
            DeviceState.Online => s.Signals.Count == 0 ? HealthColor.Green : HealthColor.Amber,
            DeviceState.Busy or DeviceState.UserError => HealthColor.Amber,
            DeviceState.Unknown => HealthColor.Gray,
            _ => HealthColor.Red,
        };
    }

    private sealed record Decoded(RawXfsResult Raw, object? Parsed, string? ParseError);
}
