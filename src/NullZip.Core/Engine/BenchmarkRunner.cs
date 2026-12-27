using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using NullZip.Core.Models;
using NullZip.Core.Power;
using NullZip.Core.Worker;

namespace NullZip.Core.Engine;

/// <summary>One format/level pair to measure.</summary>
public sealed record BenchmarkRequest(string FormatId, int Level);

/// <summary>Progress event emitted while a benchmark run advances.</summary>
public sealed record BenchmarkProgress(
    int CaseIndex,
    int CaseCount,
    string FormatId,
    string FormatName,
    int Level,
    string Phase,
    double OverallPercent,
    BenchmarkResult? Result = null);

/// <summary>Measured result for one format/level pair.</summary>
public sealed record BenchmarkResult(
    string FormatId,
    string FormatName,
    int Level,
    long InputBytes,
    long OutputBytes,
    double Ratio,
    double EncodeMilliseconds,
    double DecodeMilliseconds,
    double EncodeMegabytesPerSecond,
    double DecodeMegabytesPerSecond,
    bool Verified)
{
    public double SpaceSavedPercent => InputBytes > 0 ? (1 - (double)OutputBytes / InputBytes) * 100 : 0;
}

/// <summary>
/// Clean-room benchmark harness. Generates a deterministic mixed synthetic payload, runs it through
/// NullZip's real archive writers and readers using temporary files, verifies the extracted bytes,
/// and always cleans its scratch directory. No user data and no network access are involved.
/// </summary>
public static class BenchmarkRunner
{
    public const int DefaultDataSizeBytes = 4 * 1024 * 1024;
    public const int MinimumDataSizeBytes = 64 * 1024;
    public const int MaximumDataSizeBytes = 128 * 1024 * 1024;

    private static readonly string[] DefaultFormatIds = ["7z", "zip", "tar.zst", "zst"];

    public static IReadOnlyList<string> DefaultFormats => DefaultFormatIds;

    public static IReadOnlyList<string> AvailableFormatIds =>
        ArchiveFormatCatalog.Creatable.Select(f => f.Id).ToArray();

