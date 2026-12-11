namespace Atm360.Xfs.Native;

/// <summary>How a pump window was created.</summary>
public enum PumpWindowMode
{
    MessageOnly = 1,
    TopLevelHidden = 2,
}

/// <summary>One attempt to start a pump window: what was tried and how it ended.</summary>
public sealed record PumpStartAttempt(PumpWindowMode Mode, bool Started, bool SelfTestPassed, string? Failure);

/// <summary>State of the pump for status and health reporting.</summary>
public sealed record PumpHealth(PumpWindowMode? ActiveMode, bool Running, bool SelfTestPassed, bool FellBack, long MessagesSeen, IReadOnlyList<PumpStartAttempt> Attempts);

/// <summary>
/// Primary: a message-only window (HWND_MESSAGE). Fallback: a hidden top-level window, for XFS managers that cannot post to a message-only
/// window. At start each candidate is created and must pass the self-test (window exists, loop runs and handles a message) before it is
/// accepted; otherwise it is disposed and the next one is tried. When the vendor profile says the manager needs a top-level window, only that
/// is tried: falling back to a message-only window there would start cleanly and then never receive an event.
/// The self-test proves the window and loop, not that the manager posts to it; <see cref="Health"/> exposes the message counters for that.
/// </summary>
public sealed class ResilientMessagePump : IXfsMessagePump
{
    private readonly Func<bool, IXfsMessagePump> _create;
    private readonly PumpWindowMode[] _order;
    private readonly TimeSpan _selfTestTimeout;
    private readonly List<PumpStartAttempt> _attempts = [];
    private IXfsMessagePump? _active;
    private PumpWindowMode? _mode;
    private bool _selfTestPassed;
    private int _disposed;

    /// <param name="create">Creates an unstarted pump; the argument is true for a message-only window.</param>
    /// <param name="requireTopLevel">True when the vendor profile needs a top-level window: no fallback is attempted in either direction.</param>
    /// <param name="selfTestTimeout">How long a started window may take to handle the self-test message (default 2 seconds).</param>
    public ResilientMessagePump(Func<bool, IXfsMessagePump> create, bool requireTopLevel = false, TimeSpan? selfTestTimeout = null)
    {
        _create = create ?? throw new ArgumentNullException(nameof(create));
        _order = requireTopLevel ? [PumpWindowMode.TopLevelHidden] : [PumpWindowMode.MessageOnly, PumpWindowMode.TopLevelHidden];
        _selfTestTimeout = selfTestTimeout ?? TimeSpan.FromSeconds(2);
    }

    public nint WindowHandle => _active?.WindowHandle ?? 0;

    public bool IsRunning => _active?.IsRunning ?? false;

    public event Action<Exception>? Faulted;

    public IReadOnlyList<PumpStartAttempt> Attempts => _attempts;

    public PumpHealth Health() => new(
        _mode,
        IsRunning,
        _selfTestPassed,
        _mode == PumpWindowMode.TopLevelHidden && _order.Length > 1,
        _active is IXfsPumpDiagnostics d ? d.MessageCounts.Values.Sum() : 0,
        [.. _attempts]);

    public void Start(Action<XfsWindowMessage> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_active is not null)
        {
            throw new InvalidOperationException("The message pump is already started.");
        }

        foreach (var mode in _order)
        {
            var pump = _create(mode == PumpWindowMode.MessageOnly);
            try
            {
                pump.Start(handler);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                _attempts.Add(new PumpStartAttempt(mode, false, false, ex.Message));
                pump.Dispose();
                continue;
            }

            var tested = pump is not IXfsPumpSelfTest t || t.SelfTest(_selfTestTimeout);
            if (!tested)
            {
                _attempts.Add(new PumpStartAttempt(mode, true, false, "The window started but did not handle the self-test message."));
                pump.Dispose();
                continue;
            }

            _attempts.Add(new PumpStartAttempt(mode, true, true, null));
            pump.Faulted += OnFaulted;
            _active = pump;
            _mode = mode;
            _selfTestPassed = true;
            return;
        }

        throw new InvalidOperationException("No XFS message pump window could be started: " + string.Join("; ", _attempts.Select(a => $"{a.Mode}: {a.Failure}")));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_active is { } pump)
        {
            pump.Faulted -= OnFaulted;
            pump.Dispose();
        }
    }

    private void OnFaulted(Exception ex) => Faulted?.Invoke(ex);
}
