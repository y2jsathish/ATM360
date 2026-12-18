using Atm360.Web.Configuration;
using Atm360.Web.Services.Api;
using Atm360.Web.Services.Live;
using Atm360.Web.State;
using Microsoft.AspNetCore.Components;

namespace Atm360.Web.Components.Shared;

/// <summary>
/// Common behaviour of a monitoring page: load, reload on timer, on filter change and after a live reconnect; cancel the previous request when a newer
/// one starts; keep the last good data on screen with a stale mark when the API fails. Pages implement only <see cref="LoadAsync"/>.
/// </summary>
public abstract class PageBase : ComponentBase, IAsyncDisposable
{
    private CancellationTokenSource? _cts;
    private PeriodicRefresher? _refresher;
    private int _loading;

    [Inject] protected IAtm360Api Api { get; set; } = default!;

    [Inject] protected ILiveFeed Live { get; set; } = default!;

    [Inject] protected UiState Ui { get; set; } = default!;

    [Inject] protected TimeProvider Time { get; set; } = default!;

    [Inject] protected PortalOptions Options { get; set; } = default!;

    protected ApiFailure Failure { get; private set; }

    protected string? FailureMessage { get; private set; }

    protected DateTimeOffset? LastGoodUtc { get; private set; }

    protected bool Loaded { get; private set; }

    protected virtual bool ReloadOnFilterChange => true;

    protected virtual bool AutoRefresh => true;

    protected bool Stale => LastGoodUtc is { } t && (Time.GetUtcNow() - t).TotalSeconds > Options.Refresh.StaleAfterSeconds;

    /// <summary>Return the first failed result, or null if every call succeeded. The page keeps whatever it loaded before.</summary>
    protected abstract Task<IApiResult?> LoadAsync(CancellationToken ct);

    protected static IApiResult? FirstFailure(params IApiResult[] results) => results.FirstOrDefault(r => !r.Ok);

    protected override async Task OnInitializedAsync()
    {
        Live.Resynchronise += OnResync;
        Ui.Changed += OnUiChanged;
        if (AutoRefresh)
        {
            _refresher = new PeriodicRefresher(ct => RunAsync(ct));
            _refresher.Start(Math.Max(Options.Refresh.MinSeconds, Ui.RefreshSeconds));
        }

        await ReloadAsync();
    }

    protected Task ReloadAsync()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        return RunAsync(_cts.Token);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _loading, 1) == 1 && ct.IsCancellationRequested)
        {
            return;
        }

        try
        {
            var fail = await LoadAsync(ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (fail is null)
            {
                Failure = ApiFailure.None;
                FailureMessage = null;
                LastGoodUtc = Time.GetUtcNow();
                Ui.MarkRefreshed(LastGoodUtc.Value);
            }
            else if (fail.Failure != ApiFailure.Cancelled)
            {
                Failure = fail.Failure;
                FailureMessage = fail.Message;
            }

            Loaded = true;
            await InvokeAsync(StateHasChanged);
        }
        finally
        {
            Interlocked.Exchange(ref _loading, 0);
        }
    }

    private void OnResync() => _ = InvokeAsync(ReloadAsync);

    private void OnUiChanged()
    {
        if (ReloadOnFilterChange)
        {
            _ = InvokeAsync(ReloadAsync);
        }
    }

    public virtual async ValueTask DisposeAsync()
    {
        Live.Resynchronise -= OnResync;
        Ui.Changed -= OnUiChanged;
        _cts?.Cancel();
        if (_refresher is not null)
        {
            await _refresher.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }
}
