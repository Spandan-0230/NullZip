using System.Buffers.Binary;
using System.Text;
using NullZip.Core.Engine.Native;

namespace NullZip.Core.Engine.SevenZip;

internal static class SevenZipIds
{
    public const byte End = 0x00;
    public const byte Header = 0x01;
    public const byte ArchiveProperties = 0x02;
    public const byte AdditionalStreamsInfo = 0x03;
    public const byte MainStreamsInfo = 0x04;
    public const byte FilesInfo = 0x05;
    public const byte PackInfo = 0x06;
    public const byte UnpackInfo = 0x07;
    public const byte SubStreamsInfo = 0x08;
    public const byte Size = 0x09;
    public const byte Crc = 0x0A;
    public const byte Folder = 0x0B;
    public const byte CodersUnpackSize = 0x0C;
    public const byte NumUnpackStream = 0x0D;
    public const byte EmptyStream = 0x0E;
    public const byte EmptyFile = 0x0F;
    public const byte Anti = 0x10;
    public const byte Name = 0x11;
    public const byte CTime = 0x12;
    public const byte ATime = 0x13;
    public const byte MTime = 0x14;
    public const byte WinAttributes = 0x15;
    public const byte Comment = 0x16;
    public const byte EncodedHeader = 0x17;
    public const byte StartPos = 0x18;
    public const byte Dummy = 0x19;
}

internal sealed class SevenZipBinaryReader
{
    private readonly byte[] _buffer;
    private readonly int _start;
    private readonly int _end;
    private int _position;

    public SevenZipBinaryReader(byte[] buffer)
        : this(buffer, 0, buffer.Length)
    {
    }

    public SevenZipBinaryReader(byte[] buffer, int offset, int count)
    {
        _buffer = buffer;
        _start = offset;
        _end = offset + count;
        _position = offset;
    }

    public int Position => _position - _start;
    public int Remaining => _end - _position;

    public byte ReadByte()
    {
        if (_position >= _end)
        {
            throw new InvalidDataException("The 7z archive header ended unexpectedly.");
        }
        return _buffer[_position++];
    }

    public uint ReadUInt32()
    {
        EnsureAvailable(4);
        var value = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(_position, 4));
        _position += 4;
        return value;
    }

    public ulong ReadUInt64Real()
    {
        EnsureAvailable(8);
        var value = BinaryPrimitives.ReadUInt64LittleEndian(_buffer.AsSpan(_position, 8));
        _position += 8;
        return value;
    }

    public ulong ReadUInt64()
    {
        var first = ReadByte();
        var mask = 0x80;
        for (var i = 0; i < 8; i++)
        {
            if ((first & mask) == 0)
            {
                var high = (ulong)(first & (mask - 1));
                ulong low = 0;
                for (var b = 0; b < i; b++)
                {
                    low |= (ulong)ReadByte() << (8 * b);
                }
                return (high << (8 * i)) | low;
            }
            mask >>= 1;
        }

        ulong full = 0;
        for (var b = 0; b < 8; b++)
        {
            full |= (ulong)ReadByte() << (8 * b);
        }
        return full;
    }

    public byte[] ReadBytes(int count)
    {
        if (count < 0)
        {
            throw new InvalidDataException("The 7z archive header contains a negative length.");
        }
        EnsureAvailable(count);
        var result = new byte[count];
        Buffer.BlockCopy(_buffer, _position, result, 0, count);
        _position += count;
        return result;
    }

    public void Skip(int count)
    {
        if (count < 0)
        {
            throw new InvalidDataException("The 7z archive header contains a negative length.");
        }
        EnsureAvailable(count);
        _position += count;
    }

    public bool[] ReadBitVector(int count)
    {
        if (count < 0)
        {
            throw new InvalidDataException("The 7z archive header contains an invalid bit vector.");
        }

        var result = new bool[count];
        var byteCount = (count + 7) / 8;
        for (var i = 0; i < byteCount; i++)
        {
            var value = ReadByte();
            var baseIndex = i * 8;
            for (var bit = 0; bit < 8 && baseIndex + bit < count; bit++)
            {
                result[baseIndex + bit] = (value & (0x80 >> bit)) != 0;
            }
        }
        return result;
    }

    public uint?[] ReadDigests(int count)
    {
        if (count < 0)
        {
            throw new InvalidDataException("The 7z archive header contains an invalid digest table.");
        }

        var allDefined = ReadByte() != 0;
        bool[]? defined = allDefined ? null : ReadBitVector(count);
        var result = new uint?[count];
        for (var i = 0; i < count; i++)
        {
            if (defined is null || defined[i])
            {
                result[i] = ReadUInt32();
            }
        }
        return result;
    }

    private void EnsureAvailable(int count)
    {
        if (count < 0 || count > _end - _position)
        {
            throw new InvalidDataException("The 7z archive header ended unexpectedly.");
        }
    }
}

internal sealed class SevenZipBinaryWriter
{
    private readonly MemoryStream _stream = new();

    public int Length => (int)_stream.Length;

    public void WriteByte(byte value) => _stream.WriteByte(value);

    public void WriteUInt32(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        _stream.Write(bytes);
    }

    public void WriteUInt64Real(ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        _stream.Write(bytes);
    }

