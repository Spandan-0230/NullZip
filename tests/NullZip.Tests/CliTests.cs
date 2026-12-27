using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using NullZip.Core.Cli;
using NullZip.Core.Engine;
using NullZip.Core.Hashing;
using NullZip.Core.Power;

namespace NullZip.Tests;

public sealed class CliCommandLineTests
{
    [Fact]
    public void Parse_NoArguments_RequestsGeneralHelp()
    {
        var invocation = CliCommandLine.Parse([]);

        Assert.Equal(CliCommandKind.Help, invocation.Command);
        Assert.Null(invocation.HelpTopic);
        Assert.False(invocation.Help);
        Assert.False(invocation.Json);
    }

    [Fact]
    public void Parse_HelpForms_ReturnCommandOrTopicHelp()
    {
        var bare = CliCommandLine.Parse(["help"]);
        Assert.Equal(CliCommandKind.Help, bare.Command);
        Assert.Null(bare.HelpTopic);

        var topic = CliCommandLine.Parse(["help", "extract"]);
        Assert.Equal(CliCommandKind.Help, topic.Command);
        Assert.Equal("extract", topic.HelpTopic);

        var topicAlias = CliCommandLine.Parse(["help", "x"]);
        Assert.Equal("extract", topicAlias.HelpTopic);

        var flag = CliCommandLine.Parse(["--help", "hash"]);
        Assert.Equal(CliCommandKind.Help, flag.Command);
        Assert.Equal("hash", flag.HelpTopic);

        var commandHelp = CliCommandLine.Parse(["create", "--help"]);
        Assert.Equal(CliCommandKind.Create, commandHelp.Command);
        Assert.True(commandHelp.Help);
        Assert.Equal("create", commandHelp.HelpTopic);

        var shortHelp = CliCommandLine.Parse(["extract", "-h"]);
        Assert.Equal(CliCommandKind.Extract, shortHelp.Command);
        Assert.True(shortHelp.Help);

        var unknown = Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["help", "frobnicate"]));
        Assert.Contains("Unknown help topic", unknown.Message);
    }

    [Fact]
    public void Parse_VersionForms_SupportJsonBeforeAndAfter()
    {
        Assert.Equal(CliCommandKind.Version, CliCommandLine.Parse(["version"]).Command);
        Assert.Equal(CliCommandKind.Version, CliCommandLine.Parse(["ver"]).Command);
        Assert.Equal(CliCommandKind.Version, CliCommandLine.Parse(["-V"]).Command);
        Assert.Equal(CliCommandKind.Version, CliCommandLine.Parse(["--version"]).Command);
        Assert.True(CliCommandLine.Parse(["version", "--json"]).Json);
        Assert.True(CliCommandLine.Parse(["--json", "version"]).Json);
        Assert.True(CliCommandLine.Parse(["--quiet", "--json", "version"]).Json);
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["version", "extra"]));
    }

    [Fact]
    public void Parse_LeadingGlobalFlags_ApplyToCommandsWithoutBeingPositionals()
    {
        var list = CliCommandLine.Parse(["--json", "list", "a.zip"]);
        Assert.Equal(CliCommandKind.List, list.Command);
        Assert.True(list.Json);
        Assert.Equal(["a.zip"], list.Positionals);

        var create = CliCommandLine.Parse(["--quiet", "create", "-o", "out.zip", "file.txt"]);
        Assert.Equal(CliCommandKind.Create, create.Command);
        Assert.True(create.Quiet);
        Assert.Equal(["file.txt"], create.Positionals);

        var onlyFlags = CliCommandLine.Parse(["--json", "--quiet"]);
        Assert.Equal(CliCommandKind.Help, onlyFlags.Command);
        Assert.True(onlyFlags.Json);
        Assert.True(onlyFlags.Quiet);
    }

    [Fact]
    public void Parse_Create_ReadsEveryOption()
    {
        var invocation = CliCommandLine.Parse(
        [
            "create", "-t", "7z", "-mx", "7", "-p", "s3cret", "-o", "out.7z",
            "--encrypt-headers", "--no-solid", "--solid", "-v", "64M", "--sfx",
            "--power", "unlimited", "--json", "--", "one.txt", "folder"
        ]);

        Assert.Equal(CliCommandKind.Create, invocation.Command);
        Assert.Equal("7z", invocation.Format);
        Assert.Equal(7, invocation.Level);
        Assert.Equal("s3cret", invocation.Password);
        Assert.Equal("out.7z", invocation.Output);
        Assert.True(invocation.EncryptHeaders);
        Assert.True(invocation.Solid);
        Assert.Equal(64L * 1024 * 1024, invocation.VolumeSizeBytes);
        Assert.True(invocation.CreateSfx);
        Assert.Equal(PowerMode.Unlimited, invocation.PowerMode);
        Assert.True(invocation.Json);
        Assert.Equal(["one.txt", "folder"], invocation.Positionals);
    }

    [Fact]
    public void Parse_Create_SupportsAliasesInlineValuesAndFormatShorthands()
    {
        var inline = CliCommandLine.Parse(
            ["create", "--format=7zip", "--level=9", "--password=pw", "--solid", "--no-solid", "file.bin"]);
        Assert.Equal("7z", inline.Format);
        Assert.Equal(9, inline.Level);
        Assert.Equal("pw", inline.Password);
        Assert.False(inline.Solid);

        var packed = CliCommandLine.Parse(["create", "-t=tgz", "-mx3", "-o=out.tar.gz", "file.bin"]);
        Assert.Equal("tar.gz", packed.Format);
        Assert.Equal(3, packed.Level);
        Assert.Equal("out.tar.gz", packed.Output);
        Assert.Equal("gz", CliCommandLine.Parse(["create", "-tgz", "file.bin"]).Format);

        Assert.Equal("tar.gz", CliCommandLine.Parse(["create", "-t", "tgz", "a"]).Format);
        Assert.Equal("tar.bz2", CliCommandLine.Parse(["create", "-t", "tbz2", "a"]).Format);
        Assert.Equal("tar.xz", CliCommandLine.NormalizeFormatAlias("txz"));
        var readOnlyXz = Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["create", "-t", "txz", "a"]));
        Assert.Contains("not available", readOnlyXz.Message);
        Assert.Equal("tar.zst", CliCommandLine.Parse(["create", "-t", "tzst", "a"]).Format);
        Assert.Equal("tar.lz", CliCommandLine.Parse(["create", "-t", "tlz", "a"]).Format);
        Assert.Equal("gz", CliCommandLine.Parse(["create", "-t", "gzip", "a"]).Format);
        Assert.Equal("bz2", CliCommandLine.Parse(["create", "-t", "bzip2", "a"]).Format);
        Assert.Equal("zst", CliCommandLine.Parse(["create", "-t", "zstd", "a"]).Format);
        Assert.Equal("lz", CliCommandLine.Parse(["create", "-t", "lzip", "a"]).Format);
        Assert.Equal("tar.zst", CliCommandLine.Parse(["create", "-t", "TAR.ZST", "a"]).Format);
        Assert.Null(CliCommandLine.Parse(["create", "a"]).Format);
        Assert.Equal("zip", CliCommandLine.Parse(["c", "-t", "ZIP", "a"]).Format);
    }

    [Fact]
    public void Parse_Create_ValidatesCombinations()
    {
        var headersNoPassword = Assert.Throws<CliUsageException>(() =>
            CliCommandLine.Parse(["create", "-t", "7z", "--encrypt-headers", "a"]));
        Assert.Contains("requires --password", headersNoPassword.Message);

        var headersNon7z = Assert.Throws<CliUsageException>(() =>
            CliCommandLine.Parse(["create", "-t", "zip", "-p", "pw", "--encrypt-headers", "a"]));
        Assert.Contains("only supported for 7z", headersNon7z.Message);

        var sfxNon7z = Assert.Throws<CliUsageException>(() =>
            CliCommandLine.Parse(["create", "-t", "zip", "--sfx", "a"]));
        Assert.Contains("require the 7z format", sfxNon7z.Message);

        var volumeNon7z = Assert.Throws<CliUsageException>(() =>
            CliCommandLine.Parse(["create", "-t", "zip", "-v", "10M", "a"]));
        Assert.Contains("volumes are only supported for 7z", volumeNon7z.Message);

        Assert.Null(CliCommandLine.Parse(["create", "a"]).Format);
        Assert.Equal(5, CliCommandLine.Parse(["create", "a"]).Level);

        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["create"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["create", "-t", "zip", "-t", "7z", "a"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["create", "-t", "rar", "a"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["create", "-t", "bogus", "a"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["create", "-mx", "0", "a"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["create", "-mx", "10", "a"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["create", "-mx", "fast", "a"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["create", "-mx"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["create", "-o"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["create", "-v", "1K", "a"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["create", "-v", "lots", "a"]));
    }

    [Fact]
    public void Parse_ExtractTestList_ValidateOptions()
    {
        var extract = CliCommandLine.Parse(
            ["x", "bundle.zip", "-o", "out", "-y", "-p", "pw", "--power", "high", "--json"]);
        Assert.Equal(CliCommandKind.Extract, extract.Command);
        Assert.Equal(["bundle.zip"], extract.Positionals);
        Assert.Equal("out", extract.Output);
        Assert.True(extract.Overwrite);
        Assert.Equal("pw", extract.Password);
        Assert.Equal(PowerMode.High, extract.PowerMode);
        Assert.True(extract.Json);

        var test = CliCommandLine.Parse(["t", "bundle.7z", "-p", "pw"]);
        Assert.Equal(CliCommandKind.Test, test.Command);
        Assert.Equal("pw", test.Password);

        var list = CliCommandLine.Parse(["l", "bundle.7z", "--power", "eco"]);
        Assert.Equal(CliCommandKind.List, list.Command);
        Assert.Equal(PowerMode.Eco, list.PowerMode);

        var formatOnList = Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["list", "--format", "zip", "a.zip"]));
        Assert.Contains("not valid for 'list'", formatOnList.Message);

        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["extract"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["extract", "a.zip", "b.zip"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["extract", "a.zip", "--solid"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["test", "a.zip", "-o", "dir"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["test", "a.zip", "-y"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["list", "a.zip", "--bogus"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["extract", "a.zip", "--power", "turbo"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["extract", "a.zip", "-p", "-leading-dash"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["extract", "a.zip", "-o"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["list"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["test", "a.zip", "--sfx"]));
    }

    [Fact]
    public void Parse_DoubleDash_TreatsFollowingTokensAsPaths()
    {
        var invocation = CliCommandLine.Parse(["extract", "--", "-weird.zip"]);

        Assert.Equal(["-weird.zip"], invocation.Positionals);
        Assert.Null(invocation.Output);

        var inlinePassword = CliCommandLine.Parse(["extract", "-p=-secret", "a.7z"]);
        Assert.Equal("-secret", inlinePassword.Password);
    }

    [Fact]
    public void Parse_Hash_DefaultsAndAlgorithms()
    {
        var defaults = CliCommandLine.Parse(["hash", "a.txt", "b.txt"]);
        Assert.Equal(CliCommandKind.Hash, defaults.Command);
        Assert.Equal(["crc32", "sha256", "blake3"], defaults.Algorithms);
        Assert.Equal(["a.txt", "b.txt"], defaults.Positionals);

        var alias = CliCommandLine.Parse(["checksum", "-a", "sha256,blake3", "--json", "a.txt"]);
        Assert.Equal(CliCommandKind.Hash, alias.Command);
        Assert.Equal(["sha256", "blake3"], alias.Algorithms);
        Assert.True(alias.Json);

        var repeats = CliCommandLine.Parse(["h", "-a", "SHA-256", "-a", "sha256", "-a", "CRC-32", "a.txt"]);
        Assert.Equal(CliCommandKind.Hash, repeats.Command);
        Assert.Equal(["sha256", "crc32"], repeats.Algorithms);

        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["hash"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["hash", "-a", "md5", "a.txt"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["hash", "--level", "5", "a.txt"]));
    }

    [Fact]
    public void Parse_Bench_FormatsLevelAndSize()
    {
        var defaults = CliCommandLine.Parse(["bench"]);
        Assert.Equal(CliCommandKind.Bench, defaults.Command);
        Assert.Empty(defaults.Formats);
        Assert.Equal(5, defaults.Level);
        Assert.Equal(4 * 1024 * 1024, defaults.BenchmarkSizeBytes);

        var configured = CliCommandLine.Parse(["benchmark", "-t", "7z,zip", "-t", "tar.zst", "-t", "zip", "-mx", "7", "--size", "1M", "--json"]);
        Assert.Equal(CliCommandKind.Bench, configured.Command);
        Assert.Equal(["7z", "zip", "tar.zst"], configured.Formats);
        Assert.Equal(7, configured.Level);
        Assert.Equal(1024 * 1024, configured.BenchmarkSizeBytes);
        Assert.True(configured.Json);

        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["bench", "file.txt"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["bench", "-t", "xz"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["bench", "--size", "32K"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["bench", "--size", "1T"]));
        Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["bench", "--power", "high"]));
    }

    [Fact]
    public void Parse_UnknownCommandAndOption_Throw()
    {
        var command = Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["frobnicate"]));
        Assert.Contains("Unknown command", command.Message);

        var option = Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["list", "a.zip", "--wat"]));
        Assert.Contains("Unknown option", option.Message);

        var shortOption = Assert.Throws<CliUsageException>(() => CliCommandLine.Parse(["list", "a.zip", "-q"]));
        Assert.Contains("Unknown option", shortOption.Message);
    }

    [Theory]
    [InlineData("64M", 64L * 1024 * 1024)]
    [InlineData("64m", 64L * 1024 * 1024)]
    [InlineData("64MB", 64L * 1024 * 1024)]
    [InlineData("1.5G", 1610612736L)]
    [InlineData("512KiB", 512L * 1024)]
    [InlineData("1024", 1024L)]
    [InlineData(" 2 K ", 2048L)]
    public void ParseByteSize_AcceptsUnits(string text, long expected)
    {
        Assert.Equal(expected, CliCommandLine.ParseByteSize(text, 1, long.MaxValue / 2, "size"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("10X")]
    [InlineData("-5M")]
    [InlineData("1.2.3M")]
    public void ParseByteSize_RejectsMalformedValues(string text)
    {
        Assert.Throws<CliUsageException>(() => CliCommandLine.ParseByteSize(text, 1, long.MaxValue / 2, "size"));
    }

    [Fact]
    public void ParseByteSize_EnforcesRange()
    {
        var low = Assert.Throws<CliUsageException>(() => CliCommandLine.ParseByteSize("1K", 16 * 1024, 1024 * 1024, "volume size"));
        Assert.Contains("must be between", low.Message);
        Assert.Throws<CliUsageException>(() => CliCommandLine.ParseByteSize("2M", 16 * 1024, 1024 * 1024, "volume size"));
    }

    [Theory]
    [InlineData("bundle.7z", "bundle")]
    [InlineData("bundle.zip", "bundle")]
    [InlineData("bundle.tar.gz", "bundle")]
    [InlineData("bundle.tgz", "bundle")]
    [InlineData("bundle.tar.bz2", "bundle")]
    [InlineData("bundle.tar.zst", "bundle")]
    [InlineData("bundle.tar.lz", "bundle")]
    [InlineData("bundle.7z.001", "bundle")]
    [InlineData("bundle.exe", "bundle")]
    [InlineData("bundle.exe.001", "bundle")]
    [InlineData("notes.txt.gz", "notes.txt")]
    [InlineData("noext", "noext")]
    public void DefaultExtractDirectory_StripsArchiveSuffixes(string archiveName, string expectedFolder)
    {
        var result = CliRunner.DefaultExtractDirectory(Path.Combine(@"C:\Archives", archiveName));

        Assert.Equal(expectedFolder, Path.GetFileName(result));
        Assert.Equal(Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, expectedFolder)), Path.GetFullPath(result));
    }

    [Fact]
    public void Help_ContainsEveryCommand()
    {
        var general = CliHelp.General("1.2.3");
        Assert.Contains("NullZip CLI 1.2.3", general);
        foreach (var phrase in new[] { "create", "extract", "test", "list", "hash", "bench", "version", "help" })
        {
            Assert.Contains(phrase, general);
            Assert.False(string.IsNullOrWhiteSpace(CliHelp.ForTopic(phrase)));
        }

        Assert.Throws<CliUsageException>(() => CliHelp.ForTopic("nope"));
    }
}

public sealed class CliRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NullZipCliTests", Guid.NewGuid().ToString("N"));
    private readonly ArchiveEngine _engine = new();

    public CliRunnerTests()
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

    private async Task<(int Code, string Out, string Err)> InvokeAsync(
        string[] args,
        CancellationToken token = default,
        bool interactive = false)
    {
        var invocation = CliCommandLine.Parse(args);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var runner = new CliRunner(_engine);
        var code = await runner.RunAsync(invocation, output, error, token, interactive);
        return (code, output.ToString(), error.ToString());
    }

    private static string CreateTextFile(string path, string text)
    {
        File.WriteAllText(path, text);
        return path;
    }

    private static byte[] CreateBinaryFile(string path, int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 37 + (i >> 4)) & 0xFF);
        }
        File.WriteAllBytes(path, bytes);
        return bytes;
    }

    [Fact]
    public async Task Create_List_Test_Extract_AndHash_RoundTrip()
    {
        var hello = Path.Combine(_root, "hello.txt");
        var data = Path.Combine(_root, "data.bin");
        var helloText = string.Concat(Enumerable.Repeat("NullZip CLI round trip line.\n", 128));
        CreateTextFile(hello, helloText);
        var dataBytes = CreateBinaryFile(data, 8192);
        var archive = Path.Combine(_root, "bundle.zip");

        // Create with visible progress.
        var create = await InvokeAsync(["create", "-t", "zip", "-mx", "6", "-o", archive, hello, data]);
        Assert.Equal(0, create.Code);
        Assert.True(File.Exists(archive));
        Assert.Contains("Created", create.Out);
        Assert.Contains("ZIP", create.Out);
        Assert.Contains("Compressing", create.Err);
        Assert.DoesNotContain("Error:", create.Err);
        var progressLines = create.Err.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(progressLines);
        Assert.Equal(progressLines.Length, progressLines.Distinct(StringComparer.Ordinal).Count());

        // Quiet mode suppresses everything on success.
        var quiet = await InvokeAsync(["create", "--quiet", "-t", "zip", "-o", archive, hello, data]);
        Assert.Equal(0, quiet.Code);
        Assert.Equal(string.Empty, quiet.Out);
        Assert.Equal(string.Empty, quiet.Err);

        // JSON create emits only a JSON document on stdout.
        var archive2 = Path.Combine(_root, "bundle2.zip");
        var jsonCreate = await InvokeAsync(["create", "-t", "zip", "--json", "-o", archive2, hello]);
        Assert.Equal(0, jsonCreate.Code);
        Assert.Equal(string.Empty, jsonCreate.Err);
        using (var document = JsonDocument.Parse(jsonCreate.Out))
        {
            Assert.True(document.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal(archive2, document.RootElement.GetProperty("outputPath").GetString());
            Assert.True(document.RootElement.GetProperty("outputBytes").GetInt64() > 0);
            Assert.Equal(helloText.Length, document.RootElement.GetProperty("inputBytes").GetInt64());
        }

        // List: human-readable and JSON.
        var list = await InvokeAsync(["list", archive]);
        Assert.Equal(0, list.Code);
        Assert.Contains("Archive:", list.Out);
        Assert.Contains("Format:", list.Out);
        Assert.Contains("hello.txt", list.Out);
        Assert.Contains("data.bin", list.Out);

        var listJson = await InvokeAsync(["list", archive, "--json"]);
        Assert.Equal(0, listJson.Code);
        using (var document = JsonDocument.Parse(listJson.Out))
        {
            Assert.Equal("zip", document.RootElement.GetProperty("formatId").GetString());
            Assert.Equal(2, document.RootElement.GetProperty("entryCount").GetInt32());
            Assert.Equal(2, document.RootElement.GetProperty("entries").GetArrayLength());
            var names = document.RootElement.GetProperty("entries").EnumerateArray()
                .Select(entry => entry.GetProperty("key").GetString())
                .ToList();
            Assert.Contains("hello.txt", names);
            Assert.Contains("data.bin", names);
        }

        // Test: human-readable and JSON.
        var test = await InvokeAsync(["test", archive]);
        Assert.Equal(0, test.Code);
        Assert.Contains("OK:", test.Out);
        Assert.Contains("Testing", test.Err);

        var testJson = await InvokeAsync(["test", archive, "--json"]);
        Assert.Equal(0, testJson.Code);
        using (var document = JsonDocument.Parse(testJson.Out))
        {
            Assert.Equal("result", document.RootElement.GetProperty("type").GetString());
            Assert.True(document.RootElement.GetProperty("success").GetBoolean());
        }

        var testQuiet = await InvokeAsync(["test", archive, "--quiet"]);
        Assert.Equal(0, testQuiet.Code);
        Assert.Equal(string.Empty, testQuiet.Out);
        Assert.Equal(string.Empty, testQuiet.Err);

        // Extract: first pass writes files, second skips them, -y overwrites.
        var outDir = Path.Combine(_root, "extracted");
        var extract = await InvokeAsync(["extract", archive, "-o", outDir]);
        Assert.Equal(0, extract.Code);
        Assert.Contains("Extracted 2 entries", extract.Out);
        Assert.Equal(helloText, await File.ReadAllTextAsync(Path.Combine(outDir, "hello.txt")));
        Assert.Equal(dataBytes, await File.ReadAllBytesAsync(Path.Combine(outDir, "data.bin")));

        var again = await InvokeAsync(["extract", archive, "-o", outDir]);
        Assert.Equal(0, again.Code);
        Assert.Contains("2 existing files skipped", again.Out);

        await File.WriteAllTextAsync(Path.Combine(outDir, "hello.txt"), "stale");
        var forced = await InvokeAsync(["extract", archive, "-o", outDir, "-y"]);
        Assert.Equal(0, forced.Code);
        Assert.DoesNotContain("skipped", forced.Out);
        Assert.Equal(helloText, await File.ReadAllTextAsync(Path.Combine(outDir, "hello.txt")));

        var outDir2 = Path.Combine(_root, "extracted-json");
        var extractJson = await InvokeAsync(["--json", "extract", archive, "-o", outDir2]);
        Assert.Equal(0, extractJson.Code);
        using (var document = JsonDocument.Parse(extractJson.Out))
        {
            Assert.True(document.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal(outDir2, document.RootElement.GetProperty("outputPath").GetString());
            Assert.Equal(2, document.RootElement.GetProperty("entries").GetInt32());
        }

        // Hash: defaults, JSON, explicit algorithms.
        var expected = ChecksumService.Compute(await File.ReadAllBytesAsync(hello), ChecksumCatalog.DefaultSelection);
        Assert.Equal(3, expected.Count);

        var hashJson = await InvokeAsync(["hash", hello, "--json"]);
        Assert.Equal(0, hashJson.Code);
        using (var document = JsonDocument.Parse(hashJson.Out))
        {
            var file = document.RootElement.GetProperty("files")[0];
            Assert.Equal(hello, file.GetProperty("path").GetString());
            Assert.Equal("hello.txt", file.GetProperty("name").GetString());
            Assert.Equal(helloText.Length, file.GetProperty("size").GetInt64());
            var algorithms = file.GetProperty("algorithms").EnumerateArray()
                .ToDictionary(a => a.GetProperty("id").GetString()!, a => a.GetProperty("hex").GetString()!);
            Assert.Equal(3, algorithms.Count);
            foreach (var digest in expected)
            {
                Assert.Equal(digest.Hex, algorithms[digest.Definition.Id]);
            }
        }

        var expectedSha = expected.Single(d => d.Definition.Id == "sha256");
        var single = await InvokeAsync(["hash", "-a", "sha256", hello]);
        Assert.Equal(0, single.Code);
        Assert.Equal($"{expectedSha.Hex}  {hello}", single.Out.TrimEnd('\r', '\n'));

        var multi = await InvokeAsync(["hash", "-a", "sha256,blake3", hello]);
        Assert.Equal(0, multi.Code);
        Assert.Contains("SHA-256", multi.Out);
        Assert.Contains("BLAKE3", multi.Out);
        Assert.Contains(expectedSha.Hex, multi.Out);
    }

    [Fact]
    public async Task EncryptedSevenZip_RequiresCorrectPassword_AndMapsFailures()
    {
        var hello = Path.Combine(_root, "hello.txt");
        var helloText = "classified NullZip payload\n";
        CreateTextFile(hello, helloText);
        var archive = Path.Combine(_root, "secret.7z");

        var create = await InvokeAsync(
            ["create", "-t", "7z", "-p", "s3cret", "--encrypt-headers", "--no-solid", "-o", archive, hello]);
        Assert.Equal(0, create.Code);
        Assert.True(File.Exists(archive));

        var listNoPassword = await InvokeAsync(["list", archive]);
        Assert.Equal(1, listNoPassword.Code);
        Assert.Equal(string.Empty, listNoPassword.Out);
        Assert.Contains("encrypted, or the password is incorrect", listNoPassword.Err, StringComparison.OrdinalIgnoreCase);

        var listWrong = await InvokeAsync(["list", archive, "-p", "wrong", "--json"]);
        Assert.Equal(1, listWrong.Code);
        using (var document = JsonDocument.Parse(listWrong.Out))
        {
            Assert.False(document.RootElement.GetProperty("success").GetBoolean());
            Assert.Contains("password", document.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        var listOk = await InvokeAsync(["list", archive, "-p", "s3cret", "--json"]);
        Assert.Equal(0, listOk.Code);
        using (var document = JsonDocument.Parse(listOk.Out))
        {
            Assert.True(document.RootElement.GetProperty("isEncrypted").GetBoolean());
            Assert.Equal(1, document.RootElement.GetProperty("entryCount").GetInt32());
            Assert.Equal("hello.txt", document.RootElement.GetProperty("entries")[0].GetProperty("key").GetString());
        }

        var testWrong = await InvokeAsync(["test", archive, "-p", "wrong"]);
        Assert.Equal(1, testWrong.Code);
        Assert.Contains("Error:", testWrong.Err);

        var testOk = await InvokeAsync(["test", archive, "-p", "s3cret"]);
        Assert.Equal(0, testOk.Code);
        Assert.Contains("OK:", testOk.Out);

        var badOut = Path.Combine(_root, "bad-out");
        var extractWrong = await InvokeAsync(["extract", archive, "-p", "wrong", "-o", badOut]);
        Assert.Equal(1, extractWrong.Code);
        Assert.False(Directory.Exists(badOut) && Directory.EnumerateFiles(badOut, "*", SearchOption.AllDirectories).Any());

        var goodOut = Path.Combine(_root, "good-out");
        var extractOk = await InvokeAsync(["extract", archive, "-p", "s3cret", "-o", goodOut, "--json"]);
        Assert.Equal(0, extractOk.Code);
        using (var document = JsonDocument.Parse(extractOk.Out))
        {
            Assert.True(document.RootElement.GetProperty("success").GetBoolean());
        }
        Assert.Equal(helloText, await File.ReadAllTextAsync(Path.Combine(goodOut, "hello.txt")));
    }

    [Fact]
    public async Task Create_NewFormats_AndSingleFileValidation()
    {
        var hello = Path.Combine(_root, "hello.txt");
        var helloText = string.Concat(Enumerable.Repeat("NullZip formats through the CLI.\n", 64));
        CreateTextFile(hello, helloText);
        var data = CreateBinaryFile(Path.Combine(_root, "data.bin"), 4096);
        var dataPath = Path.Combine(_root, "data.bin");

        // Folder into TAR.ZST.
        var folder = Path.Combine(_root, "folder");
        Directory.CreateDirectory(Path.Combine(folder, "inner"));
        CreateTextFile(Path.Combine(folder, "inner", "note.txt"), "inside folder");
        var tarZst = Path.Combine(_root, "folder.tar.zst");
        var createTarZst = await InvokeAsync(["create", "-t", "tar.zst", "-mx", "4", "-o", tarZst, folder]);
        Assert.Equal(0, createTarZst.Code);
        Assert.True(File.Exists(tarZst));
        Assert.Equal(0, (await InvokeAsync(["test", tarZst])).Code);
        var listTarZst = await InvokeAsync(["list", tarZst]);
        Assert.Equal(0, listTarZst.Code);
        Assert.Contains("note.txt", listTarZst.Out);
        var outTarZst = Path.Combine(_root, "out-tar-zst");
        Assert.Equal(0, (await InvokeAsync(["extract", tarZst, "-o", outTarZst])).Code);
        Assert.Equal("inside folder", await File.ReadAllTextAsync(Directory.GetFiles(outTarZst, "note.txt", SearchOption.AllDirectories).Single()));

        // Single-file Zstandard.
        var zst = Path.Combine(_root, "hello.txt.zst");
        var createZst = await InvokeAsync(["create", "-t", "zst", "-mx", "3", "-o", zst, hello]);
        Assert.Equal(0, createZst.Code);
        Assert.Equal(0, (await InvokeAsync(["test", zst])).Code);
        var listZst = await InvokeAsync(["list", zst]);
        Assert.Equal(0, listZst.Code);
        Assert.Contains("hello.txt", listZst.Out);
        var outZst = Path.Combine(_root, "out-zst");
        Assert.Equal(0, (await InvokeAsync(["extract", zst, "-o", outZst])).Code);
        Assert.Equal(helloText, await File.ReadAllTextAsync(Path.Combine(outZst, "hello.txt")));

        // Single-file formats reject folders and multiple sources with a usage error.
        var gzFolder = Path.Combine(_root, "folder.gz");
        var folderFailure = await InvokeAsync(["create", "-t", "gz", "-o", gzFolder, folder]);
        Assert.Equal(2, folderFailure.Code);
        Assert.Contains("stores exactly one file", folderFailure.Err);
        Assert.Contains("tar.gz", folderFailure.Err);
        Assert.False(File.Exists(gzFolder));

        var bz2Multiple = Path.Combine(_root, "multi.bz2");
        var multiFailure = await InvokeAsync(["create", "-t", "bz2", "-o", bz2Multiple, hello, dataPath]);
        Assert.Equal(2, multiFailure.Code);
        Assert.Contains("stores exactly one file", multiFailure.Err);
        Assert.False(File.Exists(bz2Multiple));

        // Single-file GZip works.
        var gz = Path.Combine(_root, "hello.txt.gz");
        Assert.Equal(0, (await InvokeAsync(["create", "-t", "gz", "-o", gz, hello])).Code);
        var outGz = Path.Combine(_root, "out-gz");
        Assert.Equal(0, (await InvokeAsync(["extract", gz, "-o", outGz])).Code);
        Assert.Equal(helloText, await File.ReadAllTextAsync(Path.Combine(outGz, "hello.txt")));

        // Output extension inference, including .exe refusal and read-only formats.
        var inferred = Path.Combine(_root, "inferred.tar.gz");
        Assert.Equal(0, (await InvokeAsync(["create", "-o", inferred, folder])).Code);
        Assert.True(File.Exists(inferred));

        var exeTarget = Path.Combine(_root, "tool.exe");
        var exeFailure = await InvokeAsync(["create", "-o", exeTarget, hello]);
        Assert.Equal(2, exeFailure.Code);
        Assert.Contains("self-extracting", exeFailure.Err, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(exeTarget));

        var xzTarget = Path.Combine(_root, "out.xz");
        var xzFailure = await InvokeAsync(["create", "-o", xzTarget, hello]);
        Assert.Equal(2, xzFailure.Code);
        Assert.Contains("not available", xzFailure.Err, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(xzTarget));

        // Missing sources are operational failures, not usage errors.
        var missingTarget = Path.Combine(_root, "missing.zip");
        var missing = await InvokeAsync(["create", "-t", "zip", "-o", missingTarget, Path.Combine(_root, "nope.txt")]);
        Assert.Equal(1, missing.Code);
        Assert.Contains("Source not found", missing.Err);
        Assert.False(File.Exists(missingTarget));

        var missingArchive = await InvokeAsync(["list", Path.Combine(_root, "nope.zip")]);
        Assert.Equal(1, missingArchive.Code);
        Assert.Equal(string.Empty, missingArchive.Out);
        Assert.Contains("Error:", missingArchive.Err);
    }

    [Fact]
    public async Task Extract_ToDefaultFolder_UsesArchiveStem()
    {
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        var hello = CreateTextFile(Path.Combine(source, "hello.txt"), "default destination");
        var work = Path.Combine(_root, "work");
        Directory.CreateDirectory(work);
        var archive = Path.Combine(work, "sample.bundle.tar.zst");
        Assert.Equal(0, (await InvokeAsync(["create", "-t", "tar.zst", "-o", archive, source])).Code);

        var previous = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = work;
            var extract = await InvokeAsync(["extract", archive]);
            Assert.Equal(0, extract.Code);
            Assert.Contains(Path.Combine(work, "sample.bundle"), extract.Out);
            var extracted = Path.Combine(work, "sample.bundle", "source", "hello.txt");
            Assert.True(File.Exists(extracted));
            Assert.Equal("default destination", await File.ReadAllTextAsync(extracted));
        }
        finally
        {
            Environment.CurrentDirectory = previous;
        }
    }

    [Fact]
    public async Task Bench_ReportsVerifiedJsonAndTextResults()
    {
        var json = await InvokeAsync(["bench", "-t", "gz,zst", "-mx", "2", "--size", "64K", "--json"]);
        Assert.Equal(0, json.Code);
        Assert.Equal(string.Empty, json.Err);
        using (var document = JsonDocument.Parse(json.Out))
        {
            Assert.Equal(65536, document.RootElement.GetProperty("dataSizeBytes").GetInt32());
            Assert.Equal(2, document.RootElement.GetProperty("level").GetInt32());
            var results = document.RootElement.GetProperty("results");
            Assert.Equal(2, results.GetArrayLength());
            foreach (var result in results.EnumerateArray())
            {
                Assert.True(result.GetProperty("verified").GetBoolean());
                Assert.Equal(2, result.GetProperty("level").GetInt32());
                Assert.True(result.GetProperty("outputBytes").GetInt64() > 0);
                Assert.True(result.GetProperty("encodeMegabytesPerSecond").GetDouble() > 0);
                Assert.True(result.GetProperty("decodeMegabytesPerSecond").GetDouble() > 0);
            }
        }

        var text = await InvokeAsync(["bench", "-t", "tar", "--size", "64K", "-mx", "1"]);
        Assert.Equal(0, text.Code);
        Assert.Contains("Synthetic benchmark", text.Out);
        Assert.Contains("TAR", text.Out);
        Assert.Contains("TAR level 1 complete", text.Err);
    }

    [Fact]
    public async Task VersionAndHelp_WriteToOutput()
    {
        var version = await InvokeAsync(["version"]);
        Assert.Equal(0, version.Code);
        Assert.Contains("NullZip CLI", version.Out);
        Assert.Equal(string.Empty, version.Err);

        var json = await InvokeAsync(["--json", "version"]);
        Assert.Equal(0, json.Code);
        using (var document = JsonDocument.Parse(json.Out))
        {
            Assert.Equal("NullZip CLI", document.RootElement.GetProperty("name").GetString());
            Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("version").GetString()));
        }

        var help = await InvokeAsync(["help"]);
        Assert.Equal(0, help.Code);
        Assert.Contains("Usage:", help.Out);
        Assert.Contains("bench", help.Out);

        var topic = await InvokeAsync(["extract", "--help"]);
        Assert.Equal(0, topic.Code);
        Assert.Contains("NullZip.Cli extract", topic.Out);

        var missingSource = await InvokeAsync(["create", "-t", "zip", "-o", Path.Combine(_root, "missing.zip"), Path.Combine(_root, "nope.txt")]);
        Assert.Equal(1, missingSource.Code);
        Assert.Contains("Error:", missingSource.Err);
    }

    [Fact]
    public async Task CancelledRun_Returns130_AndLeavesNoOutput()
    {
        var hello = Path.Combine(_root, "hello.txt");
        CreateTextFile(hello, string.Concat(Enumerable.Repeat("cancel me\n", 512)));
        var archive = Path.Combine(_root, "cancel.zip");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await InvokeAsync(["create", "-t", "zip", "-o", archive, hello], cts.Token);

        Assert.Equal(130, result.Code);
        Assert.Contains("Cancelled", result.Err);
        Assert.False(File.Exists(archive));
    }
}

public sealed class CliProcessTests
{
    [Fact]
    public async Task CliExe_ReportsVersionHelpAndUsageErrors()
    {
        var exe = LocateCli();

        var version = await RunAsync(exe, "version", "--json");
        Assert.Equal(0, version.ExitCode);
        using (var document = JsonDocument.Parse(version.Output))
        {
            Assert.Equal("NullZip CLI", document.RootElement.GetProperty("name").GetString());
            Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("version").GetString()));
        }

        var leading = await RunAsync(exe, "--json", "version");
        Assert.Equal(0, leading.ExitCode);
        using (JsonDocument.Parse(leading.Output))
        {
        }

        var help = await RunAsync(exe, "help", "create");
        Assert.Equal(0, help.ExitCode);
        Assert.Contains("NullZip.Cli create", help.Output);

        var unknown = await RunAsync(exe, "frobnicate");
        Assert.Equal(2, unknown.ExitCode);
        Assert.Contains("Unknown command", unknown.Error);
        Assert.Contains("NullZip.Cli help", unknown.Error);

        var badOption = await RunAsync(exe, "extract", "--bogus", "a.zip");
        Assert.Equal(2, badOption.ExitCode);
        Assert.Contains("Unknown option", badOption.Error);

        var jsonError = await RunAsync(exe, "--json", "frobnicate");
        Assert.Equal(2, jsonError.ExitCode);
        Assert.Equal(string.Empty, jsonError.Error);
        using (var document = JsonDocument.Parse(jsonError.Output))
        {
            Assert.False(document.RootElement.GetProperty("success").GetBoolean());
            Assert.Contains("Unknown command", document.RootElement.GetProperty("error").GetString());
        }
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(string exe, params string[] args)
    {
        var startInfo = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(exe)!
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)!;
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        var exitTask = process.WaitForExitAsync();
        if (await Task.WhenAny(exitTask, Task.Delay(30_000)) != exitTask)
        {
            process.Kill(entireProcessTree: true);
            await exitTask;
            Assert.Fail("NullZip.Cli.exe did not exit in time.");
        }

        return (process.ExitCode, await outputTask, await errorTask);
    }

    private static string LocateCli()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && directory is not null; i++, directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "NullZip.slnx")) &&
                !File.Exists(Path.Combine(directory.FullName, "NullZip.sln")))
            {
                continue;
            }

            var configuration = AppContext.BaseDirectory.Contains(
                $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase)
                ? "Release"
                : "Debug";

            string[] candidates =
            [
                Path.Combine(directory.FullName, "src", "NullZip.Cli", "bin", configuration, "net10.0", "NullZip.Cli.exe"),
                Path.Combine(directory.FullName, "src", "NullZip.Cli", "bin", configuration, "net10.0", "win-x64", "NullZip.Cli.exe"),
                Path.Combine(AppContext.BaseDirectory, "NullZip.Cli.exe")
            ];

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            Assert.Fail("NullZip.Cli.exe was not found. Build the solution before running the tests.");
        }

        Assert.Fail("Could not locate the repository root (NullZip.slnx).");
        return string.Empty;
    }
}
