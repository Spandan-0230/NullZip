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
    [InlineData("tar.zst")]
    [InlineData("tar.lz")]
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
    public void GZip_Without_OriginalFileName_FallsBackToArchiveStem()
    {
        // GZipStream writes a bare header with no FNAME field, like Python's gzip.compress.
        var payload = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("gzip stream without a header name\n", 200)));
        var archivePath = Path.Combine(_root, "nameless.txt.gz");
        using (var file = File.Create(archivePath))
        using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
        {
            gzip.Write(payload);
        }

        var inspection = _engine.Inspect(archivePath);
        Assert.Equal("gz", inspection.FormatId);
        var entry = Assert.Single(inspection.Entries);
        Assert.Equal("nameless.txt", entry.Key);
        Assert.Equal(payload.Length, entry.Size);
        Assert.Equal(payload.Length, inspection.TotalUncompressedSize);

        var output = Path.Combine(_root, "nameless-out");
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output,
            Overwrite = true
        });
        Assert.True(extract.Success);
        Assert.Equal(1, extract.Entries);
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(output, "nameless.txt")));

        var test = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archivePath
        });
        Assert.True(test.Success);
    }

    [Theory]
    [InlineData("gz", ".gz")]
    [InlineData("bz2", ".bz2")]
    [InlineData("zst", ".zst")]
    [InlineData("lz", ".lz")]
    public void Create_Inspect_Extract_SingleFile_RoundTrip(string formatId, string extension)
    {
        var source = CreateSampleTree();
        var input = Path.Combine(source, "hello.txt");
        var archivePath = Path.Combine(_root, "hello.txt" + extension);

        var create = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [input],
            OutputPath = archivePath,
            FormatId = formatId,
            CompressionLevel = 5
        });
        Assert.True(create.Success);
        Assert.True(File.Exists(archivePath));
        Assert.Equal(1, create.Entries);

        var inspection = _engine.Inspect(archivePath);
        Assert.Equal(formatId, inspection.FormatId);
        Assert.Equal(ArchiveFormatCatalog.Find(formatId)!.Name, inspection.FormatName);
        var entry = Assert.Single(inspection.Entries);
        Assert.Equal("hello.txt", entry.Key);
        Assert.False(entry.IsDirectory);
        Assert.Equal(new FileInfo(input).Length, entry.Size);
        Assert.Equal(entry.Size, inspection.TotalUncompressedSize);

        var output = Path.Combine(_root, "single-out-" + formatId);
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output,
            Overwrite = true
        });
        Assert.True(extract.Success);
        Assert.Equal(1, extract.Entries);
        Assert.Equal("hello NullZip", File.ReadAllText(Path.Combine(output, "hello.txt")));

        var test = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archivePath
        });
        Assert.True(test.Success);
        Assert.Equal(1, test.Entries);
    }

    [Theory]
    [InlineData("gz")]
    [InlineData("bz2")]
    [InlineData("zst")]
    [InlineData("lz")]
    public void SingleFile_Formats_Reject_Folders_And_MultipleFiles(string formatId)
    {
        var source = CreateSampleTree();
        var archivePath = Path.Combine(_root, "reject" + ArchiveFormatCatalog.Find(formatId)!.Extension);
        var folderEx = Assert.Throws<InvalidOperationException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = formatId
        }));
        Assert.Contains("exactly one file", folderEx.Message);

        var multiEx = Assert.Throws<InvalidOperationException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [Path.Combine(source, "hello.txt"), Path.Combine(source, "nested", "deep", "note.txt")],
            OutputPath = archivePath,
            FormatId = formatId
        }));
        Assert.Contains("exactly one file", multiEx.Message);
        Assert.False(File.Exists(archivePath));
    }

    [Fact]
    public void Xz_Fixtures_Inspect_Extract_And_Test()
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var expected = string.Concat(Enumerable.Repeat("NullZip XZ fixture line.\n", 64));

        var xzPath = Path.Combine(fixtures, "sample.txt.xz");
        var xzInspection = _engine.Inspect(xzPath);
        Assert.Equal("xz", xzInspection.FormatId);
        var xzEntry = Assert.Single(xzInspection.Entries);
        Assert.Equal("sample.txt", xzEntry.Key);
        Assert.Equal(expected.Length, xzInspection.TotalUncompressedSize);

        var xzOut = Path.Combine(_root, "xz-out");
        var xzExtract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = xzPath,
            OutputPath = xzOut,
            Overwrite = true
        });
        Assert.True(xzExtract.Success);
        Assert.Equal(expected, File.ReadAllText(Path.Combine(xzOut, "sample.txt")));

        var xzTest = Run(new WorkerRequest { Operation = WorkerOperation.Test, InputPath = xzPath });
        Assert.True(xzTest.Success);

        var tarPath = Path.Combine(fixtures, "sample.tar.xz");
        var tarInspection = _engine.Inspect(tarPath);
        Assert.Equal("tar.xz", tarInspection.FormatId);
        Assert.Contains(tarInspection.Entries, e => e.Key == "folder/hello.txt");

        var tarOut = Path.Combine(_root, "tarxz-out");
        var tarExtract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = tarPath,
            OutputPath = tarOut,
            Overwrite = true
        });
        Assert.True(tarExtract.Success);
        Assert.Equal(expected, File.ReadAllText(Path.Combine(tarOut, "folder", "hello.txt")));

        Assert.False(ArchiveFormatCatalog.Find("xz")!.CanCreate);
        var creationEx = Assert.Throws<ArgumentException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [Path.Combine(fixtures, "sample.txt.xz")],
            OutputPath = Path.Combine(_root, "nope.xz"),
            FormatId = "xz"
        }));
        Assert.Contains("not available", creationEx.Message);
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