    public void WriteUInt64(ulong value)
    {
        if (value < 0x80)
        {
            WriteByte((byte)value);
            return;
        }

        for (var extra = 1; extra <= 7; extra++)
        {
            if (value < (1UL << (7 * (extra + 1))))
            {
                var prefix = (byte)(((0xFF << (8 - extra)) & 0xFF) | (int)(value >> (8 * extra)));
                WriteByte(prefix);
                for (var b = 0; b < extra; b++)
                {
                    WriteByte((byte)(value >> (8 * b)));
                }
                return;
            }
        }

        WriteByte(0xFF);
        WriteUInt64Real(value);
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes) => _stream.Write(bytes);

    public void WriteBitVector(IReadOnlyList<bool> bits)
    {
        byte current = 0;
        var mask = 0x80;
        for (var i = 0; i < bits.Count; i++)
        {
            if (bits[i])
            {
                current |= (byte)mask;
            }
            mask >>= 1;
            if (mask == 0)
            {
                WriteByte(current);
                current = 0;
                mask = 0x80;
            }
        }

        if (mask != 0x80)
        {
            WriteByte(current);
        }
    }

    public void WriteAllDefinedDigests(IReadOnlyList<uint> crcs)
    {
        WriteByte(1);
        for (var i = 0; i < crcs.Count; i++)
        {
            WriteUInt32(crcs[i]);
        }
    }

    public byte[] ToArray() => _stream.ToArray();
}

internal sealed class SevenZipCoder
{
    public required byte[] CodecId { get; init; }
    public long NumInStreams { get; set; } = 1;
    public long NumOutStreams { get; set; } = 1;
    public byte[]? Properties { get; set; }

    public bool IsCopy => CodecId.Length == 1 && CodecId[0] == 0x00;

    public bool IsLzma1 => CodecId.Length == 3 && CodecId[0] == 0x03 && CodecId[1] == 0x01 && CodecId[2] == 0x01;

    public bool IsLzma2 => CodecId.Length == 1 && CodecId[0] == 0x21;

    public bool IsAes => CodecId.Length == 4 && CodecId[0] == 0x06 && CodecId[1] == 0xF1 && CodecId[2] == 0x07 && CodecId[3] == 0x01;

    public bool IsDelta => CodecId.Length == 1 && CodecId[0] == 0x03;

    public bool IsBcj => TryGetBcjFilterId(out _);

    public bool IsPostFilter => IsDelta || IsBcj;

    public bool IsSupported => IsCopy || IsLzma1 || IsLzma2 || IsAes || IsDelta || IsBcj;

    public string Name => IsCopy ? "Copy"
        : IsLzma1 ? "LZMA"
        : IsLzma2 ? "LZMA2"
        : IsAes ? "AES"
        : IsDelta ? "Delta"
        : IsBcj ? "BCJ"
        : Convert.ToHexString(CodecId);

    public bool TryGetBcjFilterId(out ulong filterId)
    {
        filterId = 0;
        if (CodecId.Length == 4 && CodecId[0] == 0x03 && CodecId[1] == 0x03)
        {
            filterId = (CodecId[2], CodecId[3]) switch
            {
                (0x01, 0x03) => NativeLzmaFilter.X86,
                (0x02, 0x05) => NativeLzmaFilter.PowerPc,
                (0x04, 0x01) => NativeLzmaFilter.Ia64,
                (0x05, 0x01) => NativeLzmaFilter.Arm,
                (0x07, 0x01) => NativeLzmaFilter.ArmThumb,
                (0x08, 0x05) => NativeLzmaFilter.Sparc,
                _ => 0
            };
        }
        else if (CodecId.Length == 1)
        {
            filterId = CodecId[0] switch
            {
                0x0A => NativeLzmaFilter.Arm64,
                0x0B => NativeLzmaFilter.RiscV,
                _ => 0
            };
        }
        return filterId != 0;
    }

    public static SevenZipCoder CreateLzma1(byte[] properties)
    {
        return new SevenZipCoder
        {
            CodecId = [0x03, 0x01, 0x01],
            Properties = properties
        };
    }

    public static SevenZipCoder CreateAes(byte[] properties)
    {
        return new SevenZipCoder
        {
            CodecId = [0x06, 0xF1, 0x07, 0x01],
            Properties = properties
        };
    }
}

internal sealed record SevenZipChainStep(SevenZipCoder Coder, int CoderIndex, long OutputSize);

internal sealed class SevenZipFolder
{
    public List<SevenZipCoder> Coders { get; } = [];
    public List<(long InIndex, long OutIndex)> BindPairs { get; } = [];
    public List<long> PackedStreamIndices { get; } = [];
    public long TotalInStreams { get; set; }
    public long TotalOutStreams { get; set; }
    public long FinalOutputIndex { get; set; } = -1;
    public long[] UnpackSizes { get; set; } = [];
    public uint? Crc { get; set; }
    public int StreamCount { get; set; } = 1;

    /// <summary>Total packed bytes for this folder, relative to the archive data base.</summary>
    public long PackOffset { get; set; }
    public long PackSize { get; set; }

    public long UnpackSize => FinalOutputIndex >= 0 && FinalOutputIndex < UnpackSizes.Length
        ? UnpackSizes[FinalOutputIndex]
        : 0;

    public bool IsEncrypted => Coders.Any(c => c.IsAes);

