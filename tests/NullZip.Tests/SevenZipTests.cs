using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NullZip.Core.Engine;
using NullZip.Core.Engine.Native;
using NullZip.Core.Engine.SevenZip;
using NullZip.Core.Models;
using NullZip.Core.Worker;

namespace NullZip.Tests;

public sealed class SevenZipTests : IDisposable
{
    private static readonly DateTime FixedStamp = new(2024, 3, 4, 5, 6, 8, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NullZipSevenZipTests", Guid.NewGuid().ToString("N"));
    private readonly ArchiveEngine _engine = new();

    public SevenZipTests()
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
            // Test cleanup is best-effort.
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Create_Inspect_Extract_Solid_And_NonSolid_RoundTrip(bool solid)
    {
        var source = CreateSampleTree();
        var archivePath = Path.Combine(_root, solid ? "solid.7z" : "streamed.7z");

        var create = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            CompressionLevel = 5,
            Solid = solid,
            PowerMode = "Balanced"
        });

        Assert.True(create.Success);
        Assert.Equal(4, create.Entries); // directories do not count as files
        Assert.True(File.Exists(archivePath));
        Assert.Equal(archivePath, create.OutputPath);

        var inspection = _engine.Inspect(archivePath);
        Assert.Equal("7z", inspection.FormatId);
        Assert.False(inspection.IsEncrypted);
        Assert.Equal(solid, inspection.IsSolid);
        Assert.Equal(4, inspection.Entries.Count(e => !e.IsDirectory));
        Assert.Contains(inspection.Entries, e => e.Key.Replace('\\', '/').TrimEnd('/') == "src/empty-folder" && e.IsDirectory);
        Assert.Contains(inspection.Entries, e => e.Key.Replace('\\', '/') == "src/readme.txt" && !e.IsDirectory);
        Assert.Contains(inspection.Entries, e => e.Key.Replace('\\', '/') == "src/empty.bin" && e.Size == 0);
        Assert.Equal(solid, inspection.Entries.Any(e => !e.IsDirectory && e.IsSolid));

