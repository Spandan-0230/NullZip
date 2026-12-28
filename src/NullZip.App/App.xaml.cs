using System.IO;
using System.Windows;
using System.Windows.Threading;
using NullZip.App.Services;
using NullZip.App.ViewModels;
using NullZip.Core.Cli;

namespace NullZip.App;

public partial class App : Application
{
    private MainViewModel? _viewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogCrash(args.ExceptionObject as Exception);

        // Installer-owned registry actions run headlessly and must not open a window or steal focus.
        var maintenanceExitCode = ShellIntegration.RunMaintenance(e.Args);
        if (maintenanceExitCode >= 0)
        {
            Environment.Exit(maintenanceExitCode);
            return;
        }

        if (LaunchArguments.IsUninstallInvocation(e.Args))
        {
            Environment.Exit(Uninstaller.Run(e.Args));
            return;
        }

        // A second launch forwards its arguments to the running window and exits immediately.
        if (!SingleInstance.TryAcquire())
        {
            SingleInstance.SendArguments(e.Args);
            Environment.Exit(0);
            return;
        }

        AppServices.Initialize();
        _viewModel = new MainViewModel();

        SingleInstance.StartListening(args => Dispatcher.BeginInvoke(() =>
        {
            // Make the window visible and active before routing so Power Draw and password
            // prompts from Explorer quick actions have a visible owner.
            (MainWindow as MainWindow)?.ShowFromTray();
            _viewModel?.HandleCommandLineArgs(args);
        }));

        var window = new MainWindow { DataContext = _viewModel };
        MainWindow = window;
        window.Show();

        if (e.Args.Length > 0)
        {
            _viewModel.HandleCommandLineArgs(e.Args);
        }

        _viewModel.StartBackgroundServices();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _viewModel?.Shutdown();
        SingleInstance.StopListening();
        SingleInstance.Release();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash(e.Exception);
        e.Handled = true;
        try
        {
            MessageBox.Show(
                "NullZip hit an unexpected error and recovered. Details were written to:\n\n" + CrashLogPath,
                "NullZip",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch
        {
            // Nothing more we can do.
        }
    }

    private static string CrashLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NullZip", "logs", "error.log");

    private static void LogCrash(Exception? exception)
    {
        if (exception is null)
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(CrashLogPath)!;
            Directory.CreateDirectory(directory);
            File.AppendAllText(CrashLogPath, $"[{DateTime.Now:O}] {exception}\n\n");
        }
        catch
        {
            // Logging is best-effort.
        }
    }
}