    public bool IsSupportedLinearChain()
    {
        try
        {
            _ = GetLinearChain();
            return true;
        }
        catch (SevenZipUnsupportedFeatureException)
        {
            return false;
        }
    }

    public IReadOnlyList<SevenZipChainStep> GetLinearChain()
    {
        if (PackedStreamIndices.Count != 1)
        {
            throw new SevenZipUnsupportedFeatureException("7z folders with multiple packed streams are not supported by the built-in engine.");
        }

        if (Coders.Count == 0 || UnpackSizes.Length != TotalOutStreams)
        {
            throw new InvalidDataException("The 7z folder definition is incomplete.");
        }

        foreach (var coder in Coders)
        {
            if (coder.NumInStreams != 1 || coder.NumOutStreams != 1)
            {
                throw new SevenZipUnsupportedFeatureException("7z folders with complex coders are not supported by the built-in engine.");
            }
            if (!coder.IsSupported)
            {
                throw new SevenZipUnsupportedFeatureException($"The 7z coder '{coder.Name}' is not supported by the built-in engine.");
            }
        }

        // Every coder now has exactly one input and one output, so the global stream
        // indices map one-to-one onto coder indices.
        if (TotalInStreams != Coders.Count || TotalOutStreams != Coders.Count)
        {
            throw new InvalidDataException("The 7z folder stream counts are inconsistent.");
        }

        var start = (int)PackedStreamIndices[0];
        if (start < 0 || start >= Coders.Count)
        {
            throw new InvalidDataException("The 7z folder packed stream index is out of range.");
        }

        var next = new Dictionary<int, int>();
        foreach (var (inIndex, outIndex) in BindPairs)
        {
            if (inIndex < 0 || inIndex >= Coders.Count || outIndex < 0 || outIndex >= Coders.Count)
            {
                throw new InvalidDataException("The 7z folder bind pair is out of range.");
            }
            if (!next.TryAdd((int)outIndex, (int)inIndex))
            {
                throw new SevenZipUnsupportedFeatureException("The 7z folder contains a branching coder graph.");
            }
        }

        var chain = new List<SevenZipChainStep>(Coders.Count);
        var visited = new HashSet<int>();
        var current = start;
        while (true)
        {
            if (!visited.Add(current))
            {
                throw new InvalidDataException("The 7z folder coder graph contains a cycle.");
            }

            chain.Add(new SevenZipChainStep(Coders[current], current, UnpackSizes[current]));
            if (!next.TryGetValue(current, out var nextCoder))
            {
                break;
            }
            current = nextCoder;
        }

        if (chain.Count != Coders.Count || chain[^1].CoderIndex != FinalOutputIndex)
        {
            throw new SevenZipUnsupportedFeatureException("The 7z folder is not a simple linear coder chain.");
        }

        ValidateFilterChain(chain);
        return chain;
    }

    /// <summary>
    /// Validates coder properties and Delta/BCJ post-filter placement at open time so unsupported
    /// chains reject the in-house reader before extraction starts and ArchiveEngine can fall back
    /// to SharpCompress without partial output or reset progress.
    /// </summary>
    private static void ValidateFilterChain(IReadOnlyList<SevenZipChainStep> chain)
    {
        for (var i = 0; i < chain.Count; i++)
        {
            var step = chain[i];
            var coder = step.Coder;
            if (step.OutputSize < 0)
            {
                throw new InvalidDataException("The 7z coder has a negative output size.");
            }

            if (coder.IsLzma1 || coder.IsLzma2)
            {
                if (!NativeLzmaStream.TryParseRawProperties(
                        coder.Properties,
                        coder.IsLzma2,
                        out var dictionarySize,
                        out _,
                        out _,
                        out _))
                {
                    throw new InvalidDataException($"The 7z {coder.Name} coder properties are invalid.");
                }

                if (dictionarySize < 4096 || dictionarySize > NativeLzma.DictionaryLimit)
                {
                    throw new SevenZipUnsupportedFeatureException(
                        $"The 7z {coder.Name} dictionary size is not supported by the built-in decoder.");
                }

                var filterCount = 0;
                while (i + 1 < chain.Count && chain[i + 1].Coder.IsPostFilter)
                {
                    i++;
                    filterCount++;
                    var filterStep = chain[i];
                    var filter = filterStep.Coder;
                    if (filterStep.OutputSize != step.OutputSize)
                    {
                        throw new InvalidDataException("The 7z filter coder has a mismatched output size.");
                    }

                    if (filter.IsDelta)
                    {
                        if (filter.Properties is null || filter.Properties.Length != 1)
                        {
                            throw new InvalidDataException("The 7z Delta coder properties are invalid.");
                        }
                    }
                    else if (filter.Properties is { Length: > 0 })
                    {
                        throw new SevenZipUnsupportedFeatureException($"The 7z coder '{filter.Name}' uses unsupported properties.");
                    }
                }

                if (filterCount > NativeLzmaFilter.MaxFilters - 1)
                {
                    throw new SevenZipUnsupportedFeatureException("The 7z archive uses a coder chain with too many filters for the built-in engine.");
                }

                if (filterCount > 0 && NativeLzma.Api is null)
                {
                    throw new SevenZipUnsupportedFeatureException("The 7z archive uses a filtered coder chain that requires the native LZMA decoder.");
                }
            }
            else if (coder.IsPostFilter)
            {
                throw new SevenZipUnsupportedFeatureException($"The 7z coder '{coder.Name}' is not attached to a supported LZMA coder.");
            }
        }
    }
}

