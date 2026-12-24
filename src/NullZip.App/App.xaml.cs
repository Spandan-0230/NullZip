using System.IO;
using System.Windows;
using System.Windows.Threading;
using NullZip.App.Services;
using NullZip.App.ViewModels;

namespace NullZip.App;

public partial class App : Application
{
    private MainViewModel? _viewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogCrash(args.ExceptionObject as Exception);

        AppServices.Initialize();
        _viewModel = new MainViewModel();
        var window = new MainWindow { DataContext = _viewModel };
        MainWindow = window;
        window.Show();

        var startupFile = e.Args.FirstOrDefault(a => !a.StartsWith('-') && File.Exists(a));
        if (startupFile is not null && NullZip.Core.Models.ArchiveFormatCatalog.IsSupportedArchiveExtension(startupFile))
        {
            _ = _viewModel.OpenArchiveInBrowseAsync(Path.GetFullPath(startupFile));
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _viewModel?.Shutdown();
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
