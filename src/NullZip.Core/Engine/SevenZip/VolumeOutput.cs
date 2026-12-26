using System.Globalization;
using System.Text.RegularExpressions;

namespace NullZip.Core.Engine.SevenZip;

/// <summary>Splits a staged archive into final .001/.002/... volumes, replacing stale trailing volumes.</summary>
internal static class SevenZipVolumeOutput
{
    private static readonly Regex Trailing001 = new(@"\.001$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string GetBasePath(string outputPath) => Trailing001.Replace(outputPath, string.Empty);

    public static (string FirstVolumePath, long TotalBytes, int VolumeCount) SplitAndPublish(
        string stagedPath,
        string outputPath,
        long volumeSizeBytes,
        Action? checkpoint)
    {
        if (volumeSizeBytes < 16 * 1024)
        {
            throw new ArgumentException("Volume size must be at least 16 KB.");
        }

        var basePath = GetBasePath(outputPath);
        var directory = Path.GetDirectoryName(basePath) ?? Environment.CurrentDirectory;
        var baseName = Path.GetFileName(basePath);
        if (string.IsNullOrEmpty(baseName))
        {
            throw new ArgumentException("The volume output path is invalid.");
        }
        Directory.CreateDirectory(directory);

        var token = Guid.NewGuid().ToString("N");
        var tempFiles = new List<string>();
        var finalFiles = new List<string>();
        long total = 0;
        try
        {
            using (var input = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan))
            {
                var buffer = new byte[1024 * 1024];
                var volumeIndex = 1;
                while (input.Position < input.Length)
                {
                    var tempPath = Path.Combine(directory, $".{baseName}.{token}.{volumeIndex:000}.nzpart");
                    long remaining = volumeSizeBytes;
                    using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan))
                    {
                        while (remaining > 0)
                        {
                            checkpoint?.Invoke();
                            var available = Math.Min(remaining, input.Length - input.Position);
                            if (available <= 0)
                            {
                                break;
                            }
                            var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, available));
                            if (read <= 0)
                            {
                                break;
                            }
                            output.Write(buffer, 0, read);
                            remaining -= read;
                            total += read;
                        }
                    }

                    tempFiles.Add(tempPath);
                    volumeIndex++;
                    if (volumeIndex > 100_000)
                    {
                        throw new InvalidOperationException("The archive would need too many volumes.");
                    }
                }
            }

            if (tempFiles.Count == 0)
            {
                var tempPath = Path.Combine(directory, $".{baseName}.{token}.001.nzpart");
                using (new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                }
                tempFiles.Add(tempPath);
            }

            checkpoint?.Invoke();
            var volumeCount = tempFiles.Count;

            // Remove stale higher-numbered volumes from a previous split output.
            var pattern = new Regex(
                "^" + Regex.Escape(baseName) + @"\.(?<index>\d{3,})$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (var existing in Directory.EnumerateFiles(directory, baseName + ".*"))
            {
                var match = pattern.Match(Path.GetFileName(existing));
                if (match.Success &&
                    int.TryParse(match.Groups["index"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                    index > volumeCount)
                {
                    try
                    {
                        File.Delete(existing);
                    }
                    catch
                    {
                        // Stale-volume cleanup is best-effort.
                    }
                }
            }

            for (var i = 0; i < tempFiles.Count; i++)
            {
                var finalPath = Path.Combine(directory, baseName + "." + (i + 1).ToString("000", CultureInfo.InvariantCulture));
                File.Move(tempFiles[i], finalPath, overwrite: true);
                tempFiles[i] = string.Empty;
                finalFiles.Add(finalPath);
            }

            return (finalFiles[0], total, volumeCount);
        }
        catch
        {
            foreach (var file in tempFiles)
            {
                if (!string.IsNullOrEmpty(file))
                {
                    TryDelete(file);
                }
            }
            throw;
        }
    }

    private static void TryDelete(string path)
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
            // Cleanup is best-effort.
        }
    }
}
