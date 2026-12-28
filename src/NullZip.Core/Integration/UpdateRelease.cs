using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace NullZip.Core.Integration;

/// <summary>A major.minor.patch version used to compare the running app with GitHub release tags.</summary>
public readonly record struct AppVersion(int Major, int Minor, int Patch) : IComparable<AppVersion>
{
    public static bool TryParse(string? text, out AppVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        if (value.StartsWith('v') || value.StartsWith('V'))
        {
            value = value[1..];
        }

        // Build metadata (+commit) and prerelease suffixes (-beta) do not change the base version.
        var suffix = value.IndexOfAny(['-', '+', ' ', '\t']);
        if (suffix >= 0)
        {
            value = value[..suffix];
        }

        var parts = value.Split('.');
        if (parts.Length is < 2 or > 4)
        {
            return false;
        }

        if (!TryComponent(parts[0], out var major) ||
            !TryComponent(parts[1], out var minor) ||
            (parts.Length >= 3 && !TryComponent(parts[2], out var _)))
        {
            return false;
        }

        var patch = 0;
        if (parts.Length >= 3)
        {
            TryComponent(parts[2], out patch);
        }

        if (parts.Length == 4 && !TryComponent(parts[3], out _))
        {
            return false;
        }

        version = new AppVersion(major, minor, patch);
        return true;
    }

    public int CompareTo(AppVersion other)
    {
        var major = Major.CompareTo(other.Major);
        if (major != 0)
        {
            return major;
        }

        var minor = Minor.CompareTo(other.Minor);
        return minor != 0 ? minor : Patch.CompareTo(other.Patch);
    }

    public static bool operator >(AppVersion left, AppVersion right) => left.CompareTo(right) > 0;
    public static bool operator <(AppVersion left, AppVersion right) => left.CompareTo(right) < 0;
    public static bool operator >=(AppVersion left, AppVersion right) => left.CompareTo(right) >= 0;
    public static bool operator <=(AppVersion left, AppVersion right) => left.CompareTo(right) <= 0;

    public override string ToString() => $"{Major}.{Minor}.{Patch}";

    private static bool TryComponent(string text, out int value)
    {
        value = 0;
        return text.Length > 0 &&
               text.All(char.IsAsciiDigit) &&
               int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}

public sealed record UpdateAsset(string Name, string DownloadUrl, long SizeBytes, string? Sha256);

public sealed record UpdateReleaseInfo(
    AppVersion Version,
    string TagName,
    string ReleaseUrl,
    string Notes,
    DateTimeOffset? PublishedAt,
    UpdateAsset Asset);

/// <summary>
/// Pure GitHub release parsing and package checks used by the in-app updater.
/// </summary>
public static class UpdateReleaseParser
{
    public const string Owner = "Spandan-0230";
    public const string Repository = "NullZip";
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/Spandan-0230/NullZip/releases/latest";

    public static string InstallerAssetName(string architecture) =>
        string.Equals(architecture, "arm64", StringComparison.OrdinalIgnoreCase)
            ? "NullZipSetup-win-arm64.exe"
            : "NullZipSetup-win-x64.exe";

    public static string ArchitectureFromProcess() =>
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64
            ? "arm64"
            : "x64";

    public static UpdateReleaseInfo? ParseLatestRelease(
        string json,
        AppVersion currentVersion,
        string architecture,
        string owner = Owner,
        string repository = Repository)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (GetBool(root, "draft") || GetBool(root, "prerelease"))
            {
                return null;
            }

            var tagName = GetString(root, "tag_name");
            if (string.IsNullOrWhiteSpace(tagName) || !AppVersion.TryParse(tagName, out var version) || version <= currentVersion)
            {
                return null;
            }

            var expectedAssetName = InstallerAssetName(architecture);
            string? downloadUrl = null;
            long size = 0;
            string? sha256 = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var name = GetString(asset, "name");
                    if (!string.Equals(name, expectedAssetName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    downloadUrl = GetString(asset, "browser_download_url");
                    if (asset.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var parsedSize))
                    {
                        size = parsedSize;
                    }

                    sha256 = ParseDigest(GetString(asset, "digest"));
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl) || size <= 0 || !IsTrustedDownloadUrl(downloadUrl, owner, repository))
            {
                return null;
            }

            var releaseUrl = GetString(root, "html_url");
            if (!IsTrustedGitHubUrl(releaseUrl))
            {
                releaseUrl = $"https://github.com/{owner}/{repository}/releases/tag/{Uri.EscapeDataString(tagName)}";
            }

            DateTimeOffset? publishedAt = null;
            if (DateTimeOffset.TryParse(
                    GetString(root, "published_at"),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsedPublished))
            {
                publishedAt = parsedPublished;
            }

            return new UpdateReleaseInfo(
                version,
                tagName.Trim(),
                releaseUrl!,
                GetString(root, "body") ?? string.Empty,
                publishedAt,
                new UpdateAsset(expectedAssetName, downloadUrl, size, sha256));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsTrustedDownloadUrl(string? url, string owner = Owner, string repository = Repository)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Host, "www.github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var expectedPrefix = $"/{owner}/{repository}/releases/download/";
        return uri.AbsolutePath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTrustedGitHubUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(uri.Host, "www.github.com", StringComparison.OrdinalIgnoreCase));

    private static string? ParseDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var hex = digest[prefix.Length..].Trim();
        return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex.ToLowerInvariant() : null;
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
}

