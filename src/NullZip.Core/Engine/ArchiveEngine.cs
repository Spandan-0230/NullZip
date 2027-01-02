using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NullZip.Core.Engine.SevenZip;
using NullZip.Core.Models;
using NullZip.Core.Power;
using NullZip.Core.Worker;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Common.Options;
using SharpCompress.Compressors.ZStandard;
using SharpCompress.Factories;
using SharpCompress.Readers;
using SharpCompress.Writers;
using SharpCompress.Writers.SevenZip;
using SharpCompress.Writers.Tar;
using SharpCompress.Writers.Zip;
using SharpCompressGZipStream = SharpCompress.Compressors.Deflate.GZipStream;

namespace NullZip.Core.Engine;

public sealed class ArchiveEngine
{
    private const int DefaultBufferSize = 256 * 1024;
    private static readonly Regex SevenZipCandidateName = new(
        @"\.(7z|exe)(\.\d{3,})?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SevenZipSplitSuffix = new(
        @"\.7z\.\d{3,}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> ReaderFirstExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tgz", ".tbz", ".tbz2", ".txz", ".tzst", ".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst", ".tar.lz"
    };

    public Task<ArchiveInspection> InspectAsync(string archivePath, string? password = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => Inspect(archivePath, password, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Reports whether an archive needs a password by reading only header/index metadata.
    /// Used by Explorer extraction actions so they can prompt before queueing without listing
    /// entries in Browse. Header-encrypted archives throw the same password exceptions as
    /// <see cref="Inspect"/> when the password is missing or wrong.
    /// </summary>
    public Task<bool> IsEncryptedAsync(string archivePath, string? password = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => IsEncrypted(archivePath, password, cancellationToken), cancellationToken);
    }

    public bool IsEncrypted(string archivePath, string? password = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(archivePath))
        {
            throw new ArgumentException("Choose an archive to open.", nameof(archivePath));
        }

        var fullPath = ResolveArchiveInputPath(Path.GetFullPath(archivePath));
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("The archive no longer exists.", fullPath);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (CompressedStreams.IsSingleStreamFileName(fullPath))
        {
            return false;
        }

        var useSharpCompressFallback = false;
        if (IsSevenZipCandidate(fullPath))
        {
            try
            {
                if (SevenZipArchive.TryOpen(fullPath, password, cancellationToken, out var sevenZip))
                {
                    using (sevenZip)
                    {
                        return sevenZip!.IsEncrypted;
                    }
                }
            }
            catch (SevenZipUnsupportedFeatureException)
            {
                useSharpCompressFallback = true;
            }

            fullPath = VolumeStore.FindSfxPayloadFirstVolume(fullPath) ?? fullPath;
        }

        if (!useSharpCompressFallback && !CanBeEncrypted(fullPath))
        {
            return false;
        }

        var options = CreateReaderOptions(password);
        using var archive = ArchiveFactory.OpenArchive(fullPath, options);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.IsEncrypted)
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanBeEncrypted(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        return name.EndsWith(".7z") || SevenZipSplitSuffix.IsMatch(name) ||
               name.EndsWith(".zip") || name.EndsWith(".rar") ||
               name.EndsWith(".jar") || name.EndsWith(".apk") || name.EndsWith(".nupkg") ||
               name.EndsWith(".docx") || name.EndsWith(".xlsx") || name.EndsWith(".pptx") ||
               name.EndsWith(".epub");
    }

    public Task<WorkerEvent> ExecuteAsync(WorkerRequest request, Action<WorkerEvent>? onProgress, PauseController pause, CancellationToken cancellationToken)
    {
        return Task.Run(() => Execute(request, onProgress, pause, cancellationToken), cancellationToken);
    }

    public ArchiveInspection Inspect(string archivePath, string? password = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(archivePath))
        {
            throw new ArgumentException("Choose an archive to open.");
        }

        var fullPath = Path.GetFullPath(archivePath);
        fullPath = ResolveArchiveInputPath(fullPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("The archive no longer exists.", fullPath);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (CompressedStreams.IsSingleStreamFileName(fullPath))
        {
            return InspectSingleStream(fullPath, cancellationToken);
        }

        if (IsSevenZipCandidate(fullPath))
        {
            try
            {
                if (SevenZipArchive.TryOpen(fullPath, password, cancellationToken, out var sevenZip))
                {
                    using (sevenZip)
                    {
                        return InspectSevenZip(sevenZip!.ArchivePath, sevenZip, cancellationToken);
                    }
                }
            }
            catch (SevenZipUnsupportedFeatureException)
            {
                // The in-house reader handles a subset of 7z coders; SharpCompress covers the rest.
            }

            // A multi-volume SFX stub is a standalone .exe next to name.7z.001/.002/...
            fullPath = VolumeStore.FindSfxPayloadFirstVolume(fullPath) ?? fullPath;
        }

        var options = CreateReaderOptions(password);
        using var session = OpenSession(fullPath, options, preferReader: PreferReader(fullPath));
        var entries = new List<ArchiveEntryInfo>();
        var isEncrypted = false;
        var isSolid = session.Archive?.IsSolid ?? false;

        // ZIP listings walk the streaming reader so damaged local headers are still reported.
        // Other formats with an archive index use the cheap metadata snapshot instead of draining
        // solid or streaming payloads just to list entries.
        if (session.Metadata is { } metadata && session.Reader.Type != ArchiveType.Zip)
        {
            foreach (var item in metadata)
            {
                cancellationToken.ThrowIfCancellationRequested();
                isEncrypted |= item.IsEncrypted;
                isSolid |= item.IsSolid;
                entries.Add(item);
            }
        }
        else
        {
            while (session.Reader.MoveToNextEntry())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = session.Reader.Entry;
                isEncrypted |= entry.IsEncrypted;
                isSolid |= entry.IsSolid;
                var entryKey = ResolveEntryKey(session.Reader, entry, fullPath);
                entries.Add(ToInfo(entry, entryKey));
            }
        }

