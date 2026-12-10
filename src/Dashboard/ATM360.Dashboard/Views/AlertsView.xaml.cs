using System.Windows.Controls;
using Atm360.Dashboard.Core.ViewModels;

namespace Atm360.Dashboard.Views;

public partial class AlertsView : UserControl
{
    public AlertsView() => InitializeComponent();

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && DataContext is AlertsViewModel vm && e.AddedItems.Count > 0)
        {
            _ = vm.LoadAsync(CancellationToken.None);
        }
    }
}