    public static Task<IReadOnlyList<BenchmarkResult>> RunAsync(
        IReadOnlyList<BenchmarkRequest> requests,
        int dataSizeBytes = DefaultDataSizeBytes,
        IProgress<BenchmarkProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => Run(requests, dataSizeBytes, progress, cancellationToken), cancellationToken);
    }

    private static IReadOnlyList<BenchmarkResult> Run(
        IReadOnlyList<BenchmarkRequest> requests,
        int dataSizeBytes,
        IProgress<BenchmarkProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (requests.Count == 0)
        {
            throw new ArgumentException("Choose at least one format to benchmark.");
        }

        var size = Math.Clamp(dataSizeBytes, MinimumDataSizeBytes, MaximumDataSizeBytes);
        var resolved = new List<(BenchmarkRequest Request, ArchiveFormatOption Format)>(requests.Count);
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var format = ArchiveFormatCatalog.Find(request.FormatId)
                         ?? throw new ArgumentException($"Unsupported archive format: {request.FormatId}");
            if (!format.CanCreate)
            {
                throw new ArgumentException($"{format.Name} creation is not available.");
            }

            var level = Math.Clamp(request.Level, 1, 9);
            resolved.Add((new BenchmarkRequest(format.Id, level), format));
        }

        var root = Path.Combine(Path.GetTempPath(), "NullZipBench", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var engine = new ArchiveEngine();
        var results = new List<BenchmarkResult>(resolved.Count);

        try
        {
            var payload = CreateSyntheticData(size);
            var sourcePath = Path.Combine(root, "benchmark-data.bin");
            File.WriteAllBytes(sourcePath, payload);
            var sourceHash = SHA256.HashData(payload);
            var caseCount = resolved.Count;

            for (var index = 0; index < caseCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var request = resolved[index].Request;
                var format = resolved[index].Format;
                void Report(string phase, double fraction, BenchmarkResult? result = null)
                {
                    var overall = (index + Math.Clamp(fraction, 0, 1)) / caseCount * 100.0;
                    progress?.Report(new BenchmarkProgress(index, caseCount, format.Id, format.Name, request.Level, phase, overall, result));
                }

                Report("Encoding", 0.05);

                var archivePath = Path.Combine(root, $"case-{index:D2}{format.Extension}");
                var extractDirectory = Path.Combine(root, $"extract-{index:D2}");
                using var pause = new PauseController();

                void ReportEngineProgress(string phase, double start, double span, WorkerEvent update)
                {
                    var fraction = Math.Clamp(update.Percent / 100.0, 0, 1);
                    Report(phase, start + span * fraction);
                }

                var encodeWatch = Stopwatch.StartNew();
                var createResult = engine.Execute(
                    new WorkerRequest
                    {
                        Operation = WorkerOperation.Create,
                        Sources = [sourcePath],
                        OutputPath = archivePath,
                        FormatId = format.Id,
                        CompressionLevel = request.Level,
                        PowerMode = nameof(PowerMode.Balanced),
                        BufferSizeKb = 256
                    },
                    update => ReportEngineProgress("Encoding", 0.05, 0.45, update),
                    pause,
                    cancellationToken);
                encodeWatch.Stop();
                cancellationToken.ThrowIfCancellationRequested();
                if (createResult.Success != true || !File.Exists(archivePath))
                {
                    throw new InvalidDataException(createResult.Message ?? $"Benchmark encode failed for {format.Name}.");
                }

                var outputBytes = new FileInfo(archivePath).Length;
                Report("Decoding", 0.55);

                var decodeWatch = Stopwatch.StartNew();
                var extractResult = engine.Execute(
                    new WorkerRequest
                    {
                        Operation = WorkerOperation.Extract,
                        InputPath = archivePath,
                        OutputPath = extractDirectory,
                        Overwrite = true,
                        PreserveFileTime = false,
                        PowerMode = nameof(PowerMode.Balanced),
                        BufferSizeKb = 256
                    },
                    update => ReportEngineProgress("Decoding", 0.55, 0.40, update),
                    pause,
                    cancellationToken);
                decodeWatch.Stop();
                cancellationToken.ThrowIfCancellationRequested();
                if (extractResult.Success != true)
                {
                    throw new InvalidDataException(extractResult.Message ?? $"Benchmark decode failed for {format.Name}.");
                }

                var extracted = Directory.Exists(extractDirectory)
                    ? Directory.GetFiles(extractDirectory, "*", SearchOption.AllDirectories)
                    : [];
                var verified = false;
                if (extracted.Length == 1)
                {
                    var info = new FileInfo(extracted[0]);
                    if (info.Length == size)
                    {
                        using var stream = File.OpenRead(extracted[0]);
                        var extractedHash = SHA256.HashData(stream);
                        verified = CryptographicOperations.FixedTimeEquals(sourceHash, extractedHash);
                    }
                }

                if (!verified)
                {
                    throw new InvalidDataException($"Benchmark verification failed for {format.Name}.");
                }

                var encodeSeconds = Math.Max(encodeWatch.Elapsed.TotalSeconds, 0.0001);
                var decodeSeconds = Math.Max(decodeWatch.Elapsed.TotalSeconds, 0.0001);
                var inputMiB = size / (1024.0 * 1024.0);
                var result = new BenchmarkResult(
                    format.Id,
                    format.Name,
                    request.Level,
                    size,
                    outputBytes,
                    outputBytes / (double)size,
                    encodeWatch.Elapsed.TotalMilliseconds,
                    decodeWatch.Elapsed.TotalMilliseconds,
                    inputMiB / encodeSeconds,
                    inputMiB / decodeSeconds,
                    verified);
                results.Add(result);
                Report("Done", 1.0, result);
            }

            return results;
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    /// <summary>
    /// Builds a deterministic payload with three regions: structured text-like records,
    /// low-entropy repeating patterns, and incompressible pseudo-random bytes.
    /// </summary>
    public static byte[] CreateSyntheticData(int size)
    {
        size = Math.Clamp(size, MinimumDataSizeBytes, MaximumDataSizeBytes);
        var data = new byte[size];
        var structuredEnd = (int)(size * 0.60);
        var patternEnd = (int)(size * 0.80);

        var words = new[]
        {
            "archive", "stream", "verify", "folder", "index", "header", "record", "window",
            "solid", "buffer", "checksum", "packet", "volume", "update", "signal", "result"
        };
        var position = 0;
        var line = 0;
        while (position < structuredEnd)
        {
            var lineText = $"NullZip synthetic record {line:D7} | {words[line % words.Length]} {words[(line * 7) % words.Length]} {words[(line * 11) % words.Length]} | value={(line * 37) % 9973:D4}\n";
            var bytes = Encoding.ASCII.GetBytes(lineText);
            var copy = Math.Min(bytes.Length, structuredEnd - position);
            Buffer.BlockCopy(bytes, 0, data, position, copy);
            position += copy;
            line++;
        }

        for (var i = position; i < patternEnd; i++)
        {
            var offset = i - position;
            data[i] = (byte)((offset & 31) < 16 ? (offset * 3) & 0x7F : 0x20 + (offset % 61));
        }

        uint state = 0x9E3779B9;
        for (var i = patternEnd; i < size; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            data[i] = (byte)(state >> 24);
        }

        return data;
    }

    private static void TryDeleteDirectory(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
                return;
            }
            catch
            {
                Thread.Sleep(40);
            }
        }
    }
}
