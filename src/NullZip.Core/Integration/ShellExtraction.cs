using NullZip.Core.Cli;

namespace NullZip.Core.Integration;

public enum ShellExtractionDestination
{
    /// <summary>Ask the user to choose one destination folder for the selection.</summary>
    Prompt,
    /// <summary>Extract into the folder that contains each archive.</summary>
    ArchiveFolder,
    /// <summary>Extract into a new sibling folder named after each archive.</summary>
    NewFolder
}

public sealed record ShellExtractionPlan(
    string ArchivePath,
    ShellExtractionDestination Destination,
    string? TargetFolder = null)
{
    public bool NeedsDestinationPrompt => Destination == ShellExtractionDestination.Prompt;
}

/// <summary>
/// Resolves the Explorer extraction verbs into direct extraction plans. All three verbs share
/// the same queue-first path (never Browse inspection); only their destination differs.
/// Multiple archives share one folder for Extract files, use each archive's folder for
/// Extract Here, and receive sibling folders with unique names for Extract to.
/// </summary>
public static class ShellExtractionPlanner
{
    public static IReadOnlyList<ShellExtractionPlan> Create(LaunchCommand command) =>
        Create(command.Action, command.Paths);

    public static IReadOnlyList<ShellExtractionPlan> Create(LaunchAction action, IReadOnlyList<string> archivePaths)
    {
        if (action is not (LaunchAction.Extract or LaunchAction.ExtractHere or LaunchAction.ExtractTo))
        {
            return [];
        }

        var plans = new List<ShellExtractionPlan>();
        var seenArchives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var archivePath in archivePaths)
        {
            if (string.IsNullOrWhiteSpace(archivePath))
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(archivePath);
            }
            catch
            {
                continue;
            }

            if (!seenArchives.Add(fullPath))
            {
                continue;
            }

            switch (action)
            {
                case LaunchAction.Extract:
                    plans.Add(new ShellExtractionPlan(fullPath, ShellExtractionDestination.Prompt));
                    break;
                case LaunchAction.ExtractHere:
                    plans.Add(new ShellExtractionPlan(
                        fullPath,
                        ShellExtractionDestination.ArchiveFolder,
                        Path.GetDirectoryName(fullPath) ?? Path.GetPathRoot(fullPath) ?? string.Empty));
                    break;
                case LaunchAction.ExtractTo:
                    var folder = UniqueFolder(ArchiveNaming.GetExtractDestinationPath(fullPath), usedFolders);
                    usedFolders.Add(folder);
                    plans.Add(new ShellExtractionPlan(fullPath, ShellExtractionDestination.NewFolder, folder));
                    break;
            }
        }

        return plans;
    }

    private static string UniqueFolder(string basePath, HashSet<string> usedFolders)
    {
        if (!usedFolders.Contains(basePath))
        {
            return basePath;
        }

        var directory = Path.GetDirectoryName(basePath) ?? string.Empty;
        var name = Path.GetFileName(basePath);
        for (var index = 2; ; index++)
        {
            var candidate = Path.Combine(directory, $"{name} ({index})");
            if (!usedFolders.Contains(candidate))
            {
                return candidate;
            }
        }
    }
}
