using System.Windows.Controls;
using System.Windows.Input;
using NullZip.App.ViewModels;

namespace NullZip.App.Views;

public partial class BrowseView : UserControl
{
    public BrowseView()
    {
        InitializeComponent();
    }

    private BrowseViewModel? Vm => DataContext as BrowseViewModel;

    private void OnEntrySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Vm?.UpdateSelection(EntryList.SelectedItems.OfType<EntryRow>());
    }

    private void OnEntryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Vm is null)
        {
            return;
        }

        if (EntryList.SelectedItem is EntryRow row && row.IsDirectory)
        {
            Vm.OpenEntryCommand.Execute(row);
            e.Handled = true;
        }
    }

    private void OnEntryKeyDown(object sender, KeyEventArgs e)
    {
        if (Vm is null)
        {
            return;
        }

        if (e.Key == Key.Enter && EntryList.SelectedItem is EntryRow row)
        {
            if (row.IsDirectory)
            {
                Vm.OpenEntryCommand.Execute(row);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Back && Vm.CanGoUp && EntryList.SelectedItems.Count == 0)
        {
            Vm.UpCommand.Execute(null);
            e.Handled = true;
        }
    }
}
