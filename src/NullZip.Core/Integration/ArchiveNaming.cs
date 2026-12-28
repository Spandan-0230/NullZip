using System.Text.RegularExpressions;

namespace NullZip.Core.Integration;

/// <summary>
/// Pure naming helpers shared by the Explorer submenu, app launch routing, and extraction defaults.
/// The native shell extension mirrors these rules so menu labels and launched actions agree.
/// </summary>
public static class ArchiveNaming
{
    private static readonly Regex SplitSevenZipSuffix = new(@"\.7z\.\d{3,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SplitSfxSuffix = new(@"\.exe\.\d{3,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] CompoundArchiveSuffixes =
    [
        ".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst", ".tar.lz",
        ".tgz", ".tbz2", ".tbz", ".txz", ".tzst"
    ];

    /// <summary>
    /// Derives the base name used for context-menu archive names. A single folder uses its leaf
    /// name, a single file drops its final extension, and a multi-selection uses the parent folder
    /// name of the first selected item.
    /// </summary>
    public static string GetArchiveBaseName(IReadOnlyList<string> selectedPaths, Func<string, bool> isDirectory)
    {
        if (selectedPaths.Count == 0)
        {
            return "Archive";
        }

        var first = TrimTrailingSeparators(selectedPaths[0]);
        if (selectedPaths.Count == 1)
        {
            if (isDirectory(selectedPaths[0]) || isDirectory(first) || IsDirectoryLikePath(selectedPaths[0], first))
            {
                return LeafName(first, "Archive");
            }

            var fileName = Path.GetFileName(first);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return "Archive";
            }

            var stem = Path.GetFileNameWithoutExtension(fileName);
            return string.IsNullOrWhiteSpace(stem) ? fileName : stem;
        }

        var parent = Path.GetDirectoryName(first);
        if (string.IsNullOrWhiteSpace(parent))
        {
            return "Archive";
        }

        return LeafName(parent, "Archive");
    }

    /// <summary>Full path of the default archive beside the first selected item for quick-add actions.</summary>
    public static string GetQuickArchivePath(IReadOnlyList<string> selectedPaths, string formatId, Func<string, bool> isDirectory)
    {
        if (selectedPaths.Count == 0)
        {
            throw new ArgumentException("At least one selected path is required.", nameof(selectedPaths));
        }

        var first = TrimTrailingSeparators(selectedPaths[0]);
        var directory = Path.GetDirectoryName(first);
        if (string.IsNullOrWhiteSpace(directory))
        {
            // Drive and UNC roots have no parent directory; the new archive belongs beside the root.
            directory = Path.GetPathRoot(first) ?? Environment.CurrentDirectory;
        }

        var baseName = GetArchiveBaseName(selectedPaths, isDirectory);
        return Path.Combine(directory, baseName + "." + formatId.ToLowerInvariant());
    }

    /// <summary>
    /// Folder name used for "Extract to" actions. Strips split-volume and compound archive
    /// suffixes so bundle.tar.gz extracts to a bundle folder.
    /// </summary>
    public static string GetExtractFolderName(string archivePath)
    {
        var fileName = Path.GetFileName(archivePath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "extracted";
        }

        var stem = fileName;
        if (SplitSevenZipSuffix.IsMatch(stem))
        {
            stem = SplitSevenZipSuffix.Replace(stem, string.Empty);
        }
        else if (SplitSfxSuffix.IsMatch(stem))
        {
            stem = SplitSfxSuffix.Replace(stem, string.Empty);
        }
        else
        {
            var compound = CompoundArchiveSuffixes.FirstOrDefault(s => stem.EndsWith(s, StringComparison.OrdinalIgnoreCase));
            if (compound is not null)
            {
                stem = stem[..^compound.Length];
            }
            else
            {
                stem = StripFinalExtension(stem);
            }
        }

        return string.IsNullOrWhiteSpace(stem) ? "extracted" : stem;
    }

    private static string StripFinalExtension(string fileName)
    {
        var dot = fileName.LastIndexOf('.');
        return dot > 0 ? fileName[..dot] : fileName;
    }

    public static string GetExtractDestinationPath(string archivePath)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(archivePath);
        }
        catch
        {
            fullPath = archivePath;
        }

        var directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        return Path.Combine(directory, GetExtractFolderName(fullPath));
    }

    private static bool IsDirectoryLikePath(string original, string trimmed)
    {
        if (original.EndsWith(Path.DirectorySeparatorChar) || original.EndsWith(Path.AltDirectorySeparatorChar))
        {
            return true;
        }

        var root = Path.GetPathRoot(trimmed);
        return !string.IsNullOrEmpty(root) &&
               string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimTrailingSeparators(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        var root = Path.GetPathRoot(path);
        var minimumLength = root?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length ?? 0;
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length <= minimumLength)
        {
            return string.IsNullOrEmpty(root) ? trimmed : root;
        }

        return trimmed;
    }

    private static string LeafName(string path, string fallback)
    {
        var trimmed = TrimTrailingSeparators(path);
        var name = Path.GetFileName(trimmed);
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        var root = Path.GetPathRoot(trimmed);
        if (!string.IsNullOrWhiteSpace(root))
        {
            var label = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, ':');
            if (!string.IsNullOrWhiteSpace(label))
            {
                return label;
            }
        }

        return fallback;
    }
}
