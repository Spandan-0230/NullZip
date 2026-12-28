using System.Security.Cryptography;
using System.Text;
using NullZip.Core.Integration;

namespace NullZip.Tests;

public class UpdateTests
{
    [Theory]
    [InlineData("0.1.0", 0, 1, 0)]
    [InlineData("v0.1.0", 0, 1, 0)]
    [InlineData("V2.10.3", 2, 10, 3)]
    [InlineData("0.1.0+357754b", 0, 1, 0)]
    [InlineData("0.2.0-beta.1", 0, 2, 0)]
    [InlineData("1.3", 1, 3, 0)]
    [InlineData("0.1.0.0", 0, 1, 0)]
    public void AppVersion_ParsesCommonForms(string text, int major, int minor, int patch)
    {
        Assert.True(AppVersion.TryParse(text, out var version));
        Assert.Equal(new AppVersion(major, minor, patch), version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("v")]
    [InlineData("1")]
    [InlineData("1.2.3.4.5")]
    [InlineData("1.x.0")]
    [InlineData("-1.0.0")]
    [InlineData("1..0")]
    public void AppVersion_RejectsMalformed(string text)
    {
        Assert.False(AppVersion.TryParse(text, out _));
    }

    [Fact]
    public void AppVersion_ComparesNumerically()
    {
        Assert.True(new AppVersion(0, 10, 0) > new AppVersion(0, 9, 9));
        Assert.True(new AppVersion(1, 0, 0) > new AppVersion(0, 99, 99));
        Assert.True(new AppVersion(0, 1, 1) > new AppVersion(0, 1, 0));
        Assert.Equal(0, new AppVersion(0, 1, 0).CompareTo(new AppVersion(0, 1, 0)));
        Assert.False(new AppVersion(0, 1, 0) > new AppVersion(0, 1, 0));
    }

    [Fact]
    public void Parser_SelectsMatchingArchitectureAndDigest()
    {
        var json = BuildReleaseJson(
            "v0.2.0",
            ("NullZipSetup-win-x64.exe", "https://github.com/Spandan-0230/NullZip/releases/download/v0.2.0/NullZipSetup-win-x64.exe", 123456, "sha256:" + new string('a', 64)),
            ("NullZipSetup-win-arm64.exe", "https://github.com/Spandan-0230/NullZip/releases/download/v0.2.0/NullZipSetup-win-arm64.exe", 234567, null));

        var x64 = UpdateReleaseParser.ParseLatestRelease(json, new AppVersion(0, 1, 0), "x64");
        Assert.NotNull(x64);
        Assert.Equal(new AppVersion(0, 2, 0), x64!.Version);
        Assert.Equal("NullZipSetup-win-x64.exe", x64.Asset.Name);
        Assert.Equal(123456, x64.Asset.SizeBytes);
        Assert.Equal(new string('a', 64), x64.Asset.Sha256);
        Assert.Equal("https://github.com/Spandan-0230/NullZip/releases/tag/v0.2.0", x64.ReleaseUrl);
        Assert.Equal("Release notes", x64.Notes);

        var arm64 = UpdateReleaseParser.ParseLatestRelease(json, new AppVersion(0, 1, 0), "arm64");
        Assert.NotNull(arm64);
        Assert.Equal("NullZipSetup-win-arm64.exe", arm64!.Asset.Name);
        Assert.Null(arm64.Asset.Sha256);
    }

    [Fact]
    public void Parser_IgnoresSameOrOlderVersions()
    {
        var json = BuildReleaseJson(
            "v0.1.0",
            ("NullZipSetup-win-x64.exe", "https://github.com/Spandan-0230/NullZip/releases/download/v0.1.0/NullZipSetup-win-x64.exe", 100, null));
        Assert.Null(UpdateReleaseParser.ParseLatestRelease(json, new AppVersion(0, 1, 0), "x64"));
        Assert.Null(UpdateReleaseParser.ParseLatestRelease(json, new AppVersion(0, 2, 0), "x64"));
        Assert.NotNull(UpdateReleaseParser.ParseLatestRelease(json, new AppVersion(0, 0, 9), "x64"));
    }

    [Fact]
    public void Parser_RejectsDraftPrereleaseMissingAssetAndUntrustedUrls()
    {
        const string assetUrl = "https://github.com/Spandan-0230/NullZip/releases/download/v0.2.0/NullZipSetup-win-x64.exe";
        Assert.Null(UpdateReleaseParser.ParseLatestRelease("{not json", new AppVersion(0, 1, 0), "x64"));
        Assert.Null(UpdateReleaseParser.ParseLatestRelease(BuildReleaseJsonCustom("v0.2.0", true, false, ("NullZipSetup-win-x64.exe", assetUrl, 10, null)), new AppVersion(0, 1, 0), "x64"));
        Assert.Null(UpdateReleaseParser.ParseLatestRelease(BuildReleaseJsonCustom("v0.2.0", false, true, ("NullZipSetup-win-x64.exe", assetUrl, 10, null)), new AppVersion(0, 1, 0), "x64"));
        Assert.Null(UpdateReleaseParser.ParseLatestRelease(BuildReleaseJson("v0.2.0", ("NullZipSetup-win-arm64.exe", assetUrl, 10, null)), new AppVersion(0, 1, 0), "x64"));
        Assert.Null(UpdateReleaseParser.ParseLatestRelease(BuildReleaseJson("v0.2.0", ("NullZipSetup-win-x64.exe", "http://github.com/Spandan-0230/NullZip/releases/download/v0.2.0/NullZipSetup-win-x64.exe", 10, null)), new AppVersion(0, 1, 0), "x64"));
        Assert.Null(UpdateReleaseParser.ParseLatestRelease(BuildReleaseJson("v0.2.0", ("NullZipSetup-win-x64.exe", "https://example.com/NullZipSetup-win-x64.exe", 10, null)), new AppVersion(0, 1, 0), "x64"));
        Assert.Null(UpdateReleaseParser.ParseLatestRelease(BuildReleaseJson("v0.2.0", ("NullZipSetup-win-x64.exe", assetUrl, 0, null)), new AppVersion(0, 1, 0), "x64"));
        Assert.Null(UpdateReleaseParser.ParseLatestRelease(BuildReleaseJson("not-a-version", ("NullZipSetup-win-x64.exe", assetUrl, 10, null)), new AppVersion(0, 1, 0), "x64"));
    }

    [Fact]
    public void Parser_TrustedDownloadUrlsMatchRepository()
    {
        Assert.True(UpdateReleaseParser.IsTrustedDownloadUrl("https://github.com/Spandan-0230/NullZip/releases/download/v0.2.0/NullZipSetup-win-x64.exe"));
        Assert.False(UpdateReleaseParser.IsTrustedDownloadUrl("https://github.com/someone/else/releases/download/v0.2.0/NullZipSetup-win-x64.exe"));
        Assert.False(UpdateReleaseParser.IsTrustedDownloadUrl("https://github.com/Spandan-0230/NullZip/releases/latest"));
        Assert.False(UpdateReleaseParser.IsTrustedDownloadUrl("file:///C:/NullZipSetup.exe"));
        Assert.False(UpdateReleaseParser.IsTrustedDownloadUrl(""));
    }

    [Fact]
    public void PackageValidator_AcceptsSignedSizeHashAndArchitecture()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "NullZipSetup-0.2.0-x64.exe");
            var bytes = BuildPe(machine: UpdatePackageValidator.MachineAmd64);
            File.WriteAllBytes(path, bytes);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var release = ReleaseFor(bytes.Length, hash);