internal sealed class SevenZipPackInfo
{
    public long PackPos { get; set; }
    public long[] PackSizes { get; set; } = [];
    public uint?[] PackCrcs { get; set; } = [];
}

internal sealed class SevenZipSubStream
{
    public int FolderIndex { get; init; }
    public long Offset { get; init; }
    public long Size { get; init; }
    public uint? Crc { get; init; }
    public long CompressedSize { get; init; }
}

internal sealed class SevenZipStreamsInfo
{
    public SevenZipPackInfo? PackInfo { get; set; }
    public List<SevenZipFolder> Folders { get; } = [];
    public List<SevenZipSubStream> Streams { get; } = [];
}

internal sealed class SevenZipFileRecord
{
    public string Name { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public bool IsEmptyStream { get; set; }
    public bool IsEmptyFile { get; set; }
    public bool IsAnti { get; set; }
    public long Size { get; set; }
    public uint? Crc { get; set; }
    public DateTime? LastModified { get; set; }
    public uint? Attributes { get; set; }
    public int StreamIndex { get; set; } = -1;
    public int FolderIndex { get; set; } = -1;
    public long CompressedSize { get; set; }
}

internal sealed class SevenZipArchiveHeader
{
    public SevenZipStreamsInfo? MainStreams { get; set; }
    public List<SevenZipFileRecord> Files { get; } = [];
}

internal static class SevenZipHeaderParser
{
    private const int MaxCoders = 64;
    private const int MaxStreams = 1_000_000;

    public static SevenZipArchiveHeader ParseHeader(byte[] bytes)
    {
        var reader = new SevenZipBinaryReader(bytes);
        var marker = reader.ReadByte();
        if (marker != SevenZipIds.Header)
        {
            throw new InvalidDataException("The 7z header marker is invalid.");
        }

        var header = new SevenZipArchiveHeader();
        while (true)
        {
            var property = reader.ReadByte();
            switch (property)
            {
                case SevenZipIds.End:
                    ResolveFiles(header);
                    return header;

                case SevenZipIds.ArchiveProperties:
                    ParseArchiveProperties(reader);
                    break;

                case SevenZipIds.AdditionalStreamsInfo:
                    // Additional streams are only needed for externally stored properties, which
                    // the in-house reader rejects; still consume the structure to keep parsing.
                    _ = ParseStreamsInfo(reader);
                    break;

                case SevenZipIds.MainStreamsInfo:
                    header.MainStreams = ParseStreamsInfo(reader);
                    break;

                case SevenZipIds.FilesInfo:
                    ParseFilesInfo(reader, header);
                    break;

                default:
                    throw new InvalidDataException($"Unexpected 7z header property 0x{property:X2}.");
            }
        }
    }

    public static SevenZipStreamsInfo ParseStreamsInfo(SevenZipBinaryReader reader)
    {
        var info = new SevenZipStreamsInfo();
        var state = new SubStreamsState();
        while (true)
        {
            var tag = reader.ReadByte();
            switch (tag)
            {
                case SevenZipIds.End:
                    ResolveStreams(info, state);
                    return info;

                case SevenZipIds.PackInfo:
                    info.PackInfo = ParsePackInfo(reader);
                    break;

                case SevenZipIds.UnpackInfo:
                    ParseUnpackInfo(reader, info);
                    break;

                case SevenZipIds.SubStreamsInfo:
                    ParseSubStreamsInfo(reader, info, state);
                    break;

                default:
                    throw new InvalidDataException($"Unexpected 7z streams property 0x{tag:X2}.");
            }
        }
    }

    private static void ParseArchiveProperties(SevenZipBinaryReader reader)
    {
        while (true)
        {
            var type = reader.ReadByte();
            if (type == SevenZipIds.End)
            {
                return;
            }
            var size = ReadLength(reader);
            reader.Skip(size);
        }
    }

    private static SevenZipPackInfo ParsePackInfo(SevenZipBinaryReader reader)
    {
        var info = new SevenZipPackInfo
        {
            PackPos = ReadLength64(reader)
        };
        var count = ReadCount(reader, MaxStreams);
        while (true)
        {
            var tag = reader.ReadByte();
            if (tag == SevenZipIds.End)
            {
                break;
            }
            if (tag == SevenZipIds.Size)
            {
                var sizes = new long[count];
                for (var i = 0; i < count; i++)
                {
                    sizes[i] = ReadLength64(reader);
                }
                info.PackSizes = sizes;
            }
            else if (tag == SevenZipIds.Crc)
            {
                info.PackCrcs = reader.ReadDigests(count);
            }
            else
            {
                throw new InvalidDataException($"Unexpected 7z pack info property 0x{tag:X2}.");
            }
        }

        if (info.PackSizes.Length != count)
        {
            throw new InvalidDataException("The 7z pack info is missing stream sizes.");
        }
        return info;
    }

