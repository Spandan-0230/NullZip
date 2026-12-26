using System.Security.Cryptography;
using System.Text;
using SharpCompress.Compressors.LZMA;

namespace NullZip.Core.Engine.SevenZip;

internal sealed class SevenZipWriteEntry
{
    public required string EntryName { get; init; }
    public bool IsDirectory { get; init; }
    public string? SourcePath { get; init; }
    public long Size { get; init; }
    public DateTime LastWriteTimeUtc { get; init; } = DateTime.UtcNow;
    public uint Attributes { get; init; }

    public string NormalizedName
    {
        get
        {
            var normalized = EntryName.Replace('\\', '/').TrimEnd('/');
            return normalized;
        }
    }
}

internal sealed class SevenZipWriteOptions
{
    public int CompressionLevel { get; init; } = 5;
    public int BufferSize { get; init; } = 256 * 1024;
    public string? Password { get; init; }
    public bool EncryptHeaders { get; init; }
    public bool Solid { get; init; } = true;
    public byte[]? SfxStub { get; init; }
    public Func<SevenZipWriteEntry, Stream>? OpenSource { get; init; }
    public Action<SevenZipWriteEntry>? OnEntryStarted { get; init; }
    public Action<SevenZipWriteEntry>? OnEntryCompleted { get; init; }
    public Action<int>? OnDataRead { get; init; }
    public Action? Checkpoint { get; init; }
}

internal sealed class SevenZipWriteResult
{
    public long ArchiveSize { get; init; }
    public long DataPackedSize { get; init; }
    public int EntryCount { get; init; }
    public int StreamCount { get; init; }
    public int FolderCount { get; init; }
    public long TotalUnpackSize { get; init; }
}

internal static class SevenZipArchiveWriter
{
    private const int AesCycles = 19;

    public static SevenZipWriteResult Write(Stream output, IReadOnlyList<SevenZipWriteEntry> sourceEntries, SevenZipWriteOptions options)
    {
        if (!output.CanSeek || !output.CanWrite)
        {
            throw new ArgumentException("The 7z writer requires a seekable writable stream.", nameof(output));
        }

        var entries = sourceEntries.Select(e => new NormalizedEntry(e)).ToList();
        if (entries.Count == 0)
        {
            throw new ArgumentException("At least one entry is required to create a 7z archive.");
        }

        var password = string.IsNullOrEmpty(options.Password) ? null : options.Password;
        var encryptHeaders = password is not null && options.EncryptHeaders;
        var encryptData = password is not null;
        var keyCache = new SevenZipKeyCache();
        var bufferSize = Math.Max(64 * 1024, options.BufferSize);
        var buffer = new byte[bufferSize];

        var stub = options.SfxStub ?? [];
        output.Position = 0;
        if (stub.Length > 0)
        {
            output.Write(stub, 0, stub.Length);
        }
        var signatureOffset = output.Position;
        output.Write(new byte[32], 0, 32); // signature header placeholder
        var dataStart = output.Position;

        var folders = BuildFolders(entries, options.Solid);
        foreach (var folder in folders)
        {
            var folderStart = output.Position;
            SevenZipAesParameters? aesParameters = encryptData ? SevenZipAesParameters.CreateDefaults() : null;
            using var encryptedSink = aesParameters is not null
                ? new AesCbcEncryptStream(output, keyCache.GetKey(password!, AesCycles, aesParameters.Salt), aesParameters.Iv)
                : null;
            Stream compressedTarget = (Stream?)encryptedSink ?? output;
            var (dictSize, fastBytes) = GetLzmaSettings(options.CompressionLevel);
            var encoderProps = new LzmaEncoderProperties(eos: true, dictionary: dictSize, numFastBytes: fastBytes);

            LzmaStream? encoder = null;
            byte[]? lzmaProperties = null;
            long folderUnpackSize = 0;
            try
            {
                encoder = LzmaStream.Create(encoderProps, isLzma2: false, compressedTarget);
                foreach (var streamEntry in folder.Entries)
                {
                    options.Checkpoint?.Invoke();
                    options.OnEntryStarted?.Invoke(streamEntry.Entry.Entry);
                    using var source = OpenEntryStream(streamEntry.Entry.Entry, options);
                    var crc = new Crc32();
                    long streamSize = 0;
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        options.Checkpoint?.Invoke();
                        crc.Append(buffer.AsSpan(0, read));
                        encoder.Write(buffer, 0, read);
                        options.OnDataRead?.Invoke(read);
                        streamSize += read;
                    }

                    streamEntry.ActualSize = streamSize;
                    streamEntry.Crc = crc.Value;
                    folderUnpackSize += streamSize;
                    options.OnEntryCompleted?.Invoke(streamEntry.Entry.Entry);
                }

                lzmaProperties = encoder.Properties is { Length: > 0 } props ? props.ToArray() : null;
                encoder.Dispose();
                encoder = null;
            }
            catch
            {
                encoder?.Dispose();
                throw;
            }

            if (lzmaProperties is null)
            {
                throw new InvalidOperationException("The LZMA encoder did not produce coder properties.");
            }

            long compressedSize;
            if (encryptedSink is not null)
            {
                compressedSize = encryptedSink.PlaintextLength;
                encryptedSink.Finish();
            }
            else
            {
                compressedSize = output.Position - folderStart;
            }

            long packedSize = output.Position - folderStart;
            if (packedSize < 0)
            {
                throw new InvalidOperationException("The 7z writer produced an invalid packed size.");
            }

            if (encryptedSink is not null)
            {
                folder.Coders =
                [
                    SevenZipCoder.CreateAes(aesParameters!.ToProperties()),
                    SevenZipCoder.CreateLzma1(lzmaProperties)
                ];
                folder.BindPairs = [(1, 0)];
                folder.UnpackSizes = [compressedSize, folderUnpackSize];
            }
            else
            {
                folder.Coders = [SevenZipCoder.CreateLzma1(lzmaProperties)];
                folder.BindPairs = [];
                folder.UnpackSizes = [folderUnpackSize];
            }

            folder.PackedSize = packedSize;
            folder.UnpackSize = folderUnpackSize;
        }

