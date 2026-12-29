using System.Buffers.Binary;

namespace NullZip.Core.Engine;

/// <summary>
/// Reads single-stream compressed headers and footers to determine the uncompressed length without
/// decoding the payload. Formats without an embedded length (BZip2 and streaming Zstandard frames)
/// return false so the caller can decide whether a validation pass is worthwhile.
/// </summary>
internal static class CompressedStreamMetadata
{
    private const uint ZstdFrameMagic = 0xFD2FB528;
    private const uint ZstdSkippableMask = 0xFFFFFFF0;
    private const uint ZstdSkippableMagic = 0x184D2A50;
    private const long MaxXzIndexBytes = 64L * 1024 * 1024;

    public static bool TryGetUncompressedLength(Stream stream, CompressedStreamKind kind, out long length)
    {
        length = 0;
        if (!stream.CanSeek || stream.Length <= 0)
        {
            return false;
        }

        try
        {
            return kind switch
            {
                CompressedStreamKind.Xz => TryReadXz(stream, out length),
                CompressedStreamKind.Zstd => TryReadZstd(stream, out length),
                CompressedStreamKind.LZip => TryReadLZip(stream, out length),
                _ => false
            };
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or OverflowException)
        {
            length = 0;
            return false;
        }
    }

    private static bool TryReadXz(Stream stream, out long length)
    {
        length = 0;
        ulong total = 0;
        var pos = stream.Length;
        Span<byte> padding = stackalloc byte[4];
        Span<byte> footer = stackalloc byte[12];
        Span<byte> header = stackalloc byte[12];

        while (pos > 0)
        {
            // Stream Padding: zero bytes in multiples of four between and after streams.
            while (pos >= 4)
            {
                if (!TryReadAt(stream, pos - 4, padding))
                {
                    return false;
                }
                if (padding[0] != 0 || padding[1] != 0 || padding[2] != 0 || padding[3] != 0)
                {
                    break;
                }
                pos -= 4;
            }

            if (pos < 12)
            {
                return false;
            }

            if (!TryReadAt(stream, pos - 12, footer))
            {
                return false;
            }
            if (footer[10] != 0x59 || footer[11] != 0x5A)
            {
                return false;
            }
            if (Crc32.Compute(footer[4..10]) != BinaryPrimitives.ReadUInt32LittleEndian(footer[0..4]))
            {
                return false;
            }

            var flags = footer[8..10];
            if (!IsValidXzFlags(flags))
            {
                return false;
            }

            var backwardSize = BinaryPrimitives.ReadUInt32LittleEndian(footer[4..8]);
            var indexSize = (ulong)(backwardSize + 1UL) * 4UL;
            if (indexSize < 8 || indexSize > MaxXzIndexBytes)
            {
                return false;
            }
            var indexStart = pos - 12 - (long)indexSize;
            if (indexStart < 12)
            {
                return false;
            }

            var index = new byte[(int)indexSize];
            if (!TryReadAt(stream, indexStart, index))
            {
                return false;
            }
            if (Crc32.Compute(index.AsSpan(0, index.Length - 4)) !=
                BinaryPrimitives.ReadUInt32LittleEndian(index.AsSpan(index.Length - 4)))
            {
                return false;
            }
            if (!TryParseXzIndex(index.AsSpan(0, index.Length - 4), out var streamUncompressed, out var paddedBlocks))
            {
                return false;
            }

            var streamStart = indexStart - 12 - (long)paddedBlocks;
            if (streamStart < 0)
            {
                return false;
            }

            if (!TryReadAt(stream, streamStart, header))
            {
                return false;
            }
            if (header[0] != 0xFD || header[1] != 0x37 || header[2] != 0x7A ||
                header[3] != 0x58 || header[4] != 0x5A || header[5] != 0x00)
            {
                return false;
            }
            if (!header[6..8].SequenceEqual(flags))
            {
                return false;
            }
            if (Crc32.Compute(header[6..8]) != BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]))
            {
                return false;
            }

