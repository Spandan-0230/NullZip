namespace NullZip.Core.Integration;

/// <summary>
/// Well-known file-system locations used by the per-user installer and uninstaller.
/// Pure path helpers so the layout can be unit tested without touching the user profile.
/// </summary>
public static class InstallLayout
{
    public const string AppName = "NullZip";
    public const string ExeName = "NullZip.exe";
    public const string ShortcutName = "NullZip.lnk";
    public const string SetupExeName = "NullZipSetup.exe";

    public static string DefaultInstallDirectory(string localAppData) =>
        Path.Combine(localAppData, "Programs", AppName);

    public static string InstalledExePath(string installDirectory) =>
        Path.Combine(installDirectory, ExeName);

    public static string StartMenuShortcutPath(string roamingAppData) =>
        Path.Combine(roamingAppData, "Microsoft", "Windows", "Start Menu", "Programs", ShortcutName);

    public static string DesktopShortcutPath(string desktopDirectory) =>
        Path.Combine(desktopDirectory, ShortcutName);

    public static string SettingsDirectory(string roamingAppData) =>
        Path.Combine(roamingAppData, AppName);

    public static string UpdatesDirectory(string localAppData) =>
        Path.Combine(localAppData, AppName, "updates");
}
