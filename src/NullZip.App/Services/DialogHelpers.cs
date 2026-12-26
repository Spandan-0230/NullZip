using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace NullZip.App.Services;

public static class DialogHelpers
{
    public const string ArchiveFilter =
        "Archives|*.7z;*.7z.*;*.exe.*;*.zip;*.rar;*.tar;*.tar.gz;*.tgz;*.tar.bz2;*.tbz2;*.tbz;*.tar.xz;*.txz;*.tar.zst;*.tzst;*.tar.lz;*.gz;*.bz2;*.xz;*.zst;*.lz;*.cab;*.iso;*.jar;*.apk;*.nupkg;*.docx;*.xlsx;*.pptx;*.epub|Self-extracting archives|*.exe|All files|*.*";

    private static Window? Owner => Application.Current?.MainWindow is { IsLoaded: true } window ? window : null;

    public static string? PickArchive(string title = "Open archive", string? initialDirectory = null)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = ArchiveFilter,
            CheckFileExists = true,
            Multiselect = false
        };
        if (Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }
        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    public static string[] PickFiles(string title = "Add files", string? initialDirectory = null)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = "All files|*.*",
            CheckFileExists = true,
            Multiselect = true
        };
        if (Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }
        return dialog.ShowDialog(Owner) == true ? dialog.FileNames : [];
    }

    public static string[] PickFolders(string title = "Add folder", string? initialDirectory = null)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            Multiselect = true
        };
        if (Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }
        return dialog.ShowDialog(Owner) == true ? dialog.FolderNames : [];
    }

    public static string? PickFolder(string title = "Choose a folder", string? initialDirectory = null)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            Multiselect = false
        };
        if (Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }
        return dialog.ShowDialog(Owner) == true ? dialog.FolderName : null;
    }

    public static string? PickSaveArchive(string suggestedFileName, string extension, string formatName)
    {
        var dialog = new SaveFileDialog
        {
            Title = $"Save {formatName} archive",
            FileName = suggestedFileName,
            DefaultExt = extension,
            Filter = $"{formatName} archive|*{extension}|All files|*.*",
            AddExtension = true,
            OverwritePrompt = true
        };
        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    public static void OpenInExplorer(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            }
            else if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
        }
        catch
        {
            // Shell integration is best-effort.
        }
    }

    public static void OpenUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch
        {
            // Opening a system page is best-effort.
        }
    }

    public static bool IsSupportedArchive(string path) =>
        File.Exists(path) && NullZip.Core.Models.ArchiveFormatCatalog.IsSupportedArchiveExtension(path);
}