            Assert.Null(UpdatePackageValidator.Validate(path, release, "x64", out var actualHash));
            Assert.Equal(hash, actualHash);

            Assert.NotNull(UpdatePackageValidator.Validate(path, release, "arm64", out _));
            Assert.NotNull(UpdatePackageValidator.Validate(path, ReleaseFor(bytes.Length + 1, hash), "x64", out _));
            Assert.NotNull(UpdatePackageValidator.Validate(path, ReleaseFor(bytes.Length, new string('0', 64)), "x64", out _));
            Assert.NotNull(UpdatePackageValidator.Validate(Path.Combine(directory, "missing.exe"), release, "x64", out _));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void PackageValidator_RejectsNonPeFiles()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "fake.exe");
            File.WriteAllText(path, "not a portable executable");
            Assert.False(UpdatePackageValidator.TryReadPeMachine(path, out _));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void UpdateInstallerArguments_PreservesChoicesAndWaitsForOldProcess()
    {
        var args = UpdateInstallerArguments.Build(
            @"C:\Users\me\AppData\Local\Programs\NullZip",
            desktopShortcut: true,
            contextMenus: false,
            associations: true,
            launchAfterInstall: true,
            waitForProcessId: 4242);

        Assert.Equal("--silent", args[0]);
        Assert.Contains("--dir", args);
        Assert.Contains(@"C:\Users\me\AppData\Local\Programs\NullZip", args);
        Assert.Contains("--desktop", args);
        Assert.Contains("--no-context-menus", args);
        Assert.Contains("--associations", args);
        Assert.Contains("--launch", args);
        var waitIndex = args.ToList().IndexOf("--wait-for-pid");
        Assert.True(waitIndex >= 0);
        Assert.Equal("4242", args[waitIndex + 1]);
    }

    [Fact]
    public void UpdatesDirectory_LivesUnderLocalAppData()
    {
        Assert.Equal(@"C:\Local\NullZip\updates", InstallLayout.UpdatesDirectory(@"C:\Local"));
    }

    [Fact]
    public void WindowSizing_Fits1366x768WorkArea()
    {
        var fit = WindowSizing.Fit(1260, 820, 900, 540, 1366, 720);
        Assert.Equal(1260, fit.Width);
        Assert.Equal(704, fit.Height);
        Assert.Equal(900, fit.MinWidth);
        Assert.Equal(540, fit.MinHeight);
        Assert.True(fit.Height <= 720);
    }

    [Fact]
    public void WindowSizing_ShrinksForHighDpiAndTinyDisplays()
    {
        var zoomed = WindowSizing.Fit(1260, 820, 900, 540, 1092, 576);
        Assert.Equal(1076, zoomed.Width);
        Assert.Equal(560, zoomed.Height);

        var tiny = WindowSizing.Fit(1260, 820, 900, 540, 910, 480);
        Assert.Equal(894, tiny.Width);
        Assert.Equal(464, tiny.Height);
        Assert.Equal(894, tiny.MinWidth);
        Assert.Equal(464, tiny.MinHeight);
        Assert.True(tiny.Width <= 894 && tiny.Height <= 464);
    }

    [Fact]
    public void WindowSizing_KeepsDesignSizeOnLargeDisplays()
    {
        var fit = WindowSizing.Fit(1260, 820, 900, 540, 1920, 1040);
        Assert.Equal(1260, fit.Width);
        Assert.Equal(820, fit.Height);
        Assert.Equal(900, fit.MinWidth);
        Assert.Equal(540, fit.MinHeight);
    }

    private static string BuildReleaseJson(
        string tag,
        params (string Name, string Url, long Size, string? Digest)[] assets) =>
        BuildReleaseJsonCustom(tag, false, false, assets);

    private static string BuildReleaseJsonCustom(
        string tag,
        bool draft,
        bool prerelease,
        params (string Name, string Url, long Size, string? Digest)[] assets)
    {
        var assetJson = string.Join(",", assets.Select(a =>
            $$"""
            {
              "name": "{{a.Name}}",
              "browser_download_url": "{{a.Url}}",
              "size": {{a.Size}},
              "digest": {{(a.Digest is null ? "null" : "\"" + a.Digest + "\"")}}
            }
            """));
        return $$"""
        {
          "tag_name": "{{tag}}",
          "draft": {{(draft ? "true" : "false")}},
          "prerelease": {{(prerelease ? "true" : "false")}},
          "html_url": "https://github.com/Spandan-0230/NullZip/releases/tag/{{tag}}",
          "body": "Release notes",
          "published_at": "2026-12-28T00:00:00Z",
          "assets": [{{assetJson}}]
        }
        """;
    }

    private static UpdateReleaseInfo ReleaseFor(long size, string? sha256) =>
        new(
            new AppVersion(0, 2, 0),
            "v0.2.0",
            "https://github.com/Spandan-0230/NullZip/releases/tag/v0.2.0",
            "Release notes",
            DateTimeOffset.Parse("2026-12-28T00:00:00Z"),
            new UpdateAsset("NullZipSetup-win-x64.exe", "https://github.com/Spandan-0230/NullZip/releases/download/v0.2.0/NullZipSetup-win-x64.exe", size, sha256));

    private static byte[] BuildPe(ushort machine)
    {
        var bytes = new byte[256];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        const int peOffset = 0x80;
        BitConverter.GetBytes(peOffset).CopyTo(bytes, 0x3C);
        bytes[peOffset] = (byte)'P';
        bytes[peOffset + 1] = (byte)'E';
        BitConverter.GetBytes(machine).CopyTo(bytes, peOffset + 4);
        return bytes;
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "NullZipUpdateTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
