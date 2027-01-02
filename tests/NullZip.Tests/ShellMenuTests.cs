using NullZip.Core.Cli;
using NullZip.Core.Integration;

namespace NullZip.Tests;

public sealed class ShellLaunchArgumentsTests
{
    [Fact]
    public void ParseCompressWithEmail_SetsModifier()
    {
        var command = LaunchArguments.ParseInteraction(
            ["--email", "--compress", @"C:\Spandan"]);

        Assert.Equal(LaunchAction.Compress, command.Action);
        Assert.True(command.EmailAfter);
        Assert.Equal([@"C:\Spandan"], command.Paths);
    }

    [Theory]
    [InlineData("7z", false)]
    [InlineData("zip", false)]
    [InlineData("7z", true)]
    [InlineData("zip", true)]
    public void ParseQuickCompress_ReadsFormatAndPaths(string format, bool email)
    {
        var args = email
            ? new[] { "--quick", format, @"C:\Work\Spandan", "--email" }
            : new[] { "--quick", format, @"C:\Work\Spandan" };

        var command = LaunchArguments.ParseInteraction(args);

        Assert.Equal(LaunchAction.QuickCompress, command.Action);
        Assert.Equal(format, command.Option);
        Assert.Equal([@"C:\Work\Spandan"], command.Paths);
        Assert.Equal(email, command.EmailAfter);
    }

    [Fact]
    public void ParseQuickCompressWithoutFormat_ReturnsNone()
    {
        Assert.Equal(LaunchAction.None, LaunchArguments.ParseInteraction(["--quick"]).Action);
        Assert.Equal(LaunchAction.None, LaunchArguments.ParseInteraction(["--quick", "--email"]).Action);
    }

    [Fact]
    public void ParseChecksum_ReadsAlgorithmAndMultiplePaths()
    {
        var command = LaunchArguments.ParseInteraction(
            ["--checksum", "sha256", @"C:\one.bin", @"C:\folder with spaces"]);

        Assert.Equal(LaunchAction.Checksum, command.Action);
        Assert.Equal("sha256", command.Option);
        Assert.Equal([@"C:\one.bin", @"C:\folder with spaces"], command.Paths);
        Assert.False(command.EmailAfter);
    }

    [Fact]
    public void ParseChecksumAll_AcceptsStarOption()
    {
        var command = LaunchArguments.ParseInteraction(["--checksum", "all", "file.bin"]);

        Assert.Equal(LaunchAction.Checksum, command.Action);
        Assert.Equal("all", command.Option);
        Assert.Equal(["file.bin"], command.Paths);
    }

    [Theory]
    [InlineData("--extract-here", LaunchAction.ExtractHere)]
    [InlineData("--extract-to", LaunchAction.ExtractTo)]
    public void ParseExtractShortcuts_ReturnDedicatedActions(string flag, LaunchAction expected)
    {
        var command = LaunchArguments.ParseInteraction([flag, @"D:\Downloads\bundle.tar.gz"]);

        Assert.Equal(expected, command.Action);
        Assert.Equal([@"D:\Downloads\bundle.tar.gz"], command.Paths);
    }

    [Fact]
    public void ParseExtractHereTakesPrecedenceOverOtherFlags()
    {
        var command = LaunchArguments.ParseInteraction(
            ["--compress", "a.txt", "--extract-here", "b.7z", "--open", "c.zip"]);

        Assert.Equal(LaunchAction.ExtractHere, command.Action);
        Assert.Equal(["b.7z"], command.Paths);
    }

    [Fact]
    public void EmailFlagAlone_IsIgnored()
    {
        Assert.Equal(LaunchAction.None, LaunchArguments.ParseInteraction(["--email"]).Action);
    }
}

public sealed class ShellExtractionPlannerTests
{
    [Fact]
    public void ParseExtract_PlansDestinationPrompt()
    {
        var command = LaunchArguments.ParseInteraction(["--extract", @"D:\Downloads\bundle.7z"]);
        var plan = Assert.Single(ShellExtractionPlanner.Create(command));

        Assert.Equal(@"D:\Downloads\bundle.7z", plan.ArchivePath);
        Assert.Equal(ShellExtractionDestination.Prompt, plan.Destination);
        Assert.True(plan.NeedsDestinationPrompt);
        Assert.Null(plan.TargetFolder);
    }

