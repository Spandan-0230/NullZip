using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NullZip.Core.Engine.Native;
using NullZip.Core.Power;
using NullZip.Core.Worker;

namespace NullZip.Tests;

public sealed class WorkerProcessTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NullZipWorkerTests", Guid.NewGuid().ToString("N"));

    public WorkerProcessTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task Worker_runs_create_test_and_extract_round_trip()
    {
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        var text = string.Concat(Enumerable.Repeat("NullZip worker integration line.\n", 512));
        await File.WriteAllTextAsync(Path.Combine(source, "notes.txt"), text);
        var binary = new byte[96 * 1024];
        Random.Shared.NextBytes(binary);
        await File.WriteAllBytesAsync(Path.Combine(source, "blob.bin"), binary);

        var archive = Path.Combine(_root, "bundle.zip");
        var create = new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archive,
            FormatId = "zip",
            CompressionLevel = 5,
            PowerMode = "Balanced"
        };

        var created = await RunWorkerAsync(create);
        Assert.Equal(0, created.ExitCode);
        Assert.True(File.Exists(archive));
        var createResult = Assert.Single(created.Events, e => e.Type == "result");
        Assert.True(createResult.Success);
        Assert.False(createResult.Cancelled);
        var progress = created.Events.Where(e => e.Type == "progress").ToList();
        Assert.NotEmpty(progress);
        Assert.InRange(progress.Max(e => e.Percent), 99.5, 100.0);
        Assert.Equal("result", created.Events[^1].Type);
        Assert.Equal(PowerPlanner.Create(PowerMode.Balanced).Summary, createResult.PowerSummary);
        Assert.DoesNotContain(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories), f => f.Contains("bundle.zip"));

        var test = new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archive,
            PowerMode = "Eco"
        };
        var tested = await RunWorkerAsync(test);
        Assert.Equal(0, tested.ExitCode);
        var testResult = Assert.Single(tested.Events, e => e.Type == "result");
        Assert.True(testResult.Success);
        Assert.True(testResult.Entries >= 1);
        Assert.Equal(PowerPlanner.Create(PowerMode.Eco).Summary, testResult.PowerSummary);

        var destination = Path.Combine(_root, "extracted");
        var extract = new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archive,
            OutputPath = destination,
            Overwrite = true,
            PreserveFileTime = true,
            PowerMode = "High"
        };
        var extracted = await RunWorkerAsync(extract);
        Assert.Equal(0, extracted.ExitCode);
        var extractResult = Assert.Single(extracted.Events, e => e.Type == "result");
        Assert.True(extractResult.Success);
        var extractedBlob = Path.Combine(destination, "source", "blob.bin");
        Assert.True(File.Exists(extractedBlob));
        Assert.Equal(binary, await File.ReadAllBytesAsync(extractedBlob));
        Assert.Equal(text, await File.ReadAllTextAsync(Path.Combine(destination, "source", "notes.txt")));
    }

    [Fact]
    public async Task Worker_reports_corrupt_archive_as_failed_event()
    {
        var corrupt = Path.Combine(_root, "corrupt.zip");
        await File.WriteAllBytesAsync(corrupt, Encoding.UTF8.GetBytes("this is definitely not a zip archive"));
        var request = new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = corrupt,
            OutputPath = Path.Combine(_root, "out"),
            PowerMode = "Balanced"
        };

        var run = await RunWorkerAsync(request);
        Assert.NotEqual(0, run.ExitCode);
        var failure = run.Events.LastOrDefault(e => e.Type is "error" or "result");
        Assert.NotNull(failure);
        Assert.False(failure!.Success ?? false);
        Assert.False(string.IsNullOrWhiteSpace(failure.Message) && string.IsNullOrWhiteSpace(run.Stderr));
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Worker_cancels_running_job_and_removes_partial_archive()
    {
        var bigFile = Path.Combine(_root, "random.bin");
        var buffer = new byte[48 * 1024 * 1024];
        Random.Shared.NextBytes(buffer);
        await File.WriteAllBytesAsync(bigFile, buffer);

        var archive = Path.Combine(_root, "cancelled.zip");
        var request = new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [bigFile],
            OutputPath = archive,
            FormatId = "zip",
            CompressionLevel = 9,
            PowerMode = "Unlimited"
        };

        var worker = LocateWorker();
        var requestFile = await WriteRequestAsync(request);
        var startInfo = new ProcessStartInfo(worker)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(worker)!
        };
        startInfo.ArgumentList.Add(requestFile);

        using var process = Process.Start(startInfo)!;
        var stderrTask = process.StandardError.ReadToEndAsync();
        var events = new List<WorkerEvent>();
        var cancelSent = false;

        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var workerEvent = JsonSerializer.Deserialize<WorkerEvent>(line, WorkerJson.Options);
            if (workerEvent is null)
            {
                continue;
            }

            events.Add(workerEvent);
            if (!cancelSent && workerEvent.Type == "progress")
            {
                cancelSent = true;
                await process.StandardInput.WriteLineAsync(WorkerCommands.Cancel);
                await process.StandardInput.FlushAsync();
            }
        }

        var exitTask = process.WaitForExitAsync();
        if (await Task.WhenAny(exitTask, Task.Delay(60_000)) != exitTask)
        {
            process.Kill(entireProcessTree: true);
            await exitTask;
        }
        await stderrTask;

        Assert.True(cancelSent, "Expected at least one progress event before cancellation.");
        Assert.True(process.HasExited);
        var final = events.LastOrDefault(e => e.Type is "result" or "error");
        Assert.NotNull(final);
        Assert.True(final!.Cancelled, $"Expected a cancelled result, got: {final.Type} / {final.Message}");
        Assert.False(File.Exists(archive), "Cancelled compression must not publish an archive.");
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Worker_honors_native_lzma_disable_environment()
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var largeDictionary = Path.Combine(fixtures, "lzma1_80m_dict.7z");
        var request = new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = largeDictionary,
            PowerMode = "Unlimited"
        };

        var native = await RunWorkerAsync(request);
        Assert.Equal(0, native.ExitCode);
        var nativeResult = Assert.Single(native.Events, e => e.Type == "result");
        Assert.True(nativeResult.Success);

        var disabledEnvironment = new Dictionary<string, string>
        {
            [NativeLzma.DisableEnvironmentVariable] = "1"
        };
        var disabled = await RunWorkerAsync(request, environment: disabledEnvironment);
        Assert.NotEqual(0, disabled.ExitCode);
        var disabledFailure = disabled.Events.LastOrDefault(e => e.Type is "result" or "error");
        Assert.NotNull(disabledFailure);
        Assert.False(disabledFailure!.Success ?? false);
        Assert.False(string.IsNullOrWhiteSpace(disabledFailure.Message) && string.IsNullOrWhiteSpace(disabled.Stderr));

        var filtered = await RunWorkerAsync(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = Path.Combine(fixtures, "bcj_lzma2.7z"),
            PowerMode = "Unlimited"
        }, environment: disabledEnvironment);
        Assert.Equal(0, filtered.ExitCode);
        var filteredResult = Assert.Single(filtered.Events, e => e.Type == "result");
        Assert.True(filteredResult.Success);
    }

    private async Task<string> WriteRequestAsync(WorkerRequest request)
    {
        var directory = Path.Combine(_root, "requests");
        Directory.CreateDirectory(directory);
        var requestFile = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(requestFile, JsonSerializer.Serialize(request, WorkerJson.Options));
        return requestFile;
    }

    private async Task<(int ExitCode, List<WorkerEvent> Events, string Stderr)> RunWorkerAsync(
        WorkerRequest request,
        int timeoutMs = 90_000,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var worker = LocateWorker();
        var requestFile = await WriteRequestAsync(request);
        var startInfo = new ProcessStartInfo(worker)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(worker)!
        };
        startInfo.ArgumentList.Add(requestFile);
        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        using var process = Process.Start(startInfo)!;
        var events = new List<WorkerEvent>();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var readTask = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var workerEvent = JsonSerializer.Deserialize<WorkerEvent>(line, WorkerJson.Options);
                    if (workerEvent is not null)
                    {
                        events.Add(workerEvent);
                    }
                }
                catch (JsonException)
                {
                    // Ignore non-protocol output lines.
                }
            }
        });

        var exitTask = process.WaitForExitAsync();
        var completed = await Task.WhenAny(exitTask, Task.Delay(timeoutMs));
        if (completed != exitTask)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("The worker process did not exit within the timeout.");
        }

        await readTask;
        var stderr = await stderrTask;
        return (process.ExitCode, events, stderr);
    }

    private static string LocateWorker()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && directory is not null; i++, directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "NullZip.slnx")) &&
                !File.Exists(Path.Combine(directory.FullName, "NullZip.sln")))
            {
                continue;
            }

            var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                ? "Release"
                : "Debug";

            string[] candidates =
            [
                Path.Combine(directory.FullName, "src", "NullZip.Worker", "bin", configuration, "net10.0", "NullZip.Worker.exe"),
                Path.Combine(directory.FullName, "src", "NullZip.Worker", "bin", configuration, "net10.0", "win-x64", "NullZip.Worker.exe"),
                Path.Combine(AppContext.BaseDirectory, "NullZip.Worker.exe")
            ];

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            Assert.Fail("NullZip.Worker.exe was not found. Build the solution before running the tests.");
        }

        Assert.Fail("Could not locate the repository root (NullZip.slnx).");
        return string.Empty;
    }
}
