namespace NullZip.Core.Cli;

public enum LaunchAction
{
    None,
    Auto,
    Open,
    Extract,
    Compress,
    Tools,
    QuickCompress,
    ExtractHere,
    ExtractTo,
    Checksum
}

/// <param name="Option">Format id for QuickCompress, or checksum id (or "all") for Checksum.</param>
/// <param name="EmailAfter">Open a new email with the finished archive attached.</param>
public sealed record LaunchCommand(
    LaunchAction Action,
    IReadOnlyList<string> Paths,
    string? Option = null,
    bool EmailAfter = false)
{
    public static readonly LaunchCommand None = new(LaunchAction.None, []);
}

/// <summary>
/// Parses command-line arguments used by shortcuts, file associations, and Explorer verbs.
/// Kept free of file-system access so it can be unit tested.
/// </summary>
public static class LaunchArguments
{
    public const string OpenFlag = "--open";
    public const string ExtractFlag = "--extract";
    public const string ExtractHereFlag = "--extract-here";
    public const string ExtractToFlag = "--extract-to";
    public const string CompressFlag = "--compress";
    public const string QuickFlag = "--quick";
    public const string ChecksumFlag = "--checksum";
    public const string EmailFlag = "--email";
    public const string ToolsFlag = "--tools";
    public const string RegisterShellFlag = "--register-shell";
    public const string UnregisterShellFlag = "--unregister-shell";
    public const string RegisterAssociationsFlag = "--register-associations";
    public const string UnregisterAssociationsFlag = "--unregister-associations";
    public const string UninstallFlag = "--uninstall";
    public const string SilentFlag = "--silent";

    public static bool HasFlag(IReadOnlyList<string> args, string flag) =>
        args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    public static bool IsMaintenanceInvocation(IReadOnlyList<string> args) =>
        HasFlag(args, RegisterShellFlag) ||
        HasFlag(args, UnregisterShellFlag) ||
        HasFlag(args, RegisterAssociationsFlag) ||
        HasFlag(args, UnregisterAssociationsFlag);

    public static bool IsUninstallInvocation(IReadOnlyList<string> args) =>
        HasFlag(args, UninstallFlag);

    public static LaunchCommand ParseInteraction(IReadOnlyList<string> args)
    {
        string? open = null;
        string? extract = null;
        string? extractHere = null;
        string? extractTo = null;
        string? quickFormat = null;
        string? checksumAlgorithm = null;
        var emailAfter = false;
        List<string>? compress = null;
        List<string>? tools = null;
        List<string>? quickPaths = null;
        List<string>? checksumPaths = null;
        var plain = new List<string>();

        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (token.Equals(EmailFlag, StringComparison.OrdinalIgnoreCase))
            {
                emailAfter = true;
                continue;
            }

            if (token.Equals(OpenFlag, StringComparison.OrdinalIgnoreCase))
            {
                if (TryTakeValue(args, ref i, out var value))
                {
                    open ??= value;
                }
                continue;
            }

            if (token.Equals(ExtractFlag, StringComparison.OrdinalIgnoreCase))
            {
                if (TryTakeValue(args, ref i, out var value))
                {
                    extract ??= value;
                }
                continue;
            }

            if (token.Equals(ExtractHereFlag, StringComparison.OrdinalIgnoreCase))
            {
                if (TryTakeValue(args, ref i, out var value))
                {
                    extractHere ??= value;
                }
                continue;
            }

            if (token.Equals(ExtractToFlag, StringComparison.OrdinalIgnoreCase))
            {
                if (TryTakeValue(args, ref i, out var value))
                {
                    extractTo ??= value;
                }
                continue;
            }

            if (token.Equals(CompressFlag, StringComparison.OrdinalIgnoreCase))
            {
                compress ??= [];
                while (i + 1 < args.Count && !IsFlag(args[i + 1]))
                {
                    compress.Add(args[++i]);
                }
                continue;
            }

            if (token.Equals(QuickFlag, StringComparison.OrdinalIgnoreCase))
            {
                quickPaths ??= [];
                if (TryTakeValue(args, ref i, out var format))
                {
                    quickFormat ??= format;
                }
                while (i + 1 < args.Count && !IsFlag(args[i + 1]))
                {
                    quickPaths.Add(args[++i]);
                }
                continue;
            }

            if (token.Equals(ChecksumFlag, StringComparison.OrdinalIgnoreCase))
            {
                checksumPaths ??= [];
                if (TryTakeValue(args, ref i, out var algorithm))
                {
                    checksumAlgorithm ??= algorithm;
                }
                while (i + 1 < args.Count && !IsFlag(args[i + 1]))
                {
                    checksumPaths.Add(args[++i]);
                }
                continue;
            }

            if (token.Equals(ToolsFlag, StringComparison.OrdinalIgnoreCase))
            {
                tools ??= [];
                while (i + 1 < args.Count && !IsFlag(args[i + 1]))
                {
                    tools.Add(args[++i]);
                }
                continue;
            }

            if (!IsFlag(token))
            {
                plain.Add(token);
            }
        }

        if (!string.IsNullOrWhiteSpace(extractHere))
        {
            return new LaunchCommand(LaunchAction.ExtractHere, [extractHere]);
        }

        if (!string.IsNullOrWhiteSpace(extractTo))
        {
            return new LaunchCommand(LaunchAction.ExtractTo, [extractTo]);
        }

        if (!string.IsNullOrWhiteSpace(extract))
        {
            return new LaunchCommand(LaunchAction.Extract, [extract]);
        }

        if (!string.IsNullOrWhiteSpace(checksumAlgorithm))
        {
            return new LaunchCommand(LaunchAction.Checksum, checksumPaths ?? [], checksumAlgorithm);
        }

        if (!string.IsNullOrWhiteSpace(quickFormat))
        {
            return new LaunchCommand(LaunchAction.QuickCompress, quickPaths ?? [], quickFormat, emailAfter);
        }

        if (!string.IsNullOrWhiteSpace(open))
        {
            return new LaunchCommand(LaunchAction.Open, [open]);
        }

        if (compress is not null)
        {
            return new LaunchCommand(LaunchAction.Compress, compress, EmailAfter: emailAfter);
        }

        if (tools is not null)
        {
            return new LaunchCommand(LaunchAction.Tools, tools);
        }

        if (plain.Count > 0)
        {
            return new LaunchCommand(LaunchAction.Auto, plain);
        }

        return LaunchCommand.None;
    }

    private static bool IsFlag(string token) => token.StartsWith("--", StringComparison.Ordinal);

    private static bool TryTakeValue(IReadOnlyList<string> args, ref int index, out string value)
    {
        if (index + 1 < args.Count && !IsFlag(args[index + 1]))
        {
            value = args[++index];
            return !string.IsNullOrWhiteSpace(value);
        }

        value = string.Empty;
        return false;
    }
}