        var output = Path.Combine(_root, solid ? "solid-out" : "streamed-out");
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output,
            Overwrite = true,
            PowerMode = "Unlimited"
        });

        Assert.True(extract.Success);
        Assert.Equal(4, extract.Entries);
        var extractedRoot = Path.Combine(output, "src");
        Assert.Equal("readme \u2713", File.ReadAllText(Path.Combine(extractedRoot, "readme.txt")));
        Assert.Equal("deep note", File.ReadAllText(Path.Combine(extractedRoot, "nested", "deep", "note.txt")));
        Assert.Equal(IncompressibleBytes(150_000), File.ReadAllBytes(Path.Combine(extractedRoot, "nested", "random.bin")));
        Assert.Equal(0, new FileInfo(Path.Combine(extractedRoot, "empty.bin")).Length);
        Assert.True(Directory.Exists(Path.Combine(extractedRoot, "empty-folder")));

        AssertWithinTolerance(FixedStamp, File.GetLastWriteTimeUtc(Path.Combine(extractedRoot, "readme.txt")));
        AssertWithinTolerance(FixedStamp, File.GetLastWriteTimeUtc(Path.Combine(extractedRoot, "empty.bin")));
        AssertWithinTolerance(FixedStamp, Directory.GetLastWriteTimeUtc(Path.Combine(extractedRoot, "empty-folder")));
        AssertWithinTolerance(FixedStamp, Directory.GetLastWriteTimeUtc(Path.Combine(extractedRoot, "nested", "deep")));
        AssertWithinTolerance(FixedStamp, Directory.GetLastWriteTimeUtc(extractedRoot));

        var test = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archivePath
        });
        Assert.True(test.Success);
        Assert.Equal(4, test.Entries);
        Assert.Equal(0, test.OutputBytes);
        Assert.Contains("successfully", test.Message);
    }

    [Fact]
    public void EmptyOnly_7z_Archive_RoundTrips()
    {
        var source = Path.Combine(_root, "only-empty-src", "hollow");
        Directory.CreateDirectory(Path.Combine(source, "empty-folder"));
        File.WriteAllBytes(Path.Combine(source, "zero.txt"), []);
        Directory.SetLastWriteTimeUtc(Path.Combine(source, "empty-folder"), FixedStamp);

        var archivePath = Path.Combine(_root, "hollow.7z");
        var create = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            Solid = true
        });
        Assert.True(create.Success);
        Assert.Equal(1, create.Entries);

        var inspection = _engine.Inspect(archivePath);
        Assert.Equal("7z", inspection.FormatId);
        Assert.False(inspection.IsSolid);
        Assert.Contains(inspection.Entries, e => e.IsDirectory && e.Key.Replace('\\', '/').TrimEnd('/') == "hollow/empty-folder");
        Assert.Contains(inspection.Entries, e => e.Key.Replace('\\', '/') == "hollow/zero.txt" && e.Size == 0);

        var output = Path.Combine(_root, "hollow-out");
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output
        });
        Assert.True(extract.Success);
        Assert.Equal(1, extract.Entries);
        Assert.True(File.Exists(Path.Combine(output, "hollow", "zero.txt")));
        Assert.True(Directory.Exists(Path.Combine(output, "hollow", "empty-folder")));
        AssertWithinTolerance(FixedStamp, Directory.GetLastWriteTimeUtc(Path.Combine(output, "hollow", "empty-folder")));

        var test = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archivePath
        });
        Assert.True(test.Success);
        Assert.Equal(1, test.Entries);
    }

    [Fact]
    public void Encrypted_Data_Uses_Password_And_Reports_Password_Errors()
    {
        var source = CreateSampleTree(binarySize: 80_000);
        var archivePath = Path.Combine(_root, "encrypted-data.7z");

        var create = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            Password = "correct horse",
            EncryptHeaders = false,
            Solid = true
        });
        Assert.True(create.Success);

        // The header is readable without a password, but NullZip still knows the payload is encrypted.
        var inspection = _engine.Inspect(archivePath);
        Assert.True(inspection.IsEncrypted);
        Assert.Equal(4, inspection.Entries.Count(e => !e.IsDirectory));
        Assert.All(inspection.Entries.Where(e => !e.IsDirectory), e => Assert.True(e.IsEncrypted));
        Assert.DoesNotContain("readme", Encoding.UTF8.GetString(File.ReadAllBytes(archivePath)));

        var output = Path.Combine(_root, "encrypted-data-out");
        Assert.Throws<ArchivePasswordRequiredException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output
        }));
        Assert.Throws<ArchiveWrongPasswordException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output,
            Password = "wrong password"
        }));
        Assert.Throws<ArchivePasswordRequiredException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archivePath
        }));
        Assert.Throws<ArchiveWrongPasswordException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archivePath,
            Password = "wrong password"
        }));
        Assert.False(Directory.Exists(output) && Directory.GetFiles(output, "*", SearchOption.AllDirectories).Length > 0);
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));

        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output,
            Password = "correct horse"
        });
        Assert.True(extract.Success);
        Assert.Equal(4, extract.Entries);
        Assert.Equal("readme \u2713", File.ReadAllText(Path.Combine(output, "src", "readme.txt")));
        Assert.Equal(IncompressibleBytes(80_000), File.ReadAllBytes(Path.Combine(output, "src", "nested", "random.bin")));

        var test = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archivePath,
            Password = "correct horse"
        });
        Assert.True(test.Success);
        Assert.Equal(4, test.Entries);
    }

    [Fact]
    public void Encrypted_Header_Hides_Listing_Until_Password_Is_Supplied()
    {
        var source = CreateSampleTree(binarySize: 80_000);
        var archivePath = Path.Combine(_root, "encrypted-header.7z");

        var create = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            Password = "s3cret!",
            EncryptHeaders = true,
            Solid = false
        });
        Assert.True(create.Success);
        var bytes = File.ReadAllBytes(archivePath);
        Assert.DoesNotContain("readme", Encoding.UTF8.GetString(bytes));

        Assert.Throws<ArchivePasswordRequiredException>(() => _engine.Inspect(archivePath));
        Assert.Throws<ArchiveWrongPasswordException>(() => _engine.Inspect(archivePath, "nope"));
        Assert.Throws<ArchiveWrongPasswordException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archivePath,
            Password = "nope"
        }));

        var inspection = _engine.Inspect(archivePath, "s3cret!");
        Assert.True(inspection.IsEncrypted);
        Assert.False(inspection.IsSolid);
        Assert.Equal(4, inspection.Entries.Count(e => !e.IsDirectory));

        var output = Path.Combine(_root, "encrypted-header-out");
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output,
            Password = "s3cret!"
        });
        Assert.True(extract.Success);
        Assert.Equal("deep note", File.ReadAllText(Path.Combine(output, "src", "nested", "deep", "note.txt")));
        Assert.Equal(IncompressibleBytes(80_000), File.ReadAllBytes(Path.Combine(output, "src", "nested", "random.bin")));
    }

    [Fact]
    public void Split_Volumes_Create_Inspect_Extract_And_Clean_Stale_Parts()
    {
        var source = CreateSampleTree(binarySize: 220_000);
        var outputPath = Path.Combine(_root, "split", "parts.7z");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        var create = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = outputPath,
            FormatId = "7z",
            CompressionLevel = 1,
            Solid = false,
            VolumeSizeBytes = 64 * 1024
        });
        Assert.True(create.Success);

        var basePath = Path.Combine(_root, "split", "parts.7z");
        Assert.False(File.Exists(basePath));
        var expectedFirst = basePath + ".001";
        Assert.Equal(expectedFirst, create.OutputPath);
        Assert.True(File.Exists(expectedFirst));
        Assert.True(File.Exists(basePath + ".002"));
        Assert.Contains("volumes", create.Message);

        var volumeFiles = Directory.GetFiles(Path.GetDirectoryName(basePath)!, "parts.7z.*")
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.True(volumeFiles.Length >= 3);
        for (var i = 0; i < volumeFiles.Length; i++)
        {
            Assert.EndsWith("." + (i + 1).ToString("000"), volumeFiles[i]);
            var length = new FileInfo(volumeFiles[i]).Length;
            Assert.InRange(length, 1, 64 * 1024);
            if (i < volumeFiles.Length - 1)
            {
                Assert.Equal(64 * 1024, length);
            }
        }
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));

        // All common entry points resolve the first volume.
        var byFirst = _engine.Inspect(expectedFirst);
        var byBase = _engine.Inspect(basePath);
        var bySecond = _engine.Inspect(basePath + ".002");
        Assert.Equal("7z", byFirst.FormatId);
        Assert.Equal(volumeFiles.Sum(f => new FileInfo(f).Length), byFirst.ArchiveSize);
        Assert.Equal(byFirst.ArchiveSize, byBase.ArchiveSize);
        Assert.Equal(byFirst.ArchiveSize, bySecond.ArchiveSize);
        Assert.Equal(4, byFirst.Entries.Count(e => !e.IsDirectory));
        Assert.Equal(4, byBase.Entries.Count(e => !e.IsDirectory));
        Assert.Equal(4, bySecond.Entries.Count(e => !e.IsDirectory));

        var extractOutput = Path.Combine(_root, "split-out");
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = expectedFirst,
            OutputPath = extractOutput
        });
        Assert.True(extract.Success);
        Assert.Equal(4, extract.Entries);
        Assert.Equal(IncompressibleBytes(220_000), File.ReadAllBytes(Path.Combine(extractOutput, "src", "nested", "random.bin")));

        var test = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = basePath + ".002"
        });
        Assert.True(test.Success);
        Assert.Equal(4, test.Entries);

        // Recreating with a larger volume size removes the now-stale trailing volumes.
        var recreate = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = outputPath,
            FormatId = "7z",
            CompressionLevel = 1,
            Solid = false,
            VolumeSizeBytes = 4 * 1024 * 1024
        });
        Assert.True(recreate.Success);
        Assert.Equal(basePath + ".001", recreate.OutputPath);
        Assert.Equal(
            [basePath + ".001"],
            Directory.GetFiles(Path.GetDirectoryName(basePath)!, "parts.7z.*").OrderBy(path => path, StringComparer.Ordinal).ToArray());
        Assert.Equal(4, _engine.Inspect(basePath + ".001").Entries.Count(e => !e.IsDirectory));
    }

    [Fact]
    public void Volume_Size_Below_Minimum_Is_Rejected_Without_Leftovers()
    {
        var source = CreateSampleTree(binarySize: 10_000);
        var outputPath = Path.Combine(_root, "too-small.7z");
        var ex = Assert.Throws<ArgumentException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = outputPath,
            FormatId = "7z",
            VolumeSizeBytes = 8 * 1024
        }));
        Assert.Contains("16 KB", ex.Message);
        Assert.False(File.Exists(outputPath + ".001"));
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));
    }

    [Fact]
    public void Sfx_Archive_Create_Inspect_Extract_And_SfxRuntime()
    {
        var source = CreateSampleTree(binarySize: 90_000);
        var stubPath = Path.Combine(_root, "fake-stub.exe");
        var stub = StubBytes();
        File.WriteAllBytes(stubPath, stub);
        var archivePath = Path.Combine(_root, "bundle.exe");

        var create = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            Password = "sfx-pass",
            EncryptHeaders = true,
            CreateSfx = true,
            SfxStubPath = stubPath
        });
        Assert.True(create.Success);
        var archiveBytes = File.ReadAllBytes(archivePath);
        Assert.True(archiveBytes.Length > stub.Length);
        Assert.Equal(stub, archiveBytes[..stub.Length]);
        Assert.True(ArchiveFormatCatalog.IsSupportedArchiveExtension(archivePath));

        Assert.Throws<ArchivePasswordRequiredException>(() => _engine.Inspect(archivePath));
        var inspection = _engine.Inspect(archivePath, "sfx-pass");
        Assert.Equal("7z", inspection.FormatId);
        Assert.True(inspection.IsEncrypted);
        Assert.Equal(4, inspection.Entries.Count(e => !e.IsDirectory));
        using (var sfxArchive = SevenZipArchive.Open(archivePath, "sfx-pass"))
        {
            Assert.Equal(stub.Length, sfxArchive.SignatureOffset);
            Assert.Equal(stub.Length + 32, sfxArchive.BaseOffset);
        }

        var engineOutput = Path.Combine(_root, "sfx-engine-out");
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = engineOutput,
            Password = "sfx-pass"
        });
        Assert.True(extract.Success);
        Assert.Equal("readme \u2713", File.ReadAllText(Path.Combine(engineOutput, "src", "readme.txt")));
        Assert.Equal(IncompressibleBytes(90_000), File.ReadAllBytes(Path.Combine(engineOutput, "src", "nested", "random.bin")));

        var test = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archivePath,
            Password = "sfx-pass"
        });
        Assert.True(test.Success);
        Assert.Equal(4, test.Entries);

        // The public SFX runtime entry point used by the standalone stub.
        Assert.Throws<ArchivePasswordRequiredException>(() => SfxArchive.Extract(archivePath, new SfxExtractOptions { OutputDirectory = Path.Combine(_root, "sfx-no-password") }));
        Assert.Throws<ArchiveWrongPasswordException>(() => SfxArchive.Extract(archivePath, new SfxExtractOptions
        {
            OutputDirectory = Path.Combine(_root, "sfx-wrong-password"),
            Password = "bad"
        }));

        var sfxOutput = Path.Combine(_root, "sfx-out");
        var visited = new List<string>();
        var sfxResult = SfxArchive.Extract(archivePath, new SfxExtractOptions
        {
            OutputDirectory = sfxOutput,
            Password = "sfx-pass",
            OnEntry = visited.Add
        });
        Assert.Equal(4, sfxResult.Entries);
        Assert.Equal(0, sfxResult.Skipped);
        Assert.Contains("src/readme.txt", visited);
        Assert.Equal(archiveBytes.Length, sfxResult.InputBytes);
        Assert.Equal(sfxOutput, sfxResult.OutputPath);
        Assert.Equal("deep note", File.ReadAllText(Path.Combine(sfxOutput, "src", "nested", "deep", "note.txt")));

        var testOnlyOutput = Path.Combine(_root, "sfx-test-only");
        var testResult = SfxArchive.Extract(archivePath, new SfxExtractOptions
        {
            TestOnly = true,
            OutputDirectory = testOnlyOutput,
            Password = "sfx-pass"
        });
        Assert.Equal(4, testResult.Entries);
        Assert.Equal(0, testResult.OutputBytes);
        Assert.Equal(archivePath, testResult.OutputPath);
        Assert.False(Directory.Exists(testOnlyOutput));
    }

    [Fact]
    public void Sfx_With_Volumes_Splits_And_Extracts()
    {
        var source = CreateSampleTree(binarySize: 180_000);
        var stubPath = Path.Combine(_root, "fake-stub.exe");
        var stub = StubBytes();
        File.WriteAllBytes(stubPath, stub);
        var directory = Path.Combine(_root, "sfx-split");
        var archivePath = Path.Combine(directory, "installer.exe");
        Directory.CreateDirectory(directory);
        var payloadBasePath = Path.Combine(directory, "installer.7z");

        var create = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            CompressionLevel = 1,
            Solid = false,
            CreateSfx = true,
            SfxStubPath = stubPath,
            VolumeSizeBytes = 64 * 1024
        });
        Assert.True(create.Success);
        Assert.Equal(archivePath, create.OutputPath);
        Assert.True(File.Exists(archivePath));
        Assert.Equal(stub, File.ReadAllBytes(archivePath));
        Assert.False(File.Exists(archivePath + ".001"));
        Assert.False(File.Exists(payloadBasePath));

        var volumeFiles = Directory.GetFiles(directory, "installer.7z.*")
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.True(volumeFiles.Length >= 3);
        Assert.Equal(payloadBasePath + ".001", volumeFiles[0]);
        for (var i = 0; i < volumeFiles.Length; i++)
        {
            Assert.EndsWith("." + (i + 1).ToString("000"), volumeFiles[i]);
            var length = new FileInfo(volumeFiles[i]).Length;
            Assert.InRange(length, 1, 64 * 1024);
            if (i < volumeFiles.Length - 1)
            {
                Assert.Equal(64 * 1024, length);
            }
        }
        Assert.Equal([0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C], File.ReadAllBytes(volumeFiles[0])[..6]);
        Assert.Equal(stub.Length + volumeFiles.Sum(f => new FileInfo(f).Length), create.OutputBytes);
        Assert.Contains("volumes", create.Message);
        Assert.True(ArchiveFormatCatalog.IsSupportedArchiveExtension(archivePath));
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));

        // The stub, the base name and numbered payload volumes all resolve to the same archive.
        var byStub = _engine.Inspect(archivePath);
        var byVolume = _engine.Inspect(payloadBasePath + ".001");
        Assert.Equal(payloadBasePath + ".001", byStub.ArchivePath);
        Assert.Equal("7z", byStub.FormatId);
        Assert.Equal(4, byStub.Entries.Count(e => !e.IsDirectory));
        Assert.Equal(volumeFiles.Sum(f => new FileInfo(f).Length), byStub.ArchiveSize);
        Assert.Equal(byStub.ArchiveSize, byVolume.ArchiveSize);

        var sfxOutput = Path.Combine(_root, "sfx-split-out");
        var sfxResult = SfxArchive.Extract(archivePath, new SfxExtractOptions { OutputDirectory = sfxOutput });
        Assert.Equal(4, sfxResult.Entries);
        Assert.Equal(IncompressibleBytes(180_000), File.ReadAllBytes(Path.Combine(sfxOutput, "src", "nested", "random.bin")));

        var testResult = SfxArchive.Extract(archivePath, new SfxExtractOptions { TestOnly = true });
        Assert.Equal(4, testResult.Entries);

        // Recreating with fewer volumes removes stale trailing parts and keeps the standalone stub.
        var recreate = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            CompressionLevel = 1,
            Solid = false,
            CreateSfx = true,
            SfxStubPath = stubPath,
            VolumeSizeBytes = 4 * 1024 * 1024
        });
        Assert.True(recreate.Success);
        Assert.Equal(archivePath, recreate.OutputPath);
        Assert.Equal(stub, File.ReadAllBytes(archivePath));
        Assert.Equal(
            [payloadBasePath + ".001"],
            Directory.GetFiles(directory, "installer.7z.*").OrderBy(path => path, StringComparer.Ordinal).ToArray());
        Assert.Equal(4, _engine.Inspect(archivePath).Entries.Count(e => !e.IsDirectory));
    }

    [Fact]
    public void Sfx_Requires_Exe_Output_Name()
    {
        var source = CreateSampleTree(binarySize: 5_000);
        var stubPath = Path.Combine(_root, "stub-for-name.exe");
        File.WriteAllBytes(stubPath, StubBytes());
        var outputPath = Path.Combine(_root, "not-an-exe.7z");

        var ex = Assert.Throws<ArgumentException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = outputPath,
            FormatId = "7z",
            CreateSfx = true,
            SfxStubPath = stubPath
        }));
        Assert.Contains(".exe", ex.Message);
        Assert.False(File.Exists(outputPath));
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));
    }

    [Fact]
    public void Sfx_Missing_Stub_Fails_Cleanly()
    {
        var source = CreateSampleTree(binarySize: 5_000);
        var archivePath = Path.Combine(_root, "missing-stub.exe");
        var ex = Assert.Throws<FileNotFoundException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            CreateSfx = true,
            SfxStubPath = Path.Combine(_root, "nope.exe")
        }));
        Assert.Contains("SFX stub", ex.Message);
        Assert.False(File.Exists(archivePath));
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));
    }

    [Fact]
    public void Extract_Selection_And_NoOverwrite_Work_For_7z()
    {
        var source = CreateSampleTree(binarySize: 40_000);
        var archivePath = Path.Combine(_root, "selection.7z");
        Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            Solid = true
        });

        var selectedOutput = Path.Combine(_root, "selected-out");
        var selected = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = selectedOutput,
            SelectedEntries = ["src/readme.txt"]
        });
        Assert.True(selected.Success);
        Assert.Equal(1, selected.Entries);
        Assert.Equal("readme \u2713", File.ReadAllText(Path.Combine(selectedOutput, "src", "readme.txt")));
        var selectedFiles = Directory.GetFiles(selectedOutput, "*", SearchOption.AllDirectories);
        Assert.Single(selectedFiles);

        var selectedFolderOutput = Path.Combine(_root, "selected-folder-out");
        var selectedFolder = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = selectedFolderOutput,
            SelectedEntries = ["src/nested"]
        });
        Assert.True(selectedFolder.Success);
        Assert.Equal(2, selectedFolder.Entries);
        Assert.True(File.Exists(Path.Combine(selectedFolderOutput, "src", "nested", "deep", "note.txt")));
        Assert.True(File.Exists(Path.Combine(selectedFolderOutput, "src", "nested", "random.bin")));
        Assert.False(File.Exists(Path.Combine(selectedFolderOutput, "src", "readme.txt")));
        Assert.False(File.Exists(Path.Combine(selectedFolderOutput, "src", "empty.bin")));

        // Test mode honours the selection too.
        var selectedTest = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = archivePath,
            SelectedEntries = ["src/readme.txt"]
        });
        Assert.True(selectedTest.Success);
        Assert.Equal(1, selectedTest.Entries);

        var overwriteOutput = Path.Combine(_root, "no-overwrite-out");
        Directory.CreateDirectory(Path.Combine(overwriteOutput, "src"));
        File.WriteAllText(Path.Combine(overwriteOutput, "src", "readme.txt"), "keep me");
        File.WriteAllBytes(Path.Combine(overwriteOutput, "src", "empty.bin"), []);
        var noOverwrite = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = overwriteOutput,
            Overwrite = false
        });
        Assert.True(noOverwrite.Success);
        Assert.Equal(2, noOverwrite.Skipped);
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(overwriteOutput, "src", "readme.txt")));
        Assert.Equal("deep note", File.ReadAllText(Path.Combine(overwriteOutput, "src", "nested", "deep", "note.txt")));
        Assert.Equal(IncompressibleBytes(40_000), File.ReadAllBytes(Path.Combine(overwriteOutput, "src", "nested", "random.bin")));
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));
    }

    [Fact]
    public void Extract_Blocks_PathTraversal_In_Crafted_7z()
    {
        var payloadPath = Path.Combine(_root, "payload.txt");
        File.WriteAllText(payloadPath, "escaped");
        var archivePath = Path.Combine(_root, "evil.7z");
        using (var stream = File.Create(archivePath))
        {
            SevenZipArchiveWriter.Write(stream,
            [
                new SevenZipWriteEntry
                {
                    EntryName = "../escaped.txt",
                    SourcePath = payloadPath,
                    Size = 7,
                    LastWriteTimeUtc = FixedStamp
                }
            ], new SevenZipWriteOptions { CompressionLevel = 1, Solid = false });
        }

        var output = Path.Combine(_root, "evil-out");
        var ex = Assert.Throws<InvalidDataException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output
        }));
        Assert.Contains("Unsafe archive path", ex.Message);
        Assert.False(File.Exists(Path.Combine(_root, "escaped.txt")));
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));

        var dirArchivePath = Path.Combine(_root, "evil-dir.7z");
        using (var stream = File.Create(dirArchivePath))
        {
            SevenZipArchiveWriter.Write(stream,
            [
                new SevenZipWriteEntry
                {
                    EntryName = "../../escaped-dir",
                    IsDirectory = true,
                    LastWriteTimeUtc = FixedStamp
                }
            ], new SevenZipWriteOptions { CompressionLevel = 1, Solid = false });
        }

        var dirEx = Assert.Throws<InvalidDataException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = dirArchivePath,
            OutputPath = output
        }));
        Assert.Contains("Unsafe archive path", dirEx.Message);
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(_root)!, "escaped-dir")));
    }

    [Fact]
    public void Corrupt_Header_And_Data_Are_Detected()
    {
        var source = CreateSampleTree(binarySize: 60_000);
        var archivePath = Path.Combine(_root, "corrupt-source.7z");
        Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            Solid = false
        });

        // Header checksum corruption is caught while opening.
        var badHeaderPath = Path.Combine(_root, "bad-header.7z");
        var headerBytes = File.ReadAllBytes(archivePath);
        headerBytes[^3] ^= 0x5A;
        File.WriteAllBytes(badHeaderPath, headerBytes);
        Assert.Throws<InvalidDataException>(() => _engine.Inspect(badHeaderPath));
        Assert.Throws<InvalidDataException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = badHeaderPath
        }));

        // Payload corruption is caught by the decoder or the folder/stream CRCs during testing.
        var badDataPath = Path.Combine(_root, "bad-data.7z");
        var dataBytes = File.ReadAllBytes(archivePath);
        dataBytes[48] ^= 0xFF;
        dataBytes[dataBytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(badDataPath, dataBytes);
        Assert.Throws<InvalidDataException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = badDataPath
        }));

        var output = Path.Combine(_root, "corrupt-out");
        Assert.Throws<InvalidDataException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = badDataPath,
            OutputPath = output
        }));
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));
    }

    [Fact]
    public void Cancellation_Leaves_No_Temporary_Files_For_Create_And_Extract()
    {
        var source = CreateSampleTree(binarySize: 300_000);
        var archivePath = Path.Combine(_root, "cancelled.7z");
        using var alreadyCancelled = new CancellationTokenSource();
        alreadyCancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            Solid = true
        }, cancellationToken: alreadyCancelled.Token));
        Assert.False(File.Exists(archivePath));
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));

        var ok = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            CompressionLevel = 1,
            Solid = false
        });
        Assert.True(ok.Success);

        var output = Path.Combine(_root, "cancelled-out");
        using var cts = new CancellationTokenSource();
        var extractException = Record.Exception(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output,
            BufferSizeKb = 64
        }, onProgress: ev =>
        {
            if (!cts.IsCancellationRequested && ev.BytesDone > 0)
            {
                cts.Cancel();
            }
        }, cancellationToken: cts.Token));
        Assert.IsType<OperationCanceledException>(extractException);
        Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Streamless_Entries_Invoke_Checkpoint_And_Preserve_Directory_Time()
    {
        var source = Path.Combine(_root, "streamless-src", "empty-root");
        Directory.CreateDirectory(Path.Combine(source, "a", "b"));
        File.WriteAllBytes(Path.Combine(source, "zero.txt"), []);
        Directory.SetLastWriteTimeUtc(Path.Combine(source, "a", "b"), FixedStamp);
        Directory.SetLastWriteTimeUtc(Path.Combine(source, "a"), FixedStamp);
        File.SetLastWriteTimeUtc(Path.Combine(source, "zero.txt"), FixedStamp);

        var archivePath = Path.Combine(_root, "streamless.7z");
        Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z"
        });

        using (var archive = SevenZipArchive.Open(archivePath, null))
        {
            // Test-only extraction has no streamed files, but still checkpoints once per entry.
            var testCheckpoints = 0;
            var testResult = SevenZipExtractor.Extract(archive, new SevenZipExtractOptions
            {
                OutputRoot = null,
                Checkpoint = () => testCheckpoints++
            });
            Assert.Equal(1, testResult.EntriesDone);
            Assert.True(testCheckpoints >= 4, $"Expected a checkpoint per selected entry, got {testCheckpoints}.");
        }

        using (var archive = SevenZipArchive.Open(archivePath, null))
        {
            // Cancelling on the checkpoint before the zero-byte file must leave no partial file behind.
            var output = Path.Combine(_root, "streamless-cancel-out");
            var checkpoints = 0;
            Assert.Throws<OperationCanceledException>(() => SevenZipExtractor.Extract(archive, new SevenZipExtractOptions
            {
                OutputRoot = output,
                Checkpoint = () =>
                {
                    checkpoints++;
                    if (checkpoints >= 4)
                    {
                        throw new OperationCanceledException();
                    }
                }
            }));
            Assert.True(checkpoints >= 4);
            Assert.False(File.Exists(Path.Combine(output, "empty-root", "zero.txt")));
            Assert.Empty(Directory.GetFiles(_root, "*.nzpart", SearchOption.AllDirectories));

            // A fresh extraction restores nested directory timestamps.
            var finalOutput = Path.Combine(_root, "streamless-out");
            var finalResult = SevenZipExtractor.Extract(archive, new SevenZipExtractOptions
            {
                OutputRoot = finalOutput,
                PreserveFileTime = true
            });
            Assert.Equal(1, finalResult.EntriesDone);
            AssertWithinTolerance(FixedStamp, Directory.GetLastWriteTimeUtc(Path.Combine(finalOutput, "empty-root", "a", "b")));
            AssertWithinTolerance(FixedStamp, Directory.GetLastWriteTimeUtc(Path.Combine(finalOutput, "empty-root", "a")));
            AssertWithinTolerance(FixedStamp, File.GetLastWriteTimeUtc(Path.Combine(finalOutput, "empty-root", "zero.txt")));
        }

        // Cancellation before opening the archive is also honored by the SFX runtime.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Task.Yield();
        Assert.Throws<OperationCanceledException>(() => SfxArchive.Extract(archivePath, new SfxExtractOptions
        {
            TestOnly = true
        }, cts.Token));
    }

    [Theory]
    [InlineData("py7zr_lzma2.7z")]
    [InlineData("py7zr_plain.7z")]
    public void Reads_External_7z_Fixtures(string fixtureName)
    {
        var fixture = FixturePath(fixtureName);
        var inspection = _engine.Inspect(fixture);
        Assert.Equal("7z", inspection.FormatId);
        Assert.False(inspection.IsEncrypted);
        Assert.Equal(4, inspection.Entries.Count(e => !e.IsDirectory));
        Assert.Contains(inspection.Entries, e => e.Key.Replace('\\', '/') == "src/sub/c.txt");

        var output = Path.Combine(_root, "fixture-out-" + Guid.NewGuid().ToString("N")[..6]);
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = fixture,
            OutputPath = output
        });
        Assert.True(extract.Success);
        Assert.Equal(4, extract.Entries);
        Assert.Equal(12_000, new FileInfo(Path.Combine(output, "src", "a.txt")).Length);
        Assert.Equal(750, new FileInfo(Path.Combine(output, "src", "sub", "c.txt")).Length);
        Assert.Equal(200_000, new FileInfo(Path.Combine(output, "src", "b.bin")).Length);
        Assert.Equal(
            "1b0bd2e056685bc9447b548d7643255e3e73f5ab941642ac6fa0925e99ad69c4",
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(output, "src", "a.txt")))));
        Assert.Equal(
            "0ff8e6e40f266b3806fc33af3ee8e45c7d1cbc781603236fc28678726498cac1",
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(output, "src", "sub", "c.txt")))));
    }

    [Fact]
    public void Reads_Bsdtar_Fixture()
    {
        var fixture = FixturePath("bsdtar.7z");
        var inspection = _engine.Inspect(fixture);
        Assert.Equal("7z", inspection.FormatId);
        Assert.Equal(4, inspection.Entries.Count(e => !e.IsDirectory));

        var output = Path.Combine(_root, "bsdtar-out");
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = fixture,
            OutputPath = output
        });
        Assert.True(extract.Success);
        Assert.Equal(4, extract.Entries);
        Assert.True(File.Exists(Path.Combine(output, "a.txt")));
        Assert.Equal(750, new FileInfo(Path.Combine(output, "sub", "c.txt")).Length);
        Assert.True(Directory.Exists(Path.Combine(output, "emptydir")));
    }

    [Theory]
    [InlineData("py7zr_plain.7z", null, false)]
    [InlineData("py7zr_encrypted_data.7z", null, true)]
    [InlineData("py7zr_encrypted_data.7z", "secret", true)]
    [InlineData("py7zr_encrypted_header.7z", "secret", true)]
    [InlineData("sample.txt.xz", null, false)]
    public void EncryptionProbe_DetectsEncryptionFromHeadersOnly(string fixtureName, string? password, bool expected)
    {
        Assert.Equal(expected, _engine.IsEncrypted(FixturePath(fixtureName), password));
    }

    [Fact]
    public void EncryptionProbe_HeaderEncrypted_ReportsPasswordFailures()
    {
        var fixture = FixturePath("py7zr_encrypted_header.7z");

        Assert.Throws<ArchivePasswordRequiredException>(() => _engine.IsEncrypted(fixture));
        Assert.Throws<ArchiveWrongPasswordException>(() => _engine.IsEncrypted(fixture, "wrong"));
    }

    [Fact]
    public void EncryptionProbe_PlainZip_ReturnsFalse()
    {
        var archivePath = Path.Combine(_root, "plain.zip");
        using (var zip = new System.IO.Compression.ZipArchive(File.Create(archivePath), System.IO.Compression.ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("a.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("hello");
        }

        Assert.False(_engine.IsEncrypted(archivePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reads_Py7zr_Encrypted_Fixtures(bool encryptedHeader)
    {
        var fixture = FixturePath(encryptedHeader ? "py7zr_encrypted_header.7z" : "py7zr_encrypted_data.7z");
        const string password = "secret";

        if (encryptedHeader)
        {
            Assert.Throws<ArchivePasswordRequiredException>(() => _engine.Inspect(fixture));
            Assert.Throws<ArchiveWrongPasswordException>(() => _engine.Inspect(fixture, "wrong"));
        }
        else
        {
            var openListing = _engine.Inspect(fixture);
            Assert.True(openListing.IsEncrypted);
            Assert.Equal(4, openListing.Entries.Count(e => !e.IsDirectory));
        }

        var inspection = _engine.Inspect(fixture, password);
        Assert.Equal("7z", inspection.FormatId);
        Assert.True(inspection.IsEncrypted);
        Assert.Equal(4, inspection.Entries.Count(e => !e.IsDirectory));

        Assert.Throws<ArchivePasswordRequiredException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = fixture
        }));
        Assert.Throws<ArchiveWrongPasswordException>(() => Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = fixture,
            Password = "wrong"
        }));

        var output = Path.Combine(_root, "py7zr-enc-out-" + Guid.NewGuid().ToString("N")[..6]);
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = fixture,
            OutputPath = output,
            Password = password
        });
        Assert.True(extract.Success);
        Assert.Equal(4, extract.Entries);
        Assert.Equal(12_000, new FileInfo(Path.Combine(output, "src", "a.txt")).Length);
        Assert.Equal(
            "2abed8532d85add1b4bc8f69ffc031c7357ed6b69b47c68a7a1e2f7ae8c3f21f",
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(output, "src", "b.bin")))));
    }

    [Theory]
    [InlineData("py7zr_bcj.7z", null)]
    [InlineData("py7zr_bcj_encrypted.7z", "secret")]
    public void Filtered_Coder_Archives_Decode_With_BuiltIn_Engine(string fixtureName, string? password)
    {
        var fixture = FixturePath(fixtureName);
        using (var archive = SevenZipArchive.Open(fixture, password))
        using (var folderStream = archive.OpenFolderStream(0))
        {
            Assert.IsType<NativeLzmaStream>(folderStream);
        }

        var inspection = _engine.Inspect(fixture, password);
        Assert.Equal("7z", inspection.FormatId);
        Assert.Equal(2, inspection.Entries.Count(e => !e.IsDirectory));
        Assert.Contains(inspection.Entries, e => e.Key.Replace('\\', '/') == "src/sub/t.txt");
        Assert.Contains(inspection.Entries, e => e.Key.Replace('\\', '/') == "src/x.bin");

        var output = Path.Combine(_root, "bcj-out-" + Guid.NewGuid().ToString("N")[..6]);
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = fixture,
            OutputPath = output,
            Password = password
        });
        Assert.True(extract.Success);
        Assert.Equal(2, extract.Entries);
        var text = File.ReadAllBytes(Path.Combine(output, "src", "sub", "t.txt"));
        var binary = File.ReadAllBytes(Path.Combine(output, "src", "x.bin"));
        Assert.Equal(20_000, text.Length);
        Assert.Equal(100_000, binary.Length);
        Assert.Equal("69949507e827eed92ef420a9c91162b42ef9a97ed295539b520b653ea637c0b4", Convert.ToHexStringLower(SHA256.HashData(text)));
        Assert.Equal("d96bab6a55ee326ba206dd4a85a6e95e14360d7fabbf448f03e689c24382b7d0", Convert.ToHexStringLower(SHA256.HashData(binary)));

        var test = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = fixture,
            Password = password
        });
        Assert.True(test.Success);
        Assert.Equal(2, test.Entries);
    }

    [Theory]
    [InlineData("5f.7z", "d.bin", 200_000, "59ae066081a93c19b7194763c40a6118dab5b13a4c0c5f1bd80b44a76863a128")]
    [InlineData("BCJ2.7z", "probe.bin", 1_024, "785b0751fc2c53dc14a4ce3d800e69ef9ce1009eb327ccf458afe09c242c26c9")]
    [InlineData("PPMd.7z", "probe.txt", 6_800, "51dbed6ee4c8ab4e0cf287c92defe3b3948af3564b5850701f59fb0343599a77")]
    public void Unsupported_Coder_Archives_Fall_Back_To_SharpCompress(
        string fixtureName,
        string expectedName,
        int expectedSize,
        string expectedHash)
    {
        var fixture = FixturePath(fixtureName);
        Assert.Throws<SevenZipUnsupportedFeatureException>(() => SevenZipArchive.TryOpen(fixture, null, CancellationToken.None, out _));

        var inspection = _engine.Inspect(fixture);
        Assert.Equal("7z", inspection.FormatId);
        var entry = Assert.Single(inspection.Entries, e => !e.IsDirectory);
        Assert.Equal(expectedName, entry.Key.Replace('\\', '/'));
        Assert.Equal(expectedSize, entry.Size);

        var output = Path.Combine(_root, "fallback-out-" + Guid.NewGuid().ToString("N")[..6]);
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = fixture,
            OutputPath = output
        });
        Assert.True(extract.Success);
        Assert.Equal(1, extract.Entries);
        var extracted = File.ReadAllBytes(Path.Combine(output, expectedName));
        Assert.Equal(expectedSize, extracted.Length);
        Assert.Equal(expectedHash, Convert.ToHexStringLower(SHA256.HashData(extracted)));

        var test = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = fixture
        });
        Assert.True(test.Success);
        Assert.Equal(1, test.Entries);
    }

    [Fact]
    public void Large_Mixed_7z_File_RoundTrips_Byte_For_Byte()
    {
        const int size = 3 * 1024 * 1024;
        var content = new byte[size];
        IncompressibleBytes(size / 2).CopyTo(content, 0);
        // Second half stays zero-filled so the folder exercises both literal and match decoding.
        var source = Path.Combine(_root, "large-source", "mixed.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllBytes(source, content);

        var archivePath = Path.Combine(_root, "large.7z");
        var create = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = [source],
            OutputPath = archivePath,
            FormatId = "7z",
            CompressionLevel = 1,
            Solid = true
        });
        Assert.True(create.Success);

        var output = Path.Combine(_root, "large-out");
        var extract = Run(new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archivePath,
            OutputPath = output,
            Overwrite = true
        });
        Assert.True(extract.Success);
        Assert.Equal(1, extract.Entries);
        var extracted = File.ReadAllBytes(Path.Combine(output, "mixed.bin"));
        Assert.Equal(content, extracted);

        var test = Run(new WorkerRequest { Operation = WorkerOperation.Test, InputPath = archivePath });
        Assert.True(test.Success);
        Assert.Equal(1, test.Entries);
    }

    [Fact]
    public void SevenZip_Options_RoundTrip_Through_WorkerJson()
    {
        var request = new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            InputPath = "in.7z",
            OutputPath = "out.exe",
            Sources = ["a.txt", "folder"],
            FormatId = "7z",
            CompressionLevel = 7,
            Password = "pw",
            EncryptHeaders = true,
            Solid = false,
            VolumeSizeBytes = 1024 * 1024,
            CreateSfx = true,
            SfxStubPath = "stub.exe",
            PowerMode = "High",
            Overwrite = false,
            PreserveFileTime = false,
            SelectedEntries = ["a.txt"],
            BufferSizeKb = 512
        };

        var json = JsonSerializer.Serialize(request, WorkerJson.Options);
        var roundTrip = JsonSerializer.Deserialize<WorkerRequest>(json, WorkerJson.Options)!;
        Assert.Equal(WorkerOperation.Create, roundTrip.Operation);
        Assert.Equal("pw", roundTrip.Password);
        Assert.True(roundTrip.EncryptHeaders);
        Assert.False(roundTrip.Solid);
        Assert.Equal(1024 * 1024, roundTrip.VolumeSizeBytes);
        Assert.True(roundTrip.CreateSfx);
        Assert.Equal("stub.exe", roundTrip.SfxStubPath);
        Assert.Equal("High", roundTrip.PowerMode);
        Assert.False(roundTrip.Overwrite);
        Assert.False(roundTrip.PreserveFileTime);
        Assert.Equal(["a.txt"], roundTrip.SelectedEntries);
        Assert.Equal(512, roundTrip.BufferSizeKb);
    }

    [Fact]
    public void FormatCatalog_Recognizes_7z_Volumes_And_Sfx()
    {
        var format = ArchiveFormatCatalog.Find("7z")!;
        Assert.True(format.CanCreate);
        Assert.Contains("AES-256", format.Description);
        Assert.Contains("SFX", format.Description);
        Assert.Equal("7z", ArchiveFormatCatalog.IdFromFileName(@"C:\archives\a.7z"));
        Assert.Equal("7z", ArchiveFormatCatalog.IdFromFileName(@"C:\archives\a.7z.001"));
        Assert.True(ArchiveFormatCatalog.IsSupportedArchiveExtension("a.7z"));
        Assert.True(ArchiveFormatCatalog.IsSupportedArchiveExtension("a.7z.001"));
        Assert.True(ArchiveFormatCatalog.IsSupportedArchiveExtension("a.exe.001"));
        Assert.False(ArchiveFormatCatalog.IsSupportedArchiveExtension("a.exe"));
    }

    private WorkerEvent Run(WorkerRequest request, Action<WorkerEvent>? onProgress = null, CancellationToken cancellationToken = default)
    {
        using var pause = new PauseController();
        return _engine.Execute(request, onProgress, pause, cancellationToken);
    }

    private string CreateSampleTree(int binarySize = 150_000)
    {
        var root = Path.Combine(_root, "src-" + Guid.NewGuid().ToString("N")[..6], "src");
        Directory.CreateDirectory(Path.Combine(root, "nested", "deep"));
        Directory.CreateDirectory(Path.Combine(root, "empty-folder"));
        File.WriteAllText(Path.Combine(root, "readme.txt"), "readme \u2713");
        File.WriteAllText(Path.Combine(root, "nested", "deep", "note.txt"), "deep note");
        File.WriteAllBytes(Path.Combine(root, "nested", "random.bin"), IncompressibleBytes(binarySize));
        File.WriteAllBytes(Path.Combine(root, "empty.bin"), []);

        // Set timestamps deepest-first so directory changes caused by creating children are overwritten.
        File.SetLastWriteTimeUtc(Path.Combine(root, "readme.txt"), FixedStamp);
        File.SetLastWriteTimeUtc(Path.Combine(root, "nested", "deep", "note.txt"), FixedStamp);
        File.SetLastWriteTimeUtc(Path.Combine(root, "nested", "random.bin"), FixedStamp);
        File.SetLastWriteTimeUtc(Path.Combine(root, "empty.bin"), FixedStamp);
        Directory.SetLastWriteTimeUtc(Path.Combine(root, "nested", "deep"), FixedStamp);
        Directory.SetLastWriteTimeUtc(Path.Combine(root, "nested"), FixedStamp);
        Directory.SetLastWriteTimeUtc(Path.Combine(root, "empty-folder"), FixedStamp);
        Directory.SetLastWriteTimeUtc(root, FixedStamp);
        return root;
    }

    private static byte[] IncompressibleBytes(int size)
    {
        var data = new byte[size];
        uint state = 0x9E3779B9;
        for (var i = 0; i < size; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            data[i] = (byte)(state >> 24);
        }
        return data;
    }

    private static byte[] StubBytes()
    {
        var stub = new byte[4096];
        stub[0] = (byte)'M';
        stub[1] = (byte)'Z';
        for (var i = 2; i < stub.Length; i++)
        {
            stub[i] = (byte)((i * 17 + 3) & 0xFF);
        }
        return stub;
    }

    private static string FixturePath(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        Assert.True(File.Exists(path), $"Missing test fixture: {path}");
        return path;
    }

    private static void AssertWithinTolerance(DateTime expected, DateTime actual)
    {
        Assert.True(
            Math.Abs((expected - actual).TotalSeconds) < 2,
            $"Expected timestamp near {expected:O} (UTC), got {actual:O} ({actual.Kind}).");
    }
}
