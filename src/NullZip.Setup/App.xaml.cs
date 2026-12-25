using System.Windows;

namespace NullZip.Setup;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var parsed = InstallerEngine.ParseArguments(e.Args);
        if (parsed.Error is not null)
        {
            if (!parsed.SilentRequested)
            {
                MessageBox.Show(parsed.Error, "NullZip Setup", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            Environment.Exit(2);
            return;
        }

        if (parsed.Options.Silent)
        {
            var result = InstallerEngine.Install(parsed.Options, progress: null);
            Environment.Exit(result.Success ? 0 : 1);
            return;
        }

        var window = new MainWindow(parsed.Options);
        MainWindow = window;
        window.Show();
    }
}
