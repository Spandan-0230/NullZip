using System.Buffers.Binary;
using System.Text;
using NullZip.Core.Engine;
using NullZip.Core.Engine.SevenZip;

namespace NullZip.Tests;

public sealed class StreamBufferingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NullZipStreamTests", Guid.NewGuid().ToString("N"));

    public StreamBufferingTests()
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

    [Fact]
    public void VolumeStore_SliceStream_Buffers_ByteReads_And_Preserves_Seek_Semantics()
    {
        var data = new byte[700_123];
        new Random(12345).NextBytes(data);
        var path = Path.Combine(_root, "payload.bin");
        File.WriteAllBytes(path, data);

        using var store = VolumeStore.Open(path);
        using var slice = store.OpenSlice(17, 600_000);

        var before = store.ReadAtCount;
        var expectedIndex = 17;
        while (true)
        {
            var value = slice.ReadByte();
            if (value < 0)
            {
                break;
            }
            Assert.Equal(data[expectedIndex++], (byte)value);
        }
        Assert.Equal(17 + 600_000, expectedIndex);
        Assert.Equal(600_000, slice.Position);
        Assert.InRange(store.ReadAtCount - before, 1, 4);

        slice.Seek(1000, SeekOrigin.Begin);
        var head = new byte[10];
        Assert.Equal(10, slice.Read(head, 0, head.Length));
        Assert.Equal(data.AsSpan(17 + 1000, 10).ToArray(), head);

        slice.Position = 250_000;
        Assert.Equal(data[17 + 250_000], (byte)slice.ReadByte());
        slice.Seek(-1, SeekOrigin.Current);
        Assert.Equal(data[17 + 250_000], (byte)slice.ReadByte());

        slice.Seek(599_990, SeekOrigin.Begin);
        var tail = new byte[100];
        Assert.Equal(10, slice.Read(tail, 0, tail.Length));
        Assert.Equal(data.AsSpan(17 + 599_990, 10).ToArray(), tail.AsSpan(0, 10).ToArray());
        Assert.Equal(-1, slice.ReadByte());

        Assert.Throws<IOException>(() => slice.Seek(-1, SeekOrigin.Begin));
        Assert.Throws<ArgumentOutOfRangeException>(() => slice.Position = 600_001);
    }

    [Fact]
    public void VolumeStore_FullStream_Buffers_ByteReads_And_Large_Reads()
    {
        var data = new byte[500_000];
        new Random(6789).NextBytes(data);
        var path = Path.Combine(_root, "full.bin");
        File.WriteAllBytes(path, data);

        using var store = VolumeStore.Open(path);
        using var stream = store.AsStream();

        var before = store.ReadAtCount;
        for (var i = 0; i < data.Length; i++)
        {
            Assert.Equal(data[i], (byte)stream.ReadByte());
        }
        Assert.Equal(-1, stream.ReadByte());
        Assert.InRange(store.ReadAtCount - before, 1, 4);

        stream.Position = data.Length - 3;
        Assert.Equal(data[^3], (byte)stream.ReadByte());
        Assert.Equal(data[^2], (byte)stream.ReadByte());
        Assert.Equal(data[^1], (byte)stream.ReadByte());
        Assert.Equal(-1, stream.ReadByte());

        stream.Position = 0;
        var directCalls = store.ReadAtCount;
        var buffer = new byte[data.Length + 16];
        Assert.Equal(data.Length, stream.Read(buffer, 0, buffer.Length));
        Assert.Equal(data, buffer.AsSpan(0, data.Length).ToArray());
        Assert.Equal(1, store.ReadAtCount - directCalls);
    }

    [Fact]
    public void StreamWrappers_Count_Byte_Operations()
    {
        var readCounts = new List<int>();
        using (var source = new MemoryStream([1, 2, 3, 4]))
        using (var progress = new ProgressReadStream(source, readCounts.Add))
        {
            Assert.Equal(1, progress.ReadByte());
            var buffer = new byte[2];
            Assert.Equal(2, progress.Read(buffer, 0, buffer.Length));
            Assert.Equal(4, progress.ReadByte());
            Assert.Equal(-1, progress.ReadByte());
        }
        Assert.Equal([1, 2, 1], readCounts);

        var writeCounts = new List<int>();
        var sink = new MemoryStream();
        using (var counting = new CountingWriteStream(sink, writeCounts.Add))
        {
            counting.WriteByte(0xAA);
            counting.Write([0xBB, 0xCC]);
            counting.WriteByte(0xDD);
        }
        Assert.Equal([1, 2, 1], writeCounts);
        Assert.Equal([0xAA, 0xBB, 0xCC, 0xDD], sink.ToArray());
    }

    [Fact]
    public void AesCbc_Byte_And_Span_Apis_RoundTrip()
    {
        var key = new byte[32];
        var iv = new byte[16];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(i * 7 + 1);
        }
        for (var i = 0; i < iv.Length; i++)
        {
            iv[i] = (byte)(i * 11 + 3);
        }
        var plain = new byte[1000];
        new Random(2468).NextBytes(plain);

        using var cipher = new MemoryStream();
        using (var encrypt = new AesCbcEncryptStream(cipher, key, iv))
        {
            var offset = 0;
            while (offset < plain.Length)
            {
                if (offset % 7 == 0)
                {
                    encrypt.WriteByte(plain[offset++]);
                }
                else
                {
                    var count = Math.Min(5, plain.Length - offset);
                    encrypt.Write(plain.AsSpan(offset, count));
                    offset += count;
                }
            }
            encrypt.Finish();
        }

        var encrypted = cipher.ToArray();
        Assert.Equal(0, encrypted.Length % 16);
        Assert.True(encrypted.Length >= plain.Length);

        using (var decrypt = new AesCbcDecryptStream(new MemoryStream(encrypted), encrypted.Length, plain.Length, key, iv))
        {
            var decoded = new byte[plain.Length];
            for (var i = 0; i < decoded.Length; i++)
            {
                var value = decrypt.ReadByte();
                Assert.True(value >= 0);
                decoded[i] = (byte)value;
            }
            Assert.Equal(-1, decrypt.ReadByte());
            Assert.Equal(plain, decoded);
        }

        using (var decrypt = new AesCbcDecryptStream(new MemoryStream(encrypted), encrypted.Length, plain.Length, key, iv))
        {
            var decoded = new byte[plain.Length];
            var offset = 0;
            while (offset < decoded.Length)
            {
                var count = decrypt.Read(decoded, offset, Math.Min(37, decoded.Length - offset));
                Assert.True(count > 0);
                offset += count;
            }
            Assert.Equal(plain, decoded);
        }
    }

    [Fact]
    public void Crc32_SlicingBy8_Matches_Known_Vectors_And_Chunking()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute(Encoding.ASCII.GetBytes("123456789")));
        Assert.Equal(0x414FA339u, Crc32.Compute(Encoding.ASCII.GetBytes("The quick brown fox jumps over the lazy dog")));
        var data = new byte[10_007];
        new Random(13579).NextBytes(data);
        foreach (var length in new[] { 0, 1, 7, 8, 9, 15, 16, 17, 43, 1000 })
        {
            Assert.Equal(ReferenceCrc32(data.AsSpan(0, length)), Crc32.Compute(data.AsSpan(0, length)));
        }
        var whole = Crc32.Compute(data);
        var chunked = new Crc32();
        for (var offset = 0; offset < data.Length;)
        {
            var count = Math.Min((offset % 13) + 1, data.Length - offset);
            chunked.Append(data.AsSpan(offset, count));
            offset += count;
        }
        Assert.Equal(whole, chunked.Value);
    }

    [Fact]
    public void CompressedStreamMetadata_Reads_Recorded_Lengths_Without_Decoding()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "sample.txt.xz");
        using (var xz = File.OpenRead(fixture))
        {
            Assert.True(CompressedStreamMetadata.TryGetUncompressedLength(xz, CompressedStreamKind.Xz, out var xzLength));
            Assert.Equal(1600, xzLength);
        }
        using (var truncated = new MemoryStream(File.ReadAllBytes(fixture)[..^1]))
        {
            Assert.False(CompressedStreamMetadata.TryGetUncompressedLength(truncated, CompressedStreamKind.Xz, out _));
        }

        var firstMember = BuildLZipMember(5_000_000_000, [1, 2, 3]);
        var secondMember = BuildLZipMember(25, [4, 5]);
        using (var lzip = new MemoryStream([.. firstMember, .. secondMember]))
        {
            Assert.True(CompressedStreamMetadata.TryGetUncompressedLength(lzip, CompressedStreamKind.LZip, out var lzipLength));
            Assert.Equal(5_000_000_025, lzipLength);
        }
        var badLzip = (byte[])secondMember.Clone();
        badLzip[0] = (byte)'X';
        using (var lzip = new MemoryStream(badLzip))
        {
            Assert.False(CompressedStreamMetadata.TryGetUncompressedLength(lzip, CompressedStreamKind.LZip, out _));
        }

        var skippable = BuildZstdSkippableFrame([9, 8, 7, 6]);
        var frame1 = BuildZstdFrame(5, [1, 2, 3]);
        var frame2 = BuildZstdFrame(7, [4, 5]);
        using (var zstd = new MemoryStream([.. skippable, .. frame1, .. frame2]))
        {
            Assert.True(CompressedStreamMetadata.TryGetUncompressedLength(zstd, CompressedStreamKind.Zstd, out var zstdLength));
            Assert.Equal(12, zstdLength);
        }
        using (var noSize = new MemoryStream(BuildZstdFrameWithoutSize([1, 2, 3])))
        {
            Assert.False(CompressedStreamMetadata.TryGetUncompressedLength(noSize, CompressedStreamKind.Zstd, out _));
        }
        using (var truncated = new MemoryStream(frame1[..^1]))
        {
            Assert.False(CompressedStreamMetadata.TryGetUncompressedLength(truncated, CompressedStreamKind.Zstd, out _));
        }
    }

    [Fact]
    public void Inspect_Large_UnknownSize_SingleStream_Reports_Unknown_Without_FullDecode()
    {
        var path = Path.Combine(_root, "huge.bz2");
        using (var file = File.Create(path))
        {
            file.Write("BZh9"u8);
            file.SetLength(CompressedStreams.FullInspectScanLimitBytes + 4096);
        }

        var inspection = new ArchiveEngine().Inspect(path);
        Assert.False(inspection.SizeKnown);
        Assert.Contains("uncompressed size", inspection.Warning ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, inspection.TotalUncompressedSize);
        var entry = Assert.Single(inspection.Entries);
        Assert.False(entry.SizeKnown);
        Assert.Equal(0, entry.Size);
        Assert.Equal("huge", entry.Key);
    }

    private static uint ReferenceCrc32(ReadOnlySpan<byte> data)
    {
        var state = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            state ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                state = (state & 1) != 0 ? 0xEDB88320u ^ (state >> 1) : state >> 1;
            }
        }
        return ~state;
    }

    private static byte[] BuildLZipMember(long uncompressedSize, byte[] payload)
    {
        var member = new byte[6 + payload.Length + 20];
        "LZIP"u8.CopyTo(member);
        member[4] = 1;
        member[5] = 0;
        payload.CopyTo(member, 6);
        var trailer = member.AsSpan(6 + payload.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(trailer[4..12], (ulong)uncompressedSize);
        BinaryPrimitives.WriteUInt64LittleEndian(trailer[12..20], (ulong)member.Length);
        return member;
    }

    private static byte[] BuildZstdFrame(byte frameSize, byte[] payload)
    {
        var frame = new byte[9 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0), 0xFD2FB528);
        frame[4] = 0x20; // Single_Segment_Flag with a 1-byte Frame_Content_Size.
        frame[5] = frameSize;
        WriteZstdRawBlockHeader(frame.AsSpan(6), payload.Length);
        payload.CopyTo(frame, 9);
        return frame;
    }

    private static byte[] BuildZstdFrameWithoutSize(byte[] payload)
    {
        var frame = new byte[9 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0), 0xFD2FB528);
        frame[4] = 0x00;
        frame[5] = 0x58; // Window descriptor.
        WriteZstdRawBlockHeader(frame.AsSpan(6), payload.Length);
        payload.CopyTo(frame, 9);
        return frame;
    }

    private static byte[] BuildZstdSkippableFrame(byte[] payload)
    {
        var frame = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0), 0x184D2A50);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), (uint)payload.Length);
        payload.CopyTo(frame, 8);
        return frame;
    }

    private static void WriteZstdRawBlockHeader(Span<byte> destination, int size)
    {
        var header = (size << 3) | 1; // Last block, raw block type.
        destination[0] = (byte)header;
        destination[1] = (byte)(header >> 8);
        destination[2] = (byte)(header >> 16);
    }
}