    [Fact]
    public void ParseExtractHere_PlansArchiveFolderWithoutPrompt()
    {
        var command = LaunchArguments.ParseInteraction(["--extract-here", @"D:\Downloads\bundle.tar.gz"]);
        var plan = Assert.Single(ShellExtractionPlanner.Create(command));

        Assert.Equal(@"D:\Downloads\bundle.tar.gz", plan.ArchivePath);
        Assert.Equal(ShellExtractionDestination.ArchiveFolder, plan.Destination);
        Assert.False(plan.NeedsDestinationPrompt);
        Assert.Equal(@"D:\Downloads", plan.TargetFolder);
    }

    [Fact]
    public void ParseExtractTo_PlansSiblingFolderLikeExtractHere()
    {
        var here = Assert.Single(ShellExtractionPlanner.Create(
            LaunchArguments.ParseInteraction(["--extract-here", @"D:\Downloads\bundle.tar.gz"])));
        var to = Assert.Single(ShellExtractionPlanner.Create(
            LaunchArguments.ParseInteraction(["--extract-to", @"D:\Downloads\bundle.tar.gz"])));

        Assert.False(here.NeedsDestinationPrompt);
        Assert.False(to.NeedsDestinationPrompt);
        Assert.Equal(ShellExtractionDestination.NewFolder, to.Destination);
        Assert.Equal(@"D:\Downloads\bundle", to.TargetFolder);
    }

    [Theory]
    [InlineData("--extract")]
    [InlineData("--extract-here")]
    [InlineData("--extract-to")]
    public void ParseExtractMultiplePaths_AcceptsWholeSelection(string flag)
    {
        var command = LaunchArguments.ParseInteraction(
            [flag, @"D:\Downloads\one.zip", @"D:\Downloads\two.zip", @"D:\Other\three.7z"]);

        Assert.Equal([@"D:\Downloads\one.zip", @"D:\Downloads\two.zip", @"D:\Other\three.7z"], command.Paths);
    }

    [Fact]
    public void MultipleExtract_AllShareOnePromptedDestination()
    {
        var plans = ShellExtractionPlanner.Create(
            LaunchArguments.ParseInteraction(["--extract", @"D:\Downloads\a.zip", @"D:\Other\b.zip"]));

        Assert.Equal(2, plans.Count);
        Assert.All(plans, plan =>
        {
            Assert.Equal(ShellExtractionDestination.Prompt, plan.Destination);
            Assert.True(plan.NeedsDestinationPrompt);
            Assert.Null(plan.TargetFolder);
        });
    }

    [Fact]
    public void MultipleExtractHere_UsesEachArchiveFolder()
    {
        var plans = ShellExtractionPlanner.Create(
            LaunchArguments.ParseInteraction(["--extract-here", @"D:\One\a.zip", @"D:\Two\b.zip"]));

        Assert.Equal(2, plans.Count);
        Assert.Equal(@"D:\One", plans[0].TargetFolder);
        Assert.Equal(@"D:\Two", plans[1].TargetFolder);
    }

    [Fact]
    public void MultipleExtractTo_CreatesSeparateUniqueFolders()
    {
        var plans = ShellExtractionPlanner.Create(
            LaunchArguments.ParseInteraction(
                ["--extract-to", @"D:\Downloads\a.zip", @"D:\Downloads\a.7z", @"D:\Downloads\b.zip"]));

        Assert.Equal(3, plans.Count);
        Assert.Equal(@"D:\Downloads\a", plans[0].TargetFolder);
        Assert.Equal(@"D:\Downloads\a (2)", plans[1].TargetFolder);
        Assert.Equal(@"D:\Downloads\b", plans[2].TargetFolder);
    }

