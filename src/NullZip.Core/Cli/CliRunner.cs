using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using NullZip.Core.Engine;
using NullZip.Core.Hashing;
using NullZip.Core.Models;
using NullZip.Core.Power;
using NullZip.Core.Worker;

namespace NullZip.Core.Cli;

/// <summary>
/// Executes a parsed CLI invocation against the same clean-room engine, checksum service, and
/// benchmark harness used by the desktop app. Streams are injected so tests can drive it directly.
/// Exit codes: 0 success, 1 operational failure, 2 usage error, 130 cancelled.
/// </summary>
public sealed class CliRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly Regex SplitSevenZipSuffix = new(@"\.7z\.\d{3,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SplitSfxSuffix = new(@"\.exe\.\d{3,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] CompoundArchiveSuffixes =
    [
        ".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst", ".tar.lz",
        ".tgz", ".tbz2", ".tbz", ".txz", ".tzst"
    ];

    private readonly ArchiveEngine _engine;

    public CliRunner(ArchiveEngine? engine = null)
    {
        _engine = engine ?? new ArchiveEngine();
    }

    public static string Version
    {
        get
        {
            var version = typeof(CliRunner).Assembly.GetName().Version;
            return version is null ? "1.0.0" : version.ToString(3);
        }
    }

    public async Task<int> RunAsync(
        CliInvocation invocation,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default,
        bool interactive = false)
    {
        try
        {
            if (invocation.Help)
            {
                output.WriteLine(invocation.HelpTopic is null
                    ? CliHelp.General(Version)
                    : CliHelp.ForTopic(invocation.HelpTopic));
                return 0;
            }

            switch (invocation.Command)
            {
                case CliCommandKind.Help:
                    output.WriteLine(invocation.HelpTopic is null
                        ? CliHelp.General(Version)
                        : CliHelp.ForTopic(invocation.HelpTopic));
                    return 0;
                case CliCommandKind.Version:
                    WriteVersion(invocation, output);
                    return 0;
                case CliCommandKind.Create:
                    await RunCreateAsync(invocation, output, error, cancellationToken, interactive).ConfigureAwait(false);
                    return 0;
                case CliCommandKind.Extract:
                    await RunExtractAsync(invocation, output, error, cancellationToken, interactive).ConfigureAwait(false);
                    return 0;
                case CliCommandKind.Test:
                    await RunTestAsync(invocation, output, error, cancellationToken, interactive).ConfigureAwait(false);
                    return 0;
                case CliCommandKind.List:
                    await RunListAsync(invocation, output, cancellationToken).ConfigureAwait(false);
                    return 0;
                case CliCommandKind.Hash:
                    await RunHashAsync(invocation, output, cancellationToken).ConfigureAwait(false);
                    return 0;
                case CliCommandKind.Bench:
                    await RunBenchAsync(invocation, output, error, cancellationToken, interactive).ConfigureAwait(false);
                    return 0;
                default:
                    throw new CliUsageException("Unknown command.");
            }
        }
        catch (CliUsageException ex)
        {
            WriteFailure(invocation, output, error, ex.Message);
            return 2;
        }
        catch (OperationCanceledException)
        {
            WriteCancellation(invocation, output, error);
            return 130;
        }
        catch (Exception ex)
        {
            WriteFailure(invocation, output, error, ArchiveErrorFormatter.Describe(ex));
            return 1;
        }
    }

    private static void WriteVersion(CliInvocation invocation, TextWriter output)
    {
        if (invocation.Json)
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                name = "NullZip CLI",
                version = Version,
                runtime = RuntimeInformation.FrameworkDescription,
                os = RuntimeInformation.OSDescription
            }, JsonOptions));
            return;
        }

        output.WriteLine($"NullZip CLI {Version} ({RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription})");
    }

    private async Task RunCreateAsync(
        CliInvocation invocation,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken,
        bool interactive)
    {
        var inputs = invocation.Positionals.Select(Path.GetFullPath).ToList();
        var (formatId, format, outputPath) = ResolveCreateTarget(invocation, inputs);
        var request = new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = inputs,
            OutputPath = outputPath,
            FormatId = formatId,
            CompressionLevel = invocation.Level,
            Password = invocation.Password,
            EncryptHeaders = invocation.EncryptHeaders,
            Solid = invocation.Solid,
            VolumeSizeBytes = invocation.VolumeSizeBytes,
            CreateSfx = invocation.CreateSfx,
            PowerMode = invocation.PowerMode.ToString(),
            Overwrite = true,
            PreserveFileTime = true,
            BufferSizeKb = 256
        };

        PowerRuntime.Apply(PowerPlanner.Create(invocation.PowerMode));
        using var pause = new PauseController();
        var printer = new WorkerProgressPrinter(error, interactive, !invocation.Quiet && !invocation.Json);
        WorkerEvent result;
        try
        {
            result = await _engine.ExecuteAsync(request, printer.Report, pause, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            printer.Finish();
        }

        if (result.Success != true)
        {
            throw new InvalidDataException(result.Message ?? "The archive could not be created.");
        }

        if (invocation.Json)
        {
            output.WriteLine(JsonSerializer.Serialize(result, JsonOptions));
        }
        else if (!invocation.Quiet)
        {
            output.WriteLine(
                $"Created {result.OutputPath} ({format.Name}, {PowerPlan.FormatBytes(result.InputBytes)} -> {PowerPlan.FormatBytes(result.OutputBytes)}, {result.ElapsedMs} ms)");
        }
    }

    private static (string FormatId, ArchiveFormatOption Format, string OutputPath) ResolveCreateTarget(
        CliInvocation invocation,
        IReadOnlyList<string> inputs)
    {
        string formatId;
        if (invocation.Format is not null)
        {
            formatId = invocation.Format;
        }
        else if (!string.IsNullOrWhiteSpace(invocation.Output))
        {
            var candidate = invocation.Output;
            if (candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (!invocation.CreateSfx)
                {
                    throw new CliUsageException("Output ends in .exe. Add --sfx to build a self-extracting archive, or choose another extension.");
                }
                formatId = "7z";
            }
            else
            {
                var inferred = ArchiveFormatCatalog.IdFromFileName(candidate);
                if (inferred == "archive")
                {
                    formatId = "7z";
                }
                else
                {
                    var inferredFormat = ArchiveFormatCatalog.Find(inferred);
                    if (inferredFormat is null || !inferredFormat.CanCreate)
                    {
                        throw new CliUsageException($"{inferredFormat?.Name ?? inferred} creation is not available.");
                    }
                    formatId = inferredFormat.Id;
                }
            }
        }
        else
        {
            formatId = "7z";
        }

        var format = ArchiveFormatCatalog.Find(formatId)
                     ?? throw new CliUsageException($"Unknown archive format '{formatId}'.");
        if (!format.CanCreate)
        {
            throw new CliUsageException($"{format.Name} creation is not available.");
        }

        if (invocation.CreateSfx && format.Id != "7z")
        {
            throw new CliUsageException("Self-extracting archives require the 7z format.");
        }
        if (invocation.VolumeSizeBytes > 0 && format.Id != "7z")
        {
            throw new CliUsageException("Split volumes are only supported for 7z archives.");
        }
        if (invocation.EncryptHeaders && format.Id != "7z")
        {
            throw new CliUsageException("Header encryption is only supported for 7z archives.");
        }

        if (format.Id is "gz" or "bz2" or "zst" or "lz")
        {
            if (inputs.Count != 1 || Directory.Exists(inputs[0]))
            {
                var companion = format.Id switch
                {
                    "bz2" => "tar.bz2",
                    "zst" => "tar.zst",
                    "lz" => "tar.lz",
                    _ => "tar.gz"
                };
                throw new CliUsageException($"{format.Name} stores exactly one file. Pick a single file, or use {companion} for folders and multiple files.");
            }
        }

        string outputPath;
        if (!string.IsNullOrWhiteSpace(invocation.Output))
        {
            outputPath = Path.GetFullPath(invocation.Output);
        }
        else
        {
            var first = inputs[0];
            string baseName;
            if (format.Id is "gz" or "bz2" or "zst" or "lz")
            {
                baseName = Path.GetFileName(first);
            }
            else if (Directory.Exists(first))
            {
                var trimmed = first.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                baseName = Path.GetFileName(trimmed);
            }
            else
            {
                baseName = Path.GetFileNameWithoutExtension(first);
            }

            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = "archive";
            }

            var extension = invocation.CreateSfx ? ".exe" : format.Extension;
            outputPath = Path.Combine(Environment.CurrentDirectory, baseName + extension);
        }

        if (invocation.CreateSfx && !outputPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new CliUsageException("Self-extracting archives require an output path ending in .exe.");
        }

        return (format.Id, format, outputPath);
    }

    private async Task RunExtractAsync(
        CliInvocation invocation,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken,
        bool interactive)
    {
        var archivePath = Path.GetFullPath(invocation.Positionals[0]);
        var outputRoot = string.IsNullOrWhiteSpace(invocation.Output)
            ? DefaultExtractDirectory(archivePath)
            : Path.GetFullPath(invocation.Output);
        var request = new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = outputRoot,
            Password = invocation.Password,
            Overwrite = invocation.Overwrite,
            PreserveFileTime = true,
            PowerMode = invocation.PowerMode.ToString(),
            BufferSizeKb = 256
        };

        PowerRuntime.Apply(PowerPlanner.Create(invocation.PowerMode));
        using var pause = new PauseController();
        var printer = new WorkerProgressPrinter(error, interactive, !invocation.Quiet && !invocation.Json);
        WorkerEvent result;
        try
        {
            result = await _engine.ExecuteAsync(request, printer.Report, pause, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            printer.Finish();
        }

        if (result.Success != true)
        {
            throw new InvalidDataException(result.Message ?? "The archive could not be extracted.");
        }

        if (invocation.Json)
        {
            output.WriteLine(JsonSerializer.Serialize(result, JsonOptions));
        }
        else if (!invocation.Quiet)
        {
            var entriesWord = result.Entries == 1 ? "entry" : "entries";
            var line = $"Extracted {result.Entries} {entriesWord} to {result.OutputPath}";
            if (result.Skipped > 0)
            {
                line += $" ({result.Skipped} existing {(result.Skipped == 1 ? "file" : "files")} skipped; use -y to overwrite)";
            }
            output.WriteLine(line);
        }
    }

    private async Task RunTestAsync(
        CliInvocation invocation,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken,
        bool interactive)
    {
        var archivePath = Path.GetFullPath(invocation.Positionals[0]);
        var request = new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archivePath,
            Password = invocation.Password,
            PowerMode = invocation.PowerMode.ToString(),
            BufferSizeKb = 256
        };

        PowerRuntime.Apply(PowerPlanner.Create(invocation.PowerMode));
        using var pause = new PauseController();
        var printer = new WorkerProgressPrinter(error, interactive, !invocation.Quiet && !invocation.Json);
        WorkerEvent result;
        try
        {
            result = await _engine.ExecuteAsync(request, printer.Report, pause, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            printer.Finish();
        }

        if (result.Success != true)
        {
            throw new InvalidDataException(result.Message ?? "The archive failed its integrity test.");
        }

        if (invocation.Json)
        {
            output.WriteLine(JsonSerializer.Serialize(result, JsonOptions));
        }
        else if (!invocation.Quiet)
        {
            output.WriteLine($"OK: {result.Message} ({result.ElapsedMs} ms)");
        }
    }

    private async Task RunListAsync(CliInvocation invocation, TextWriter output, CancellationToken cancellationToken)
    {
        var archivePath = Path.GetFullPath(invocation.Positionals[0]);
        var inspection = await _engine.InspectAsync(archivePath, invocation.Password, cancellationToken).ConfigureAwait(false);
        if (invocation.Json)
        {
            output.WriteLine(JsonSerializer.Serialize(inspection, JsonOptions));
            return;
        }

        output.WriteLine($"Archive: {inspection.ArchivePath}");
        output.WriteLine($"Format:  {inspection.FormatName} ({inspection.FormatId})");
        output.WriteLine($"Size:    {PowerPlan.FormatBytes(inspection.ArchiveSize)} on disk, {PowerPlan.FormatBytes(inspection.TotalUncompressedSize)} uncompressed");
        var flags = new List<string>();
        if (inspection.IsSolid) flags.Add("solid");
        if (inspection.IsEncrypted) flags.Add("encrypted");
        output.WriteLine($"Entries: {inspection.EntryCount}" + (flags.Count > 0 ? $" [{string.Join(", ", flags)}]" : string.Empty));
        if (!string.IsNullOrWhiteSpace(inspection.Warning))
        {
            output.WriteLine($"Warning: {inspection.Warning}");
        }

        if (inspection.Entries.Count == 0)
        {
            return;
        }

        output.WriteLine();
        output.WriteLine($"{"Size",12}  {"Compressed",12}  {"Modified",19}  Name");
        foreach (var entry in inspection.Entries)
        {
            var name = entry.Key;
            if (entry.IsDirectory && !name.EndsWith("/", StringComparison.Ordinal) && !name.EndsWith("\\", StringComparison.Ordinal))
            {
                name += "/";
            }
            var size = entry.IsDirectory ? "<DIR>" : entry.Size.ToString("N0", CultureInfo.InvariantCulture);
            var compressed = entry.IsDirectory ? string.Empty : entry.CompressedSize.ToString("N0", CultureInfo.InvariantCulture);
            var modified = entry.LastModified?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty;
            output.WriteLine($"{size,12}  {compressed,12}  {modified,-19}  {name}");
        }
    }

    private async Task RunHashAsync(CliInvocation invocation, TextWriter output, CancellationToken cancellationToken)
    {
        var algorithms = invocation.Algorithms
            .Select(id => ChecksumCatalog.Find(id)?.Algorithm)
            .Where(a => a is not null)
            .Select(a => a!.Value)
            .ToArray();
        if (algorithms.Length == 0)
        {
            algorithms = ChecksumCatalog.DefaultSelection.ToArray();
        }

        var files = new List<(string Path, long Size, IReadOnlyList<ChecksumDigest> Digests)>();
        foreach (var raw in invocation.Positionals)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.GetFullPath(raw);
            var digests = await ChecksumService.ComputeFileAsync(fullPath, algorithms, null, cancellationToken).ConfigureAwait(false);
            var size = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;
            files.Add((fullPath, size, digests));
        }

        if (invocation.Json)
        {
            var payload = new
            {
                files = files.Select(file => new
                {
                    path = file.Path,
                    name = Path.GetFileName(file.Path),
                    size = file.Size,
                    algorithms = file.Digests.Select(digest => new
                    {
                        id = digest.Definition.Id,
                        name = digest.Name,
                        hex = digest.Hex
                    }).ToArray()
                }).ToArray()
            };
            output.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
            return;
        }

        foreach (var file in files)
        {
            if (file.Digests.Count == 1)
            {
                output.WriteLine($"{file.Digests[0].Hex}  {file.Path}");
            }
            else
            {
                output.WriteLine(file.Path);
                foreach (var digest in file.Digests)
                {
                    output.WriteLine($"  {digest.Name,-8} {digest.Hex}");
                }
            }
        }
    }

    private async Task RunBenchAsync(
        CliInvocation invocation,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken,
        bool interactive)
    {
        var formatIds = invocation.Formats.Count > 0 ? invocation.Formats : BenchmarkRunner.DefaultFormats;
        var requests = formatIds.Select(id => new BenchmarkRequest(id, invocation.Level)).ToArray();
        var size = invocation.BenchmarkSizeBytes;
        var progress = new InlineProgress<BenchmarkProgress>(update =>
        {
            if (invocation.Json || invocation.Quiet)
            {
                return;
            }
            if (!interactive)
            {
                if (update.Phase == "Done")
                {
                    error.WriteLine($"[{update.CaseIndex + 1}/{update.CaseCount}] {update.FormatName} level {update.Level} complete");
                }
                return;
            }

            var label = update.Phase == "Done"
                ? $"[{update.CaseIndex + 1}/{update.CaseCount}] {update.FormatName} level {update.Level} complete"
                : $"[{update.CaseIndex + 1}/{update.CaseCount}] {update.FormatName} level {update.Level} - {update.Phase}";
            error.Write($"\r{label.PadRight(72)}");
            if (update.Phase == "Done")
            {
                error.WriteLine();
            }
        });

        var results = await BenchmarkRunner.RunAsync(requests, size, progress, cancellationToken).ConfigureAwait(false);
        if (invocation.Json)
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                dataSizeBytes = size,
                level = invocation.Level,
                results
            }, JsonOptions));
            return;
        }

        output.WriteLine($"Synthetic benchmark - {PowerPlan.FormatBytes(size)} mixed data - level {invocation.Level}");
        output.WriteLine();
        output.WriteLine($"{"Format",-10} {"Level",5}  {"Ratio",7}  {"Output",10}  {"Encode",12}  {"Decode",12}  Verified");
        foreach (var result in results)
        {
            output.WriteLine(
                $"{result.FormatName,-10} {result.Level,5}  {result.Ratio * 100,6:0.0}%  {PowerPlan.FormatBytes(result.OutputBytes),10}  {result.EncodeMegabytesPerSecond,7:0.0} MB/s  {result.DecodeMegabytesPerSecond,7:0.0} MB/s  {(result.Verified ? "yes" : "no")}");
        }

        if (!invocation.Quiet)
        {
            output.WriteLine();
            output.WriteLine("Ratio is compressed size divided by original size; lower is smaller.");
        }
    }

    public static string DefaultExtractDirectory(string archivePath)
    {
        var fileName = Path.GetFileName(archivePath);
        var stem = fileName;
        if (SplitSevenZipSuffix.IsMatch(stem))
        {
            stem = Regex.Replace(stem, @"\.7z\.\d{3,}$", string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        else if (SplitSfxSuffix.IsMatch(stem))
        {
            stem = Regex.Replace(stem, @"\.exe\.\d{3,}$", string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        else
        {
            var matchedCompound = CompoundArchiveSuffixes.FirstOrDefault(s => stem.EndsWith(s, StringComparison.OrdinalIgnoreCase));
            if (matchedCompound is not null)
            {
                stem = stem[..^matchedCompound.Length];
            }
            else
            {
                stem = Path.GetFileNameWithoutExtension(stem);
            }
        }

        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = "extracted";
        }
        return Path.Combine(Environment.CurrentDirectory, stem);
    }

    private static void WriteFailure(CliInvocation invocation, TextWriter output, TextWriter error, string message)
    {
        if (invocation.Json)
        {
            output.WriteLine(JsonSerializer.Serialize(new { success = false, error = message }, JsonOptions));
        }
        else
        {
            error.WriteLine("Error: " + message);
        }
    }

    private static void WriteCancellation(CliInvocation invocation, TextWriter output, TextWriter error)
    {
        if (invocation.Json)
        {
            output.WriteLine(JsonSerializer.Serialize(new { success = false, cancelled = true, error = "Cancelled." }, JsonOptions));
        }
        else
        {
            error.WriteLine("Cancelled.");
        }
    }

    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;

        public InlineProgress(Action<T> handler) => _handler = handler;

        public void Report(T value) => _handler(value);
    }

    private sealed class WorkerProgressPrinter
    {
        private readonly TextWriter _error;
        private readonly bool _interactive;
        private readonly bool _enabled;
        private readonly object _gate = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private string? _lastLine;
        private long _lastWriteMs = -1000;
        private bool _openLine;

        public WorkerProgressPrinter(TextWriter error, bool interactive, bool enabled)
        {
            _error = error;
            _interactive = interactive;
            _enabled = enabled;
        }

        public void Report(WorkerEvent update)
        {
            if (!_enabled || update.Type != "progress")
            {
                return;
            }

            var percent = double.IsFinite(update.Percent) ? Math.Clamp(update.Percent, 0, 100) : 0;
            var phase = string.IsNullOrWhiteSpace(update.Phase) ? "Working" : update.Phase!;
            var line = $"{phase} {percent,3:0}%  {PowerPlan.FormatBytes(update.BytesDone)} / {PowerPlan.FormatBytes(update.BytesTotal)}";
            var now = _clock.ElapsedMilliseconds;
            lock (_gate)
            {
                if (line == _lastLine)
                {
                    return;
                }

                // Redirected logs stay readable: at most about three progress lines per second,
                // plus the final line even if it lands inside the throttle window.
                var final = percent >= 100 || (update.BytesTotal > 0 && update.BytesDone >= update.BytesTotal);
                if (!_interactive && !final && now - _lastWriteMs < 300)
                {
                    return;
                }
                _lastLine = line;
                _lastWriteMs = now;

                if (_interactive)
                {
                    _error.Write("\r" + line.PadRight(78));
                    _openLine = true;
                }
                else
                {
                    _error.WriteLine(line);
                }
            }
        }

        public void Finish()
        {
            lock (_gate)
            {
                if (_openLine)
                {
                    _error.WriteLine();
                    _openLine = false;
                }
            }
        }
    }
}
