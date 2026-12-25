using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace NullZip.Setup;

public partial class MainWindow : Window
{
    private bool _busy;
    private bool _installed;

    public MainWindow(InstallOptions options)
    {
        InitializeComponent();

        VersionLine.Text = $"Archive Studio · Version {InstallerEngine.Version} · per-user install";
        DirectoryBox.Text = options.InstallDirectory;
        ContextMenusBox.IsChecked = options.CreateContextMenus;
        AssociationsBox.IsChecked = options.AssociateArchives;
        DesktopShortcutBox.IsChecked = options.DesktopShortcut;
        LaunchBox.IsChecked = options.LaunchAfterInstall;

        DirectoryBox.TextChanged += (_, _) => UpdateLocationNote();
        UpdateLocationNote();
        Closing += OnWindowClosing;

        if (!InstallerEngine.HasPayload)
        {
            StatusTitle.Text = "Installer payload missing";
            StatusText.Text = "Build the installer with tools/build-installer.ps1 so the application payload is embedded.";
            InstallButton.IsEnabled = false;
        }
        else
        {
            StatusTitle.Text = "Ready to install";
            StatusText.Text = $"Installs NullZip {InstallerEngine.Version} for this Windows account. Your settings and archives are never touched.";
        }
    }

    private void UpdateLocationNote()
    {
        var directory = DirectoryBox.Text.Trim();
        var hasExisting = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            {
                hasExisting = File.Exists(Path.Combine(directory, "NullZip.exe"));
            }
        }
        catch
        {
            hasExisting = false;
        }

        if (hasExisting)
        {
            ExistingNote.Text = "An existing NullZip install was found here. Setup will replace its files and keep your settings.";
            ExistingNote.Visibility = Visibility.Visible;
            if (!_installed && !_busy)
            {
                InstallButton.Content = "Update NullZip";
            }
        }
        else
        {
            ExistingNote.Visibility = Visibility.Collapsed;
            if (!_installed && !_busy)
            {
                InstallButton.Content = "Install NullZip";
            }
        }
    }

    private void OnWindowDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed || e.ClickCount != 1 || _busy)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && HasInteractiveAncestor(source))
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch
        {
            // Dragging is cosmetic and can fail if the button was released mid-call.
        }
    }

    private static bool HasInteractiveAncestor(DependencyObject source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ButtonBase or TextBox)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        var current = DirectoryBox.Text.Trim();
        var dialog = new OpenFolderDialog
        {
            Title = "Choose where to install NullZip",
            Multiselect = false
        };

        try
        {
            if (Directory.Exists(current))
            {
                dialog.InitialDirectory = current;
            }
            else
            {
                var parent = Path.GetDirectoryName(current);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                {
                    dialog.InitialDirectory = parent;
                }
            }
        }
        catch
        {
            // Use the dialog's default folder.
        }

        if (dialog.ShowDialog(this) == true)
        {
            DirectoryBox.Text = dialog.FolderName;
        }
    }

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        if (_installed)
        {
            Close();
            return;
        }

        var options = new InstallOptions
        {
            InstallDirectory = DirectoryBox.Text.Trim(),
            CreateContextMenus = ContextMenusBox.IsChecked == true,
            DesktopShortcut = DesktopShortcutBox.IsChecked == true,
            AssociateArchives = AssociationsBox.IsChecked == true,
            LaunchAfterInstall = LaunchBox.IsChecked == true,
            Silent = false
        };

        SetBusy(true);
        StatusTitle.Text = "Installing NullZip";
        StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));
        StatusText.Text = "Preparing install…";

        var progress = new Progress<string>(message => StatusText.Text = message);
        var result = await Task.Run(() => InstallerEngine.Install(options, progress));

        SetBusy(false);

        if (result.Success)
        {
            _installed = true;
            StatusTitle.Text = "NullZip is installed";
            StatusText.Text = "Ready to use. You can uninstall it later from Windows Settings → Apps, or by running NullZip.exe --uninstall.";
            DirectoryBox.IsEnabled = false;
            BrowseButton.IsEnabled = false;
            ContextMenusBox.IsEnabled = false;
            DesktopShortcutBox.IsEnabled = false;
            AssociationsBox.IsEnabled = false;
            LaunchBox.IsEnabled = false;
            CancelButton.Visibility = Visibility.Collapsed;
            InstallButton.Content = "Finish";
            InstallButton.IsEnabled = true;
            InstallButton.Focus();
        }
        else
        {
            StatusTitle.Text = "Setup could not finish";
            StatusText.Text = result.Message;
            InstallButton.Content = "Try again";
            InstallButton.IsEnabled = true;
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        DirectoryBox.IsEnabled = !busy;
        BrowseButton.IsEnabled = !busy;
        ContextMenusBox.IsEnabled = !busy;
        DesktopShortcutBox.IsEnabled = !busy;
        AssociationsBox.IsEnabled = !busy;
        LaunchBox.IsEnabled = !busy;
        CancelButton.IsEnabled = !busy;
        CloseButton.IsEnabled = !busy;
        InstallButton.IsEnabled = !busy;
        InstallButton.Content = busy ? "Installing…" : InstallButton.Content;

        if (busy)
        {
            ProgressHost.Visibility = Visibility.Visible;
            StartProgressAnimation();
        }
        else
        {
            StopProgressAnimation();
            ProgressHost.Visibility = Visibility.Collapsed;
        }
    }

    private void StartProgressAnimation()
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            return;
        }

        var width = Math.Max(ProgressHost.ActualWidth, 720);
        var animation = new DoubleAnimation(-140, width + 20, TimeSpan.FromMilliseconds(1250))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        ProgressTransform.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private void StopProgressAnimation()
    {
        ProgressTransform.BeginAnimation(TranslateTransform.XProperty, null);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (!_busy)
        {
            Close();
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (!_busy)
        {
            Close();
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
            return;
        }

        StopProgressAnimation();
    }
}
