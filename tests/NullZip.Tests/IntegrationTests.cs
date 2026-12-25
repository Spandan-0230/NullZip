using NullZip.Core.Cli;
using NullZip.Core.Integration;

namespace NullZip.Tests;

public sealed class LaunchArgumentsTests
{
    [Fact]
    public void ParseOpen_ReturnsSingleArchive()
    {
        var command = LaunchArguments.ParseInteraction(["--open", @"C:\Archives\sample.zip"]);

        Assert.Equal(LaunchAction.Open, command.Action);
        Assert.Equal([@"C:\Archives\sample.zip"], command.Paths);
    }

    [Fact]
    public void ParseExtract_ReturnsExtractAction()
    {
        var command = LaunchArguments.ParseInteraction(["--extract", @"D:\Downloads\bundle.7z"]);

        Assert.Equal(LaunchAction.Extract, command.Action);
        Assert.Equal([@"D:\Downloads\bundle.7z"], command.Paths);
    }

    [Fact]
    public void ParseCompress_CollectsMultiplePathsUntilNextFlag()
    {
        var command = LaunchArguments.ParseInteraction(
            ["--compress", @"C:\one.txt", @"C:\two.txt", @"C:\Folder With Spaces", "--silent"]);

        Assert.Equal(LaunchAction.Compress, command.Action);
        Assert.Equal([@"C:\one.txt", @"C:\two.txt", @"C:\Folder With Spaces"], command.Paths);
    }

    [Fact]
    public void ParseTools_CollectsFiles()
    {
        var command = LaunchArguments.ParseInteraction(["--tools", "a.bin", "b.bin"]);

        Assert.Equal(LaunchAction.Tools, command.Action);
        Assert.Equal(["a.bin", "b.bin"], command.Paths);
    }

    [Fact]
    public void ParsePlainPaths_ReturnsAutoAndKeepsAllPaths()
    {
        var command = LaunchArguments.ParseInteraction([@"C:\a.txt", @"C:\b.txt"]);

        Assert.Equal(LaunchAction.Auto, command.Action);
        Assert.Equal([@"C:\a.txt", @"C:\b.txt"], command.Paths);
    }

    [Fact]
    public void ParseEmpty_ReturnsNone()
    {
        Assert.Equal(LaunchAction.None, LaunchArguments.ParseInteraction([]).Action);
        Assert.Equal(LaunchAction.None, LaunchArguments.ParseInteraction(["--silent"]).Action);
    }

    [Fact]
    public void ParseIsCaseInsensitiveAndIgnoresUnknownFlags()
    {
        var command = LaunchArguments.ParseInteraction(["--OPEN", @"C:\a.rar", "--whatever"]);

        Assert.Equal(LaunchAction.Open, command.Action);
        Assert.Equal([@"C:\a.rar"], command.Paths);
    }

    [Fact]
    public void ParseFlagWithoutValue_ReturnsNone()
    {
        Assert.Equal(LaunchAction.None, LaunchArguments.ParseInteraction(["--extract"]).Action);
        Assert.Equal(LaunchAction.None, LaunchArguments.ParseInteraction(["--open", "--silent"]).Action);
    }

    [Fact]
    public void ParseToolsOrCompressWithoutPaths_StillRoutesToPage()
    {
        var tools = LaunchArguments.ParseInteraction(["--tools"]);
        Assert.Equal(LaunchAction.Tools, tools.Action);
        Assert.Empty(tools.Paths);

        var compress = LaunchArguments.ParseInteraction(["--compress"]);
        Assert.Equal(LaunchAction.Compress, compress.Action);
        Assert.Empty(compress.Paths);
    }

    [Fact]
    public void ParseFlagPrecedence_ExtractBeforeOpenBeforeCompress()
    {
        var command = LaunchArguments.ParseInteraction(
            ["--compress", "a.txt", "--open", "b.zip", "--extract", "c.7z"]);

        Assert.Equal(LaunchAction.Extract, command.Action);
        Assert.Equal(["c.7z"], command.Paths);
    }

    [Fact]
    public void MaintenanceFlags_AreRecognizedSeparatelyFromUninstall()
    {
        Assert.True(LaunchArguments.IsMaintenanceInvocation(["--register-shell"]));
        Assert.True(LaunchArguments.IsMaintenanceInvocation(["--unregister-shell"]));
        Assert.True(LaunchArguments.IsMaintenanceInvocation(["--register-associations"]));
        Assert.True(LaunchArguments.IsMaintenanceInvocation(["--unregister-associations"]));
        Assert.False(LaunchArguments.IsMaintenanceInvocation(["--uninstall"]));
        Assert.False(LaunchArguments.IsMaintenanceInvocation(["--open", "a.zip"]));
        Assert.True(LaunchArguments.IsUninstallInvocation(["--uninstall", "--silent"]));
        Assert.False(LaunchArguments.IsUninstallInvocation(["--open", "a.zip"]));
        Assert.True(LaunchArguments.HasFlag(["--silent"], LaunchArguments.SilentFlag));
    }
}

