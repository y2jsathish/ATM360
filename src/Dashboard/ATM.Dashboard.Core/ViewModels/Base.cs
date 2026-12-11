using Atm360.Dashboard.Core.Api;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Atm360.Dashboard.Core.ViewModels;

/// <summary>Moves work onto the UI thread. WPF supplies the real one; tests run inline.</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

public sealed class InlineDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

public abstract partial class PageViewModel : ObservableObject
{
    private int _loads;

    public abstract string Title { get; }

    /// <summary>The lowest role rank (0 none, 1 viewer, 2 operator, 3 supervisor) for which the navigation offers this page. The server still decides what the role may do.</summary>
    public virtual int MinimumRank => 0;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private DateTimeOffset? _lastUpdatedUtc;

    /// <summary>(Re)loads the page. Safe to call while a previous call is running: only the newest result is applied.</summary>
    public abstract Task LoadAsync(CancellationToken ct);

    protected async Task RunAsync(Func<Task> work)
    {
        var mine = Interlocked.Increment(ref _loads);
        IsBusy = true;
        try
        {
            await work();
        }
        finally
        {
            if (mine == Volatile.Read(ref _loads))
            {
                IsBusy = false;
            }
        }
    }

    /// <summary>True while this call is still the newest one, so a slow older response cannot overwrite a newer one.</summary>
    protected bool IsLatest(int token) => token == Volatile.Read(ref _loads);

    protected int CurrentLoad => Volatile.Read(ref _loads);

    protected bool Accept<T>(ApiResult<T> r)
    {
        if (r.IsOk)
        {
            ErrorMessage = null;
            LastUpdatedUtc = DateTimeOffset.UtcNow;
            return true;
        }

        ErrorMessage = r.DisplayMessage;
        return false;
    }
}