    private static void ParseUnpackInfo(SevenZipBinaryReader reader, SevenZipStreamsInfo info)
    {
        var hasFolderSizes = false;
        while (true)
        {
            var tag = reader.ReadByte();
            if (tag == SevenZipIds.End)
            {
                break;
            }

            if (tag == SevenZipIds.Folder)
            {
                var count = ReadCount(reader, MaxStreams);
                var external = reader.ReadByte();
                if (external != 0)
                {
                    throw new SevenZipUnsupportedFeatureException("7z folders stored in additional streams are not supported by the built-in engine.");
                }

                for (var i = 0; i < count; i++)
                {
                    info.Folders.Add(ParseFolder(reader));
                }
            }
            else if (tag == SevenZipIds.CodersUnpackSize)
            {
                foreach (var folder in info.Folders)
                {
                    if (folder.TotalOutStreams <= 0 || folder.TotalOutStreams > MaxStreams)
                    {
                        throw new InvalidDataException("The 7z folder output stream count is invalid.");
                    }
                    var sizes = new long[folder.TotalOutStreams];
                    for (var i = 0; i < sizes.Length; i++)
                    {
                        sizes[i] = ReadLength64(reader);
                    }
                    folder.UnpackSizes = sizes;
                }
                hasFolderSizes = true;
            }
            else if (tag == SevenZipIds.Crc)
            {
                var crcs = reader.ReadDigests(info.Folders.Count);
                for (var i = 0; i < crcs.Length; i++)
                {
                    info.Folders[i].Crc = crcs[i];
                }
            }
            else
            {
                throw new InvalidDataException($"Unexpected 7z unpack info property 0x{tag:X2}.");
            }
        }

        if (info.Folders.Count > 0 && !hasFolderSizes)
        {
            throw new InvalidDataException("The 7z unpack info is missing folder output sizes.");
        }
    }

    private static SevenZipFolder ParseFolder(SevenZipBinaryReader reader)
    {
        var folder = new SevenZipFolder();
        var coderCount = ReadCount(reader, MaxCoders);
        if (coderCount == 0)
        {
            throw new InvalidDataException("The 7z folder must contain at least one coder.");
        }

        long totalIn = 0;
        long totalOut = 0;
        for (var i = 0; i < coderCount; i++)
        {
            var flags = reader.ReadByte();
            var idSize = flags & 0x0F;
            var complex = (flags & 0x10) != 0;
            var hasAttributes = (flags & 0x20) != 0;
            if ((flags & 0x80) != 0)
            {
                throw new SevenZipUnsupportedFeatureException("7z alternative coder methods are not supported by the built-in engine.");
            }
            if (idSize == 0)
            {
                throw new InvalidDataException("The 7z coder has an empty codec id.");
            }

            var codecId = reader.ReadBytes(idSize);
            var coder = new SevenZipCoder { CodecId = codecId };
            if (complex)
            {
                coder.NumInStreams = ReadLength64(reader);
                coder.NumOutStreams = ReadLength64(reader);
                if (coder.NumInStreams < 1 || coder.NumOutStreams < 1 ||
                    coder.NumInStreams > MaxStreams || coder.NumOutStreams > MaxStreams)
                {
                    throw new InvalidDataException("The 7z coder stream counts are invalid.");
                }
            }
            if (hasAttributes)
            {
                var propSize = ReadCount(reader, int.MaxValue);
                coder.Properties = reader.ReadBytes(propSize);
            }

            totalIn = checked(totalIn + coder.NumInStreams);
            totalOut = checked(totalOut + coder.NumOutStreams);
            if (totalIn > MaxStreams || totalOut > MaxStreams)
            {
                throw new InvalidDataException("The 7z folder has too many streams.");
            }
            folder.Coders.Add(coder);
        }

        folder.TotalInStreams = totalIn;
        folder.TotalOutStreams = totalOut;
        if (totalOut < 1)
        {
            throw new InvalidDataException("The 7z folder has no output stream.");
        }

        var bindPairCount = totalOut - 1;
        for (long i = 0; i < bindPairCount; i++)
        {
            var inIndex = ReadLength64(reader);
            var outIndex = ReadLength64(reader);
            if (inIndex < 0 || inIndex >= totalIn || outIndex < 0 || outIndex >= totalOut)
            {
                throw new InvalidDataException("The 7z folder bind pair is out of range.");
            }
            folder.BindPairs.Add((inIndex, outIndex));
        }

        var expectedPacked = totalIn - bindPairCount;
        if (expectedPacked < 1)
        {
            throw new InvalidDataException("The 7z folder has no packed stream.");
        }

        var explicitPacked = new List<long>();
        if (expectedPacked > 1)
        {
            for (long i = 0; i < expectedPacked; i++)
            {
                var index = ReadLength64(reader);
                if (index < 0 || index >= totalIn)
                {
                    throw new InvalidDataException("The 7z folder packed stream index is out of range.");
                }
                explicitPacked.Add(index);
            }
        }

        var boundInputs = new HashSet<long>();
        var boundOutputs = new HashSet<long>();
        foreach (var (inIndex, outIndex) in folder.BindPairs)
        {
            if (!boundInputs.Add(inIndex))
            {
                throw new InvalidDataException("The 7z folder binds one input stream twice.");
            }
            boundOutputs.Add(outIndex);
        }

        var unboundInputs = new List<long>();
        for (long i = 0; i < totalIn; i++)
        {
            if (!boundInputs.Contains(i))
            {
                unboundInputs.Add(i);
            }
        }

        if (expectedPacked == 1)
        {
            if (unboundInputs.Count != 1)
            {
                throw new InvalidDataException("The 7z folder packed stream is ambiguous.");
            }
            folder.PackedStreamIndices.Add(unboundInputs[0]);
        }
        else
        {
            folder.PackedStreamIndices.AddRange(explicitPacked);
        }

        var unboundOutputs = new List<long>();
        for (long i = 0; i < totalOut; i++)
        {
            if (!boundOutputs.Contains(i))
            {
                unboundOutputs.Add(i);
            }
        }
        if (unboundOutputs.Count == 1)
        {
            folder.FinalOutputIndex = unboundOutputs[0];
        }

        return folder;
    }

