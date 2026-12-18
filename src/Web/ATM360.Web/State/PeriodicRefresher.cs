namespace Atm360.Web.State;

/// <summary>
/// Calls a refresh delegate on an interval, never overlapping itself, and cancels the in-flight request when the page is left or the interval is replaced.
/// This is the "controlled refresh" for pages that have no live feed or whose feed is only a hint.
/// </summary>
public sealed class PeriodicRefresher : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task> _work;
    private CancellationTokenSource? _cts;
    private Task _loop = Task.CompletedTask;

    public PeriodicRefresher(Func<CancellationToken, Task> work) => _work = work;

    public void Start(int seconds)
    {
        Stop();
        _cts = new CancellationTokenSource();
        _loop = Run(TimeSpan.FromSeconds(Math.Max(1, seconds)), _cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
    }

    private async Task Run(TimeSpan every, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(every);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await _work(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        await _loop.ConfigureAwait(false);
    }
}
