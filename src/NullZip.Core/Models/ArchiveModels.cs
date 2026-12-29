using System.Text.RegularExpressions;
using NullZip.Core.Engine.SevenZip;

namespace NullZip.Core.Models;

public sealed record ArchiveEntryInfo(
    string Key,
    bool IsDirectory,
    long Size,
    long CompressedSize,
    DateTime? LastModified,
    bool IsEncrypted,
    bool IsSolid,
    string? LinkTarget = null,
    bool SizeKnown = true)
{
    public string Name => Key.TrimEnd('/', '\\').Split('/', '\\').LastOrDefault() ?? Key;
    public string? ParentPath
    {
        get
        {
            var normalized = Key.Replace('\\', '/').TrimEnd('/');
            var index = normalized.LastIndexOf('/');
            return index > 0 ? normalized[..index] : null;
        }
    }
}

public sealed class ArchiveInspection
{
    public required string ArchivePath { get; init; }
    public required string FormatId { get; init; }
    public required string FormatName { get; init; }
    public long ArchiveSize { get; init; }
    public bool IsSolid { get; init; }
    public bool IsEncrypted { get; init; }
    public long TotalUncompressedSize { get; init; }
    public bool SizeKnown { get; init; } = true;
    public IReadOnlyList<ArchiveEntryInfo> Entries { get; init; } = [];
    public string? Warning { get; init; }
    public int EntryCount => Entries.Count;
}

public sealed class ArchiveFormatOption
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Extension { get; init; }
    public required string Description { get; init; }
    public bool CanCreate { get; init; }
    public bool CanExtract { get; init; } = true;
}

public static class ArchiveFormatCatalog
{
    private static readonly Regex SplitSevenZipName = new(@"\.7z\.\d{3,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SplitSfxName = new(@"\.exe\.\d{3,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static IReadOnlyList<ArchiveFormatOption> All { get; } =
    [
        new() { Id = "7z", Name = "7z", Extension = ".7z", Description = "Best compression. LZMA with solid blocks, AES-256 encryption, volumes and SFX.", CanCreate = true },
        new() { Id = "zip", Name = "ZIP", Extension = ".zip", Description = "Universal compatibility. Deflate with Zip64 support.", CanCreate = true },
        new() { Id = "tar", Name = "TAR", Extension = ".tar", Description = "Uncompressed POSIX archive for pipelines.", CanCreate = true },
        new() { Id = "tar.gz", Name = "TAR.GZ", Extension = ".tar.gz", Description = "TAR with GZip compression.", CanCreate = true },
        new() { Id = "tar.bz2", Name = "TAR.BZ2", Extension = ".tar.bz2", Description = "TAR with BZip2 compression.", CanCreate = true },
        new() { Id = "tar.zst", Name = "TAR.ZST", Extension = ".tar.zst", Description = "TAR with fast Zstandard compression.", CanCreate = true },
        new() { Id = "tar.lz", Name = "TAR.LZ", Extension = ".tar.lz", Description = "TAR with LZip (LZMA) compression.", CanCreate = true },
        new() { Id = "gz", Name = "GZip", Extension = ".gz", Description = "Single-file GZip compression.", CanCreate = true },
        new() { Id = "bz2", Name = "BZip2", Extension = ".bz2", Description = "Single-file BZip2 compression.", CanCreate = true },
        new() { Id = "zst", Name = "Zstandard", Extension = ".zst", Description = "Single-file Zstandard compression.", CanCreate = true },
        new() { Id = "lz", Name = "LZip", Extension = ".lz", Description = "Single-file LZip compression.", CanCreate = true },
        new() { Id = "xz", Name = "XZ", Extension = ".xz", Description = "Read and extract single-file XZ streams.", CanCreate = false },
        new() { Id = "tar.xz", Name = "TAR.XZ", Extension = ".tar.xz", Description = "Read and extract XZ-compressed TAR archives.", CanCreate = false },
        new() { Id = "rar", Name = "RAR", Extension = ".rar", Description = "Read and extract RAR4 / RAR5 archives.", CanCreate = false }
    ];

    public static IReadOnlyList<ArchiveFormatOption> Creatable { get; } = All.Where(f => f.CanCreate).ToArray();

    public static ArchiveFormatOption? Find(string? id) =>
        All.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));

    public static bool IsSupportedArchiveExtension(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        if (SplitSevenZipName.IsMatch(name) || SplitSfxName.IsMatch(name))
        {
            return true;
        }

        if (name.EndsWith(".exe"))
        {
            return File.Exists(path) && SevenZipArchive.IsSevenZipFile(path);
        }

        return name.EndsWith(".7z") || name.EndsWith(".zip") || name.EndsWith(".rar") ||
               name.EndsWith(".tar") || name.EndsWith(".tar.gz") || name.EndsWith(".tgz") ||
               name.EndsWith(".tar.bz2") || name.EndsWith(".tbz2") || name.EndsWith(".tbz") ||
               name.EndsWith(".tar.xz") || name.EndsWith(".txz") || name.EndsWith(".tar.zst") ||
               name.EndsWith(".tzst") || name.EndsWith(".tar.lz") || name.EndsWith(".gz") ||
               name.EndsWith(".bz2") || name.EndsWith(".xz") || name.EndsWith(".zst") ||
               name.EndsWith(".lz") || name.EndsWith(".arj") || name.EndsWith(".arc") ||
               name.EndsWith(".ace") || name.EndsWith(".lzh") || name.EndsWith(".lha") ||
               name.EndsWith(".cab") || name.EndsWith(".iso") || name.EndsWith(".xar") ||
               name.EndsWith(".cpio") || name.EndsWith(".ar") || name.EndsWith(".jar") ||
               name.EndsWith(".apk") || name.EndsWith(".nupkg") || name.EndsWith(".docx") ||
               name.EndsWith(".xlsx") || name.EndsWith(".pptx") || name.EndsWith(".epub");
    }

    public static string IdFromFileName(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        if (name.EndsWith(".tar.gz") || name.EndsWith(".tgz")) return "tar.gz";
        if (name.EndsWith(".tar.bz2") || name.EndsWith(".tbz2") || name.EndsWith(".tbz")) return "tar.bz2";
        if (name.EndsWith(".tar.xz") || name.EndsWith(".txz")) return "tar.xz";
        if (name.EndsWith(".tar.zst") || name.EndsWith(".tzst")) return "tar.zst";
        if (name.EndsWith(".tar.lz")) return "tar.lz";
        if (name.EndsWith(".tar")) return "tar";
        if (name.EndsWith(".7z") || SplitSevenZipName.IsMatch(name)) return "7z";
        if (name.EndsWith(".zip") || name.EndsWith(".jar") || name.EndsWith(".apk") || name.EndsWith(".docx") || name.EndsWith(".xlsx") || name.EndsWith(".pptx") || name.EndsWith(".epub") || name.EndsWith(".nupkg")) return "zip";
        if (name.EndsWith(".rar")) return "rar";
        if (name.EndsWith(".gz") || name.EndsWith(".gzip")) return "gz";
        if (name.EndsWith(".bz2") || name.EndsWith(".bzip2")) return "bz2";
        if (name.EndsWith(".xz")) return "xz";
        if (name.EndsWith(".zst") || name.EndsWith(".zstd")) return "zst";
        if (name.EndsWith(".lz")) return "lz";
        return "archive";
    }

    public static string DisplayName(string formatId) =>
        Find(formatId)?.Name ?? formatId.ToUpperInvariant();
}
