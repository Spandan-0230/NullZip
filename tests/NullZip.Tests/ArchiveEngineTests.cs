using System.IO.Compression;
using NullZip.Core.Engine;
using NullZip.Core.Models;
using NullZip.Core.Power;
using NullZip.Core.Worker;

namespace NullZip.Tests;

public sealed class ArchiveEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NullZipTests", Guid.NewGuid().ToString("N"));
    private readonly ArchiveEngine _engine = new();

    public ArchiveEngineTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Test cleanup is best-effort.
        }
    }

    [Theory]
    [InlineData("7z")]
    [InlineData("zip")]
    [InlineData("tar")]
    [InlineData("tar.gz")]
    [InlineData("tar.bz2")]
    public void Create_Inspect_Extract_RoundTrip(string formatId)
    {
        var source = CreateSampleTree();
        var format = ArchiveFormatCatalog.Find(formatId)!;
        var archivePath = Path.Combine(_root, "sample" + format.Extension);

        var create = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = formatId,
            CompressionLevel = 5,
            PowerMode = "Balanced"
        });

        Assert.True(create.Success);
        Assert.True(File.Exists(archivePath));
        Assert.True(new FileInfo(archivePath).Length > 0);
        Assert.Equal(3, create.Entries);

        var inspection = _engine.Inspect(archivePath);
        Assert.Equal(formatId, inspection.FormatId);
        Assert.Contains(inspection.Entries, e => e.Key.EndsWith("hello.txt", StringComparison.Ordinal));
        Assert.Contains(inspection.Entries, e => e.Key.EndsWith("nested/binary.bin", StringComparison.Ordinal));
        Assert.True(inspection.TotalUncompressedSize > 100_000);

        var output = Path.Combine(_root, "out-" + formatId.Replace('.', '_'));
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output,
            Overwrite = true,
            PowerMode = "Unlimited"
        });

        Assert.True(extract.Success);
        Assert.Equal(3, extract.Entries);
        var extractedRoot = Path.Combine(output, "sample");
        Assert.Equal("hello NullZip", File.ReadAllText(Path.Combine(extractedRoot, "hello.txt")));
        Assert.Equal("second file", File.ReadAllText(Path.Combine(extractedRoot, "nested", "deep", "note.txt")));
        Assert.Equal(BuildBinary(150_000), File.ReadAllBytes(Path.Combine(extractedRoot, "nested", "binary.bin")));
        Assert.True(Directory.Exists(Path.Combine(extractedRoot, "empty-folder")));
    }

    [Fact]
    public void Create_And_Extract_GZip_SingleFile()
    {
        var source = CreateSampleTree();
        var archivePath = Path.Combine(_root, "hello.txt.gz");
        var create = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [Path.Combine(source, "hello.txt")],
            OutputPath = archivePath,
            FormatId = "gz",
            CompressionLevel = 5
        });
        Assert.True(create.Success);
        Assert.True(File.Exists(archivePath));

        var inspection = _engine.Inspect(archivePath);
        Assert.Equal("gz", inspection.FormatId);
        Assert.Single(inspection.Entries);

        var output = Path.Combine(_root, "gz-out");
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output,
            Overwrite = true
        });
        Assert.True(extract.Success);
        Assert.Equal("hello NullZip", File.ReadAllText(Path.Combine(output, "hello.txt")));
    }

    [Fact]
    public void Test_Operation_Reads_All_Entries()
    {
        var source = CreateSampleTree();
        var archivePath = Path.Combine(_root, "test.zip");
        Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "zip"
        });

        var result = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archivePath
        });
        Assert.True(result.Success);
        Assert.Equal(3, result.Entries);
    }

    [Fact]
    public void Extract_SelectedEntries_Only()
    {
        var source = CreateSampleTree();
        var archivePath = Path.Combine(_root, "selected.zip");
        Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "zip"
        });

        var output = Path.Combine(_root, "selected-out");
        var result = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output,
            SelectedEntries = ["sample/hello.txt"]
        });
        Assert.True(result.Success);
        Assert.Equal(1, result.Entries);
        Assert.True(File.Exists(Path.Combine(output, "sample", "hello.txt")));
        Assert.False(File.Exists(Path.Combine(output, "sample", "nested", "deep", "note.txt")));
    }

    [Fact]
    public void Extract_WithoutOverwrite_Skips_Existing_Files()
    {
        var source = CreateSampleTree();
        var archivePath = Path.Combine(_root, "overwrite.zip");
        Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "zip"
        });

        var output = Path.Combine(_root, "overwrite-out");
        Directory.CreateDirectory(Path.Combine(output, "sample"));
        File.WriteAllText(Path.Combine(output, "sample", "hello.txt"), "keep me");

        var result = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output,
            Overwrite = false
        });
        Assert.True(result.Success);
        Assert.Equal(1, result.Skipped);
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(output, "sample", "hello.txt")));
    }

    [Fact]
    public void Extract_Blocks_PathTraversal()
    {
        var archivePath = Path.Combine(_root, "evil.zip");
        using (var fs = File.Create(archivePath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("../escaped.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("should never escape");
        }

        var output = Path.Combine(_root, "safe-out");
        var ex = Assert.Throws<InvalidDataException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output
        }));
        Assert.Contains("Unsafe archive path", ex.Message);
        Assert.False(File.Exists(Path.Combine(_root, "escaped.txt")));
    }

    [Fact]
    public void Create_Rejects_Output_Inside_SourceFolder()
    {
        var source = CreateSampleTree();
        var archivePath = Path.Combine(source, "inside.zip");
        var ex = Assert.Throws<InvalidOperationException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "zip"
        }));
        Assert.Contains("inside a folder", ex.Message);
    }

    [Fact]
    public void Create_Does_Not_Leave_TemporaryFile_On_Failure()
    {
        var archivePath = Path.Combine(_root, "fail.gz");
        var source = CreateSampleTree();
        Assert.Throws<InvalidOperationException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "gz"
        }));
        Assert.False(File.Exists(archivePath));
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));
    }

    [Fact]
    public void Cancellation_Leaves_No_Partial_Output()
    {
        var source = CreateSampleTree(binarySize: 8_000_000);
        var archivePath = Path.Combine(_root, "cancel.zip");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => _engine.Execute(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "zip"
        }, null, new PauseController(), cts.Token));

        Assert.False(File.Exists(archivePath));
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));
    }

    [Fact]
    public void SafePath_Rejects_Traversal_And_Sanitizes_WindowsNames()
    {
        var root = Path.Combine(_root, "root");
        Assert.Throws<InvalidDataException>(() => SafePath.Resolve(root, "../outside.txt"));
        Assert.Throws<InvalidDataException>(() => SafePath.Resolve(root, "a/../../outside.txt"));
        var resolved = SafePath.Resolve(root, "folder/CON/a:b?.txt");
        Assert.StartsWith(Path.GetFullPath(root), resolved, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("_CON", resolved);
        Assert.DoesNotContain(":", resolved[(root.Length + 1)..]);
    }

    [Fact]
    public void PowerPlanner_Produces_Safe_Plans()
    {
        var plans = PowerPlanner.All();
        Assert.Equal(4, plans.Count);
        var cores = PowerPlanner.GetLogicalCores();
        foreach (var plan in plans)
        {
            Assert.InRange(plan.Threads, 1, cores);
            Assert.True(plan.MemoryBudgetBytes > 0);
            Assert.True(plan.MemoryBudgetBytes <= plan.TotalMemoryBytes);
            Assert.NotEqual(WorkerPriority.AboveNormal, WorkerPriority.BelowNormal);
        }

        var unlimited = plans.Single(p => p.Mode == PowerMode.Unlimited);
        Assert.Equal(cores, unlimited.Threads);
        Assert.Equal(WorkerPriority.AboveNormal, unlimited.Priority);
        Assert.False(unlimited.EfficiencyThrottling);
        Assert.True(unlimited.IsUnlimited);
        Assert.Equal(25, plans.Single(p => p.Mode == PowerMode.Eco).CpuPercent);
        Assert.True(plans.Single(p => p.Mode == PowerMode.Eco).EfficiencyThrottling);
    }

    [Fact]
    public void Progress_Is_Reported_And_Reaches_100()
    {
        var source = CreateSampleTree();
        var archivePath = Path.Combine(_root, "progress.zip");
        var events = new List<WorkerEvent>();
        var result = _engine.Execute(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "zip"
        }, ev => events.Add(ev), new PauseController(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotEmpty(events);
        Assert.Equal(100, events[^1].Percent, 3);
        Assert.Equal(result.InputBytes, events[^1].BytesTotal);
    }

    private WorkerEvent Run(WorkerRequest request)
    {
        using var pause = new PauseController();
        return _engine.Execute(request, null, pause, CancellationToken.None);
    }

    private string CreateSampleTree(int binarySize = 150_000)
    {
        var root = Path.Combine(_root, "src-" + Guid.NewGuid().ToString("N")[..6], "sample");
        Directory.CreateDirectory(Path.Combine(root, "nested", "deep"));
        Directory.CreateDirectory(Path.Combine(root, "empty-folder"));
        File.WriteAllText(Path.Combine(root, "hello.txt"), "hello NullZip");
        File.WriteAllText(Path.Combine(root, "nested", "deep", "note.txt"), "second file");
        File.WriteAllBytes(Path.Combine(root, "nested", "binary.bin"), BuildBinary(binarySize));
        return root;
    }

    private static byte[] BuildBinary(int size)
    {
        var data = new byte[size];
        for (var i = 0; i < size; i++)
        {
            data[i] = (byte)((i * 31 + (i >> 8)) & 0xFF);
        }
        return data;
    }
}
