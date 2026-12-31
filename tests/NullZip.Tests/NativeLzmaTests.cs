using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using NullZip.Core.Engine;
using NullZip.Core.Engine.Native;
using NullZip.Core.Engine.SevenZip;
using SharpCompress.Common;

namespace NullZip.Tests;

public sealed class NativeLzmaTests : IDisposable
{
    private const string EmptyHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
    private const string XzCheckHash = "f3550264651699a635f524f20afa92657dd0abaaa7b83cf1abb121b5157125a7";
    private const string SampleXzHash = "bb0831a9d726454921063c0fbdaca1140cd006e2345b3ec84765d928762f80fc";
    private const string LZipAHash = "4e8d9802123219457ae4ac37d26bcb88ecab4a347560904b8fda99a0b701795c";
    private const string LZipBHash = "785b0751fc2c53dc14a4ce3d800e69ef9ce1009eb327ccf458afe09c242c26c9";
    private const string LZipMultiHash = "8c577249ecb41f82c9cacffb92a7b9010096ba184e4d5a764ed58ea34effdd34";
    private const string FilteredDataHash = "59ae066081a93c19b7194763c40a6118dab5b13a4c0c5f1bd80b44a76863a128";

    private const string RawPayload =
        "NullZip native raw LZMA test payload.\n";

    private const string RawLzma1Base64 =
        "ACcdSZhaNVpYc/znBYYYLWxv4PIupDLu1b6SiWQ98xpwuUNiz99Ol/J7TvVd1///xGIAAA==";

    private const string RawLzma2Base64 =
        "4AEvAC5dACcdSZhaNVpYc/znBYYYLWxv4PIupDLu1b6SiWQ98xpwuUNiz99Ol/J7TnaQAAAA";

    private static readonly byte[] Lzma1Properties = [0x5D, 0x00, 0x00, 0x04, 0x00];
    private static readonly byte[] Lzma2Properties = [0x10]; // 1 MiB dictionary

    private readonly string _root = Path.Combine(Path.GetTempPath(), "NullZipNativeLzmaTests", Guid.NewGuid().ToString("N"));

    public NativeLzmaTests()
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
    public void Environment_Disable_Parser_Recognizes_Only_Explicit_Off_Values()
    {
        Assert.False(NativeLzma.IsDisabledEnvironmentValue(null));
        Assert.False(NativeLzma.IsDisabledEnvironmentValue(string.Empty));
        Assert.False(NativeLzma.IsDisabledEnvironmentValue("   "));
        Assert.False(NativeLzma.IsDisabledEnvironmentValue("0"));
        Assert.False(NativeLzma.IsDisabledEnvironmentValue(" 0 "));
        Assert.False(NativeLzma.IsDisabledEnvironmentValue("false"));
        Assert.False(NativeLzma.IsDisabledEnvironmentValue(" FALSE "));
        Assert.True(NativeLzma.IsDisabledEnvironmentValue("1"));
        Assert.True(NativeLzma.IsDisabledEnvironmentValue("true"));
        Assert.True(NativeLzma.IsDisabledEnvironmentValue("yes"));
    }

    [Fact]
    public void Native_Library_And_Embedded_Payload_Are_Available()
    {
        Assert.True(OperatingSystem.IsWindows());
        Assert.NotNull(NativeLzma.Api);
        Assert.True(NativeLzma.IsAvailable);
        Assert.InRange(NativeLzma.DictionaryLimit, 64L << 20, 1L << 30);
        Assert.InRange(NativeLzma.ContainerMemoryLimit, 256UL << 20, 4UL << 30);

        var rid = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "win-x64",
            Architecture.Arm64 => "win-arm64",
            _ => throw new InvalidOperationException("Unsupported test architecture.")
        };
        foreach (var embeddedRid in new[] { "win-x64", "win-arm64" })
        {
            using var resource = typeof(NativeLzma).Assembly.GetManifestResourceStream(
                $"NullZip.Core.Native.{embeddedRid}.NullZip.Lzma.dll");
            Assert.NotNull(resource);
            Assert.True(resource!.Length > 300_000, $"Unexpected native payload length for {embeddedRid}: {resource.Length}");
        }

