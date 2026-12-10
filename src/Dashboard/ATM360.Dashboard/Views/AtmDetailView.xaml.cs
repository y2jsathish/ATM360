using System.Windows.Controls;
using Atm360.Dashboard.Core.ViewModels;

namespace Atm360.Dashboard.Views;

public partial class AtmDetailView : UserControl
{
    public AtmDetailView() => InitializeComponent();

    private void OnSeverityChanged(object sender, SelectionChangedEventArgs e)
    {
        // The binding has already written MinSeverity by the time this runs; reload so the list matches the filter.
        if (IsLoaded && DataContext is AtmDetailViewModel vm && e.AddedItems.Count > 0)
        {
            _ = vm.LoadAsync(CancellationToken.None);
        }
    }
}