            total = checked(total + streamUncompressed);
            pos = streamStart;
        }

        if (total > long.MaxValue)
        {
            return false;
        }

        length = (long)total;
        return true;
    }

    private static bool IsValidXzFlags(ReadOnlySpan<byte> flags) =>
        flags[0] == 0x00 && flags[1] is 0x00 or 0x01 or 0x04 or 0x0A;

    private static bool TryParseXzIndex(ReadOnlySpan<byte> index, out ulong uncompressedTotal, out ulong paddedBytes)
    {
        uncompressedTotal = 0;
        paddedBytes = 0;
        if (index.Length < 2 || index[0] != 0x00)
        {
            return false;
        }

        var offset = 1;
        if (!TryReadXzVli(index, ref offset, out var recordCount))
        {
            return false;
        }
        if (recordCount > (ulong)(index.Length - offset) / 2)
        {
            return false;
        }

        for (ulong i = 0; i < recordCount; i++)
        {
            if (!TryReadXzVli(index, ref offset, out var unpaddedSize) ||
                !TryReadXzVli(index, ref offset, out var uncompressedSize))
            {
                return false;
            }
            if (unpaddedSize == 0 || unpaddedSize > long.MaxValue)
            {
                return false;
            }

            paddedBytes = checked(paddedBytes + ((unpaddedSize + 3UL) & ~3UL));
            uncompressedTotal = checked(uncompressedTotal + uncompressedSize);
        }

        if (index.Length - offset >= 4)
        {
            return false;
        }
        for (; offset < index.Length; offset++)
        {
            if (index[offset] != 0)
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryReadXzVli(ReadOnlySpan<byte> data, ref int offset, out ulong value)
    {
        value = 0;
        for (var i = 0; i < 9; i++)
        {
            if (offset >= data.Length)
            {
                return false;
            }
            var current = data[offset++];
            if (i == 8 && (current & 0x80) != 0)
            {
                return false;
            }
            value |= (ulong)(current & 0x7F) << (i * 7);
            if ((current & 0x80) == 0)
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryReadZstd(Stream stream, out long length)
    {
        length = 0;
        var fileLength = stream.Length;
        long pos = 0;
        ulong total = 0;
        var frames = 0;
        Span<byte> fcs = stackalloc byte[8];
        Span<byte> blockHeader = stackalloc byte[3];

        while (pos < fileLength)
        {
            if (fileLength - pos < 4 || !TryReadUInt32(stream, pos, out var magic))
            {
                return false;
            }
            pos += 4;

            if ((magic & ZstdSkippableMask) == ZstdSkippableMagic)
            {
                if (fileLength - pos < 4 || !TryReadUInt32(stream, pos, out var skipSize))
                {
                    return false;
                }
                pos += 4;
                if (skipSize > (ulong)(fileLength - pos))
                {
                    return false;
                }
                pos += skipSize;
                continue;
            }
            if (magic != ZstdFrameMagic)
            {
                return false;
            }

            if (fileLength - pos < 1 || !TryReadByte(stream, pos, out var descriptor))
            {
                return false;
            }
            pos++;
            var fcsFlag = (descriptor >> 6) & 0x3;
            var singleSegment = (descriptor & 0x20) != 0;
            if ((descriptor & 0x08) != 0)
            {
                return false;
            }
            var dictIdFlag = descriptor & 0x03;

            var headerBytes = singleSegment ? 0 : 1;
            headerBytes += dictIdFlag switch
            {
                1 => 1,
                2 => 2,
                3 => 4,
                _ => 0
            };
            var fcsBytes = fcsFlag switch
            {
                0 => singleSegment ? 1 : 0,
                1 => 2,
                2 => 4,
                _ => 8
            };
            var fcsOffset = pos + headerBytes;
            if (fcsBytes == 0)
            {
                // Streaming frames omit the content size. Stop before walking their block chain;
                // the caller needs a yes/no answer and would decode the stream anyway when small.
                return false;
            }
            if (fileLength - fcsOffset < fcsBytes)
            {
                return false;
            }
            if (!TryReadAt(stream, fcsOffset, fcs[..fcsBytes]))
            {
                return false;
            }
            ulong frameSize = fcsBytes switch
            {
                1 => fcs[0],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(fcs) + 256UL,
                4 => BinaryPrimitives.ReadUInt32LittleEndian(fcs),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(fcs)
            };
            total = checked(total + frameSize);
            pos = fcsOffset + fcsBytes;

            var lastBlock = false;
            while (!lastBlock)
            {
                if (fileLength - pos < 3)
                {
                    return false;
                }
                if (!TryReadAt(stream, pos, blockHeader))
                {
                    return false;
                }
                pos += 3;
                var header = blockHeader[0] | ((uint)blockHeader[1] << 8) | ((uint)blockHeader[2] << 16);
                lastBlock = (header & 1) != 0;
                var blockType = (header >> 1) & 0x3;
                if (blockType == 3)
                {
                    return false;
                }
                var payloadSize = blockType == 1 ? 1UL : header >> 3;
                if (payloadSize > (ulong)(fileLength - pos))
                {
                    return false;
                }
                pos += (long)payloadSize;
            }

            frames++;
        }

        if (frames == 0 || total > long.MaxValue)
        {
            return false;
        }
        length = (long)total;
        return true;
    }

    private static bool TryReadLZip(Stream stream, out long length)
    {
        length = 0;
        ulong total = 0;
        var pos = stream.Length;
        var members = 0;
        Span<byte> trailer = stackalloc byte[20];
        Span<byte> magic = stackalloc byte[4];

        while (pos > 0)
        {
            if (pos < 26 || !TryReadAt(stream, pos - 20, trailer))
            {
                return false;
            }
            var dataSize = BinaryPrimitives.ReadUInt64LittleEndian(trailer[4..12]);
            var memberSize = BinaryPrimitives.ReadUInt64LittleEndian(trailer[12..20]);
            if (memberSize < 26 || memberSize > (ulong)pos)
            {
                return false;
            }

            var memberStart = pos - (long)memberSize;
            if (!TryReadAt(stream, memberStart, magic) ||
                magic[0] != 0x4C || magic[1] != 0x5A || magic[2] != 0x49 || magic[3] != 0x50)
            {
                return false;
            }

            total = checked(total + dataSize);
            pos = memberStart;
            members++;
        }

        if (members == 0 || total > long.MaxValue)
        {
            return false;
        }
        length = (long)total;
        return true;
    }

    private static bool TryReadAt(Stream stream, long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset > stream.Length - buffer.Length)
        {
            return false;
        }

        stream.Position = offset;
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read <= 0)
            {
                return false;
            }
            total += read;
        }
        return true;
    }

    private static bool TryReadByte(Stream stream, long offset, out byte value)
    {
        Span<byte> buffer = stackalloc byte[1];
        if (!TryReadAt(stream, offset, buffer))
        {
            value = 0;
            return false;
        }
        value = buffer[0];
        return true;
    }

    private static bool TryReadUInt32(Stream stream, long offset, out uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        if (!TryReadAt(stream, offset, buffer))
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        return true;
    }
}
