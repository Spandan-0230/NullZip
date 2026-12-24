using System.Windows;
using System.Windows.Input;

namespace NullZip.App.Views;

public partial class PasswordDialog : Window
{
    public string Password => PasswordInput.Password;

    private PasswordDialog(string title, string message, bool retry)
    {
        InitializeComponent();
        TitleText.Text = title;
        MessageText.Text = message;
        if (retry)
        {
            ErrorText.Text = "That password didn't unlock the archive. Check it and try again.";
            ErrorText.Visibility = Visibility.Visible;
        }

        Loaded += (_, _) => PasswordInput.Focus();
    }

    public static string? Prompt(Window? owner, string archiveName, bool retry = false)
    {
        var dialog = new PasswordDialog(
            retry ? "Incorrect password" : "Password required",
            $"“{archiveName}” is encrypted. Enter its password to continue.",
            retry);
        if (owner is not null && owner.IsVisible)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        return dialog.ShowDialog() == true ? dialog.Password : null;
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(PasswordInput.Password))
        {
            ErrorText.Text = "Enter the archive password.";
            ErrorText.Visibility = Visibility.Visible;
            PasswordInput.Focus();
            return;
        }

        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OnConfirm(sender, e);
            e.Handled = true;
        }
    }
}