/// <summary>Verifies downloaded installer bytes before the updater runs them.</summary>
public static class UpdatePackageValidator
{
    public const ushort MachineAmd64 = 0x8664;
    public const ushort MachineArm64 = 0xAA64;

    /// <summary>Returns null when the file passes all available checks, otherwise a short reason.</summary>
    public static string? Validate(string filePath, UpdateReleaseInfo release, string architecture, out string? actualSha256)
    {
        actualSha256 = null;
        try
        {
            if (!File.Exists(filePath))
            {
                return "The downloaded update file is missing.";
            }

            var info = new FileInfo(filePath);
            if (info.Length != release.Asset.SizeBytes)
            {
                return "The update file size does not match the GitHub release.";
            }

            using (var stream = File.OpenRead(filePath))
            {
                actualSha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }

            if (!string.IsNullOrWhiteSpace(release.Asset.Sha256) &&
                !string.Equals(actualSha256, release.Asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return "The update file failed its SHA-256 integrity check.";
            }

            var expectedMachine = string.Equals(architecture, "arm64", StringComparison.OrdinalIgnoreCase)
                ? MachineArm64
                : MachineAmd64;
            if (!TryReadPeMachine(filePath, out var machine) || machine != expectedMachine)
            {
                return "The update file does not match this PC's processor architecture.";
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "The update file could not be read.";
        }
    }

    public static bool TryReadPeMachine(string filePath, out ushort machine)
    {
        machine = 0;
        try
        {
            using var stream = File.OpenRead(filePath);
            using var reader = new BinaryReader(stream);
            if (stream.Length < 0x40 || reader.ReadUInt16() != 0x5A4D) // "MZ"
            {
                return false;
            }

            stream.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            if (peOffset < 0 || peOffset > stream.Length - 6)
            {
                return false;
            }

            stream.Position = peOffset;
            if (reader.ReadUInt32() != 0x00004550) // "PE\0\0"
            {
                return false;
            }

            machine = reader.ReadUInt16();
            return machine != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

public static class UpdateInstallerArguments
{
    /// <summary>
    /// Builds the silent installer arguments used by an in-app update while preserving the
    /// user's current shortcut, Explorer menu, and association choices.
    /// </summary>
    public static IReadOnlyList<string> Build(
        string installDirectory,
        bool desktopShortcut,
        bool contextMenus,
        bool associations,
        bool launchAfterInstall,
        int waitForProcessId)
    {
        var args = new List<string>
        {
            "--silent",
            "--dir",
            installDirectory,
            desktopShortcut ? "--desktop" : "--no-desktop",
            contextMenus ? "--context-menus" : "--no-context-menus",
            associations ? "--associations" : "--no-associations",
            launchAfterInstall ? "--launch" : "--no-launch"
        };

        if (waitForProcessId > 0)
        {
            args.Add("--wait-for-pid");
            args.Add(waitForProcessId.ToString(CultureInfo.InvariantCulture));
        }

        return args;
    }
}
