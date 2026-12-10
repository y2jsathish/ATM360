using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Atm360.XfsExplorer.UI.ViewModels;

public abstract class TabViewModel(string title) : ObservableObject
{
    public string Title { get; } = title;
}

public static class Ui
{
    /// <summary>Runs on the UI thread. XFS events and connection changes arrive on other threads.</summary>
    public static void Post(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess())
        {
            action();
        }
        else
        {
            d.BeginInvoke(action);
        }
    }
}