public sealed class ShellDefinitionsTests
{
    [Fact]
    public void Commands_QuoteExecutableAndPassExplorerPlaceholders()
    {
        var exe = @"C:\Program Files\NullZip\NullZip.exe";

        Assert.Equal("\"C:\\Program Files\\NullZip\\NullZip.exe\" --open \"%1\"", ShellDefinitions.OpenCommand(exe));
        Assert.Equal("\"C:\\Program Files\\NullZip\\NullZip.exe\" --extract \"%1\"", ShellDefinitions.ExtractCommand(exe));
        Assert.Equal("\"C:\\Program Files\\NullZip\\NullZip.exe\" --compress \"%1\"", ShellDefinitions.CompressFileCommand(exe));
        Assert.Equal("\"C:\\Program Files\\NullZip\\NullZip.exe\" --compress \"%V\"", ShellDefinitions.CompressBackgroundCommand(exe));
        Assert.Equal("\"C:\\Program Files\\NullZip\\NullZip.exe\",0", ShellDefinitions.IconLocation(exe));
        Assert.Equal("\"C:\\Program Files\\NullZip\\NullZip.exe\" --uninstall", ShellDefinitions.UninstallCommand(exe));
        Assert.Equal("\"C:\\Program Files\\NullZip\\NullZip.exe\" --uninstall --silent", ShellDefinitions.QuietUninstallCommand(exe));
    }

    [Fact]
    public void Quote_EscapesEmbeddedQuotes()
    {
        Assert.Equal("\"a\\\"b\"", ShellDefinitions.Quote("a\"b"));
    }

    [Fact]
    public void Extensions_AreUniqueLowercaseAndIncludeCommonFormats()
    {
        Assert.Equal(ShellDefinitions.OpenWithExtensions.Count, ShellDefinitions.OpenWithExtensions.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(ShellDefinitions.OpenWithExtensions, ext => Assert.StartsWith(".", ext));
        Assert.All(ShellDefinitions.OpenWithExtensions, ext => Assert.Equal(ext.ToLowerInvariant(), ext));

        foreach (var common in new[] { ".7z", ".zip", ".rar", ".tar", ".gz", ".xz", ".zst", ".cab", ".iso" })
        {
            Assert.Contains(common, ShellDefinitions.DefaultAssociationExtensions);
            Assert.Contains(common, ShellDefinitions.OpenWithExtensions);
        }

        foreach (var extra in new[] { ".jar", ".apk", ".docx", ".xlsx", ".pptx", ".epub" })
        {
            Assert.Contains(extra, ShellDefinitions.OpenWithOnlyExtensions);
            Assert.Contains(extra, ShellDefinitions.OpenWithExtensions);
        }
    }

    [Fact]
    public void DefaultExtensionsAndOpenWithOnly_AreDisjoint()
    {
        Assert.Empty(ShellDefinitions.DefaultAssociationExtensions.Intersect(
            ShellDefinitions.OpenWithOnlyExtensions, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void SystemFileAssociationKeys_TargetPerExtensionVerbs()
    {
        Assert.Equal(@"SystemFileAssociations\.zip\shell\NullZip.Open", ShellDefinitions.SystemOpenVerbKey(".zip"));
        Assert.Equal(@"SystemFileAssociations\.7z\shell\NullZip.Extract", ShellDefinitions.SystemExtractVerbKey(".7z"));
    }

    [Fact]
    public void RegistryRoots_ArePerUserClassesAndUninstallLocations()
    {
        Assert.Equal(@"Software\Classes\NullZip.Archive", ShellDefinitions.ArchiveProgIdKey);
        Assert.Equal(@"*\shell\NullZip.Compress", ShellDefinitions.CompressFileVerbKey);
        Assert.Equal(@"Directory\shell\NullZip.Compress", ShellDefinitions.CompressFolderVerbKey);
        Assert.Equal(@"Directory\Background\shell\NullZip.Create", ShellDefinitions.CompressBackgroundVerbKey);
        Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\NullZip", ShellDefinitions.UninstallKey);
    }
}

public sealed class InstallLayoutTests
{
    [Fact]
    public void DefaultInstallDirectory_IsPerUserProgramsFolder()
    {
        Assert.Equal(@"C:\Users\Sam\AppData\Local\Programs\NullZip",
            InstallLayout.DefaultInstallDirectory(@"C:\Users\Sam\AppData\Local"));
        Assert.Equal(@"C:\Apps\NullZip\NullZip.exe",
            InstallLayout.InstalledExePath(@"C:\Apps\NullZip"));
    }

    [Fact]
    public void Shortcuts_LiveInStartMenuAndDesktop()
    {
        Assert.Equal(@"C:\Users\Sam\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\NullZip.lnk",
            InstallLayout.StartMenuShortcutPath(@"C:\Users\Sam\AppData\Roaming"));
        Assert.Equal(@"C:\Users\Sam\Desktop\NullZip.lnk",
            InstallLayout.DesktopShortcutPath(@"C:\Users\Sam\Desktop"));
    }

    [Fact]
    public void SettingsDirectory_IsUnderRoamingAppData()
    {
        Assert.Equal(@"C:\Users\Sam\AppData\Roaming\NullZip",
            InstallLayout.SettingsDirectory(@"C:\Users\Sam\AppData\Roaming"));
    }
}
