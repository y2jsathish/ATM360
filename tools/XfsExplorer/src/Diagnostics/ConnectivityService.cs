using System.Collections.Concurrent;
using System.Diagnostics;
using Atm360.Xfs;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Diagnostics;

/// <summary>
/// Opens, closes and reconnects logical services (WFSOpen/WFSClose) and tracks Connected, Disconnected, Busy and Error per service.
/// Opening a service is read-only on the device. Nothing here issues an execute command.
/// </summary>
public sealed class ConnectivityService(ExplorerXfsHost host, TimeProvider? time = null) : IAsyncDisposable
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private bool _started;
    private string? _startError;

    public event EventHandler<ConnectionInfo>? StateChanged;

    public IReadOnlyList<ConnectionInfo> Connections => [.. _entries.Values.Select(e => e.Info).OrderBy(i => i.DeviceClass).ThenBy(i => i.LogicalName, StringComparer.OrdinalIgnoreCase)];

    public IXfsSession? GetSession(string logicalName) => _entries.TryGetValue(logicalName, out var e) ? e.Session : null;

    public ConnectionInfo? Get(string logicalName) => _entries.TryGetValue(logicalName, out var e) ? e.Info : null;

    /// <summary>WFSStartUp once; a failure is remembered as the reason for every Error.</summary>
    private async Task<string?> EnsureStartedAsync(CancellationToken ct)
    {
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started)
            {
                return null;
            }

            try
            {
                await host.StartAsync(ct).ConfigureAwait(false);
                _started = true;
                _startError = null;
            }
            catch (Exception ex) when (ex is XfsException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or PlatformNotSupportedException)
            {
                _startError = ex is XfsException x
                    ? $"WFSStartUp failed: {x.Message}"
                    : ex is BadImageFormatException
                        ? "The XFS manager DLL has a different bitness than this process. Run the 32-bit build of the Explorer on 32-bit XFS."
                        : $"The XFS manager could not be loaded: {ex.Message}";
            }

            return _startError;
        }
        finally
        {
            _ = _startGate.Release();
        }
    }

    public async Task<ConnectionInfo> ConnectAsync(LogicalServiceInfo service, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        var entry = _entries.GetOrAdd(service.LogicalName, _ => new Entry(service));
        if (entry.Info.State == ConnectionState.Connected)
        {
            return entry.Info;
        }

        if (service.DeviceClass == DeviceClassId.Unknown)
        {
            return Set(entry, ConnectionState.Error, null, null, null, null, $"Class '{service.ClassText}' is not supported by the Explorer.", 0);
        }

        _ = Set(entry, ConnectionState.Busy, null, null, null, null, null, 0);
        var sw = Stopwatch.StartNew();
        var startError = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        if (startError is not null)
        {
            return Set(entry, ConnectionState.Error, null, null, null, null, startError, sw.ElapsedMilliseconds);
        }

        var open = timeout ?? TimeSpan.FromSeconds(30);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(open + TimeSpan.FromSeconds(10));
        try
        {
            var session = await host.OpenAsync(service.LogicalName, service.DeviceClass, open, cts.Token).ConfigureAwait(false);
            entry.Session = session;
            return Set(entry, ConnectionState.Connected, session.ServiceHandle, session.ServiceVersion.Version.ToString(), session.SpiVersion.Version.ToString(), 0, null, sw.ElapsedMilliseconds);
        }
        catch (XfsException ex)
        {
            var timedOut = ex.ResultCode == (int)XfsResultCode.Timeout;
            return Set(entry, ConnectionState.Error, null, null, null, ex.ResultCode, timedOut ? $"Open timed out after {open.TotalSeconds:0}s. {ex.Message}" : ex.Message, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Set(entry, ConnectionState.Error, null, null, null, (int)XfsResultCode.Timeout, $"Open did not return within {open.TotalSeconds:0}s (timeout detected).", sw.ElapsedMilliseconds);
        }
    }

    public async Task<ConnectionInfo?> DisconnectAsync(string logicalName, CancellationToken cancellationToken = default)
    {
        if (!_entries.TryGetValue(logicalName, out var entry))
        {
            return null;
        }

        var session = entry.Session;
        entry.Session = null;
        if (session is not null)
        {
            try
            {
                await session.CloseAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (XfsException ex)
            {
                return Set(entry, ConnectionState.Error, null, null, null, ex.ResultCode, $"Close failed: {ex.Message}", 0);
            }
        }

        return Set(entry, ConnectionState.Disconnected, null, null, null, null, null, 0);
    }

    public async Task<ConnectionInfo> ReconnectAsync(LogicalServiceInfo service, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        _ = await DisconnectAsync(service.LogicalName, cancellationToken).ConfigureAwait(false);
        return await ConnectAsync(service, timeout, cancellationToken).ConfigureAwait(false);
    }

    public async Task DisconnectAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var name in _entries.Keys.ToList())
        {
            _ = await DisconnectAsync(name, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAllAsync().ConfigureAwait(false);
        _startGate.Dispose();
    }

    private ConnectionInfo Set(Entry entry, ConnectionState state, ushort? handle, string? ver, string? spi, int? code, string? error, long elapsed)
    {
        var info = new ConnectionInfo(entry.Service.LogicalName, entry.Service.DeviceClass, state, handle, ver, spi, code, error, _time.GetUtcNow(), elapsed);
        entry.Info = info;
        StateChanged?.Invoke(this, info);
        return info;
    }

    private sealed class Entry(LogicalServiceInfo service)
    {
        public LogicalServiceInfo Service { get; } = service;

        public IXfsSession? Session { get; set; }

        public ConnectionInfo Info { get; set; } = new(service.LogicalName, service.DeviceClass, ConnectionState.Disconnected, null, null, null, null, null, DateTimeOffset.MinValue, 0);
    }
}