        using var current = typeof(NativeLzma).Assembly.GetManifestResourceStream(
            $"NullZip.Core.Native.{rid}.NullZip.Lzma.dll");
        Assert.NotNull(current);
        Assert.True(current!.Length > 300_000, $"Unexpected native payload length: {current.Length}");
    }

    [Fact]
    public void Raw_Property_Parser_Validates_Lzma1_And_Lzma2_Properties()
    {
        Assert.True(NativeLzmaStream.TryParseRawProperties(
            Lzma1Properties, isLzma2: false, out var dictionary, out var lc, out var lp, out var pb));
        Assert.Equal(262_144u, dictionary);
        Assert.Equal(3u, lc);
        Assert.Equal(0u, lp);
        Assert.Equal(2u, pb);

        Assert.True(NativeLzmaStream.TryParseRawProperties(
            [0x10], isLzma2: true, out dictionary, out _, out _, out _));
        Assert.Equal(1u << 20, dictionary);

        Assert.True(NativeLzmaStream.TryParseRawProperties(
            [0x00], isLzma2: true, out dictionary, out _, out _, out _));
        Assert.Equal(4_096u, dictionary);

        Assert.True(NativeLzmaStream.TryParseRawProperties(
            [40], isLzma2: true, out dictionary, out _, out _, out _));
        Assert.Equal(uint.MaxValue, dictionary);

        Assert.False(NativeLzmaStream.TryParseRawProperties(null, isLzma2: false, out _, out _, out _, out _));
        Assert.False(NativeLzmaStream.TryParseRawProperties([0x5D, 0, 0, 4], isLzma2: false, out _, out _, out _, out _));
        Assert.False(NativeLzmaStream.TryParseRawProperties([225, 0, 0, 4, 0], isLzma2: false, out _, out _, out _, out _));
        Assert.False(NativeLzmaStream.TryParseRawProperties([224, 0, 0, 4, 0], isLzma2: false, out _, out _, out _, out _));
        Assert.False(NativeLzmaStream.TryParseRawProperties([37, 0, 0, 4, 0], isLzma2: false, out _, out _, out _, out _));
        Assert.False(NativeLzmaStream.TryParseRawProperties([41], isLzma2: true, out _, out _, out _, out _));
        Assert.False(NativeLzmaStream.TryParseRawProperties([0x10, 0x00], isLzma2: true, out _, out _, out _, out _));

        var api = NativeLzma.Api!;
        using var input = new MemoryStream([1, 2, 3, 4]);
        Assert.False(NativeLzmaStream.TryCreateRaw(api, [0x5D, 0, 0, 0, 0], null, input, 4, 0, isLzma2: false, leaveOpen: false, out _));
        Assert.False(NativeLzmaStream.TryCreateRaw(api, [40], null, input, 4, 0, isLzma2: true, leaveOpen: false, out _));
        Assert.False(NativeLzmaStream.TryCreateRaw(api, [0x5D, 0xFF, 0xFF, 0xFF, 0x7F], null, input, 4, 0, isLzma2: false, leaveOpen: false, out _));
        Assert.False(NativeLzmaStream.TryCreateRaw(api, [0x10], [NativeLzmaRawFilter.Delta(null)], input, 4, 0, isLzma2: true, leaveOpen: false, out _));
        Assert.False(NativeLzmaStream.TryCreateRaw(api, [0x10], [NativeLzmaRawFilter.Bcj(0x99)], input, 4, 0, isLzma2: true, leaveOpen: false, out _));

        var fourDeltas = Enumerable.Repeat(NativeLzmaRawFilter.Delta([0]), NativeLzmaFilter.MaxFilters).ToArray();
        Assert.False(NativeLzmaStream.TryCreateRaw(api, [0x10], fourDeltas, input, 4, 0, isLzma2: true, leaveOpen: false, out _));

        Assert.True(NativeLzmaRawFilter.IsSupportedBcjFilterId(NativeLzmaFilter.X86));
        Assert.True(NativeLzmaRawFilter.IsSupportedBcjFilterId(NativeLzmaFilter.Arm64));
        Assert.True(NativeLzmaRawFilter.IsSupportedBcjFilterId(NativeLzmaFilter.RiscV));
        Assert.False(NativeLzmaRawFilter.IsSupportedBcjFilterId(0));
        Assert.False(NativeLzmaRawFilter.IsSupportedBcjFilterId(NativeLzmaFilter.RiscV + 1));
    }

    [Fact]
    public void Native_Raw_Lzma2_Stream_Decodes_Byte_For_Byte()
    {
        AssertRawDecode(Lzma2Properties, Convert.FromBase64String(RawLzma2Base64), isLzma2: true);
    }

    [Fact]
    public void Native_Raw_Lzma1_Stream_Decodes_Byte_For_Byte()
    {
        AssertRawDecode(Lzma1Properties, Convert.FromBase64String(RawLzma1Base64), isLzma2: false);
    }

    [Fact]
    public void Native_Raw_Stream_Rejects_Malformed_Input_And_Empty_Stream_Bounds()
    {
        var lzma2 = Convert.FromBase64String(RawLzma2Base64);
        var lzma1 = Convert.FromBase64String(RawLzma1Base64);
        var expectedLength = Encoding.UTF8.GetByteCount(string.Concat(Enumerable.Repeat(RawPayload, 8)));

        AssertNativeRawFails(Lzma2Properties, lzma2[..^1], expectedLength, isLzma2: true);
        AssertNativeRawFails(Lzma2Properties, [.. lzma2, 0xFF], expectedLength, isLzma2: true);
        AssertNativeRawFails(Lzma2Properties, lzma2, expectedLength - 1, isLzma2: true);
        AssertNativeRawFails(Lzma2Properties, lzma2, expectedLength + 1, isLzma2: true);
        AssertNativeRawFails(Lzma2Properties, [], 0, isLzma2: true);
        AssertNativeRawFails(Lzma2Properties, [], 1, isLzma2: true);
        AssertNativeRawFails(Lzma2Properties, [0x00, 0xFF], 0, isLzma2: true);

        AssertNativeRawFails(Lzma1Properties, lzma1[..^1], expectedLength, isLzma2: false);
        AssertNativeRawFails(Lzma1Properties, [.. lzma1, 0x00], expectedLength, isLzma2: false);
        AssertNativeRawFails(Lzma1Properties, lzma1, expectedLength - 1, isLzma2: false);
        AssertNativeRawFails(Lzma1Properties, lzma1, expectedLength + 1, isLzma2: false);

        using (var emptyInput = new MemoryStream([0x00]))
        using (var empty = LzmaDecodeStream.Create(
                   Lzma2Properties, emptyInput, 1, 0, isLzma2: true))
        {
            Assert.IsType<NativeLzmaStream>(empty);
            Assert.Equal(0, empty.Length);
            Assert.Equal(0, empty.Position);
            Assert.Equal(0, empty.Read(new byte[4], 0, 4));
            Assert.Equal(0, empty.Read(new byte[4], 0, 4));
        }
    }

    [Fact]
    public async Task Native_Raw_Stream_Faults_Permanently_And_Honors_Cancellation_And_LeaveOpen()
    {
        var payload = Convert.FromBase64String(RawLzma2Base64);
        var expectedLength = Encoding.UTF8.GetByteCount(string.Concat(Enumerable.Repeat(RawPayload, 8)));
        var api = NativeLzma.Api!;

        using (var input = new MemoryStream(payload))
        {
            Assert.True(NativeLzmaStream.TryCreateRaw(
                api, Lzma2Properties, null, input, payload.Length, expectedLength, isLzma2: true, leaveOpen: true, out var stream));
            var native = Assert.IsType<NativeLzmaStream>(stream);
            try
            {
                var canceled = new CancellationToken(canceled: true);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => native.ReadAsync(new byte[4], canceled).AsTask());
                Assert.Equal(0, native.Position);

                var buffer = new byte[16];
                var read = await native.ReadAsync(buffer, CancellationToken.None);
                Assert.Equal(16, read);
                Assert.Equal(Encoding.UTF8.GetBytes(RawPayload)[..16], buffer);
                Assert.Equal(16, native.Position);
            }
            finally
            {
                native.Dispose();
            }

            Assert.True(input.CanRead);
            input.Position = 0;
            Assert.Equal(payload[0], (byte)input.ReadByte());
            Assert.False(native.CanRead);
            Assert.Throws<ObjectDisposedException>(() => native.Read(new byte[1], 0, 1));
        }

        using var truncatedInput = new MemoryStream(payload[..^1]);
        using var truncated = LzmaDecodeStream.Create(
            Lzma2Properties, truncatedInput, payload.Length - 1, expectedLength, isLzma2: true);
        Assert.IsType<NativeLzmaStream>(truncated);
        var buffer2 = new byte[64];
        Assert.Throws<InvalidDataException>(() =>
        {
            while (truncated.Read(buffer2, 0, buffer2.Length) > 0)
            {
            }
        });
        var faulted = Assert.Throws<InvalidDataException>(() => truncated.Read(buffer2, 0, buffer2.Length));
        Assert.Contains("faulted", faulted.Message, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => truncated.ReadAsync(new byte[1], CancellationToken.None).AsTask());
    }

    [Fact]
    public void Native_Container_Stream_Exposes_Unsupported_Seek_And_Length_Properties()
    {
        var api = NativeLzma.Api!;
        using var input = new MemoryStream(File.ReadAllBytes(FixturePath("empty.xz")));
        Assert.True(NativeLzmaStream.TryCreateContainer(api, input, isLZip: false, leaveOpen: true, out var stream));
        var native = Assert.IsType<NativeLzmaStream>(stream);
        AssertContainerNotSeekable(native);
        Assert.Equal(0, native.Read(new byte[1], 0, 1));
        Assert.Equal(0, native.Read(new byte[1], 0, 1));
        native.Dispose();

        Assert.True(input.CanRead);
        Assert.False(native.CanRead);
        Assert.Throws<ObjectDisposedException>(() => _ = native.Length);
    }

    [Theory]
    [InlineData("check_crc32.xz", 1_280, XzCheckHash)]
    [InlineData("check_crc64.xz", 1_280, XzCheckHash)]
    [InlineData("check_none.xz", 1_280, XzCheckHash)]
    [InlineData("check_sha256.xz", 1_280, XzCheckHash)]
    [InlineData("concat.xz", 1_280, XzCheckHash)]
    [InlineData("concat_padded.xz", 1_280, XzCheckHash)]
    [InlineData("empty.xz", 0, EmptyHash)]
    [InlineData("sample.txt.xz", 1_600, SampleXzHash)]
    public void Native_Xz_Container_Decodes_Valid_Fixtures(string fixture, int expectedLength, string expectedHash)
    {
        using var stream = CompressedStreams.OpenDecompression(FixturePath(fixture));
        Assert.IsType<NativeLzmaStream>(stream);
        AssertContainerNotSeekable(stream);
        var content = ReadAll(stream);
        Assert.Equal(expectedLength, content.Length);
        Assert.Equal(expectedHash, Sha256Hex(content));
        Assert.Equal(0, stream.Read(new byte[1], 0, 1));
    }

    [Theory]
    [InlineData("a.lz", 7_200, LZipAHash)]
    [InlineData("b.lz", 1_024, LZipBHash)]
    [InlineData("empty.lz", 0, EmptyHash)]
    [InlineData("multi.lz", 8_224, LZipMultiHash)]
    [InlineData("multi_empty.lz", 7_200, LZipAHash)]
    public void Native_LZip_Container_Decodes_Valid_Fixtures(string fixture, int expectedLength, string expectedHash)
    {
        using var stream = CompressedStreams.OpenDecompression(FixturePath(fixture));
        Assert.IsType<NativeLzmaStream>(stream);
        AssertContainerNotSeekable(stream);
        var content = ReadAll(stream);
        Assert.Equal(expectedLength, content.Length);
        Assert.Equal(expectedHash, Sha256Hex(content));
        Assert.Equal(0, stream.Read(new byte[1], 0, 1));
    }

    [Theory]
    [InlineData("concat_badpad.xz")]
    [InlineData("corrupt.xz")]
    [InlineData("reserved_check.xz")]
    [InlineData("trailing_junk.xz")]
    [InlineData("truncated.xz")]
    [InlineData("truncated1.xz")]
    public void Native_Xz_Container_Rejects_Damaged_Or_Trailing_Input(string fixture)
    {
        using var stream = CompressedStreams.OpenDecompression(FixturePath(fixture));
        Assert.IsType<NativeLzmaStream>(stream);
        var error = Assert.Throws<InvalidDataException>(() => AssertReadFails(stream));
        if (fixture == "reserved_check.xz")
        {
            Assert.Contains("unsupported integrity check", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Throws<InvalidDataException>(() => stream.Read(new byte[1], 0, 1));
    }

    [Theory]
    [InlineData("headonly.lz")]
    [InlineData("tail3.lz")]
    [InlineData("tailjunk.lz")]
    [InlineData("tailmagic.lz")]
    [InlineData("trunc.lz")]
    [InlineData("trunc2.lz")]
    public void Native_LZip_Container_Rejects_Damaged_Or_Trailing_Input(string fixture)
    {
        using var stream = CompressedStreams.OpenDecompression(FixturePath(fixture));
        Assert.IsType<NativeLzmaStream>(stream);
        Assert.Throws<InvalidDataException>(() => AssertReadFails(stream));
        Assert.Throws<InvalidDataException>(() => stream.Read(new byte[1], 0, 1));
    }

    [Fact]
    public void Native_LZip_Rejects_Corrupt_Member_Crc()
    {
        var member = File.ReadAllBytes(FixturePath("a.lz"));
        member[^20] ^= 0xFF;
        var path = Path.Combine(_root, "corrupt-crc.lz");
        File.WriteAllBytes(path, member);
        using var stream = CompressedStreams.OpenDecompression(path);
        Assert.IsType<NativeLzmaStream>(stream);
        Assert.Throws<InvalidDataException>(() => AssertReadFails(stream));
        Assert.Throws<InvalidDataException>(() => stream.Read(new byte[1], 0, 1));
    }

    [Fact]
    public void Native_LZip_Rejects_Short_Trailing_Magic_Tails()
    {
        var member = File.ReadAllBytes(FixturePath("a.lz"));
        byte[][] tails = [[0x4C], [0x4C, 0x5A], [0x4C, 0x5A, 0x49], [0x4C, 0x5A, 0x49, 0x50]];
        foreach (var tail in tails)
        {
            var path = Path.Combine(_root, $"tail-{tail.Length}.lz");
            File.WriteAllBytes(path, [.. member, .. tail]);
            using var stream = CompressedStreams.OpenDecompression(path);
            Assert.IsType<NativeLzmaStream>(stream);
            Assert.Throws<InvalidDataException>(() => AssertReadFails(stream));
        }
    }

    [Theory]
    [InlineData("bcj_lzma1.7z", null)]
    [InlineData("bcj_lzma2.7z", null)]
    [InlineData("delta4.7z", null)]
    [InlineData("delta_bcj.7z", null)]
    [InlineData("delta_delta_bcj.7z", null)]
    [InlineData("arm64.7z", null)]
    [InlineData("riscv.7z", null)]
    [InlineData("encrypted_bcj.7z", "secret")]
    [InlineData("py7zr_bcj.7z", null)]
    [InlineData("py7zr_bcj_encrypted.7z", "secret")]
    public void Filtered_7z_Fixtures_Use_Native_Folder_Stream(string fixture, string? password)
    {
        using var archive = SevenZipArchive.Open(FixturePath(fixture), password);
        var folder = archive.GetFolder(0);
        Assert.NotNull(folder.GetLinearChain());
        using var stream = archive.OpenFolderStream(0);
        Assert.IsType<NativeLzmaStream>(stream);
        var buffer = new byte[64];
        Assert.True(stream.Read(buffer, 0, buffer.Length) > 0);
    }

    [Theory]
    [InlineData("bcj_lzma1.7z", null)]
    [InlineData("bcj_lzma2.7z", null)]
    [InlineData("delta4.7z", null)]
    [InlineData("delta_bcj.7z", null)]
    [InlineData("delta_delta_bcj.7z", null)]
    [InlineData("arm64.7z", null)]
    [InlineData("riscv.7z", null)]
    [InlineData("encrypted_bcj.7z", "secret")]
    public void Filtered_7z_Fixtures_Decode_To_Expected_Content(string fixture, string? password)
    {
        using var archive = SevenZipArchive.Open(FixturePath(fixture), password);
        using var stream = archive.OpenFolderStream(0);
        Assert.IsType<NativeLzmaStream>(stream);
        var content = ReadAll(stream);
        Assert.Equal(200_000, content.Length);
        Assert.Equal(FilteredDataHash, Sha256Hex(content));
    }

    [Fact]
    public void Large_Dictionary_Lzma1_Fixture_Decodes_Natively_While_Managed_Rejects_It()
    {
        const long expectedSize = 80L * 1024 * 1024;
        using var archive = SevenZipArchive.Open(FixturePath("lzma1_80m_dict.7z"), null);
        var folder = archive.GetFolder(0);
        var chain = folder.GetLinearChain();
        var step = Assert.Single(chain);
        var properties = step.Coder.Properties!;
        Assert.Equal([0x5D, 0x00, 0x00, 0x00, 0x05], properties);
        Assert.True(NativeLzmaStream.TryParseRawProperties(
            properties, isLzma2: false, out var dictionary, out _, out _, out _));
        Assert.Equal(expectedSize, dictionary);
        Assert.True(NativeLzma.DictionaryLimit >= expectedSize);

        using (var managedInput = new MemoryStream([0, 1, 2, 3]))
        {
            Assert.Throws<InvalidFormatException>(() =>
                LzmaDecodeStream.CreateManaged(properties, managedInput, 4, 64, isLzma2: false));
        }

        using var stream = archive.OpenFolderStream(0);
        Assert.IsType<NativeLzmaStream>(stream);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            total += read;
        }

        Assert.Equal(expectedSize, total);
        Assert.Equal("33a3a11d54de8ede604c243cedfde1ef4b534d5ea3279c9dd57df314045c23df", Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    private static void AssertRawDecode(byte[] properties, byte[] payload, bool isLzma2)
    {
        var expected = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(RawPayload, 8)));
        using var input = new MemoryStream(payload);
        using var stream = LzmaDecodeStream.Create(properties, input, payload.Length, expected.Length, isLzma2);
        Assert.IsType<NativeLzmaStream>(stream);
        Assert.True(stream.CanRead);
        Assert.False(stream.CanSeek);
        Assert.False(stream.CanWrite);
        Assert.Equal(expected.Length, stream.Length);
        Assert.Equal(0, stream.Position);
        Assert.Throws<NotSupportedException>(() => stream.Position = 1);
        Assert.Throws<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => stream.SetLength(1));
        Assert.Throws<NotSupportedException>(() => stream.Write(Array.Empty<byte>(), 0, 0));
        Assert.Throws<ArgumentNullException>(() => stream.Read(null!, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Read(new byte[1], 0, 2));
        Assert.Equal(0, stream.Read(Array.Empty<byte>(), 0, 0));
        Assert.Equal(0, stream.Position);

        var output = new List<byte>(expected.Length);
        var buffer = new byte[7];
        while (true)
        {
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                break;
            }

            for (var i = 0; i < read; i++)
            {
                output.Add(buffer[i]);
            }
            Assert.Equal(output.Count, stream.Position);
        }

        Assert.Equal(expected, output.ToArray());
        Assert.Equal(expected.Length, stream.Position);
        Assert.Equal(0, stream.Read(buffer, 0, buffer.Length));
        stream.Dispose();
        Assert.False(input.CanRead);
    }

    private static void AssertNativeRawFails(byte[] properties, byte[] payload, long outputSize, bool isLzma2)
    {
        using var input = new MemoryStream(payload);
        using var stream = LzmaDecodeStream.Create(properties, input, payload.Length, outputSize, isLzma2);
        Assert.IsType<NativeLzmaStream>(stream);
        var buffer = new byte[64];
        Assert.Throws<InvalidDataException>(() =>
        {
            while (stream.Read(buffer, 0, buffer.Length) > 0)
            {
            }
        });
        var faulted = Assert.Throws<InvalidDataException>(() => stream.Read(buffer, 0, buffer.Length));
        Assert.Contains("faulted", faulted.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertContainerNotSeekable(Stream stream)
    {
        Assert.True(stream.CanRead);
        Assert.False(stream.CanSeek);
        Assert.False(stream.CanWrite);
        Assert.Throws<NotSupportedException>(() => _ = stream.Length);
        Assert.Throws<NotSupportedException>(() => _ = stream.Position);
        Assert.Throws<NotSupportedException>(() => stream.Position = 0);
        Assert.Throws<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => stream.SetLength(0));
        Assert.Throws<NotSupportedException>(() => stream.Write(Array.Empty<byte>(), 0, 0));
    }

    private static void AssertReadFails(Stream stream)
    {
        var buffer = new byte[4096];
        while (true)
        {
            if (stream.Read(buffer, 0, buffer.Length) <= 0)
            {
                Assert.Fail("Expected stream validation to fail.");
            }
        }
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static string FixturePath(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        Assert.True(File.Exists(path), $"Missing test fixture: {path}");
        return path;
    }
}
