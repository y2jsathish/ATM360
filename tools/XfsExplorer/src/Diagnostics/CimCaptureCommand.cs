using System.Globalization;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Diagnostics;

/// <summary>Parsed command line of the headless CIM cash-unit capture (the WPF window is not involved).</summary>
public sealed record CimCaptureArguments(string Service, string? DefinitionsPath, string? DnNativePath, string OutputFolder, int TimeoutSeconds, bool RawOnly = false, bool Inventory = false)
{
    public const string Switch = "--cim-cash-units";

    public const string Usage =
        "ATM360.XfsExplorer.exe --cim-cash-units --service <logical CIM service> [--definitions <cim-definitions.json>] [--dn-native <dn-values.json>] [--out <folder>] [--timeout <seconds>] [--raw-only] | [--inventory]\n" +
        "Read-only: one WFSGetInfo with the category taken from the definitions file. Without --definitions nothing is sent to the device.";

    public static CimCaptureArguments? TryParse(string[] args, out string error)
    {
        var err = string.Empty;
        string? service = null, definitions = null, native = null, outFolder = null;
        var timeout = 30;
        var rawOnly = false;
        var inventory = false;
        for (var i = 0; i < args.Length; i++)
        {
            string Next()
            {
                if (i + 1 >= args.Length)
                {
                    err = $"{args[i]} needs a value.";
                    return string.Empty;
                }

                return args[++i];
            }

            switch (args[i].ToLowerInvariant())
            {
                case Switch: break;
                case "--service": service = Next(); break;
                case "--definitions": definitions = Next(); break;
                case "--dn-native": native = Next(); break;
                case "--out": outFolder = Next(); break;
                case "--raw-only": rawOnly = true; break;
                case "--inventory": inventory = true; break;
                case "--timeout":
                    if (!int.TryParse(Next(), NumberStyles.None, CultureInfo.InvariantCulture, out timeout) || timeout is < 1 or > 300)
                    {
                        err = "--timeout must be 1..300 seconds.";
                    }

                    break;
                default: err = $"Unknown argument '{args[i]}'."; break;
            }

            if (err.Length > 0)
            {
                error = err;
                return null;
            }
        }

        if (string.IsNullOrWhiteSpace(service))
        {
            error = "--service is required.";
            return null;
        }

        error = string.Empty;
        if (inventory && (rawOnly || definitions is null))
        {
            error = "--inventory needs --definitions and cannot be combined with --raw-only.";
            return null;
        }

        outFolder ??= Path.Combine(Path.GetTempPath(), "ATM360-XfsExplorer-CIM-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        return new CimCaptureArguments(service.Trim(), definitions, native, outFolder, timeout, rawOnly, inventory);
    }
}

public static class CimCaptureCommand
{
    /// <summary>Connects the named service, runs the read-only capture, writes the evidence folder. Returns 0 only when units were decoded or raw evidence was kept.</summary>
    public static async Task<int> RunAsync(ExplorerSession session, CimCaptureArguments a, TextWriter output, CancellationToken ct = default)
    {
        CimDefinitions? defs = null;
        if (a.DefinitionsPath is not null)
        {
            try
            {
                defs = CimDefinitions.Load(a.DefinitionsPath);
                if (a.RawOnly)
                {
                    defs = defs with { Verified = false }; // same single query, nothing decoded: Stage A evidence
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or System.Text.Json.JsonException)
            {
                await output.WriteLineAsync($"Definitions rejected, nothing was sent to the device: {ex.Message}").ConfigureAwait(false);
                return 2;
            }
        }

        IReadOnlyList<DnNativeUnit>? native = null;
        if (a.DnNativePath is not null)
        {
            try
            {
                native = DnNativeComparison.ParseNative(await File.ReadAllTextAsync(a.DnNativePath, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or System.Text.Json.JsonException)
            {
                await output.WriteLineAsync($"DN native values rejected: {ex.Message}").ConfigureAwait(false);
                return 2;
            }
        }

        var cls = session.Services.FirstOrDefault(s => string.Equals(s.LogicalName, a.Service, StringComparison.OrdinalIgnoreCase))?.DeviceClass;
        if (cls is null)
        {
            _ = session.AddManualService(a.Service, DeviceClassId.Cim);
        }

        var conn = await session.ConnectAsync(a.Service, TimeSpan.FromSeconds(a.TimeoutSeconds), ct).ConfigureAwait(false);
        if (conn.State != ConnectionState.Connected)
        {
            await output.WriteLineAsync($"{a.Service} did not connect ({conn.State}); no cash-unit query was sent.").ConfigureAwait(false);
            _ = session.Export(a.OutputFolder);
            return 3;
        }

        CimCashUnitCaptureResult result;
        if (a.Inventory)
        {
            var inventory = await session.CaptureCimInventoryAsync(a.Service, defs!, TimeSpan.FromSeconds(a.TimeoutSeconds), ct).ConfigureAwait(false);
            await output.WriteLineAsync(CimInventoryExport.ToText(inventory)).ConfigureAwait(false);
            result = session.LastCimCashUnits!;
        }
        else
        {
            result = await session.CaptureCimCashUnitsAsync(a.Service, defs, native, TimeSpan.FromSeconds(a.TimeoutSeconds), ct).ConfigureAwait(false);
        }

        _ = await session.DisconnectAsync(a.Service, ct).ConfigureAwait(false);
        var files = session.Export(a.OutputFolder);
        await output.WriteLineAsync($"Status: {result.Status}; units: {result.Units.Count}; evidence folder: {a.OutputFolder} ({files.Count} files)").ConfigureAwait(false);
        return result.Status is CimCaptureStatus.Decoded or CimCaptureStatus.RawOnly ? 0 : 1;
    }
}