        EnsureEntriesRead(session, entries.Count);
        session.ValidateTail(cancellationToken);
        isEncrypted |= entries.Any(e => e.IsEncrypted);
        var formatId = DetermineFormatId(fullPath, session.Reader.Type);
        return new ArchiveInspection
        {
            ArchivePath = fullPath,
            FormatId = formatId,
            FormatName = ArchiveFormatCatalog.DisplayName(formatId),
            ArchiveSize = GetArchiveSize(fullPath),
            IsSolid = isSolid,
            IsEncrypted = isEncrypted,
            TotalUncompressedSize = entries.Where(e => !e.IsDirectory).Sum(e => Math.Max(0, e.Size)),
            Entries = entries
        };
    }

    private static ArchiveInspection InspectSevenZip(string path, SevenZipArchive archive, CancellationToken cancellationToken)
    {
        var entries = new List<ArchiveEntryInfo>(archive.Files.Count);
        var solidFolders = archive.Header.MainStreams?.Folders;
        var streams = archive.Header.MainStreams?.Streams;
        foreach (var file in archive.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isSolidEntry = false;
            if (!file.IsEmptyStream &&
                file.FolderIndex >= 0 &&
                solidFolders is not null &&
                file.FolderIndex < solidFolders.Count &&
                solidFolders[file.FolderIndex].StreamCount > 1 &&
                streams is not null &&
                file.StreamIndex >= 0 &&
                file.StreamIndex < streams.Count &&
                streams[file.StreamIndex].Offset > 0)
            {
                isSolidEntry = true;
            }

            entries.Add(new ArchiveEntryInfo(
                file.Name,
                file.IsDirectory,
                file.IsDirectory ? 0 : Math.Max(0, file.Size),
                file.IsDirectory ? 0 : Math.Max(0, file.CompressedSize),
                file.LastModified?.ToLocalTime(),
                archive.HasEncryptedData,
                isSolidEntry,
                null));
        }

        return new ArchiveInspection
        {
            ArchivePath = path,
            FormatId = "7z",
            FormatName = ArchiveFormatCatalog.DisplayName("7z"),
            ArchiveSize = archive.ArchiveSize,
            IsSolid = archive.IsSolid,
            IsEncrypted = archive.IsEncrypted,
            TotalUncompressedSize = entries.Where(e => !e.IsDirectory).Sum(e => Math.Max(0, e.Size)),
            Entries = entries
        };
    }

    private static ArchiveInspection InspectSingleStream(string path, CancellationToken cancellationToken)
    {
        var formatId = ArchiveFormatCatalog.IdFromFileName(path);
        var entryName = CompressedStreams.EntryNameFor(path);
        var info = new FileInfo(path);
        CompressedStreams.ValidateHeader(path);

        long length = 0;
        var sizeKnown = CompressedStreams.TryGetUncompressedLength(path, out length);
        string? warning = null;
        if (!sizeKnown)
        {
            if (info.Length <= CompressedStreams.FullInspectScanLimitBytes)
            {
                using var decoder = CompressedStreams.OpenDecompression(path);
                var buffer = new byte[256 * 1024];
                long scanned = 0;
                var exceededLimit = false;
                int read;
                while ((read = decoder.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    scanned += read;
                    if (scanned > CompressedStreams.FullInspectScanLimitBytes)
                    {
                        exceededLimit = true;
                        break;
                    }
                }

                if (!exceededLimit)
                {
                    length = scanned;
                    sizeKnown = true;
                }
            }

            if (!sizeKnown)
            {
                warning = "The uncompressed size isn't available until this stream is extracted.";
            }
        }

        return new ArchiveInspection
        {
            ArchivePath = path,
            FormatId = formatId,
            FormatName = ArchiveFormatCatalog.DisplayName(formatId),
            ArchiveSize = info.Length,
            IsSolid = false,
            IsEncrypted = false,
            TotalUncompressedSize = sizeKnown ? length : 0,
            SizeKnown = sizeKnown,
            Warning = warning,
            Entries =
            [
                new ArchiveEntryInfo(
                    entryName,
                    false,
                    sizeKnown ? length : 0,
                    info.Length,
                    info.LastWriteTime,
                    false,
                    false,
                    SizeKnown: sizeKnown)
            ]
        };
    }

    public WorkerEvent Execute(WorkerRequest request, Action<WorkerEvent>? onProgress, PauseController pause, CancellationToken cancellationToken)
    {
        return request.Operation switch
        {
            WorkerOperation.Create => ExecuteCreate(request, onProgress, pause, cancellationToken),
            WorkerOperation.Extract => ExecuteReadOperation(request, onProgress, pause, cancellationToken, testOnly: false),
            WorkerOperation.Test => ExecuteReadOperation(request, onProgress, pause, cancellationToken, testOnly: true),
            _ => throw new ArgumentOutOfRangeException(nameof(request.Operation))
        };
    }

    private static WorkerEvent ExecuteCreate(WorkerRequest request, Action<WorkerEvent>? onProgress, PauseController pause, CancellationToken cancellationToken)
    {
        var plan = PowerPlanner.Create(PowerPlanner.Parse(request.PowerMode));
        if (string.IsNullOrWhiteSpace(request.OutputPath))
        {
            throw new ArgumentException("Choose where to save the archive.");
        }

        var outputPath = Path.GetFullPath(request.OutputPath);
        var format = ArchiveFormatCatalog.Find(request.FormatId)
                     ?? throw new ArgumentException($"Unsupported archive format: {request.FormatId}");
        if (!format.CanCreate)
        {
            throw new ArgumentException($"{format.Name} creation is not available yet.");
        }

        var sources = request.Sources
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (sources.Count == 0)
        {
            throw new ArgumentException("Add at least one file or folder.");
        }

        foreach (var source in sources)
        {
            if (!File.Exists(source) && !Directory.Exists(source))
            {
                throw new FileNotFoundException($"Source not found: {Path.GetFileName(source)}", source);
            }

            if (Directory.Exists(source) && IsPathInside(outputPath, source))
            {
                throw new InvalidOperationException("The archive can't be saved inside a folder it is archiving.");
            }

            if (File.Exists(source) && string.Equals(source, outputPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The archive can't overwrite one of its own source files.");
            }
        }

        if (IsSingleFileFormat(format.Id) && (sources.Count != 1 || !File.Exists(sources[0])))
        {
            throw new InvalidOperationException(
                $"{format.Name} stores exactly one file. Choose a single file or use {SingleFileCompanion(format.Id)}.");
        }

        var entries = BuildCreatePlan(sources, out var totalBytes, out var fileCount);
        var outputDirectory = Path.GetDirectoryName(outputPath) ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(outputDirectory);
        var tempPath = Path.Combine(outputDirectory, $".{Path.GetFileName(outputPath)}.{Guid.NewGuid():N}.nzpart");
        var bufferSize = Math.Clamp(request.BufferSizeKb, 64, 4096) * 1024;
        var level = Math.Clamp(request.CompressionLevel, 1, 9);
        if (format.Id == "7z")
        {
            return ExecuteCreateSevenZip(
                request, onProgress, pause, cancellationToken, entries, outputPath, level, bufferSize, plan, totalBytes, fileCount);
        }

        if (format.Id is "bz2" or "zst" or "lz")
        {
            return ExecuteCreateSingleStream(
                format.Id, entries, outputPath, tempPath, level, bufferSize, plan, onProgress, pause, cancellationToken, totalBytes, fileCount);
        }

        var stopwatch = Stopwatch.StartNew();
        var progress = new ProgressTracker(onProgress, "Compressing", plan, fileCount, totalBytes, stopwatch);
        long bytesRead = 0;
        long bytesWritten = 0;
        var entriesDone = 0;

        try
        {
            using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize, FileOptions.SequentialScan))
            using (var counting = new CountingWriteStream(fileStream, count => { Interlocked.Add(ref bytesWritten, count); }))
            using (var pipeline = OpenArchiveWriter(counting, format.Id, level, bufferSize))
            {
                var writer = pipeline.Writer;
                foreach (var item in entries)
                {
                    pause.WaitIfPaused(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();

                    if (item.IsDirectory)
                    {
                        writer.WriteDirectory(item.EntryName.TrimEnd('/'), item.LastWriteTimeUtc);
                        continue;
                    }

                    var sourcePath = item.SourcePath!;
                    progress.SetFile(item.EntryName, force: true);
                    using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan))
                    using (var tracked = new ProgressReadStream(source, count =>
                    {
                        var done = Interlocked.Add(ref bytesRead, count);
                        progress.Report(item.EntryName, done, entriesDone, Interlocked.Read(ref bytesWritten));
                    }))
                    {
                        writer.Write(item.EntryName, tracked, item.LastWriteTimeUtc);
                    }

                    entriesDone++;
                    progress.Report(item.EntryName, Interlocked.Read(ref bytesRead), entriesDone, Interlocked.Read(ref bytesWritten), force: true);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, outputPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }

        stopwatch.Stop();
        var finalSize = new FileInfo(outputPath).Length;
        progress.Complete(fileCount, totalBytes, finalSize);
        return new WorkerEvent
        {
            Type = "result",
            Success = true,
            OutputPath = outputPath,
            Entries = fileCount,
            InputBytes = totalBytes,
            OutputBytes = finalSize,
            Ratio = totalBytes > 0 ? (double)finalSize / totalBytes : 0,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
            PowerSummary = plan.Summary,
            Message = $"Created {Path.GetFileName(outputPath)}"
        };
    }

    private static bool IsSingleFileFormat(string formatId) =>
        formatId is "gz" or "bz2" or "zst" or "lz";

    private static string SingleFileCompanion(string formatId) => formatId switch
    {
        "gz" => "TAR.GZ",
        "bz2" => "TAR.BZ2",
        "zst" => "TAR.ZST",
        "lz" => "TAR.LZ",
        _ => "TAR"
    };

    private static WorkerEvent ExecuteCreateSingleStream(
        string formatId,
        List<CreateEntry> entries,
        string outputPath,
        string tempPath,
        int level,
        int bufferSize,
        PowerPlan plan,
        Action<WorkerEvent>? onProgress,
        PauseController pause,
        CancellationToken cancellationToken,
        long totalBytes,
        int fileCount)
    {
        if (entries.Count != 1 || entries[0].IsDirectory || entries[0].SourcePath is null)
        {
            throw new ArgumentException("Single-file compression requires exactly one file.");
        }

        var kind = CompressedStreams.KindFromFormatId(formatId)
                   ?? throw new ArgumentException($"Unsupported archive format: {formatId}");
        var entry = entries[0];
        var sourcePath = entry.SourcePath!;
        var stopwatch = Stopwatch.StartNew();
        var progress = new ProgressTracker(onProgress, "Compressing", plan, fileCount, totalBytes, stopwatch);
        long bytesRead = 0;
        long bytesWritten = 0;

        try
        {
            using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize, FileOptions.SequentialScan))
            using (var counting = new CountingWriteStream(fileStream, count => Interlocked.Add(ref bytesWritten, count)))
            using (var compressor = CompressedStreams.OpenCompression(counting, kind, level))
            {
                progress.SetFile(entry.EntryName, force: true);
                using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan);
                using var tracked = new ProgressReadStream(source, count =>
                {
                    var done = Interlocked.Add(ref bytesRead, count);
                    progress.Report(entry.EntryName, done, 0, Interlocked.Read(ref bytesWritten));
                });
                pause.WaitIfPaused(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                tracked.CopyTo(compressor, bufferSize);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, outputPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }

        stopwatch.Stop();
        var finalSize = new FileInfo(outputPath).Length;
        progress.Complete(fileCount, totalBytes, finalSize);
        return new WorkerEvent
        {
            Type = "result",
            Success = true,
            OutputPath = outputPath,
            Entries = fileCount,
            InputBytes = totalBytes,
            OutputBytes = finalSize,
            Ratio = totalBytes > 0 ? (double)finalSize / totalBytes : 0,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
            PowerSummary = plan.Summary,
            Message = $"Created {Path.GetFileName(outputPath)}"
        };
    }

    private static WorkerEvent ExecuteCreateSevenZip(
        WorkerRequest request,
        Action<WorkerEvent>? onProgress,
        PauseController pause,
        CancellationToken cancellationToken,
        List<CreateEntry> planEntries,
        string outputPath,
        int level,
        int bufferSize,
        PowerPlan plan,
        long totalBytes,
        int fileCount)
    {
        var volumeSize = request.VolumeSizeBytes;
        if (volumeSize > 0 && volumeSize < 16 * 1024)
        {
            throw new ArgumentException("Volume size must be at least 16 KB.");
        }

        byte[]? stub = request.CreateSfx ? File.ReadAllBytes(ResolveSfxStubPath(request.SfxStubPath)) : null;
        var basePath = volumeSize > 0 ? SevenZipVolumeOutput.GetBasePath(outputPath) : outputPath;
        if (stub is not null && !basePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Self-extracting archives must use the .exe extension.");
        }

        var outputDirectory = Path.GetDirectoryName(basePath) ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(outputDirectory);
        var tempPath = Path.Combine(outputDirectory, $".{Path.GetFileName(basePath)}.{Guid.NewGuid():N}.nzpart");

        var entries = new List<SevenZipWriteEntry>(planEntries.Count);
        foreach (var item in planEntries)
        {
            var name = item.EntryName.TrimEnd('/');
            if (item.IsDirectory)
            {
                entries.Add(new SevenZipWriteEntry
                {
                    EntryName = name,
                    IsDirectory = true,
                    LastWriteTimeUtc = item.LastWriteTimeUtc,
                    Attributes = (uint)FileAttributes.Directory
                });
            }
            else
            {
                var sourcePath = item.SourcePath!;
                var info = new FileInfo(sourcePath);
                entries.Add(new SevenZipWriteEntry
                {
                    EntryName = name,
                    IsDirectory = false,
                    SourcePath = sourcePath,
                    Size = info.Exists ? info.Length : 0,
                    LastWriteTimeUtc = item.LastWriteTimeUtc,
                    Attributes = info.Exists ? (uint)info.Attributes : 0
                });
            }
        }

        var stopwatch = Stopwatch.StartNew();
        var progress = new ProgressTracker(onProgress, "Compressing", plan, fileCount, totalBytes, stopwatch);
        long bytesRead = 0;
        long bytesWritten = 0;
        var entriesDone = 0;
        var currentFile = string.Empty;
        var password = string.IsNullOrEmpty(request.Password) ? null : request.Password;
        string firstOutputPath;
        long finalSize;
        var volumeCount = 0;
        string? stubTempPath = null;

        try
        {
            if (stub is not null && volumeSize > 0)
            {
                // Multi-volume SFX keeps the stub as a standalone .exe and splits only the 7z payload.
                stubTempPath = Path.Combine(outputDirectory, $".{Path.GetFileName(basePath)}.{Guid.NewGuid():N}.nzpart");
                File.WriteAllBytes(stubTempPath, stub);
            }

            var writeOptions = new SevenZipWriteOptions
            {
                CompressionLevel = level,
                BufferSize = bufferSize,
                Password = password,
                EncryptHeaders = request.EncryptHeaders && password is not null,
                Solid = request.Solid,
                SfxStub = volumeSize > 0 ? null : stub,
                Checkpoint = () =>
                {
                    pause.WaitIfPaused(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                },
                OnEntryStarted = entry =>
                {
                    currentFile = entry.EntryName;
                    progress.SetFile(entry.EntryName, force: true);
                },
                OnDataRead = read =>
                {
                    var done = Interlocked.Add(ref bytesRead, read);
                    progress.Report(currentFile, done, Volatile.Read(ref entriesDone), Interlocked.Read(ref bytesWritten));
                },
                OnEntryCompleted = entry =>
                {
                    var done = Interlocked.Increment(ref entriesDone);
                    progress.Report(entry.EntryName, Interlocked.Read(ref bytesRead), done, Interlocked.Read(ref bytesWritten), force: true);
                }
            };

            using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize, FileOptions.SequentialScan))
            using (var counting = new CountingWriteStream(fileStream, count => Interlocked.Add(ref bytesWritten, count)))
            {
                _ = SevenZipArchiveWriter.Write(counting, entries, writeOptions);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (volumeSize > 0)
            {
                var volumeBasePath = stub is not null ? Path.ChangeExtension(basePath, ".7z") : basePath;
                var split = SevenZipVolumeOutput.SplitAndPublish(tempPath, volumeBasePath, volumeSize, () =>
                {
                    pause.WaitIfPaused(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                });
                if (stub is not null)
                {
                    File.Move(stubTempPath!, basePath, overwrite: true);
                    stubTempPath = null;
                    firstOutputPath = basePath;
                    finalSize = split.TotalBytes + stub.Length;
                }
                else
                {
                    firstOutputPath = split.FirstVolumePath;
                    finalSize = split.TotalBytes;
                }
                volumeCount = split.VolumeCount;
            }
            else
            {
                File.Move(tempPath, outputPath, overwrite: true);
                firstOutputPath = outputPath;
                finalSize = new FileInfo(outputPath).Length;
            }
        }
        catch
        {
            TryDeleteFile(tempPath);
            if (stubTempPath is not null)
            {
                TryDeleteFile(stubTempPath);
            }
            throw;
        }
        finally
        {
            TryDeleteFile(tempPath);
            if (stubTempPath is not null)
            {
                TryDeleteFile(stubTempPath);
            }
        }

        stopwatch.Stop();
        progress.Complete(fileCount, totalBytes, finalSize);
        var message = $"Created {Path.GetFileName(firstOutputPath)}" +
                      (volumeCount > 1 ? $" · {volumeCount} volumes" : string.Empty);
        return new WorkerEvent
        {
            Type = "result",
            Success = true,
            OutputPath = firstOutputPath,
            Entries = fileCount,
            InputBytes = totalBytes,
            OutputBytes = finalSize,
            Ratio = totalBytes > 0 ? (double)finalSize / totalBytes : 0,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
            PowerSummary = plan.Summary,
            Message = message
        };
    }

    private static string ResolveSfxStubPath(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var full = Path.GetFullPath(requested);
            if (File.Exists(full))
            {
                return full;
            }
            throw new FileNotFoundException("The SFX stub file was not found.", full);
        }

        var architecture = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        var candidates = new List<string>();
        void AddCandidate(string? directory, string fileName)
        {
            if (!string.IsNullOrWhiteSpace(directory))
            {
                candidates.Add(Path.Combine(directory, fileName));
            }
        }

        var baseDirectory = AppContext.BaseDirectory;
        AddCandidate(baseDirectory, "NullZipSfx.exe");
        AddCandidate(Path.GetDirectoryName(Environment.ProcessPath), "NullZipSfx.exe");
        AddCandidate(Directory.GetParent(baseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName, "NullZipSfx.exe");

        var directoryInfo = new DirectoryInfo(baseDirectory);
        for (var i = 0; i < 8 && directoryInfo is not null; i++, directoryInfo = directoryInfo.Parent)
        {
            if (!File.Exists(Path.Combine(directoryInfo.FullName, "NullZip.slnx")) &&
                !File.Exists(Path.Combine(directoryInfo.FullName, "NullZip.sln")))
            {
                continue;
            }

            candidates.Add(Path.Combine(directoryInfo.FullName, "artifacts", "sfx", architecture, "NullZipSfx.exe"));
            foreach (var configuration in new[] { "Release", "Debug" })
            {
                candidates.Add(Path.Combine(directoryInfo.FullName, "src", "NullZip.Sfx", "bin", configuration, "net10.0", architecture, "publish", "NullZipSfx.exe"));
                candidates.Add(Path.Combine(directoryInfo.FullName, "src", "NullZip.Sfx", "bin", configuration, "net10.0", architecture, "NullZipSfx.exe"));
            }
        }

        foreach (var candidate in candidates)
        {
            try
            {
                var full = Path.GetFullPath(candidate);
                if (File.Exists(full))
                {
                    return full;
                }
            }
            catch
            {
                // Ignore malformed candidate paths.
            }
        }

        throw new FileNotFoundException("The SFX module (NullZipSfx.exe) is missing. Reinstall NullZip to repair it.");
    }

    private static WorkerEvent ExecuteReadOperation(WorkerRequest request, Action<WorkerEvent>? onProgress, PauseController pause, CancellationToken cancellationToken, bool testOnly)
    {
        var plan = PowerPlanner.Create(PowerPlanner.Parse(request.PowerMode));
        if (string.IsNullOrWhiteSpace(request.InputPath))
        {
            throw new ArgumentException("Choose an archive to open.");
        }

        var archivePath = ResolveArchiveInputPath(Path.GetFullPath(request.InputPath));
        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException("The archive no longer exists.", archivePath);
        }

        var outputRoot = testOnly
            ? null
            : Path.GetFullPath(request.OutputPath ?? throw new ArgumentException("Choose where to extract the archive."));
        if (outputRoot is not null)
        {
            Directory.CreateDirectory(outputRoot);
        }

        var bufferSize = Math.Clamp(request.BufferSizeKb, 64, 4096) * 1024;
        if (CompressedStreams.IsSingleStreamFileName(archivePath))
        {
            return ExecuteSingleStreamRead(request, archivePath, outputRoot, plan, bufferSize, onProgress, pause, cancellationToken, testOnly);
        }

        var options = CreateReaderOptions(request.Password, bufferSize);
        var selection = request.SelectedEntries is { Count: > 0 }
            ? new HashSet<string>(request.SelectedEntries, StringComparer.Ordinal)
            : null;
        var preferReader = PreferReader(archivePath);

        if (IsSevenZipCandidate(archivePath))
        {
            try
            {
                if (SevenZipArchive.TryOpen(archivePath, request.Password, cancellationToken, out var sevenZip))
                {
                    using (sevenZip)
                    {
                        return ExecuteSevenZipRead(
                            sevenZip!, archivePath, outputRoot, selection, request, bufferSize, plan, onProgress, pause, cancellationToken, testOnly);
                    }
                }
            }
            catch (SevenZipUnsupportedFeatureException)
            {
                // Fall back to SharpCompress for coders the in-house reader does not implement.
            }

            archivePath = VolumeStore.FindSfxPayloadFirstVolume(archivePath) ?? archivePath;
            preferReader = PreferReader(archivePath);
        }

        // Pass 1: read the entry table when the archive has a cheap index. Streaming formats
        // (compressed TARs and similar) have no random-access index, so enumerating them once
        // for totals would decompress the whole archive twice; extract them in one pass instead.
        long totalBytes = 0;
        var totalEntries = 0;
        using (var scan = OpenSession(archivePath, options, preferReader))
        {
            if (scan.Metadata is { } metadata)
            {
                foreach (var item in metadata)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item.IsDirectory || !IsSelected(item.Key, selection))
                    {
                        continue;
                    }

                    totalEntries++;
                    totalBytes += Math.Max(0, item.Size);
                }
            }
        }

        var stopwatch = Stopwatch.StartNew();
        var progress = new ProgressTracker(onProgress, testOnly ? "Testing" : "Extracting", plan, totalEntries, totalBytes, stopwatch);
        long bytesDone = 0;
        long bytesWritten = 0;
        var entriesDone = 0;
        var skipped = 0;
        var entriesSeen = 0;

        using var session = OpenSession(archivePath, options, preferReader);
        while (session.Reader.MoveToNextEntry())
        {
            entriesSeen++;
            pause.WaitIfPaused(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var entry = session.Reader.Entry;
            var key = ResolveEntryKey(session.Reader, entry, archivePath);

            if (!IsSelected(key, selection))
            {
                continue;
            }

            if (entry.IsDirectory)
            {
                if (!testOnly)
                {
                    var directoryPath = SafePath.Resolve(outputRoot!, key);
                    Directory.CreateDirectory(directoryPath);
                }
                continue;
            }

            if (!string.IsNullOrEmpty(entry.LinkTarget))
            {
                skipped++;
                bytesDone += Math.Max(0, entry.Size);
                entriesDone++;
                progress.Report(key, bytesDone, entriesDone, bytesWritten, force: true);
                continue;
            }

            var destinationPath = testOnly ? null : SafePath.Resolve(outputRoot!, key);
            if (destinationPath is not null && File.Exists(destinationPath) && !request.Overwrite)
            {
                skipped++;
                bytesDone += Math.Max(0, entry.Size);
                entriesDone++;
                progress.Report(key, bytesDone, entriesDone, bytesWritten, force: true);
                continue;
            }

            progress.SetFile(key, force: true);
            var tempPath = destinationPath is null
                ? null
                : Path.Combine(Path.GetDirectoryName(destinationPath)!, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.nzpart");

            try
            {
                if (destinationPath is not null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                }

                var crc = new Crc32();
                using (var entryStream = session.Reader.OpenEntryStream())
                using (var destinationStream = destinationPath is null
                           ? null
                           : new FileStream(tempPath!, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.SequentialScan))
                {
                    var buffer = new byte[bufferSize];
                    int read;
                    while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        pause.WaitIfPaused(cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        crc.Append(buffer.AsSpan(0, read));
                        if (destinationStream is not null)
                        {
                            destinationStream.Write(buffer, 0, read);
                            bytesWritten += read;
                        }
                        bytesDone += read;
                        progress.Report(key, bytesDone, entriesDone, bytesWritten);
                    }
                }

                if (entry.Crc != 0 && (uint)(entry.Crc & 0xFFFFFFFF) != crc.Value)
                {
                    throw new InvalidDataException($"Checksum mismatch while reading '{key}'.");
                }

                if (destinationPath is not null)
                {
                    File.Move(tempPath!, destinationPath, overwrite: true);
                    if (request.PreserveFileTime && entry.LastModifiedTime is { } stamp)
                    {
                        try
                        {
                            File.SetLastWriteTime(destinationPath, stamp);
                        }
                        catch
                        {
                            // Timestamp restoration is best-effort on filesystems that reject it.
                        }
                    }
                }
            }
            catch
            {
                if (tempPath is not null)
                {
                    TryDeleteFile(tempPath);
                }
                throw;
            }

            entriesDone++;
            progress.Report(key, bytesDone, entriesDone, bytesWritten, force: true);
        }

        EnsureEntriesRead(session, entriesSeen);
        session.ValidateTail(cancellationToken);
        stopwatch.Stop();
        progress.Complete(entriesDone, bytesDone, bytesWritten);
        var archiveSize = GetArchiveSize(archivePath);
        return new WorkerEvent
        {
            Type = "result",
            Success = true,
            OutputPath = outputRoot ?? archivePath,
            Entries = entriesDone,
            Skipped = skipped,
            InputBytes = archiveSize,
            OutputBytes = bytesWritten,
            Ratio = bytesWritten > 0 ? (double)archiveSize / bytesWritten : 0,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
            PowerSummary = plan.Summary,
            Message = testOnly
                ? $"Tested {entriesDone} {(entriesDone == 1 ? "entry" : "entries")} successfully"
                : $"Extracted {entriesDone} {(entriesDone == 1 ? "entry" : "entries")}" + (skipped > 0 ? $" · {skipped} skipped" : string.Empty)
        };
    }

    private static WorkerEvent ExecuteSingleStreamRead(
        WorkerRequest request,
        string archivePath,
        string? outputRoot,
        PowerPlan plan,
        int bufferSize,
        Action<WorkerEvent>? onProgress,
        PauseController pause,
        CancellationToken cancellationToken,
        bool testOnly)
    {
        var entryName = CompressedStreams.EntryNameFor(archivePath);
        var selection = request.SelectedEntries is { Count: > 0 }
            ? new HashSet<string>(request.SelectedEntries, StringComparer.Ordinal)
            : null;
        var archiveSize = GetArchiveSize(archivePath);
        if (selection is not null && !IsSelected(entryName, selection))
        {
            return new WorkerEvent
            {
                Type = "result",
                Success = true,
                OutputPath = outputRoot ?? archivePath,
                Entries = 0,
                InputBytes = archiveSize,
                PowerSummary = plan.Summary,
                Message = testOnly ? "Tested 0 entries successfully" : "Extracted 0 entries"
            };
        }

        var destinationPath = testOnly ? null : SafePath.Resolve(outputRoot!, entryName);
        if (destinationPath is not null && File.Exists(destinationPath) && !request.Overwrite)
        {
            return new WorkerEvent
            {
                Type = "result",
                Success = true,
                OutputPath = outputRoot ?? archivePath,
                Entries = 1,
                Skipped = 1,
                InputBytes = archiveSize,
                PowerSummary = plan.Summary,
                Message = testOnly ? "Tested 1 entry successfully" : "Extracted 1 entry · 1 skipped"
            };
        }

        var totalKnown = CompressedStreams.TryGetUncompressedLength(archivePath, out var uncompressedTotal);
        var stopwatch = Stopwatch.StartNew();
        var progress = new ProgressTracker(
            onProgress,
            testOnly ? "Testing" : "Extracting",
            plan,
            1,
            totalKnown ? uncompressedTotal : 0,
            stopwatch);
        progress.SetFile(entryName, force: true);
        long bytesDone = 0;
        long bytesWritten = 0;
        string? tempPath = null;

        try
        {
            if (destinationPath is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                tempPath = Path.Combine(Path.GetDirectoryName(destinationPath)!, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.nzpart");
            }

            using (var decoder = CompressedStreams.OpenDecompression(archivePath))
            using (var destination = destinationPath is null
                       ? null
                       : new FileStream(tempPath!, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.SequentialScan))
            {
                var buffer = new byte[bufferSize];
                int read;
                while ((read = decoder.Read(buffer, 0, buffer.Length)) > 0)
                {
                    pause.WaitIfPaused(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (destination is not null)
                    {
                        destination.Write(buffer, 0, read);
                        bytesWritten += read;
                    }
                    bytesDone += read;
                    progress.Report(entryName, bytesDone, 0, bytesWritten);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (destinationPath is not null)
            {
                File.Move(tempPath!, destinationPath, overwrite: true);
                tempPath = null;
                if (request.PreserveFileTime)
                {
                    try
                    {
                        File.SetLastWriteTime(destinationPath, File.GetLastWriteTime(archivePath));
                    }
                    catch
                    {
                        // Timestamp restoration is best-effort on filesystems that reject it.
                    }
                }
            }
        }
        catch
        {
            if (tempPath is not null)
            {
                TryDeleteFile(tempPath);
            }
            throw;
        }

        stopwatch.Stop();
        progress.Complete(1, bytesDone, bytesWritten);
        return new WorkerEvent
        {
            Type = "result",
            Success = true,
            OutputPath = outputRoot ?? archivePath,
            Entries = 1,
            InputBytes = archiveSize,
            OutputBytes = bytesWritten,
            Ratio = bytesWritten > 0 ? (double)archiveSize / bytesWritten : 0,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
            PowerSummary = plan.Summary,
            Message = testOnly ? "Tested 1 entry successfully" : "Extracted 1 entry"
        };
    }

    private static WorkerEvent ExecuteSevenZipRead(
        SevenZipArchive archive,
        string archivePath,
        string? outputRoot,
        HashSet<string>? selection,
        WorkerRequest request,
        int bufferSize,
        PowerPlan plan,
        Action<WorkerEvent>? onProgress,
        PauseController pause,
        CancellationToken cancellationToken,
        bool testOnly)
    {
        long totalBytes = 0;
        var totalEntries = 0;
        foreach (var file in archive.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.IsDirectory || !IsSelected(file.Name, selection))
            {
                continue;
            }

            totalEntries++;
            totalBytes += Math.Max(0, file.Size);
        }

        var stopwatch = Stopwatch.StartNew();
        var progress = new ProgressTracker(onProgress, testOnly ? "Testing" : "Extracting", plan, totalEntries, totalBytes, stopwatch);
        var result = SevenZipExtractor.Extract(archive, new SevenZipExtractOptions
        {
            OutputRoot = outputRoot,
            Selection = selection,
            Overwrite = request.Overwrite,
            PreserveFileTime = request.PreserveFileTime,
            BufferSize = bufferSize,
            Checkpoint = () =>
            {
                pause.WaitIfPaused(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            },
            EntryStarting = key => progress.SetFile(key, force: true),
            Progress = (key, bytesDone, entriesDone, bytesWritten, force) =>
                progress.Report(key, bytesDone, entriesDone, bytesWritten, force)
        });

        stopwatch.Stop();
        progress.Complete(result.EntriesDone, totalBytes, result.BytesWritten);
        var archiveSize = archive.ArchiveSize;
        return new WorkerEvent
        {
            Type = "result",
            Success = true,
            OutputPath = outputRoot ?? archivePath,
            Entries = result.EntriesDone,
            Skipped = result.Skipped,
            InputBytes = archiveSize,
            OutputBytes = result.BytesWritten,
            Ratio = result.BytesWritten > 0 ? (double)archiveSize / result.BytesWritten : 0,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
            PowerSummary = plan.Summary,
            Message = testOnly
                ? $"Tested {result.EntriesDone} {(result.EntriesDone == 1 ? "entry" : "entries")} successfully"
                : $"Extracted {result.EntriesDone} {(result.EntriesDone == 1 ? "entry" : "entries")}" +
                  (result.Skipped > 0 ? $" · {result.Skipped} skipped" : string.Empty)
        };
    }

    private static WriterPipeline OpenArchiveWriter(Stream destination, string formatId, int level, int bufferSize)
    {
        if (formatId == "gz")
        {
            // SharpCompress's GZip writer emits no header or trailer for a zero-byte source.
            // Write the RFC 1952 container directly so empty files still produce a valid stream.
            return new WriterPipeline(new GZipStreamWriter(destination, level, bufferSize), null);
        }

        if (formatId == "tar.zst")
        {
            var zstd = new CompressionStream(destination, CompressedStreams.MapZstdLevel(level), 0, leaveOpen: true);
            try
            {
                var tar = new TarWriter(zstd, new TarWriterOptions(CompressionType.None, true)
                {
                    CompressionLevel = level,
                    BufferSize = bufferSize,
                    LeaveStreamOpen = true
                });
                return new WriterPipeline(tar, zstd);
            }
            catch
            {
                zstd.Dispose();
                throw;
            }
        }

        var (archiveType, writerOptions) = CreateWriterOptions(formatId, level, bufferSize);
        return new WriterPipeline(WriterFactory.OpenWriter(destination, archiveType, writerOptions), null);
    }

    private static (ArchiveType ArchiveType, IWriterOptions Options) CreateWriterOptions(string formatId, int level, int bufferSize)
    {
        return formatId switch
        {
            "7z" => (ArchiveType.SevenZip, new SevenZipWriterOptions(CompressionType.LZMA2)
            {
                CompressionLevel = level,
                CompressHeader = true,
                BufferSize = bufferSize
            }),
            "zip" => (ArchiveType.Zip, new ZipWriterOptions(CompressionType.Deflate)
            {
                CompressionLevel = level,
                UseZip64 = true,
                BufferSize = bufferSize
            }),
            "tar" => (ArchiveType.Tar, new TarWriterOptions(CompressionType.None, true)
            {
                CompressionLevel = level,
                BufferSize = bufferSize
            }),
            "tar.gz" => (ArchiveType.Tar, new TarWriterOptions(CompressionType.GZip, true)
            {
                CompressionLevel = level,
                BufferSize = bufferSize
            }),
            "tar.bz2" => (ArchiveType.Tar, new TarWriterOptions(CompressionType.BZip2, true)
            {
                CompressionLevel = level,
                BufferSize = bufferSize
            }),
            "tar.lz" => (ArchiveType.Tar, new TarWriterOptions(CompressionType.LZip, true)
            {
                CompressionLevel = level,
                BufferSize = bufferSize
            }),
            _ => throw new ArgumentException($"Unsupported archive format: {formatId}")
        };
    }

    private static List<CreateEntry> BuildCreatePlan(List<string> sources, out long totalBytes, out int fileCount)
    {
        var result = new List<CreateEntry>();
        var usedRootNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        totalBytes = 0;
        fileCount = 0;

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            ReturnSpecialDirectories = false
        };

        foreach (var source in sources)
        {
            if (File.Exists(source))
            {
                var rootName = UniqueRootName(Path.GetFileName(source), usedRootNames);
                var rootInfo = new FileInfo(source);
                result.Add(new CreateEntry(rootName, source, IsDirectory: false, SafeLastWriteTimeUtc(rootInfo)));
                totalBytes += rootInfo.Length;
                fileCount++;
                continue;
            }

            if (!Directory.Exists(source))
            {
                continue;
            }

            var rootNameForDirectory = UniqueRootName(new DirectoryInfo(source).Name, usedRootNames);
            result.Add(new CreateEntry(
                rootNameForDirectory + "/",
                null,
                IsDirectory: true,
                SafeLastWriteTimeUtc(new DirectoryInfo(source))));

            var directories = Directory.EnumerateDirectories(source, "*", enumerationOptions)
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase);
            foreach (var directory in directories)
            {
                var relative = Path.GetRelativePath(source, directory).Replace('\\', '/');
                result.Add(new CreateEntry(
                    $"{rootNameForDirectory}/{relative}/",
                    null,
                    IsDirectory: true,
                    SafeLastWriteTimeUtc(new DirectoryInfo(directory))));
            }

            var files = Directory.EnumerateFiles(source, "*", enumerationOptions)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
                var fileInfo = new FileInfo(file);
                result.Add(new CreateEntry(
                    $"{rootNameForDirectory}/{relative}",
                    file,
                    IsDirectory: false,
                    SafeLastWriteTimeUtc(fileInfo)));
                totalBytes += fileInfo.Length;
                fileCount++;
            }
        }

        return result;
    }

    private static DateTime SafeLastWriteTimeUtc(FileSystemInfo info)
    {
        try
        {
            return info.LastWriteTimeUtc;
        }
        catch
        {
            return DateTime.UtcNow;
        }
    }

    private static string UniqueRootName(string name, HashSet<string> used)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "archive";
        }

        var candidate = name;
        var index = 2;
        while (!used.Add(candidate))
        {
            candidate = $"{name} ({index++})";
        }
        return candidate;
    }

    private static bool IsPathInside(string candidate, string directory)
    {
        var dir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(candidate);
        return full.StartsWith(dir, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSelected(string key, HashSet<string>? selection)
    {
        if (selection is null)
        {
            return true;
        }

        var trimmed = key.Replace('\\', '/').TrimEnd('/');
        if (selection.Contains(key) || selection.Contains(trimmed))
        {
            return true;
        }

        foreach (var selected in selection)
        {
            var root = selected.Replace('\\', '/').TrimEnd('/');
            if (root.Length > 0 && trimmed.StartsWith(root + "/", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool PreferReader(string archivePath)
    {
        var name = Path.GetFileName(archivePath).ToLowerInvariant();
        return ReaderFirstExtensions.Any(name.EndsWith);
    }

    private static ReaderOptions CreateReaderOptions(string? password, int bufferSize = DefaultBufferSize)
    {
        return ReaderOptions.ForFilePath with
        {
            LookForHeader = true,
            Password = string.IsNullOrEmpty(password) ? null : password,
            BufferSize = bufferSize,
            DisableCheckIncomplete = false
        };
    }

    private static ReaderSession OpenSession(string path, ReaderOptions options, bool preferReader)
    {
        IReadOnlyList<string> volumes;
        try
        {
            volumes = VolumeStore.ResolveVolumePaths(path);
        }
        catch
        {
            volumes = [path];
        }

        if (volumes.Count > 1)
        {
            return OpenCombinedVolumeSession(path, options, preferReader);
        }

        if (IsGZipTarFile(path))
        {
            return OpenGZipTarSession(path, options);
        }

        if (TryGetNativeCompressedTarKind(path, out _))
        {
            return OpenNativeCompressedTarSession(path, options);
        }

        Exception? archiveError = null;
        bool? indexHasEntries = null;
        IReadOnlyList<ArchiveEntryInfo>? metadata = null;
        if (!preferReader)
        {
            IArchive? archive = null;
            IReader? reader = null;
            try
            {
                archive = ArchiveFactory.OpenArchive(path, options);
                metadata = TrySnapshotEntries(archive, path);
                reader = archive.ExtractAllEntries();
                return new ReaderSession(reader, archive, metadata: metadata);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (archive is not null)
                {
                    indexHasEntries = metadata is not null ? metadata.Count > 0 : TryIndexHasEntries(archive);
                }
                reader?.Dispose();
                archive?.Dispose();
                archiveError = ex;
            }
        }

        try
        {
            return new ReaderSession(
                ReaderFactory.OpenReader(path, options),
                null,
                null,
                archiveError,
                indexHasEntries,
                metadata);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw archiveError ?? ex;
        }
    }

    private static IReadOnlyList<ArchiveEntryInfo>? TrySnapshotEntries(IArchive archive, string archivePath)
    {
        try
        {
            var entries = new List<ArchiveEntryInfo>();
            foreach (var entry in archive.Entries)
            {
                var key = ResolveEntryKey(archive.Type, entry, archivePath);
                entries.Add(ToInfo(entry, key));
            }
            return entries;
        }
        catch
        {
            return null;
        }
    }

    private static bool? TryIndexHasEntries(IArchive archive)
    {
        try
        {
            foreach (var _ in archive.Entries)
            {
                return true;
            }
            return false;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsGZipTarFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetNativeCompressedTarKind(string path, out CompressedStreamKind kind)
    {
        var name = Path.GetFileName(path);
        if (name.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".txz", StringComparison.OrdinalIgnoreCase))
        {
            kind = CompressedStreamKind.Xz;
            return true;
        }
        if (name.EndsWith(".tar.lz", StringComparison.OrdinalIgnoreCase))
        {
            kind = CompressedStreamKind.LZip;
            return true;
        }
        kind = default;
        return false;
    }

    /// <summary>
    /// Decompresses an XZ- or LZip-wrapped TAR through the native-backed stream decoder so large
    /// archives don't fall back to the managed LZMA decoder. On successful completion the
    /// validating wrapper drains the remaining decompressed bytes so the stream footer and
    /// trailing-data checks run even when the TAR reader stops at the end-of-archive marker.
    /// </summary>
    private static ReaderSession OpenNativeCompressedTarSession(string path, ReaderOptions options)
    {
        var decoder = CompressedStreams.OpenDecompression(path);
        try
        {
            var validating = new ValidatingDecompressionStream(decoder);
            var streamOptions = ReaderOptions.ForExternalStream with
            {
                LookForHeader = options.LookForHeader,
                Password = options.Password,
                BufferSize = options.BufferSize,
                DisableCheckIncomplete = options.DisableCheckIncomplete,
                LeaveStreamOpen = true
            };
            var reader = new TarFactory().OpenReader(validating, streamOptions);
            return new ReaderSession(reader, null, validating);
        }
        catch
        {
            decoder.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Decompresses a GZip-wrapped TAR explicitly so the GZip trailer (CRC and size) is validated
    /// when the extraction completes. SharpCompress's composite TAR reader otherwise stops
    /// silently at a truncated deflate stream.
    /// </summary>
    private static ReaderSession OpenGZipTarSession(string path, ReaderOptions options)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, options.BufferSize, FileOptions.SequentialScan);
        try
        {
            var gzip = new GZipValidatingStream(new SharpCompressGZipStream(file, SharpCompress.Compressors.CompressionMode.Decompress));
            try
            {
                var streamOptions = ReaderOptions.ForExternalStream with
                {
                    LookForHeader = options.LookForHeader,
                    Password = options.Password,
                    BufferSize = options.BufferSize,
                    DisableCheckIncomplete = options.DisableCheckIncomplete,
                    LeaveStreamOpen = true
                };
                var reader = new TarFactory().OpenReader(gzip, streamOptions);
                return new ReaderSession(reader, null, new CombinedStreamDisposable(gzip, file), tailValidation: gzip);
            }
            catch
            {
                try
                {
                    gzip.Dispose();
                }
                catch
                {
                    // Preserve the original open failure.
                }
                throw;
            }
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Validates the GZip trailer after a successful TAR pass by draining the remaining
    /// decompressed bytes. Disposal alone never drains, so cancellation or an earlier read error
    /// cannot trigger a long decompression or mask the original exception.
    /// </summary>
    private sealed class GZipValidatingStream : Stream, ITailValidated
    {
        private readonly SharpCompressGZipStream _inner;
        private bool _disposed;
        private bool _innerDisposed;

        public GZipValidatingStream(SharpCompressGZipStream inner)
        {
            _inner = inner;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override int ReadByte() => _inner.ReadByte();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public void ValidateTail(CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                return;
            }

            var buffer = new byte[64 * 1024];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_inner.Read(buffer, 0, buffer.Length) <= 0)
                {
                    break;
                }
            }

            // SharpCompress only validates the GZip trailer (CRC and size) during Dispose, so
            // finish the stream here where truncated or corrupt input must still fail the job.
            _innerDisposed = true;
            _inner.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                if (!_innerDisposed)
                {
                    _innerDisposed = true;
                    try
                    {
                        _inner.Dispose();
                    }
                    catch
                    {
                        // The session is being abandoned without a validated completion (a
                        // metadata-only scan, cancellation, or an earlier read error). SharpCompress
                        // validates the GZip trailer during Dispose; suppress that failure so it
                        // cannot mask the original error or break a listing pass.
                    }
                }
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Validates the XZ/LZip end-of-stream footer after a successful TAR pass by draining the
    /// remaining decompressed bytes. Disposal alone never drains, so cancellation or an earlier
    /// read error cannot trigger a long decompression or mask the original exception.
    /// </summary>
    private sealed class ValidatingDecompressionStream : Stream, ITailValidated
    {
        private readonly Stream _inner;
        private bool _disposed;

        public ValidatingDecompressionStream(Stream inner)
        {
            _inner = inner;
        }

        public override bool CanRead => !_disposed && _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override int ReadByte() => _inner.ReadByte();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public void ValidateTail(CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                return;
            }

            var buffer = new byte[64 * 1024];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_inner.Read(buffer, 0, buffer.Length) <= 0)
                {
                    return;
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Guards against damaged archives that open without error but yield no entries from the
    /// streaming reader even though the archive index still contains entries.
    /// </summary>
    private static void EnsureEntriesRead(ReaderSession session, int entriesSeen)
    {
        if (entriesSeen > 0)
        {
            return;
        }

        if (session.Metadata is { Count: > 0 })
        {
            throw new InvalidDataException(
                "The archive's contents could not be read. The file may be damaged or incomplete.",
                session.FallbackError);
        }

        if (session.IndexHasEntries == true)
        {
            throw new InvalidDataException(
                "The archive's contents could not be read. The file may be damaged or incomplete.",
                session.FallbackError);
        }

        if (session.IndexHasEntries == false)
        {
            return;
        }

        if (session.Archive is not null)
        {
            try
            {
                if (TryIndexHasEntries(session.Archive) == true)
                {
                    throw new InvalidDataException("The archive's contents could not be read. The file may be damaged or incomplete.");
                }
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidDataException(
                    "The archive's contents could not be read. The file may be damaged or incomplete.",
                    ex);
            }
            return;
        }

        if (session.FallbackError is not null)
        {
            throw new InvalidDataException(
                "The archive's contents could not be read. The file may be damaged or incomplete.",
                session.FallbackError);
        }
    }

    private static ReaderSession OpenCombinedVolumeSession(string firstVolume, ReaderOptions options, bool preferReader)
    {
        var streamOptions = ReaderOptions.ForExternalStream with
        {
            LookForHeader = options.LookForHeader,
            Password = options.Password,
            BufferSize = options.BufferSize,
            DisableCheckIncomplete = options.DisableCheckIncomplete,
            LeaveStreamOpen = true
        };

        Exception? archiveError = null;
        bool? indexHasEntries = null;
        IReadOnlyList<ArchiveEntryInfo>? metadata = null;
        if (!preferReader)
        {
            VolumeStore? store = null;
            Stream? stream = null;
            IArchive? archive = null;
            IReader? reader = null;
            try
            {
                store = VolumeStore.Open(firstVolume);
                stream = store.AsStream();
                archive = ArchiveFactory.OpenArchive(stream, streamOptions);
                metadata = TrySnapshotEntries(archive, firstVolume);
                reader = archive.ExtractAllEntries();
                var session = new ReaderSession(
                    reader,
                    archive,
                    new CombinedStreamDisposable(stream, store),
                    metadata: metadata);
                store = null;
                stream = null;
                archive = null;
                reader = null;
                return session;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (archive is not null)
                {
                    indexHasEntries = metadata is not null ? metadata.Count > 0 : TryIndexHasEntries(archive);
                }
                reader?.Dispose();
                archive?.Dispose();
                stream?.Dispose();
                store?.Dispose();
                archiveError = ex;
            }
        }

        VolumeStore? fallbackStore = null;
        Stream? fallbackStream = null;
        IReader? fallbackReader = null;
        try
        {
            fallbackStore = VolumeStore.Open(firstVolume);
            fallbackStream = fallbackStore.AsStream();
            fallbackReader = ReaderFactory.OpenReader(fallbackStream, streamOptions);
            var session = new ReaderSession(
                fallbackReader,
                null,
                new CombinedStreamDisposable(fallbackStream, fallbackStore),
                archiveError,
                indexHasEntries,
                metadata);
            fallbackStore = null;
            fallbackStream = null;
            fallbackReader = null;
            return session;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            fallbackReader?.Dispose();
            fallbackStream?.Dispose();
            fallbackStore?.Dispose();
            throw archiveError ?? ex;
        }
    }

    /// <summary>
    /// GZip streams written without an original filename (for example Python's gzip.compress)
    /// expose an empty key. Fall back to the archive filename without its .gz extension so the
    /// entry stays addressable for listing, selection and extraction.
    /// </summary>
    private static string ResolveEntryKey(IReader reader, IEntry entry, string archivePath) =>
        ResolveEntryKey(reader.Type, entry, archivePath);

    private static string ResolveEntryKey(ArchiveType archiveType, IEntry entry, string archivePath)
    {
        var key = entry.Key ?? string.Empty;
        if (key.Length == 0 && archiveType == ArchiveType.GZip)
        {
            return CompressedStreams.EntryNameFor(archivePath);
        }
        return key;
    }

    private static ArchiveEntryInfo ToInfo(IEntry entry, string key)
    {
        return new ArchiveEntryInfo(
            key,
            entry.IsDirectory,
            entry.IsDirectory ? 0 : Math.Max(0, entry.Size),
            Math.Max(0, entry.CompressedSize),
            entry.LastModifiedTime,
            entry.IsEncrypted,
            entry.IsSolid,
            entry.LinkTarget);
    }

    private static string DetermineFormatId(string path, ArchiveType archiveType)
    {
        var id = ArchiveFormatCatalog.IdFromFileName(path);
        if (id != "archive")
        {
            return id;
        }

        return archiveType switch
        {
            ArchiveType.SevenZip => "7z",
            ArchiveType.Zip => "zip",
            ArchiveType.Tar => "tar",
            ArchiveType.GZip => "gz",
            ArchiveType.Rar => "rar",
            _ => archiveType.ToString().ToLowerInvariant()
        };
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Cleanup is best-effort; the original exception is more useful.
        }
    }

    private static string ResolveArchiveInputPath(string fullPath)
    {
        try
        {
            return VolumeStore.ResolveFirstVolume(fullPath);
        }
        catch (FileNotFoundException) when (File.Exists(fullPath))
        {
            return fullPath;
        }
    }

    private static bool IsSevenZipCandidate(string path)
    {
        var name = Path.GetFileName(path);
        return SevenZipCandidateName.IsMatch(name);
    }

    private static long GetArchiveSize(string path)
    {
        try
        {
            var paths = VolumeStore.ResolveVolumePaths(path);
            if (paths.Count > 1)
            {
                long total = 0;
                foreach (var volume in paths)
                {
                    total = checked(total + new FileInfo(volume).Length);
                }
                return total;
            }
        }
        catch
        {
            // Fall through to the single-file size.
        }

        return new FileInfo(path).Length;
    }

    private sealed record CreateEntry(string EntryName, string? SourcePath, bool IsDirectory, DateTime LastWriteTimeUtc);

    private sealed class WriterPipeline : IDisposable
    {
        private readonly IDisposable? _extra;

        public IWriter Writer { get; }

        public WriterPipeline(IWriter writer, IDisposable? extra)
        {
            Writer = writer;
            _extra = extra;
        }

        public void Dispose()
        {
            try
            {
                Writer.Dispose();
            }
            finally
            {
                _extra?.Dispose();
            }
        }
    }

    /// <summary>
    /// Minimal single-entry GZip writer that always emits a valid header, deflate block and trailer,
    /// including for zero-byte payloads, while preserving the original file name in the header.
    /// </summary>
    private sealed class GZipStreamWriter : IWriter
    {
        private readonly Stream _destination;
        private readonly int _level;
        private readonly int _bufferSize;
        private DeflateStream? _deflate;
        private Crc32? _crc;
        private ulong _inputSize;
        private bool _finished;

        public GZipStreamWriter(Stream destination, int level, int bufferSize)
        {
            _destination = destination;
            _level = level;
            _bufferSize = Math.Clamp(bufferSize, 1024, 4096 * 1024);
        }

        public ArchiveType Type => ArchiveType.GZip;

        public void Write(string filename, Stream source, DateTime? modificationTime)
        {
            if (_deflate is not null)
            {
                throw new ArgumentException("Can only write a single stream to a GZip file.");
            }

            WriteHeader(filename, modificationTime);
            _crc = new Crc32();
            _deflate = new DeflateStream(_destination, MapDeflateLevel(_level), leaveOpen: true);
            var buffer = new byte[_bufferSize];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                _crc.Append(buffer.AsSpan(0, read));
                _inputSize += (ulong)read;
                _deflate.Write(buffer, 0, read);
            }
        }

        public void WriteDirectory(string directoryName, DateTime? modificationTime) =>
            throw new NotSupportedException("GZip archives do not support directory entries.");

        public void Dispose()
        {
            if (_finished)
            {
                return;
            }
            _finished = true;
            if (_deflate is null)
            {
                return;
            }

            _deflate.Dispose();
            if (_inputSize == 0)
            {
                // DeflateStream emits nothing when no bytes were written; add a final empty block.
                _destination.Write([0x03, 0x00]);
            }
            Span<byte> trailer = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(trailer, _crc?.Value ?? 0);
            BinaryPrimitives.WriteUInt32LittleEndian(trailer[4..], (uint)(_inputSize & 0xFFFFFFFF));
            _destination.Write(trailer);
        }

        private void WriteHeader(string filename, DateTime? modificationTime)
        {
            var name = Path.GetFileName(filename ?? string.Empty);
            if (name.Contains('\0'))
            {
                name = name.Replace("\0", string.Empty);
            }
            byte[] nameBytes = name.Length == 0 ? [] : Encoding.UTF8.GetBytes(name);
            var seconds = 0u;
            if (modificationTime is { } time)
            {
                var utc = time.Kind == DateTimeKind.Utc ? time : time.ToUniversalTime();
                var delta = utc - DateTime.UnixEpoch;
                if (delta > TimeSpan.Zero)
                {
                    seconds = (uint)Math.Min(uint.MaxValue, (long)delta.TotalSeconds);
                }
            }

            Span<byte> header = stackalloc byte[10];
            header[0] = 0x1F;
            header[1] = 0x8B;
            header[2] = 0x08;
            header[3] = nameBytes.Length > 0 ? (byte)0x08 : (byte)0x00;
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], seconds);
            header[8] = _level >= 8 ? (byte)0x02 : _level <= 2 ? (byte)0x04 : (byte)0x00;
            header[9] = 0xFF;
            _destination.Write(header);
            if (nameBytes.Length > 0)
            {
                _destination.Write(nameBytes, 0, nameBytes.Length);
                _destination.WriteByte(0);
            }
        }

        private static CompressionLevel MapDeflateLevel(int level) =>
            level <= 2 ? CompressionLevel.Fastest :
            level >= 8 ? CompressionLevel.SmallestSize :
            CompressionLevel.Optimal;
    }

    private interface ITailValidated
    {
        void ValidateTail(CancellationToken cancellationToken);
    }

    private sealed class ReaderSession : IDisposable
    {
        private readonly IDisposable? _extra;
        private readonly ITailValidated? _tailValidation;

        public IReader Reader { get; }
        public IArchive? Archive { get; }
        public Exception? FallbackError { get; }
        public bool? IndexHasEntries { get; }
        public IReadOnlyList<ArchiveEntryInfo>? Metadata { get; }

        public ReaderSession(
            IReader reader,
            IArchive? archive,
            IDisposable? extra = null,
            Exception? fallbackError = null,
            bool? indexHasEntries = null,
            IReadOnlyList<ArchiveEntryInfo>? metadata = null,
            ITailValidated? tailValidation = null)
        {
            Reader = reader;
            Archive = archive;
            _extra = extra;
            FallbackError = fallbackError;
            IndexHasEntries = indexHasEntries;
            Metadata = metadata;
            _tailValidation = tailValidation ?? extra as ITailValidated;
        }

        public void ValidateTail(CancellationToken cancellationToken) => _tailValidation?.ValidateTail(cancellationToken);

        public void Dispose()
        {
            try
            {
                Reader.Dispose();
            }
            finally
            {
                try
                {
                    Archive?.Dispose();
                }
                finally
                {
                    _extra?.Dispose();
                }
            }
        }
    }

    private sealed class CombinedStreamDisposable : IDisposable
    {
        private readonly Stream _stream;
        private readonly IDisposable _store;

        public CombinedStreamDisposable(Stream stream, IDisposable store)
        {
            _stream = stream;
            _store = store;
        }

        public void Dispose()
        {
            try
            {
                _stream.Dispose();
            }
            finally
            {
                _store.Dispose();
            }
        }
    }

    private sealed class ProgressTracker
    {
        private readonly Action<WorkerEvent>? _onProgress;
        private readonly string _phase;
        private readonly PowerPlan _plan;
        private readonly int _entriesTotal;
        private readonly long _bytesTotal;
        private readonly Stopwatch _stopwatch;
        private readonly object _gate = new();
        private long _lastEmitTicks;
        private string? _currentFile;
        private bool _forcePending;

        public ProgressTracker(Action<WorkerEvent>? onProgress, string phase, PowerPlan plan, int entriesTotal, long bytesTotal, Stopwatch stopwatch)
        {
            _onProgress = onProgress;
            _phase = phase;
            _plan = plan;
            _entriesTotal = entriesTotal;
            _bytesTotal = bytesTotal;
            _stopwatch = stopwatch;
        }

        public void SetFile(string currentFile, bool force = false)
        {
            _currentFile = currentFile;
            if (force) _forcePending = true;
        }

        public void Report(string currentFile, long bytesDone, int entriesDone, long outputBytes, bool force = false)
        {
            if (_onProgress is null) return;
            _currentFile = currentFile;
            if (force) _forcePending = true;

            var now = Stopwatch.GetTimestamp();
            var elapsedTicks = now - Interlocked.Read(ref _lastEmitTicks);
            if (!_forcePending && elapsedTicks < Stopwatch.Frequency / 10)
            {
                return;
            }

            lock (_gate)
            {
                if (!force && !_forcePending && Stopwatch.GetTimestamp() - _lastEmitTicks < Stopwatch.Frequency / 10)
                {
                    return;
                }
                _lastEmitTicks = Stopwatch.GetTimestamp();
                _forcePending = false;
                _onProgress(BuildEvent(currentFile, bytesDone, entriesDone, outputBytes, final: false));
            }
        }

        public void Complete(int entriesDone, long bytesDone, long outputBytes)
        {
            if (_onProgress is null) return;
            lock (_gate)
            {
                _onProgress(BuildEvent(_currentFile ?? string.Empty, bytesDone, entriesDone, outputBytes, final: true));
            }
        }

        private WorkerEvent BuildEvent(string currentFile, long bytesDone, int entriesDone, long outputBytes, bool final)
        {
            var elapsed = Math.Max(0.001, _stopwatch.Elapsed.TotalSeconds);
            var speed = bytesDone / elapsed;
            var remaining = Math.Max(0, _bytesTotal - bytesDone);
            var eta = speed > 1 ? remaining / speed : 0;
            var bytesPercent = _bytesTotal > 0 ? Math.Clamp((double)bytesDone / _bytesTotal * 100.0, 0, 100) : (final ? 100 : 0);
            var entryPercent = _entriesTotal > 0 ? Math.Clamp((double)entriesDone / _entriesTotal * 100.0, 0, 100) : (final ? 100 : 0);
            var percent = _bytesTotal > 0 ? bytesPercent : entryPercent;
            if (final) percent = 100;

            return new WorkerEvent
            {
                Type = "progress",
                Phase = _phase,
                CurrentFile = currentFile,
                BytesDone = bytesDone,
                BytesTotal = _bytesTotal,
                EntriesDone = entriesDone,
                EntriesTotal = _entriesTotal,
                Percent = percent,
                BytesPerSecond = speed,
                EtaSeconds = eta,
                Ratio = bytesDone > 0 ? (double)outputBytes / bytesDone : 0,
                PowerSummary = _plan.Summary
            };
        }
    }
}

public static class ArchiveErrorFormatter
{
    public static bool IsPasswordRelated(Exception exception)
    {
        var ex = exception is AggregateException aggregate ? aggregate.GetBaseException() : exception;
        if (ex is System.Security.Cryptography.CryptographicException or SharpCompress.Common.CryptographicException)
        {
            return true;
        }

        var lower = (ex.Message ?? string.Empty).ToLowerInvariant();
        return lower.Contains("password") || lower.Contains("encrypt") || lower.Contains("cryptographic") ||
               lower.Contains("decrypt") || lower.Contains("crypt") || lower.Contains("bad password");
    }

    public static string Describe(Exception exception)
    {
        var ex = exception is AggregateException aggregate ? aggregate.GetBaseException() : exception;
        var message = ex.Message ?? string.Empty;
        var lower = message.ToLowerInvariant();

        if (ex is OperationCanceledException)
        {
            return "The operation was cancelled.";
        }

        if (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return message;
        }

        if (ex is UnauthorizedAccessException)
        {
            return "Access was denied. Choose a different location or check file permissions.";
        }

        if (lower.Contains("password") || lower.Contains("encrypt") || lower.Contains("cryptographic") || lower.Contains("decrypt"))
        {
            return "This archive is encrypted, or the password is incorrect.";
        }

        if (ex is InvalidDataException)
        {
            return message;
        }

        var typeName = ex.GetType().Name;
        if (typeName is "InvalidFormatException" or "ArchiveOperationException" or "IncompleteArchiveException"
            or "ZlibException" or "LZMAException" or "BZip2Exception" or "XZStreamException" or "LZipException")
        {
            return "This archive is damaged, incomplete, or uses an unsupported feature.";
        }

        if (lower.Contains("cannot determine") || lower.Contains("unsupported") || lower.Contains("invalid format") ||
            lower.Contains("corrupt") || lower.Contains("incomplete") || lower.Contains("premature end") ||
            lower.Contains("end of stream") || lower.Contains("end-of-file") || lower.Contains("end of file") ||
            lower.Contains("truncated") || lower.Contains("gzip") || lower.Contains("inflate") ||
            lower.Contains("deflate") || lower.Contains("trailer") || lower.Contains("not a tar file"))
        {
            return "This archive is damaged, incomplete, or uses an unsupported feature.";
        }

        if (ex is IOException && lower.Contains("space"))
        {
            return "There is not enough free disk space to finish this operation.";
        }

        return string.IsNullOrWhiteSpace(message) ? "The operation could not be completed." : message;
    }
}