    [Fact]
    public void DuplicateArchivePaths_ArePlannedOnce()
    {
        var plans = ShellExtractionPlanner.Create(
            LaunchAction.ExtractHere,
            [@"D:\One\a.zip", @"D:\One\a.zip"]);

        Assert.Single(plans);
    }

    [Theory]
    [InlineData(LaunchAction.Open)]
    [InlineData(LaunchAction.Compress)]
    [InlineData(LaunchAction.Checksum)]
    [InlineData(LaunchAction.Auto)]
    public void NonExtractActions_ReturnNoPlan(LaunchAction action)
    {
        Assert.Empty(ShellExtractionPlanner.Create(action, [@"D:\Downloads\bundle.7z"]));
    }
}

public sealed class ShellExtensionDefinitionTests
{
    [Fact]
    public void ShellExtension_UsesPerUserClsidLayout()
    {
        Assert.Matches(@"^\{[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}\}$", ShellDefinitions.ShellExtensionClsid);
        Assert.Equal(@"CLSID\" + ShellDefinitions.ShellExtensionClsid, ShellDefinitions.ShellExtensionClsidKey);
        Assert.Equal(@"*\shellex\ContextMenuHandlers\NullZip", ShellDefinitions.ShellExtensionFileHandlerKey);
        Assert.Equal(@"Directory\shellex\ContextMenuHandlers\NullZip", ShellDefinitions.ShellExtensionFolderHandlerKey);
        Assert.EndsWith(".dll", ShellDefinitions.ShellExtensionFileName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShellExtensionPath_LivesBesideInstalledExecutable()
    {
        Assert.Equal(@"C:\Program Files\NullZip\NullZip.Shell.dll",
            ShellDefinitions.ShellExtensionPath(@"C:\Program Files\NullZip\NullZip.exe"));
    }
}

public sealed class ArchiveNamingTests
{
    private static bool IsDirectory(string path) =>
        string.Equals(path.TrimEnd('\\'), @"C:\Work\folders\Spandan", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void SingleFolder_UsesFolderLeafName()
    {
        Assert.Equal("Spandan", ArchiveNaming.GetArchiveBaseName([@"C:\Work\folders\Spandan"], IsDirectory));
        Assert.Equal("Spandan", ArchiveNaming.GetArchiveBaseName([@"C:\Work\folders\Spandan\"], IsDirectory));
    }

    [Theory]
    [InlineData(@"C:\Work\files\notes.txt", "notes")]
    [InlineData(@"C:\Work\files\bundle.tar.gz", "bundle.tar")]
    [InlineData(@"C:\Work\files\noextension", "noextension")]
    public void SingleFile_DropsFinalExtension(string path, string expected)
    {
        Assert.Equal(expected, ArchiveNaming.GetArchiveBaseName([path], IsDirectory));
    }

    [Fact]
    public void MultiSelection_UsesParentFolderName()
    {
        var paths = new[] { @"C:\Work\folders\Spandan\a.txt", @"C:\Work\folders\Spandan\b.txt" };

        Assert.Equal("Spandan", ArchiveNaming.GetArchiveBaseName(paths, IsDirectory));
    }

    [Theory]
    [InlineData("bundle.7z", "bundle")]
    [InlineData("bundle.zip", "bundle")]
    [InlineData("bundle.tar.gz", "bundle")]
    [InlineData("bundle.tgz", "bundle")]
    [InlineData("bundle.tar.bz2", "bundle")]
    [InlineData("bundle.tar.zst", "bundle")]
    [InlineData("bundle.tar.lz", "bundle")]
    [InlineData("bundle.7z.001", "bundle")]
    [InlineData("bundle.exe", "bundle")]
    [InlineData("bundle.exe.001", "bundle")]
    [InlineData("notes.txt.gz", "notes.txt")]
    [InlineData("noext", "noext")]
    [InlineData(".gitignore", ".gitignore")]
    public void ExtractFolderName_StripsArchiveSuffixes(string archiveName, string expected)
    {
        Assert.Equal(expected, ArchiveNaming.GetExtractFolderName(Path.Combine(@"C:\Archives", archiveName)));
    }

    [Fact]
    public void QuickArchivePath_IsBesideSelectionWithRequestedFormat()
    {
        Assert.Equal(@"C:\Work\folders\Spandan.7z",
            ArchiveNaming.GetQuickArchivePath([@"C:\Work\folders\Spandan"], "7z", IsDirectory));
        Assert.Equal(@"C:\Work\files\notes.zip",
            ArchiveNaming.GetQuickArchivePath([@"C:\Work\files\notes.txt"], "ZIP", IsDirectory));
        Assert.Equal(@"C:\Work\folders\Spandan\Spandan.zip",
            ArchiveNaming.GetQuickArchivePath([@"C:\Work\folders\Spandan\a.txt", @"C:\Work\folders\Spandan\b.txt"], "zip", IsDirectory));
        Assert.Equal(@"C:\C.7z",
            ArchiveNaming.GetQuickArchivePath([@"C:\"], "7z", IsDirectory));
    }

    [Fact]
    public void ExtractDestination_IsSiblingFolder()
    {
        Assert.Equal(@"C:\Archives\bundle", ArchiveNaming.GetExtractDestinationPath(@"C:\Archives\bundle.tar.gz"));
    }
}

public sealed class EmailDraftTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "NullZipEmailDraftTests-" + Guid.NewGuid().ToString("N"));

    public EmailDraftTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
            // Temp cleanup is best-effort in tests.
        }
    }

    [Fact]
    public void SingleArchive_AttachesOnlyItself()
    {
        var archive = Path.Combine(_directory, "bundle.7z");
        File.WriteAllText(archive, "archive");

        Assert.Equal([archive], EmailDraft.ResolveAttachments(archive, splitVolumes: false));
    }

    [Fact]
    public void SingleVolume_ExpandsAllCompanionVolumesInOrder()
    {
        var first = Path.Combine(_directory, "bundle.7z.001");
        var second = Path.Combine(_directory, "bundle.7z.002");
        var third = Path.Combine(_directory, "bundle.7z.003");
        File.WriteAllText(first, "1");
        File.WriteAllText(second, "2");
        File.WriteAllText(third, "3");

        Assert.Equal([first, second, third], EmailDraft.ResolveAttachments(first, splitVolumes: true));
        Assert.Equal([first, second, third], EmailDraft.ResolveAttachments(Path.Combine(_directory, "bundle.7z"), splitVolumes: true));
    }

    [Fact]
    public void SplitSfx_AttachesStubThenImageVolumes()
    {
        var stub = Path.Combine(_directory, "setup.exe");
        var first = Path.Combine(_directory, "setup.7z.001");
        var second = Path.Combine(_directory, "setup.7z.002");
        File.WriteAllText(stub, "stub");
        File.WriteAllText(first, "1");
        File.WriteAllText(second, "2");

        Assert.Equal([stub, first, second], EmailDraft.ResolveAttachments(stub, splitVolumes: true));
    }

    [Fact]
    public void SplitVolumesWithoutReportedPrimary_StillAttachVolumes()
    {
        var first = Path.Combine(_directory, "bundle.7z.001");
        var second = Path.Combine(_directory, "bundle.7z.002");
        File.WriteAllText(first, "1");
        File.WriteAllText(second, "2");

        Assert.Equal([first, second],
            EmailDraft.ResolveAttachments(Path.Combine(_directory, "bundle.7z"), splitVolumes: true));
    }

    [Fact]
    public void MissingOutput_ReturnsNoAttachments()
    {
        Assert.Empty(EmailDraft.ResolveAttachments(Path.Combine(_directory, "missing.7z"), splitVolumes: false));
        Assert.Empty(EmailDraft.ResolveAttachments(null, splitVolumes: true));
    }

    [Fact]
    public void BuildMailtoUri_EscapesSubject()
    {
        Assert.Equal("mailto:", EmailDraft.BuildMailtoUri(null));
        Assert.Equal("mailto:?subject=bundle.7z", EmailDraft.BuildMailtoUri("bundle.7z"));
        Assert.Equal("mailto:?subject=a%20%26%20b.zip", EmailDraft.BuildMailtoUri("a & b.zip"));
    }
}