    private sealed class SubStreamsState
    {
        public int[]? NumUnpackStreams { get; set; }
        public List<long>? Sizes { get; set; }
        public bool HasSizes { get; set; }
        public uint?[]? Crcs { get; set; }
        public bool HasCrcs { get; set; }
    }

    private static void ParseSubStreamsInfo(SevenZipBinaryReader reader, SevenZipStreamsInfo info, SubStreamsState state)
    {
        while (true)
        {
            var tag = reader.ReadByte();
            if (tag == SevenZipIds.End)
            {
                return;
            }

            if (tag == SevenZipIds.NumUnpackStream)
            {
                var nums = new int[info.Folders.Count];
                for (var i = 0; i < nums.Length; i++)
                {
                    var value = ReadLength64(reader);
                    if (value < 1 || value > MaxStreams)
                    {
                        throw new InvalidDataException("The 7z folder has an invalid substream count.");
                    }
                    nums[i] = (int)value;
                }
                state.NumUnpackStreams = nums;
            }
            else if (tag == SevenZipIds.Size)
            {
                var sizes = new List<long>();
                for (var i = 0; i < info.Folders.Count; i++)
                {
                    var count = state.NumUnpackStreams?[i] ?? 1;
                    for (var j = 0; j < count - 1; j++)
                    {
                        sizes.Add(ReadLength64(reader));
                    }
                }
                state.Sizes = sizes;
                state.HasSizes = true;
            }
            else if (tag == SevenZipIds.Crc)
            {
                var digestCount = 0;
                for (var i = 0; i < info.Folders.Count; i++)
                {
                    var count = state.NumUnpackStreams?[i] ?? 1;
                    if (count != 1 || info.Folders[i].Crc is null)
                    {
                        digestCount = checked(digestCount + count);
                    }
                }
                state.Crcs = reader.ReadDigests(digestCount);
                state.HasCrcs = true;
            }
            else
            {
                throw new InvalidDataException($"Unexpected 7z substreams property 0x{tag:X2}.");
            }
        }
    }

    private static void ResolveStreams(SevenZipStreamsInfo info, SubStreamsState state)
    {
        if (info.Folders.Count == 0)
        {
            if (info.PackInfo is { PackSizes.Length: > 0 })
            {
                throw new InvalidDataException("The 7z archive has packed data but no folders.");
            }
            return;
        }

        var packInfo = info.PackInfo ?? throw new InvalidDataException("The 7z archive is missing pack info.");
        var packSizes = packInfo.PackSizes;
        var packCursor = 0;
        long cumulativePack = 0;
        var sizeIndex = 0;
        var digestIndex = 0;

        for (var folderIndex = 0; folderIndex < info.Folders.Count; folderIndex++)
        {
            var folder = info.Folders[folderIndex];
            if (folder.FinalOutputIndex < 0 || folder.UnpackSizes.Length != folder.TotalOutStreams)
            {
                if (!folder.IsSupportedLinearChain())
                {
                    // Keep parsing metadata for unsupported folders; the engine will fall back.
                    folder.FinalOutputIndex = folder.TotalOutStreams - 1;
                }
            }
            if (folder.UnpackSizes.Length != folder.TotalOutStreams)
            {
                throw new InvalidDataException("The 7z folder output size table is incomplete.");
            }

            var packStreamCount = folder.PackedStreamIndices.Count;
            if (packStreamCount <= 0)
            {
                throw new InvalidDataException("The 7z folder has no packed stream.");
            }

            long folderPackSize = 0;
            for (var i = 0; i < packStreamCount; i++)
            {
                if (packCursor >= packSizes.Length)
                {
                    throw new InvalidDataException("The 7z pack info has too few stream sizes.");
                }
                folderPackSize = checked(folderPackSize + packSizes[packCursor++]);
            }
            folder.PackOffset = checked(packInfo.PackPos + cumulativePack);
            folder.PackSize = folderPackSize;
            cumulativePack = checked(cumulativePack + folderPackSize);

            var streamCount = state.NumUnpackStreams?[folderIndex] ?? 1;
            if (streamCount < 1)
            {
                throw new InvalidDataException("The 7z folder has an invalid substream count.");
            }
            folder.StreamCount = streamCount;
            var folderUnpack = folder.UnpackSize;
            if (folderUnpack < 0)
            {
                throw new InvalidDataException("The 7z folder has a negative output size.");
            }

            var sizes = new long[streamCount];
            if (streamCount == 1)
            {
                sizes[0] = folderUnpack;
            }
            else
            {
                if (!state.HasSizes || state.Sizes is null)
                {
                    throw new InvalidDataException("The 7z archive is missing substream sizes.");
                }
                long sum = 0;
                for (var i = 0; i < streamCount - 1; i++)
                {
                    if (sizeIndex >= state.Sizes.Count)
                    {
                        throw new InvalidDataException("The 7z archive has too few substream sizes.");
                    }
                    sizes[i] = state.Sizes[sizeIndex++];
                    sum = checked(sum + sizes[i]);
                }
                var last = folderUnpack - sum;
                if (last < 0)
                {
                    throw new InvalidDataException("The 7z substream sizes exceed their folder size.");
                }
                sizes[streamCount - 1] = last;
            }

            long offset = 0;
            for (var i = 0; i < streamCount; i++)
            {
                uint? crc;
                if (streamCount == 1 && folder.Crc is not null)
                {
                    crc = folder.Crc;
                }
                else
                {
                    crc = null;
                    if (state.HasCrcs)
                    {
                        if (state.Crcs is null || digestIndex >= state.Crcs.Length)
                        {
                            throw new InvalidDataException("The 7z archive has too few substream digests.");
                        }
                        crc = state.Crcs[digestIndex++];
                    }
                    if (i == streamCount - 1 && crc is null && folder.Crc is not null)
                    {
                        crc = folder.Crc;
                    }
                }

                info.Streams.Add(new SevenZipSubStream
                {
                    FolderIndex = folderIndex,
                    Offset = offset,
                    Size = sizes[i],
                    Crc = crc,
                    CompressedSize = streamCount == 1 ? folderPackSize : 0
                });
                offset = checked(offset + sizes[i]);
            }

            if (offset != folderUnpack)
            {
                throw new InvalidDataException("The 7z substream sizes do not add up to the folder size.");
            }
        }

        if (packCursor != packSizes.Length)
        {
            throw new InvalidDataException("The 7z pack info has more streams than the folders reference.");
        }
        if (state.HasSizes && state.Sizes is not null && sizeIndex != state.Sizes.Count)
        {
            throw new InvalidDataException("The 7z substream size table has unexpected extra entries.");
        }
        if (state.HasCrcs && state.Crcs is not null && digestIndex != state.Crcs.Length)
        {
            throw new InvalidDataException("The 7z substream digest table has unexpected extra entries.");
        }
    }

