using NullZip.Core.Engine;

namespace NullZip.App.Services;

/// <summary>
/// Shared application state. Created once on the UI thread during startup.
/// </summary>
public static class AppServices
{
    public static AppSettings Settings { get; private set; } = new();
    public static JobManager Jobs { get; private set; } = null!;
    public static ArchiveEngine Engine { get; } = new();

    public static event Action? SettingsChanged;

    public static void Initialize()
    {
        Settings = SettingsStore.Load();
        Jobs = new JobManager();
    }

    public static void SaveSettings()
    {
        SettingsStore.Save(Settings);
        SettingsChanged?.Invoke();
    }
}
