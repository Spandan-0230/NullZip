using NullZip.Core.Engine.SevenZip;

namespace NullZip.Core.Engine;

public sealed class SfxExtractOptions
{
    public string? OutputDirectory { get; set; }
    public string? Password { get; set; }
    public bool Overwrite { get; set; } = true;
    public bool PreserveFileTime { get; set; } = true;
    public bool TestOnly { get; set; }
    public int BufferSizeKb { get; set; } = 256;
    public Action<string>? OnEntry { get; set; }
}

public sealed class SfxExtractResult
{
    public int Entries { get; init; }
    public int Skipped { get; init; }
    public long InputBytes { get; init; }
    public long OutputBytes { get; init; }
    public string OutputPath { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Small, dependency-light entry point used by NullZip self-extracting archives.
/// It decodes the 7z payload appended to the SFX stub, including split volumes and AES encryption.
/// </summary>
public static class SfxArchive
{
    public static SfxExtractResult Extract(string archivePath, SfxExtractOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new SfxExtractOptions();
        string? outputRoot = null;
        if (!options.TestOnly)
        {
            if (string.IsNullOrWhiteSpace(options.OutputDirectory))
            {
                throw new ArgumentException("Choose a folder to extract into.", nameof(options));
            }
            outputRoot = Path.GetFullPath(options.OutputDirectory);
            Directory.CreateDirectory(outputRoot);
        }

        using var archive = SevenZipArchive.Open(archivePath, options.Password, cancellationToken);
        var result = SevenZipExtractor.Extract(archive, new SevenZipExtractOptions
        {
            OutputRoot = outputRoot,
            Overwrite = options.Overwrite,
            PreserveFileTime = options.PreserveFileTime,
            BufferSize = Math.Clamp(options.BufferSizeKb, 64, 4096) * 1024,
            Checkpoint = cancellationToken.ThrowIfCancellationRequested,
            EntryStarting = options.OnEntry
        });

        var message = options.TestOnly
            ? $"Tested {result.EntriesDone} {(result.EntriesDone == 1 ? "entry" : "entries")} successfully"
            : $"Extracted {result.EntriesDone} {(result.EntriesDone == 1 ? "entry" : "entries")}" +
              (result.Skipped > 0 ? $" · {result.Skipped} skipped" : string.Empty);
        return new SfxExtractResult
        {
            Entries = result.EntriesDone,
            Skipped = result.Skipped,
            InputBytes = archive.ArchiveSize,
            OutputBytes = result.BytesWritten,
            OutputPath = outputRoot ?? archive.ArchivePath,
            Message = message
        };
    }
}