    private static void ParseFilesInfo(SevenZipBinaryReader reader, SevenZipArchiveHeader header)
    {
        var count = ReadCount(reader, MaxStreams);
        var files = new List<SevenZipFileRecord>(count);
        for (var i = 0; i < count; i++)
        {
            files.Add(new SevenZipFileRecord());
        }

        bool[]? emptyStreams = null;
        bool[]? emptyFiles = null;
        bool[]? anti = null;
        string[]? names = null;

        while (true)
        {
            var type = reader.ReadByte();
            if (type == SevenZipIds.End)
            {
                break;
            }

            var size = ReadCount(reader, int.MaxValue);
            var data = reader.ReadBytes(size);
            var sub = new SevenZipBinaryReader(data);

            switch (type)
            {
                case SevenZipIds.EmptyStream:
                    emptyStreams = sub.ReadBitVector(count);
                    break;

                case SevenZipIds.EmptyFile:
                    emptyFiles = sub.ReadBitVector(CountEmptyStreams(emptyStreams, files));
                    break;

                case SevenZipIds.Anti:
                    anti = sub.ReadBitVector(CountEmptyStreams(emptyStreams, files));
                    break;

                case SevenZipIds.Name:
                {
                    var external = sub.ReadByte();
                    if (external != 0)
                    {
                        throw new SevenZipUnsupportedFeatureException("7z file names stored in additional streams are not supported by the built-in engine.");
                    }
                    names = ReadNames(sub, count);
                    break;
                }

                case SevenZipIds.CTime:
                case SevenZipIds.ATime:
                case SevenZipIds.MTime:
                {
                    var values = ReadFileTimes(sub, count);
                    if (type == SevenZipIds.MTime)
                    {
                        for (var i = 0; i < count; i++)
                        {
                            files[i].LastModified = values[i];
                        }
                    }
                    break;
                }

                case SevenZipIds.WinAttributes:
                {
                    var values = ReadAttributes(sub, count);
                    for (var i = 0; i < count; i++)
                    {
                        files[i].Attributes = values[i];
                    }
                    break;
                }

                default:
                    // Unknown/optional properties (comment, start position, dummy, ...) are ignored.
                    break;
            }
        }

        if (count > 0 && names is null)
        {
            throw new InvalidDataException("The 7z archive header does not contain file names.");
        }

        var emptyIndex = 0;
        for (var i = 0; i < count; i++)
        {
            var file = files[i];
            var isEmptyStream = emptyStreams?[i] ?? false;
            file.IsEmptyStream = isEmptyStream;
            if (isEmptyStream)
            {
                file.IsEmptyFile = emptyFiles?[emptyIndex] ?? false;
                file.IsAnti = anti?[emptyIndex] ?? false;
                emptyIndex++;
            }

            var name = names?[i] ?? string.Empty;
            name = name.Replace('\\', '/');
            if (name.EndsWith('/'))
            {
                name = name.TrimEnd('/');
                file.IsDirectory = true;
            }
            file.Name = name;
            if (isEmptyStream && !file.IsEmptyFile)
            {
                file.IsDirectory = true;
            }
        }

        header.Files.AddRange(files);
    }

