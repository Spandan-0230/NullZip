namespace NullZip.Core.Engine.SevenZip;

internal sealed class SevenZipExtractOptions
{
    /// <summary>Destination directory, or null to run an integrity test without writing files.</summary>
    public string? OutputRoot { get; init; }
    public bool TestOnly => OutputRoot is null;
    public HashSet<string>? Selection { get; init; }
    public bool Overwrite { get; init; } = true;
    public bool PreserveFileTime { get; init; } = true;
    public int BufferSize { get; init; } = 256 * 1024;
    public Action? Checkpoint { get; init; }
    public Action<string>? EntryStarting { get; init; }
    public Action<string, long, int, long, bool>? Progress { get; init; }
}

internal sealed class SevenZipExtractResult
{
    public int EntriesDone { get; internal set; }
    public int Skipped { get; internal set; }
    public long SelectedBytes { get; internal set; }
    public long BytesWritten { get; internal set; }
}

internal static class SevenZipExtractor
{
    public static SevenZipExtractResult Extract(SevenZipArchive archive, SevenZipExtractOptions options)
    {
        var result = new SevenZipExtractResult();
        var selection = options.Selection;
        var testOnly = options.TestOnly;
        var outputRoot = options.OutputRoot;
        var bufferSize = Math.Max(64 * 1024, options.BufferSize);
        var buffer = new byte[bufferSize];

        var mainStreams = archive.Header.MainStreams;
        if (mainStreams is not null && mainStreams.Streams.Count > 0)
        {
            var streamFiles = BuildStreamFileMap(archive);
            var folderCount = mainStreams.Folders.Count;
            var streamsByFolder = new List<(int GlobalIndex, SevenZipSubStream Stream, SevenZipFileRecord File)>[folderCount];
            for (var i = 0; i < folderCount; i++)
            {
                streamsByFolder[i] = [];
            }

            for (var i = 0; i < mainStreams.Streams.Count; i++)
            {
                var stream = mainStreams.Streams[i];
                streamsByFolder[stream.FolderIndex].Add((i, stream, streamFiles[i]));
            }

            for (var folderIndex = 0; folderIndex < folderCount; folderIndex++)
            {
                var folder = mainStreams.Folders[folderIndex];
                var work = streamsByFolder[folderIndex];
                if (work.Count == 0)
                {
                    continue;
                }

                var selected = new bool[work.Count];
                var skipExisting = new bool[work.Count];
                var destinations = new string?[work.Count];
                var needsDecode = false;
                for (var i = 0; i < work.Count; i++)
                {
                    var file = work[i].File;
                    if (!IsSelected(file.Name, selection))
                    {
                        continue;
                    }

                    selected[i] = true;
                    if (!testOnly)
                    {
                        destinations[i] = SafePath.Resolve(outputRoot!, file.Name);
                        if (!options.Overwrite && File.Exists(destinations[i]))
                        {
                            skipExisting[i] = true;
                        }
                        else
                        {
                            needsDecode = true;
                        }
                    }
                    else
                    {
                        needsDecode = true;
                    }
                }

                if (!needsDecode)
                {
                    for (var i = 0; i < work.Count; i++)
                    {
                        if (!selected[i])
                        {
                            continue;
                        }

                        var file = work[i].File;
                        result.SelectedBytes += work[i].Stream.Size;
                        result.EntriesDone++;
                        result.Skipped++;
                        options.Progress?.Invoke(file.Name, result.SelectedBytes, result.EntriesDone, result.BytesWritten, true);
                    }
                    continue;
                }

                Stream? folderStream = null;
                try
                {
                    folderStream = archive.OpenFolderStream(folderIndex);
                    Crc32? folderCrc = folder.Crc is not null ? new Crc32() : null;

                    for (var i = 0; i < work.Count; i++)
                    {
                        var item = work[i];
                        var file = item.File;
                        var stream = item.Stream;
                        var key = file.Name;

                        if (!selected[i])
                        {
                            Drain(folder, folderStream, stream.Size, buffer, folderCrc, options.Checkpoint);
                            continue;
                        }

                        if (skipExisting[i])
                        {
                            Drain(folder, folderStream, stream.Size, buffer, folderCrc, options.Checkpoint);
                            result.SelectedBytes += stream.Size;
                            result.EntriesDone++;
                            result.Skipped++;
                            options.Progress?.Invoke(key, result.SelectedBytes, result.EntriesDone, result.BytesWritten, true);
                            continue;
                        }

                        options.EntryStarting?.Invoke(key);
                        var destinationPath = destinations[i];
                        string? tempPath = null;
                        FileStream? destination = null;
                        try
                        {
                            if (!testOnly)
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath!)!);
                                tempPath = Path.Combine(
                                    Path.GetDirectoryName(destinationPath!)!,
                                    $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.nzpart");
                                destination = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.SequentialScan);
                            }

                            var crc = new Crc32();
                            long remaining = stream.Size;
                            while (remaining > 0)
                            {
                                options.Checkpoint?.Invoke();
                                var toRead = (int)Math.Min(buffer.Length, remaining);
                                var read = ReadFolder(folder, folderStream, buffer, 0, toRead);
                                if (read <= 0)
                                {
                                    if (folder.IsEncrypted)
                                    {
                                        throw new ArchiveWrongPasswordException();
                                    }
                                    throw new InvalidDataException("The 7z archive data ended unexpectedly.");
                                }

                                var chunk = buffer.AsSpan(0, read);
                                crc.Append(chunk);
                                folderCrc?.Append(chunk);
                                if (destination is not null)
                                {
                                    destination.Write(buffer, 0, read);
                                    result.BytesWritten += read;
                                }

                                remaining -= read;
                                result.SelectedBytes += read;
                                options.Progress?.Invoke(key, result.SelectedBytes, result.EntriesDone, result.BytesWritten, false);
                            }

                            if (stream.Crc is { } expectedCrc && crc.Value != expectedCrc)
                            {
                                if (folder.IsEncrypted)
                                {
                                    throw new ArchiveWrongPasswordException();
                                }
                                throw new InvalidDataException($"Checksum mismatch while reading '{key}'.");
                            }

                            if (destination is not null)
                            {
                                destination.Dispose();
                                destination = null;
                                File.Move(tempPath!, destinationPath!, overwrite: true);
                                tempPath = null;
                                ApplyTimestamp(destinationPath!, file, options.PreserveFileTime);
                            }
                        }
                        catch
                        {
                            destination?.Dispose();
                            if (tempPath is not null)
                            {
                                TryDeleteFile(tempPath);
                            }
                            throw;
                        }

                        result.EntriesDone++;
                        options.Progress?.Invoke(key, result.SelectedBytes, result.EntriesDone, result.BytesWritten, true);
                    }

                    if (folderCrc is not null && folder.Crc is { } expectedFolderCrc && folderCrc.Value != expectedFolderCrc)
                    {
                        if (folder.IsEncrypted)
                        {
                            throw new ArchiveWrongPasswordException();
                        }
                        throw new InvalidDataException("The 7z folder checksum does not match.");
                    }
                }
                finally
                {
                    folderStream?.Dispose();
                }
            }
        }

        // Streamless entries: directories and zero-byte files.
        List<(string Path, DateTime Stamp)>? directoryStamps = null;
        foreach (var file in archive.Files)
        {
            if (!file.IsEmptyStream)
            {
                continue;
            }

            var key = file.Name;
            if (IsRootMarker(key) || !IsSelected(key, selection))
            {
                continue;
            }

            options.Checkpoint?.Invoke();

            if (file.IsDirectory)
            {
                if (!testOnly)
                {
                    var directoryPath = SafePath.Resolve(outputRoot!, key);
                    Directory.CreateDirectory(directoryPath);
                    if (options.PreserveFileTime && file.LastModified is { } directoryStamp)
                    {
                        directoryStamps ??= [];
                        directoryStamps.Add((directoryPath, directoryStamp));
                    }
                }
                continue;
            }

            var destinationPath = testOnly ? null : SafePath.Resolve(outputRoot!, key);
            if (!testOnly && !options.Overwrite && File.Exists(destinationPath))
            {
                result.EntriesDone++;
                result.Skipped++;
                options.Progress?.Invoke(key, result.SelectedBytes, result.EntriesDone, result.BytesWritten, true);
                continue;
            }

            options.EntryStarting?.Invoke(key);
            if (!testOnly)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath!)!);
                var tempPath = Path.Combine(
                    Path.GetDirectoryName(destinationPath!)!,
                    $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.nzpart");
                try
                {
                    using (new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.SequentialScan))
                    {
                    }
                    File.Move(tempPath, destinationPath!, overwrite: true);
                    tempPath = null;
                    ApplyTimestamp(destinationPath!, file, options.PreserveFileTime);
                }
                finally
                {
                    if (tempPath is not null)
                    {
                        TryDeleteFile(tempPath);
                    }
                }
            }

            result.EntriesDone++;
            options.Progress?.Invoke(key, result.SelectedBytes, result.EntriesDone, result.BytesWritten, true);
        }

        if (directoryStamps is not null)
        {
            // Deepest directories first so restoring a parent's timestamp isn't undone by a child.
            foreach (var (directoryPath, stamp) in directoryStamps.OrderByDescending(d => d.Path.Length))
            {
                ApplyDirectoryTimestamp(directoryPath, stamp);
            }
        }

        return result;
    }

    private static SevenZipFileRecord[] BuildStreamFileMap(SevenZipArchive archive)
    {
        var streams = archive.Header.MainStreams?.Streams ?? [];
        var map = new SevenZipFileRecord[streams.Count];
        foreach (var file in archive.Files)
        {
            if (file.StreamIndex >= 0 && file.StreamIndex < map.Length)
            {
                map[file.StreamIndex] = file;
            }
        }

        for (var i = 0; i < map.Length; i++)
        {
            if (map[i] is null)
            {
                throw new InvalidDataException("The 7z archive has a data stream without a matching file entry.");
            }
        }
        return map;
    }

    private static void Drain(SevenZipFolder folder, Stream folderStream, long size, byte[] buffer, Crc32? folderCrc, Action? checkpoint)
    {
        long remaining = size;
        while (remaining > 0)
        {
            checkpoint?.Invoke();
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = ReadFolder(folder, folderStream, buffer, 0, toRead);
            if (read <= 0)
            {
                if (folder.IsEncrypted)
                {
                    throw new ArchiveWrongPasswordException();
                }
                throw new InvalidDataException("The 7z archive data ended unexpectedly.");
            }
            folderCrc?.Append(buffer.AsSpan(0, read));
            remaining -= read;
        }
    }

    private static int ReadFolder(SevenZipFolder folder, Stream stream, byte[] buffer, int offset, int count)
    {
        try
        {
            return stream.Read(buffer, offset, count);
        }
        catch (Exception ex) when (ShouldMapToWrongPassword(folder, ex))
        {
            throw new ArchiveWrongPasswordException("Incorrect password or corrupt encrypted 7z data.", ex);
        }
        catch (SharpCompress.Common.SharpCompressException ex)
        {
            throw new InvalidDataException("The 7z archive data is corrupt.", ex);
        }
    }

    private static bool IsRootMarker(string key)
    {
        var normalized = key.Replace('\\', '/').Trim('/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        return normalized.Length == 0 || normalized == ".";
    }

    private static bool ShouldMapToWrongPassword(SevenZipFolder folder, Exception exception)
    {
        if (!folder.IsEncrypted)
        {
            return false;
        }

        return exception is not OperationCanceledException
            and not ArchivePasswordRequiredException
            and not ArchiveWrongPasswordException
            and not OutOfMemoryException
            and not SevenZipUnsupportedFeatureException
            && (exception is not IOException || exception is EndOfStreamException);
    }

    private static void ApplyTimestamp(string path, SevenZipFileRecord file, bool preserve)
    {
        if (!preserve || file.LastModified is not { } stamp)
        {
            return;
        }
        try
        {
            File.SetLastWriteTimeUtc(path, stamp.Kind == DateTimeKind.Utc ? stamp : stamp.ToUniversalTime());
        }
        catch
        {
            // Timestamp restoration is best-effort on filesystems that reject it.
        }
    }

    private static void ApplyDirectoryTimestamp(string path, DateTime stamp)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return;
            }
            var utc = stamp.Kind == DateTimeKind.Utc ? stamp : stamp.ToUniversalTime();
            Directory.SetLastWriteTimeUtc(path, utc);
        }
        catch
        {
            // Timestamp restoration is best-effort on filesystems that reject it.
        }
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
            // Best-effort temp cleanup.
        }
    }
}
