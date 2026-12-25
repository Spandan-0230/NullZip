namespace NullZip.Core.Cli;

public enum LaunchAction
{
    None,
    Auto,
    Open,
    Extract,
    Compress,
    Tools
}

public sealed record LaunchCommand(LaunchAction Action, IReadOnlyList<string> Paths)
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
    public const string CompressFlag = "--compress";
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
        List<string>? compress = null;
        List<string>? tools = null;
        var plain = new List<string>();

        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (string.IsNullOrWhiteSpace(token))
            {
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

            if (token.Equals(CompressFlag, StringComparison.OrdinalIgnoreCase))
            {
                compress ??= [];
                while (i + 1 < args.Count && !IsFlag(args[i + 1]))
                {
                    compress.Add(args[++i]);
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

        if (!string.IsNullOrWhiteSpace(extract))
        {
            return new LaunchCommand(LaunchAction.Extract, [extract]);
        }

        if (!string.IsNullOrWhiteSpace(open))
        {
            return new LaunchCommand(LaunchAction.Open, [open]);
        }

        if (compress is not null)
        {
            return new LaunchCommand(LaunchAction.Compress, compress);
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
