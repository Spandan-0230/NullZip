using NullZip.Core.Cli;

namespace NullZip.Core.Integration;

public enum ShellExtractionDestination
{
    /// <summary>Ask the user to choose a destination folder.</summary>
    Prompt,
    /// <summary>Extract into the folder that contains the archive.</summary>
    ArchiveFolder,
    /// <summary>Extract into a new sibling folder named after the archive.</summary>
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
/// </summary>
public static class ShellExtractionPlanner
{
    public static ShellExtractionPlan? Create(LaunchCommand command) =>
        Create(command.Action, command.Paths.FirstOrDefault());

    public static ShellExtractionPlan? Create(LaunchAction action, string? archivePath)
    {
        if (action is not (LaunchAction.Extract or LaunchAction.ExtractHere or LaunchAction.ExtractTo))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(archivePath))
        {
            return null;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(archivePath);
        }
        catch
        {
            return null;
        }

        return action switch
        {
            LaunchAction.Extract => new ShellExtractionPlan(fullPath, ShellExtractionDestination.Prompt),
            LaunchAction.ExtractHere => new ShellExtractionPlan(
                fullPath,
                ShellExtractionDestination.ArchiveFolder,
                Path.GetDirectoryName(fullPath) ?? Path.GetPathRoot(fullPath) ?? string.Empty),
            LaunchAction.ExtractTo => new ShellExtractionPlan(
                fullPath,
                ShellExtractionDestination.NewFolder,
                ArchiveNaming.GetExtractDestinationPath(fullPath)),
            _ => null
        };
    }
}