        var dataPackedSize = output.Position - dataStart;

        // Build the main header.
        var headerBytes = BuildMainHeader(entries, folders);
        var headerLzmaProps = new LzmaEncoderProperties(eos: true, dictionary: Math.Min(1 << 20, GetLzmaSettings(options.CompressionLevel).DictionarySize), numFastBytes: 64);
        var headerCompressed = CompressBlock(headerBytes, headerLzmaProps, out var headerLzmaProperties);

        SevenZipAesParameters? headerAesParameters = null;
        byte[] packedHeader;
        uint headerCrc = Crc32.Compute(headerBytes);
        if (encryptHeaders)
        {
            headerAesParameters = SevenZipAesParameters.CreateDefaults();
            packedHeader = SevenZipAesHelper.EncryptBlock(headerCompressed, password!, headerAesParameters, keyCache);
        }
        else
        {
            packedHeader = headerCompressed;
        }

        output.Write(packedHeader, 0, packedHeader.Length);

        var outerWriter = new SevenZipBinaryWriter();
        outerWriter.WriteByte(SevenZipIds.EncodedHeader);
        WritePackInfo(outerWriter, dataPackedSize, [packedHeader.Length]);
        outerWriter.WriteByte(SevenZipIds.UnpackInfo);
        outerWriter.WriteByte(SevenZipIds.Folder);
        outerWriter.WriteUInt64(1);
        outerWriter.WriteByte(0); // external
        if (encryptHeaders)
        {
            WriteFolderCoders(outerWriter, [SevenZipCoder.CreateAes(headerAesParameters!.ToProperties()), SevenZipCoder.CreateLzma1(headerLzmaProperties)], [(1, 0)]);
            outerWriter.WriteByte(SevenZipIds.CodersUnpackSize);
            outerWriter.WriteUInt64((ulong)headerCompressed.Length);
            outerWriter.WriteUInt64((ulong)headerBytes.Length);
        }
        else
        {
            WriteFolderCoders(outerWriter, [SevenZipCoder.CreateLzma1(headerLzmaProperties)], []);
            outerWriter.WriteByte(SevenZipIds.CodersUnpackSize);
            outerWriter.WriteUInt64((ulong)headerBytes.Length);
        }
        outerWriter.WriteByte(SevenZipIds.Crc);
        outerWriter.WriteAllDefinedDigests([headerCrc]);
        outerWriter.WriteByte(SevenZipIds.End); // end unpack info
        outerWriter.WriteByte(SevenZipIds.End); // end streams info

