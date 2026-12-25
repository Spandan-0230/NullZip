using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using NullZip.Core.Cli;
using NullZip.Core.Integration;

namespace NullZip.App.Services;

/// <summary>
/// Per-user Explorer integration: context-menu verbs, the NullZip.Archive ProgID, and optional
/// file associations. Everything lives under HKCU so no administrator rights are needed.
/// Classic registry verbs appear on Windows 10 and in the Windows 11 "Show more options" menu.
/// </summary>
public static class ShellIntegration
{
    private const string NullMarker = "__NULLZIP_NO_DEFAULT__";
    private const int ShcneAssocChanged = 0x08000000;
    private const uint ShcnfIdList = 0x0000;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    public static string CurrentExePath
    {
        get
        {
            var processPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(processPath) &&
                string.Equals(Path.GetFileName(processPath), InstallLayout.ExeName, StringComparison.OrdinalIgnoreCase))
            {
                return processPath;
            }

            return Path.Combine(AppContext.BaseDirectory, InstallLayout.ExeName);
        }
    }

    // ----- Context menus -----

    public static void InstallContextMenus(string? exePath = null)
    {
        var exe = exePath ?? CurrentExePath;
        using var classes = Registry.CurrentUser.CreateSubKey(ShellDefinitions.ClassesRootKey, writable: true)
            ?? throw new InvalidOperationException("The per-user Classes registry key could not be opened.");

        WriteProgId(classes, exe);

        WriteVerb(classes, ShellDefinitions.CompressFileVerbKey, "Compress with NullZip", exe,
            ShellDefinitions.CompressFileCommand(exe), multiSelectModel: "Player");
        WriteVerb(classes, ShellDefinitions.CompressFolderVerbKey, "Compress with NullZip", exe,
            ShellDefinitions.CompressFileCommand(exe), multiSelectModel: "Player");
        WriteVerb(classes, ShellDefinitions.CompressBackgroundVerbKey, "Create archive with NullZip", exe,
            ShellDefinitions.CompressBackgroundCommand(exe));

        foreach (var ext in ShellDefinitions.OpenWithExtensions)
        {
            WriteVerb(classes, ShellDefinitions.SystemOpenVerbKey(ext), "Open with NullZip", exe,
                ShellDefinitions.OpenCommand(exe), multiSelectModel: "Single");
            WriteVerb(classes, ShellDefinitions.SystemExtractVerbKey(ext), "Extract with NullZip\u2026", exe,
                ShellDefinitions.ExtractCommand(exe), multiSelectModel: "Single");
        }

        using (var appPath = Registry.CurrentUser.CreateSubKey(ShellDefinitions.AppPathsKey, writable: true))
        {
            if (appPath is not null)
            {
                appPath.SetValue(string.Empty, exe, RegistryValueKind.String);
                appPath.SetValue("Path", Path.GetDirectoryName(exe) ?? string.Empty, RegistryValueKind.String);
            }
        }

        NotifyShell();
    }

    public static void UninstallContextMenus()
    {
        using (var classes = Registry.CurrentUser.OpenSubKey(ShellDefinitions.ClassesRootKey, writable: true))
        {
            if (classes is not null)
            {
                var verbs = new[]
                {
                    ShellDefinitions.CompressFileVerbKey,
                    ShellDefinitions.CompressFolderVerbKey,
                    ShellDefinitions.CompressBackgroundVerbKey
                };

                foreach (var verb in verbs)
                {
                    classes.DeleteSubKeyTree(verb, throwOnMissingSubKey: false);
                }

                foreach (var ext in ShellDefinitions.OpenWithExtensions)
                {
                    var openKey = ShellDefinitions.SystemOpenVerbKey(ext);
                    var extractKey = ShellDefinitions.SystemExtractVerbKey(ext);
                    classes.DeleteSubKeyTree(openKey, throwOnMissingSubKey: false);
                    classes.DeleteSubKeyTree(extractKey, throwOnMissingSubKey: false);
                    var shellPath = $@"SystemFileAssociations\{ext}\shell";
                    DeleteKeyIfEmpty(classes, shellPath);
                    DeleteKeyIfEmpty(classes, $@"SystemFileAssociations\{ext}");
                }

                // Remove only the parent shell keys if NullZip left them empty.
                DeleteKeyIfEmpty(classes, @"SystemFileAssociations");
                DeleteKeyIfEmpty(classes, @"*\shell");
                DeleteKeyIfEmpty(classes, @"Directory\shell");
                DeleteKeyIfEmpty(classes, @"Directory\Background\shell");

                // File associations reuse the ProgID for their Open verb; keep it while they're active.
                if (HasAssociationMarkers(classes))
                {
                    classes.DeleteSubKeyTree(
                        ShellDefinitions.ProgId + @"\shell\" + ShellDefinitions.ExtractVerbName,
                        throwOnMissingSubKey: false);
                }
                else
                {
                    classes.DeleteSubKeyTree(ShellDefinitions.ProgId, throwOnMissingSubKey: false);
                }
            }
        }

        Registry.CurrentUser.DeleteSubKeyTree(ShellDefinitions.AppPathsKey, throwOnMissingSubKey: false);
        NotifyShell();
    }

    public static bool IsContextMenusInstalled(string? exePath = null)
    {
        try
        {
            var exe = exePath ?? CurrentExePath;
            using var classes = Registry.CurrentUser.OpenSubKey(ShellDefinitions.ClassesRootKey);
            if (classes is null)
            {
                return false;
            }

            if (GetDefault(classes, ShellDefinitions.CompressFileVerbKey + @"\command") != ShellDefinitions.CompressFileCommand(exe) ||
                GetDefault(classes, ShellDefinitions.CompressFolderVerbKey + @"\command") != ShellDefinitions.CompressFileCommand(exe) ||
                GetDefault(classes, ShellDefinitions.CompressBackgroundVerbKey + @"\command") != ShellDefinitions.CompressBackgroundCommand(exe) ||
                GetDefault(classes, ShellDefinitions.ProgId + @"\shell\open\command") != ShellDefinitions.OpenCommand(exe) ||
                GetDefault(classes, ShellDefinitions.ProgId + @"\shell\" + ShellDefinitions.ExtractVerbName + @"\command") != ShellDefinitions.ExtractCommand(exe))
            {
                return false;
            }

            foreach (var ext in ShellDefinitions.OpenWithExtensions)
            {
                if (GetDefault(classes, ShellDefinitions.SystemOpenVerbKey(ext) + @"\command") != ShellDefinitions.OpenCommand(exe) ||
                    GetDefault(classes, ShellDefinitions.SystemExtractVerbKey(ext) + @"\command") != ShellDefinitions.ExtractCommand(exe))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    // ----- File associations -----

    public static void InstallAssociations(string? exePath = null)
    {
        var exe = exePath ?? CurrentExePath;
        using var classes = Registry.CurrentUser.CreateSubKey(ShellDefinitions.ClassesRootKey, writable: true)
            ?? throw new InvalidOperationException("The per-user Classes registry key could not be opened.");
        WriteProgId(classes, exe);

        using var backup = Registry.CurrentUser.CreateSubKey(ShellDefinitions.AssociationsBackupKey, writable: true);
        foreach (var ext in ShellDefinitions.DefaultAssociationExtensions)
        {
            using var extKey = classes.CreateSubKey(ext, writable: true);
            if (extKey is null)
            {
                continue;
            }

            var current = extKey.GetValue(string.Empty) as string;
            if (!string.Equals(current, ShellDefinitions.ProgId, StringComparison.OrdinalIgnoreCase))
            {
                // Only remember the original owner once, so re-registering never overwrites the backup.
                if (backup?.GetValue(ext) is null)
                {
                    backup?.SetValue(ext, string.IsNullOrEmpty(current) ? NullMarker : current, RegistryValueKind.String);
                }

                extKey.SetValue(string.Empty, ShellDefinitions.ProgId, RegistryValueKind.String);
            }
        }

        foreach (var ext in ShellDefinitions.OpenWithExtensions)
        {
            using var extKey = classes.CreateSubKey(ext, writable: true);
            using var openWith = extKey?.CreateSubKey("OpenWithProgids", writable: true);
            if (openWith is not null)
            {
                openWith.SetValue(ShellDefinitions.ProgId, string.Empty, RegistryValueKind.String);
            }
        }

        NotifyShell();
    }

    public static void UninstallAssociations()
    {
        try
        {
            using (var classes = Registry.CurrentUser.OpenSubKey(ShellDefinitions.ClassesRootKey, writable: true))
            using (var backup = Registry.CurrentUser.OpenSubKey(ShellDefinitions.AssociationsBackupKey, writable: true))
            {
                if (classes is not null)
                {
                    foreach (var ext in ShellDefinitions.DefaultAssociationExtensions)
                    {
                        using (var extKey = classes.OpenSubKey(ext, writable: true))
                        {
                            if (extKey is null)
                            {
                                continue;
                            }

                            var current = extKey.GetValue(string.Empty) as string;
                            if (string.Equals(current, ShellDefinitions.ProgId, StringComparison.OrdinalIgnoreCase))
                            {
                                var previous = backup?.GetValue(ext) as string;
                                if (previous is null || previous == NullMarker)
                                {
                                    extKey.DeleteValue(string.Empty, throwOnMissingValue: false);
                                }
                                else
                                {
                                    extKey.SetValue(string.Empty, previous, RegistryValueKind.String);
                                }
                            }
                        }

                        backup?.DeleteValue(ext, throwOnMissingValue: false);
                        DeleteKeyIfEmpty(classes, ext);
                    }

                    foreach (var ext in ShellDefinitions.OpenWithExtensions)
                    {
                        var openWithPath = ext + @"\OpenWithProgids";
                        using (var openWith = classes.OpenSubKey(openWithPath, writable: true))
                        {
                            openWith?.DeleteValue(ShellDefinitions.ProgId, throwOnMissingValue: false);
                        }

                        DeleteKeyIfEmpty(classes, openWithPath);
                        DeleteKeyIfEmpty(classes, ext);
                    }

                    // With associations gone the ProgID is only useful to the context-menu verbs.
                    if (!HasContextMenuVerbs(classes))
                    {
                        classes.DeleteSubKeyTree(ShellDefinitions.ProgId, throwOnMissingSubKey: false);
                    }
                }
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(ShellDefinitions.AssociationsBackupKey, throwOnMissingSubKey: false);
            var openKey = Registry.CurrentUser.OpenSubKey(@"Software\NullZip");
            var isEmpty = openKey is { ValueCount: 0, SubKeyCount: 0 };
            openKey?.Dispose();
            if (isEmpty)
            {
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\NullZip", throwOnMissingSubKey: false);
            }
            NotifyShell();
        }
    }

    public static bool IsAssociationsInstalled(string? exePath = null)
    {
        try
        {
            using var classes = Registry.CurrentUser.OpenSubKey(ShellDefinitions.ClassesRootKey);
            using var progId = classes?.OpenSubKey(ShellDefinitions.ProgId);
            if (classes is null || progId is null)
            {
                return false;
            }

            foreach (var ext in ShellDefinitions.OpenWithExtensions)
            {
                using var openWith = classes.OpenSubKey(ext + @"\OpenWithProgids");
                if (openWith?.GetValue(ShellDefinitions.ProgId) is null)
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    // ----- Headless maintenance mode -----

    /// <summary>
    /// Runs installer-owned registry actions without showing a window.
    /// Returns -1 when the arguments are not a maintenance request, 0 on success, 1 on failure.
    /// </summary>
    public static int RunMaintenance(IReadOnlyList<string> args)
    {
        if (!LaunchArguments.IsMaintenanceInvocation(args))
        {
            return -1;
        }

        try
        {
            foreach (var arg in args)
            {
                if (arg.Equals(LaunchArguments.RegisterShellFlag, StringComparison.OrdinalIgnoreCase))
                {
                    InstallContextMenus();
                }
                else if (arg.Equals(LaunchArguments.UnregisterShellFlag, StringComparison.OrdinalIgnoreCase))
                {
                    UninstallContextMenus();
                }
                else if (arg.Equals(LaunchArguments.RegisterAssociationsFlag, StringComparison.OrdinalIgnoreCase))
                {
                    InstallAssociations();
                }
                else if (arg.Equals(LaunchArguments.UnregisterAssociationsFlag, StringComparison.OrdinalIgnoreCase))
                {
                    UninstallAssociations();
                }
            }

            return 0;
        }
        catch
        {
            return 1;
        }
    }

    // ----- Helpers -----

    private static void WriteProgId(RegistryKey classes, string exe)
    {
        using var progId = classes.CreateSubKey(ShellDefinitions.ProgId, writable: true)
            ?? throw new InvalidOperationException("The NullZip.Archive ProgID could not be created.");
        progId.SetValue(string.Empty, ShellDefinitions.ProgIdDisplayName, RegistryValueKind.String);
        progId.SetValue("FriendlyTypeName", ShellDefinitions.ProgIdDisplayName, RegistryValueKind.String);

        using (var icon = progId.CreateSubKey("DefaultIcon", writable: true))
        {
            icon?.SetValue(string.Empty, ShellDefinitions.IconLocation(exe), RegistryValueKind.String);
        }

        using (var open = progId.CreateSubKey(@"shell\open", writable: true))
        {
            open?.SetValue(string.Empty, "Open with NullZip", RegistryValueKind.String);
        }

        using (var openCommand = progId.CreateSubKey(@"shell\open\command", writable: true))
        {
            openCommand?.SetValue(string.Empty, ShellDefinitions.OpenCommand(exe), RegistryValueKind.String);
        }

        using (var extract = progId.CreateSubKey(@"shell\" + ShellDefinitions.ExtractVerbName, writable: true))
        {
            extract?.SetValue(string.Empty, "Extract with NullZip\u2026", RegistryValueKind.String);
            extract?.SetValue("Icon", ShellDefinitions.IconLocation(exe), RegistryValueKind.String);
            extract?.SetValue("MultiSelectModel", "Single", RegistryValueKind.String);
        }

        using (var extractCommand = progId.CreateSubKey(@"shell\" + ShellDefinitions.ExtractVerbName + @"\command", writable: true))
        {
            extractCommand?.SetValue(string.Empty, ShellDefinitions.ExtractCommand(exe), RegistryValueKind.String);
        }
    }

    private static void WriteVerb(
        RegistryKey classes,
        string verbKey,
        string displayName,
        string exe,
        string command,
        string? multiSelectModel = null)
    {
        using var verb = classes.CreateSubKey(verbKey, writable: true);
        if (verb is null)
        {
            return;
        }

        verb.SetValue(string.Empty, displayName, RegistryValueKind.String);
        verb.SetValue("Icon", ShellDefinitions.IconLocation(exe), RegistryValueKind.String);
        if (!string.IsNullOrEmpty(multiSelectModel))
        {
            verb.SetValue("MultiSelectModel", multiSelectModel, RegistryValueKind.String);
        }

        using var commandKey = verb.CreateSubKey("command", writable: true);
        commandKey?.SetValue(string.Empty, command, RegistryValueKind.String);
    }

    private static string? GetDefault(RegistryKey classes, string subKeyPath)
    {
        using var key = classes.OpenSubKey(subKeyPath);
        return key?.GetValue(string.Empty) as string;
    }

    private static bool HasContextMenuVerbs(RegistryKey classes)
    {
        try
        {
            using var command = classes.OpenSubKey(ShellDefinitions.CompressFileVerbKey + @"\command");
            return command?.GetValue(string.Empty) is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasAssociationMarkers(RegistryKey classes)
    {
        try
        {
            using var progId = classes.OpenSubKey(ShellDefinitions.ProgId);
            using var openWith = classes.OpenSubKey(".7z\\OpenWithProgids");
            return progId is not null && openWith?.GetValue(ShellDefinitions.ProgId) is not null;
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteKeyIfEmpty(RegistryKey parent, string subKeyPath)
    {
        try
        {
            using var key = parent.OpenSubKey(subKeyPath);
            if (key is null || key.ValueCount > 0 || key.SubKeyCount > 0)
            {
                return;
            }

            key.Close();
            parent.DeleteSubKey(subKeyPath, throwOnMissingSubKey: false);
        }
        catch
        {
            // Leaving an empty key is harmless.
        }
    }

    private static void NotifyShell()
    {
        try
        {
            SHChangeNotify(ShcneAssocChanged, ShcnfIdList, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // Explorer refreshes on its own schedule if the notification fails.
        }
    }
}