    private static int CountEmptyStreams(bool[]? emptyStreams, List<SevenZipFileRecord> files)
    {
        if (emptyStreams is null)
        {
            return 0;
        }
        var count = 0;
        for (var i = 0; i < emptyStreams.Length; i++)
        {
            if (emptyStreams[i])
            {
                count++;
            }
        }
        return count;
    }

    private static string[] ReadNames(SevenZipBinaryReader reader, int count)
    {
        var remaining = reader.Remaining;
        if (remaining < 2)
        {
            throw new InvalidDataException("The 7z file name table is truncated.");
        }

        var raw = reader.ReadBytes(remaining);
        var names = new string[count];
        var position = 0;
        for (var i = 0; i < count; i++)
        {
            var start = position;
            while (true)
            {
                if (position + 1 >= raw.Length)
                {
                    throw new InvalidDataException("The 7z file name table is truncated.");
                }
                if (raw[position] == 0 && raw[position + 1] == 0)
                {
                    break;
                }
                position += 2;
            }

            names[i] = Encoding.Unicode.GetString(raw, start, position - start);
            position += 2;
        }

        for (var i = position; i < raw.Length; i++)
        {
            if (raw[i] != 0)
            {
                throw new InvalidDataException("The 7z file name table has unexpected trailing data.");
            }
        }
        return names;
    }

    private static DateTime?[] ReadFileTimes(SevenZipBinaryReader reader, int count)
    {
        var allDefined = reader.ReadByte() != 0;
        bool[]? defined = allDefined ? null : reader.ReadBitVector(count);
        var external = reader.ReadByte();
        if (external != 0)
        {
            throw new SevenZipUnsupportedFeatureException("7z timestamps stored in additional streams are not supported by the built-in engine.");
        }

        var result = new DateTime?[count];
        for (var i = 0; i < count; i++)
        {
            if (defined is not null && !defined[i])
            {
                continue;
            }
            var fileTime = reader.ReadUInt64Real();
            if (fileTime == 0)
            {
                continue;
            }
            try
            {
                result[i] = DateTime.FromFileTimeUtc((long)fileTime);
            }
            catch (ArgumentOutOfRangeException)
            {
                result[i] = null;
            }
        }
        return result;
    }

    private static uint?[] ReadAttributes(SevenZipBinaryReader reader, int count)
    {
        var allDefined = reader.ReadByte() != 0;
        bool[]? defined = allDefined ? null : reader.ReadBitVector(count);
        var external = reader.ReadByte();
        if (external != 0)
        {
            throw new SevenZipUnsupportedFeatureException("7z attributes stored in additional streams are not supported by the built-in engine.");
        }

        var result = new uint?[count];
        for (var i = 0; i < count; i++)
        {
            if (defined is not null && !defined[i])
            {
                continue;
            }
            result[i] = reader.ReadUInt32();
        }
        return result;
    }

    private static void ResolveFiles(SevenZipArchiveHeader header)
    {
        var streams = header.MainStreams?.Streams ?? [];
        var streamIndex = 0;
        var resolved = new List<SevenZipFileRecord>(header.Files.Count);

        foreach (var file in header.Files)
        {
            if (file.IsAnti)
            {
                continue;
            }

            if (!file.IsEmptyStream)
            {
                if (streamIndex >= streams.Count)
                {
                    throw new InvalidDataException("The 7z archive has more files with data than data streams.");
                }

                var stream = streams[streamIndex];
                file.StreamIndex = streamIndex;
                file.FolderIndex = stream.FolderIndex;
                file.Size = stream.Size;
                file.Crc = stream.Crc;
                file.CompressedSize = stream.CompressedSize;
                streamIndex++;
            }
            else
            {
                file.StreamIndex = -1;
                file.FolderIndex = -1;
                file.Size = 0;
                file.Crc = null;
                file.CompressedSize = 0;
            }

            if (string.IsNullOrEmpty(file.Name))
            {
                throw new InvalidDataException("The 7z archive contains a file with an empty name.");
            }

            resolved.Add(file);
        }

        if (streamIndex != streams.Count)
        {
            throw new InvalidDataException("The 7z archive has more data streams than files.");
        }

        header.Files.Clear();
        header.Files.AddRange(resolved);
    }

    private static long ReadLength64(SevenZipBinaryReader reader)
    {
        var value = reader.ReadUInt64();
        if (value > long.MaxValue)
        {
            throw new InvalidDataException("The 7z archive contains a size or offset that is too large.");
        }
        return (long)value;
    }

    private static int ReadLength(SevenZipBinaryReader reader)
    {
        var value = reader.ReadUInt64();
        if (value > int.MaxValue)
        {
            throw new InvalidDataException("The 7z archive contains a header property that is too large.");
        }
        return (int)value;
    }

    private static int ReadCount(SevenZipBinaryReader reader, int max)
    {
        var value = reader.ReadUInt64();
        if (value > (ulong)max)
        {
            throw new InvalidDataException("The 7z archive contains an invalid item count.");
        }
        return (int)value;
    }
}
