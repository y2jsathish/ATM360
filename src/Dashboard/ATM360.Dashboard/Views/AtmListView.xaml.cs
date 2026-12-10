using System.Windows.Controls;
using System.Windows.Input;
using Atm360.Dashboard.Core.ViewModels;

namespace Atm360.Dashboard.Views;

public partial class AtmListView : UserControl
{
    public AtmListView() => InitializeComponent();

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is AtmListViewModel vm && sender is DataGridRow { Item: Atm360.Api.Contracts.AtmSummaryDto atm })
        {
            vm.OpenCommand.Execute(atm);
        }
    }
}
