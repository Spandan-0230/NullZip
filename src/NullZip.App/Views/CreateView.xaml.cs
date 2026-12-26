using System.Windows;
using System.Windows.Controls;
using NullZip.App.ViewModels;

namespace NullZip.App.Views;

public partial class CreateView : UserControl
{
    public CreateView()
    {
        InitializeComponent();
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is CreateViewModel vm && sender is PasswordBox box)
        {
            vm.Password = box.Password;
        }
    }
}
