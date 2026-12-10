using Atm360.Monitoring;

namespace Atm360.XfsSimulator;

/// <summary>The running simulator: the fleet, where it reports to, the background run and its metrics. One instance per process.</summary>
public sealed class SimulatorState(ISimClock clock, Func<string, HttpClient>? clientFor)
{
    private readonly object _gate = new();
    private IReadOnlyList<SimAtm> _fleet = [];
    private CancellationTokenSource? _run;
    private Task? _runTask;

    public ISimClock Clock { get; } = clock;

    public RunMetrics Metrics { get; private set; } = new();

    /// <summary>A dry run (nothing is sent) unless a target API and a client factory were configured.</summary>
    public IIngestTransport Transport { get; } = clientFor is null ? new NullTransport() : new HttpIngestTransport(clientFor);

    public bool DryRun => clientFor is null;

    public IReadOnlyList<SimAtm> Fleet
    {
        get
        {
            lock (_gate)
            {
                return _fleet;
            }
        }
    }

    public bool Running => _runTask is { IsCompleted: false };

    public IReadOnlyList<SimAtm> Generate(FleetSpec spec)
    {
        if (Running)
        {
            throw new InvalidOperationException("Stop the run before generating a new fleet.");
        }

        var fleet = FleetGenerator.Generate(spec, Clock);
        lock (_gate)
        {
            _fleet = fleet;
            Metrics = new RunMetrics();
        }

        return fleet;
    }

    public SimAtm? Find(string terminalId) => Fleet.FirstOrDefault(a => string.Equals(a.TerminalId, terminalId, StringComparison.OrdinalIgnoreCase));

    public void Start(FleetRunOptions options)
    {
        lock (_gate)
        {
            if (Running)
            {
                throw new InvalidOperationException("A run is already in progress.");
            }

            if (_fleet.Count == 0)
            {
                throw new InvalidOperationException("Generate a fleet first.");
            }

            Metrics = new RunMetrics();
            _run = new CancellationTokenSource();
            var fleet = _fleet;
            var metrics = Metrics;
            var ct = _run.Token;
            _runTask = Task.Run(() => FleetRunner.RunAsync(fleet, Transport, metrics, options, Clock, ct), ct);
        }
    }

    public async Task StopAsync()
    {
        Task? t;
        lock (_gate)
        {
            _run?.Cancel();
            t = _runTask;
        }

        if (t is not null)
        {
            try
            {
                await t;
            }
            catch (OperationCanceledException)
            {
                // expected
            }
        }
    }

    public IReadOnlyDictionary<OperationalState, int> StateCounts() => Fleet.GroupBy(a => a.Operational).ToDictionary(g => g.Key, g => g.Count());
}