        var outerHeader = outerWriter.ToArray();
        output.Write(outerHeader, 0, outerHeader.Length);
        output.Flush();

        var endPosition = output.Position;
        var nextHeaderOffset = checked((ulong)(dataPackedSize + packedHeader.Length));
        var nextHeaderSize = (ulong)outerHeader.Length;
        var nextHeaderCrc = Crc32.Compute(outerHeader);

        var signatureHeader = BuildSignatureHeader(nextHeaderOffset, nextHeaderSize, nextHeaderCrc);
        output.Position = signatureOffset;
        output.Write(signatureHeader, 0, signatureHeader.Length);
        output.Position = endPosition;
        output.Flush();

        var totalStreams = folders.Sum(f => f.Entries.Count);
        var totalUnpack = folders.Sum(f => f.UnpackSize);
        return new SevenZipWriteResult
        {
            ArchiveSize = endPosition - signatureOffset,
            DataPackedSize = dataPackedSize,
            EntryCount = entries.Count,
            StreamCount = totalStreams,
            FolderCount = folders.Count,
            TotalUnpackSize = totalUnpack
        };
    }

    private static Stream OpenEntryStream(SevenZipWriteEntry entry, SevenZipWriteOptions options)
    {
        if (options.OpenSource is not null)
        {
            return options.OpenSource(entry);
        }
        if (string.IsNullOrEmpty(entry.SourcePath))
        {
            throw new InvalidOperationException($"The source for '{entry.EntryName}' is not available.");
        }
        return new FileStream(entry.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, options.BufferSize, FileOptions.SequentialScan);
    }

    private static List<FolderPlan> BuildFolders(List<NormalizedEntry> entries, bool solid)
    {
        var dataEntries = entries.Where(e => !e.IsEmptyStream).ToList();
        var folders = new List<FolderPlan>();
        if (dataEntries.Count == 0)
        {
            return folders;
        }

        if (solid)
        {
            var folder = new FolderPlan();
            foreach (var entry in dataEntries)
            {
                folder.Entries.Add(new StreamPlan(entry));
            }
            folders.Add(folder);
        }
        else
        {
            foreach (var entry in dataEntries)
            {
                var folder = new FolderPlan();
                folder.Entries.Add(new StreamPlan(entry));
                folders.Add(folder);
            }
        }
        return folders;
    }

    private static byte[] BuildMainHeader(List<NormalizedEntry> entries, List<FolderPlan> folders)
    {
        var writer = new SevenZipBinaryWriter();
        writer.WriteByte(SevenZipIds.Header);

        if (folders.Count > 0)
        {
            writer.WriteByte(SevenZipIds.MainStreamsInfo);
            WritePackInfo(writer, 0, folders.Select(f => f.PackedSize).ToArray());

            writer.WriteByte(SevenZipIds.UnpackInfo);
            writer.WriteByte(SevenZipIds.Folder);
            writer.WriteUInt64((ulong)folders.Count);
            writer.WriteByte(0); // external
            foreach (var folder in folders)
            {
                WriteFolderCoders(writer, folder.Coders, folder.BindPairs);
            }
            writer.WriteByte(SevenZipIds.CodersUnpackSize);
            foreach (var folder in folders)
            {
                foreach (var size in folder.UnpackSizes)
                {
                    writer.WriteUInt64((ulong)size);
                }
            }
            writer.WriteByte(SevenZipIds.End); // end unpack info

            writer.WriteByte(SevenZipIds.SubStreamsInfo);
            var multiStreamFolder = folders.Any(f => f.Entries.Count != 1);
            if (multiStreamFolder)
            {
                writer.WriteByte(SevenZipIds.NumUnpackStream);
                foreach (var folder in folders)
                {
                    writer.WriteUInt64((ulong)folder.Entries.Count);
                }
            }
            if (folders.Any(f => f.Entries.Count > 1))
            {
                writer.WriteByte(SevenZipIds.Size);
                foreach (var folder in folders)
                {
                    for (var i = 0; i < folder.Entries.Count - 1; i++)
                    {
                        writer.WriteUInt64((ulong)folder.Entries[i].ActualSize);
                    }
                }
            }
            writer.WriteByte(SevenZipIds.Crc);
            var crcs = folders.SelectMany(f => f.Entries.Select(e => e.Crc ?? 0u)).ToArray();
            writer.WriteAllDefinedDigests(crcs);
            writer.WriteByte(SevenZipIds.End); // end substreams info

            writer.WriteByte(SevenZipIds.End); // end streams info
        }

        writer.WriteByte(SevenZipIds.FilesInfo);
        writer.WriteUInt64((ulong)entries.Count);

        if (entries.Any(e => e.IsEmptyStream))
        {
            WriteProperty(writer, SevenZipIds.EmptyStream, prop =>
            {
                prop.WriteBitVector(entries.Select(e => e.IsEmptyStream).ToArray());
            });
        }

        if (entries.Any(e => e.IsEmptyFile))
        {
            WriteProperty(writer, SevenZipIds.EmptyFile, prop =>
            {
                prop.WriteBitVector(entries.Where(e => e.IsEmptyStream).Select(e => e.IsEmptyFile).ToArray());
            });
        }

        WriteProperty(writer, SevenZipIds.Name, prop =>
        {
            prop.WriteByte(0); // external
            foreach (var entry in entries)
            {
                var bytes = Encoding.Unicode.GetBytes(entry.NormalizedName);
                prop.WriteBytes(bytes);
                prop.WriteByte(0);
                prop.WriteByte(0);
            }
        });

        WriteProperty(writer, SevenZipIds.MTime, prop =>
        {
            prop.WriteByte(1); // all defined
            prop.WriteByte(0); // external
            foreach (var entry in entries)
            {
                prop.WriteUInt64Real(ToFileTime(entry.LastWriteTimeUtc));
            }
        });

        WriteProperty(writer, SevenZipIds.WinAttributes, prop =>
        {
            prop.WriteByte(1); // all defined
            prop.WriteByte(0); // external
            foreach (var entry in entries)
            {
                var attributes = entry.Attributes;
                if (entry.IsDirectory)
                {
                    attributes |= (uint)FileAttributes.Directory;
                }
                else
                {
                    attributes |= (uint)FileAttributes.Archive;
                }
                prop.WriteUInt32(attributes);
            }
        });

        writer.WriteByte(SevenZipIds.End); // end files info
        writer.WriteByte(SevenZipIds.End); // end header
        return writer.ToArray();
    }

    private static void WritePackInfo(SevenZipBinaryWriter writer, long packPos, IReadOnlyList<long> sizes)
    {
        writer.WriteByte(SevenZipIds.PackInfo);
        writer.WriteUInt64((ulong)packPos);
        writer.WriteUInt64((ulong)sizes.Count);
        writer.WriteByte(SevenZipIds.Size);
        foreach (var size in sizes)
        {
            writer.WriteUInt64((ulong)size);
        }
        writer.WriteByte(SevenZipIds.End);
    }

    private static void WriteFolderCoders(SevenZipBinaryWriter writer, IReadOnlyList<SevenZipCoder> coders, IReadOnlyList<(long InIndex, long OutIndex)> bindPairs)
    {
        writer.WriteUInt64((ulong)coders.Count);
        foreach (var coder in coders)
        {
            var flags = (byte)(coder.CodecId.Length & 0x0F);
            if (coder.Properties is not null)
            {
                flags |= 0x20;
            }
            writer.WriteByte(flags);
            writer.WriteBytes(coder.CodecId);
            if (coder.Properties is not null)
            {
                writer.WriteUInt64((ulong)coder.Properties.Length);
                writer.WriteBytes(coder.Properties);
            }
        }
        foreach (var (inIndex, outIndex) in bindPairs)
        {
            writer.WriteUInt64((ulong)inIndex);
            writer.WriteUInt64((ulong)outIndex);
        }
    }

    private static void WriteProperty(SevenZipBinaryWriter writer, byte id, Action<SevenZipBinaryWriter> build)
    {
        var property = new SevenZipBinaryWriter();
        build(property);
        var bytes = property.ToArray();
        writer.WriteByte(id);
        writer.WriteUInt64((ulong)bytes.Length);
        writer.WriteBytes(bytes);
    }

    private static byte[] CompressBlock(byte[] data, LzmaEncoderProperties properties, out byte[] lzmaProperties)
    {
        using var compressed = new MemoryStream();
        using (var encoder = LzmaStream.Create(properties, isLzma2: false, compressed))
        {
            if (data.Length > 0)
            {
                encoder.Write(data, 0, data.Length);
            }
            lzmaProperties = encoder.Properties is { Length: > 0 } props ? props.ToArray() : [];
        }
        if (lzmaProperties.Length == 0)
        {
            throw new InvalidOperationException("The LZMA encoder did not produce coder properties.");
        }
        return compressed.ToArray();
    }

    private static byte[] BuildSignatureHeader(ulong nextHeaderOffset, ulong nextHeaderSize, uint nextHeaderCrc)
    {
        var header = new byte[32];
        byte[] magic = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
        magic.CopyTo(header, 0);
        header[6] = 0x00;
        header[7] = 0x04;

        Span<byte> start = stackalloc byte[20];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(start[..8], nextHeaderOffset);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(start.Slice(8, 8), nextHeaderSize);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(start.Slice(16, 4), nextHeaderCrc);
        var startCrc = Crc32.Compute(start);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), startCrc);
        start.CopyTo(header.AsSpan(12, 20));
        return header;
    }

    private static ulong ToFileTime(DateTime value)
    {
        if (value == default)
        {
            return 0;
        }
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
        if (utc.Year < 1601)
        {
            return 0;
        }
        return (ulong)utc.ToFileTimeUtc();
    }

    internal static (int DictionarySize, int FastBytes) GetLzmaSettings(int level)
    {
        return Math.Clamp(level, 1, 9) switch
        {
            1 => (1 << 18, 32),
            2 => (1 << 19, 32),
            3 => (1 << 20, 32),
            4 => (1 << 21, 48),
            5 => (1 << 22, 64),
            6 => (1 << 23, 64),
            7 => (12 << 20, 96),
            8 => (1 << 24, 128),
            _ => (24 << 20, 128)
        };
    }

    private sealed class NormalizedEntry
    {
        public NormalizedEntry(SevenZipWriteEntry entry)
        {
            Entry = entry;
            NormalizedName = entry.NormalizedName;
            if (NormalizedName.Length == 0)
            {
                throw new ArgumentException("An entry name cannot be empty.");
            }
            SourcePath = entry.SourcePath;
            IsDirectory = entry.IsDirectory;
            Size = entry.Size;
            LastWriteTimeUtc = entry.LastWriteTimeUtc;
            Attributes = entry.Attributes;
            IsEmptyStream = entry.IsDirectory || entry.Size <= 0;
            IsEmptyFile = !entry.IsDirectory && entry.Size <= 0;
        }

        public SevenZipWriteEntry Entry { get; }
        public string NormalizedName { get; }
        public string? SourcePath { get; }
        public bool IsDirectory { get; }
        public long Size { get; }
        public DateTime LastWriteTimeUtc { get; }
        public uint Attributes { get; }
        public bool IsEmptyStream { get; }
        public bool IsEmptyFile { get; }
    }

    private sealed class StreamPlan
    {
        public StreamPlan(NormalizedEntry entry)
        {
            Entry = entry;
        }

        public NormalizedEntry Entry { get; }
        public long ActualSize { get; set; }
        public uint? Crc { get; set; }
    }

    private sealed class FolderPlan
    {
        public List<StreamPlan> Entries { get; } = [];
        public IReadOnlyList<SevenZipCoder> Coders { get; set; } = [];
        public IReadOnlyList<(long InIndex, long OutIndex)> BindPairs { get; set; } = [];
        public IReadOnlyList<long> UnpackSizes { get; set; } = [];
        public long PackedSize { get; set; }
        public long UnpackSize { get; set; }
    }
}
