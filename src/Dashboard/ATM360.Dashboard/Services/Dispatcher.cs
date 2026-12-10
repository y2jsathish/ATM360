using Atm360.Dashboard.Core.ViewModels;

namespace Atm360.Dashboard.Services;

public sealed class WpfDispatcher(System.Windows.Threading.Dispatcher dispatcher) : IUiDispatcher
{
    public void Post(Action action)
    {
        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }
}
