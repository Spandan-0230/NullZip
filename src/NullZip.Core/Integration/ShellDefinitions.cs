namespace NullZip.Core.Integration;

/// <summary>
/// Registry layout and command templates for per-user Explorer integration. Kept in Core so
/// command-line quoting and extension lists can be unit tested without touching the registry.
/// All paths are relative to HKCU\Software\Classes unless noted otherwise.
/// </summary>
public static class ShellDefinitions
{
    public const string ProgId = "NullZip.Archive";
    public const string ProgIdDisplayName = "NullZip Archive";
    public const string ArchiveProgIdKey = @"Software\Classes\" + ProgId;
    public const string ClassesRootKey = @"Software\Classes";
    public const string CompressFileVerbKey = @"*\shell\NullZip.Compress";
    public const string CompressFolderVerbKey = @"Directory\shell\NullZip.Compress";
    public const string CompressBackgroundVerbKey = @"Directory\Background\shell\NullZip.Create";
    public const string OpenVerbName = "open";
    public const string ExtractVerbName = "NullZip.Extract";
    public const string SystemOpenVerbName = "NullZip.Open";
    public const string SystemExtractVerbName = "NullZip.Extract";
    public const string AppPathsKey = @"Software\Microsoft\Windows\CurrentVersion\App Paths\NullZip.exe";
    public const string AssociationsBackupKey = @"Software\NullZip\AssociationsBackup";
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NullZip";

    /// <summary>Archive-only extensions whose default handler is offered to NullZip.</summary>
    public static readonly IReadOnlyList<string> DefaultAssociationExtensions =
    [
        ".7z", ".zip", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".tbz",
        ".xz", ".txz", ".zst", ".tzst", ".lz", ".arj", ".arc", ".ace", ".lzh",
        ".lha", ".cab", ".iso", ".xar", ".cpio", ".nupkg"
    ];

    /// <summary>Additional container formats added to the \"Open with\" list only.</summary>
    public static readonly IReadOnlyList<string> OpenWithOnlyExtensions =
    [
        ".ar", ".jar", ".apk", ".docx", ".xlsx", ".pptx", ".epub"
    ];

    public static IReadOnlyList<string> OpenWithExtensions { get; } =
        DefaultAssociationExtensions.Concat(OpenWithOnlyExtensions).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Class-relative key for the \"Open with NullZip\" verb shown on archive file types.</summary>
    public static string SystemOpenVerbKey(string extension) =>
        $@"SystemFileAssociations\{extension}\shell\{SystemOpenVerbName}";

    /// <summary>Class-relative key for the \"Extract with NullZip\" verb shown on archive file types.</summary>
    public static string SystemExtractVerbKey(string extension) =>
        $@"SystemFileAssociations\{extension}\shell\{SystemExtractVerbName}";

    public static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

    public static string OpenCommand(string exePath) => $"{Quote(exePath)} --open \"%1\"";

    public static string ExtractCommand(string exePath) => $"{Quote(exePath)} --extract \"%1\"";

    public static string CompressFileCommand(string exePath) => $"{Quote(exePath)} --compress \"%1\"";

    public static string CompressBackgroundCommand(string exePath) => $"{Quote(exePath)} --compress \"%V\"";

    public static string IconLocation(string exePath) => $"{Quote(exePath)},0";

    public static string UninstallCommand(string exePath) => $"{Quote(exePath)} --uninstall";

    public static string QuietUninstallCommand(string exePath) => $"{Quote(exePath)} --uninstall --silent";
}
