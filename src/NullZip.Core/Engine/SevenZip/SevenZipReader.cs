using NullZip.Core.Engine.Native;

namespace NullZip.Core.Engine.SevenZip;

/// <summary>
/// In-house 7z container reader. Supports plain and encoded headers, AES-256 encryption,
/// Copy/LZMA/LZMA2/AES coder chains with Delta/BCJ post-filters, solid archives,
/// multi-volume .7z.NNN sets and SFX stubs. Archives that use other coders (BCJ2, PPMd, ...)
/// are rejected with <see cref="SevenZipUnsupportedFeatureException"/> so ArchiveEngine can
/// fall back to SharpCompress.
/// </summary>
internal sealed class SevenZipArchive : IDisposable
{
    private static readonly byte[] Magic = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
    private const long MaxSignatureScan = 64L * 1024 * 1024;

    private readonly VolumeStore _store;
    private readonly SevenZipKeyCache _keys;
    private readonly string? _password;
    private bool _disposed;

    private SevenZipArchive(
        VolumeStore store,
        string archivePath,
        long signatureOffset,
        SevenZipArchiveHeader header,
        SevenZipKeyCache keys,
        string? password,
        bool hasEncryptedHeader,
        bool hasEncryptedData,
        bool isSolid)
    {
        _store = store;
        ArchivePath = archivePath;
        SignatureOffset = signatureOffset;
        BaseOffset = checked(signatureOffset + 32);
        Header = header;
        _keys = keys;
        _password = string.IsNullOrEmpty(password) ? null : password;
        HasEncryptedHeader = hasEncryptedHeader;
        HasEncryptedData = hasEncryptedData;
        IsSolid = isSolid;
    }

    public string ArchivePath { get; }
    public long SignatureOffset { get; }
    /// <summary>Absolute offset in the (possibly SFX-prefixed) file where 7z data starts.</summary>
    public long BaseOffset { get; }
    public SevenZipArchiveHeader Header { get; }
    public IReadOnlyList<SevenZipFileRecord> Files => Header.Files;
    public bool HasEncryptedHeader { get; }
    public bool HasEncryptedData { get; }
    public bool IsEncrypted => HasEncryptedHeader || HasEncryptedData;
    public bool IsSolid { get; }
    public long ArchiveSize => _store.Length;
    public string FirstVolumePath => _store.Paths[0];

    public static bool IsSevenZipFile(string path)
    {
        try
        {
            var firstVolume = VolumeStore.ResolveFirstVolume(path);
            using (var primary = VolumeStore.Open(firstVolume))
            {
                if (TryFindSignature(primary, out _))
                {
                    return true;
                }
            }

            var payload = VolumeStore.FindSfxPayloadFirstVolume(firstVolume);
            if (payload is null)
            {
                return false;
            }

            using var payloadStore = VolumeStore.Open(payload);
            return TryFindSignature(payloadStore, out _);
        }
        catch
        {
            return false;
        }
    }

    public static SevenZipArchive Open(string archivePath, string? password, CancellationToken cancellationToken = default)
    {
        if (TryOpen(archivePath, password, cancellationToken, out var archive))
        {
            return archive!;
        }
        throw new InvalidDataException("Invalid format: the file is not a 7z archive or self-extracting 7z archive.");
    }

    public static bool TryOpen(string archivePath, string? password, CancellationToken cancellationToken, out SevenZipArchive? archive)
    {
        archive = null;
        var firstVolume = VolumeStore.ResolveFirstVolume(archivePath);
        if (TryOpenResolved(firstVolume, password, cancellationToken, out archive))
        {
            return true;
        }

        var payload = VolumeStore.FindSfxPayloadFirstVolume(firstVolume);
        return payload is not null && TryOpenResolved(payload, password, cancellationToken, out archive);
    }

    private static bool TryOpenResolved(string firstVolume, string? password, CancellationToken cancellationToken, out SevenZipArchive? archive)
    {
        archive = null;
        var store = VolumeStore.Open(firstVolume);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryFindSignature(store, out var signature))
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            byte[] nextHeader;
            if (signature.NextHeaderSize == 0)
            {
                nextHeader = [];
            }
            else
            {
                nextHeader = store.ReadExact(signature.BaseOffset + signature.NextHeaderOffset, signature.NextHeaderSize);
            }

            if (Crc32.Compute(nextHeader) != signature.NextHeaderCrc)
            {
                throw new InvalidDataException("The 7z archive header is corrupt (checksum mismatch).");
            }

            var keys = new SevenZipKeyCache();
            var hasEncryptedHeader = false;
            SevenZipArchiveHeader header;
            if (nextHeader.Length == 0)
            {
                header = new SevenZipArchiveHeader();
            }
            else if (nextHeader[0] == SevenZipIds.Header)
            {
                header = SevenZipHeaderParser.ParseHeader(nextHeader);
            }
            else if (nextHeader[0] == SevenZipIds.EncodedHeader)
            {
                header = DecodeEncodedHeader(
                    nextHeader,
                    1,
                    store,
                    signature.BaseOffset,
                    password,
                    keys,
                    cancellationToken,
                    out hasEncryptedHeader);
            }
            else
            {
                throw new InvalidDataException("The 7z archive uses an unknown header type.");
            }

            if (header.MainStreams is not null)
            {
                foreach (var folder in header.MainStreams.Folders)
                {
                    _ = folder.GetLinearChain();
                }
            }

            var hasEncryptedData = header.MainStreams?.Folders.Any(f => f.IsEncrypted) ?? false;
            var isSolid = header.MainStreams?.Folders.Any(f => f.StreamCount > 1) ?? false;
            archive = new SevenZipArchive(
                store,
                firstVolume,
                signature.Offset,
                header,
                keys,
                password,
                hasEncryptedHeader,
                hasEncryptedData,
                isSolid);
            store = null!;
            return true;
        }
        finally
        {
            store?.Dispose();
        }
    }

    public SevenZipFolder GetFolder(int folderIndex)
    {
        var streams = Header.MainStreams ?? throw new InvalidDataException("The 7z archive has no data streams.");
        return streams.Folders[folderIndex];
    }

    public IReadOnlyList<SevenZipSubStream> FolderStreams(int folderIndex)
    {
        var streams = Header.MainStreams?.Streams;
        if (streams is null)
        {
            return [];
        }

        var result = new List<SevenZipSubStream>();
        foreach (var stream in streams)
        {
            if (stream.FolderIndex == folderIndex)
            {
                result.Add(stream);
            }
        }
        return result;
    }

    /// <summary>
    /// Opens the decoded contents of one folder. The caller reads the concatenated
    /// substream data in order and must dispose the returned stream.
    /// </summary>
    public Stream OpenFolderStream(int folderIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var streams = Header.MainStreams ?? throw new InvalidDataException("The 7z archive has no data streams.");
        if (folderIndex < 0 || folderIndex >= streams.Folders.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(folderIndex));
        }

        var folder = streams.Folders[folderIndex];
        return CreateFolderStream(streams, folder, _store, BaseOffset, _password, _keys);
    }

    private static SevenZipArchiveHeader DecodeEncodedHeader(
        byte[] nextHeader,
        int startOffset,
        VolumeStore store,
        long baseOffset,
        string? password,
        SevenZipKeyCache keys,
        CancellationToken cancellationToken,
        out bool wasEncrypted)
    {
        var reader = new SevenZipBinaryReader(nextHeader, startOffset, nextHeader.Length - startOffset);
        var streams = SevenZipHeaderParser.ParseStreamsInfo(reader);
        if (streams.Folders.Count != 1)
        {
            throw new SevenZipUnsupportedFeatureException("Encoded 7z headers with multiple folders are not supported by the built-in engine.");
        }

        var folder = streams.Folders[0];
        wasEncrypted = folder.IsEncrypted;
        if (folder.IsEncrypted && string.IsNullOrEmpty(password))
        {
            throw new ArchivePasswordRequiredException();
        }

        var unpackSize = folder.UnpackSize;
        if (unpackSize < 0 || unpackSize > int.MaxValue)
        {
            throw new InvalidDataException("The encoded 7z header is too large.");
        }

        var chain = folder.GetLinearChain();
        byte[] headerBytes;
        try
        {
            using var decoded = CreateFolderStreamCore(chain, folder, store, baseOffset, password, keys);
            headerBytes = new byte[(int)unpackSize];
            var total = 0;
            while (total < headerBytes.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = decoded.Read(headerBytes, total, Math.Min(64 * 1024, headerBytes.Length - total));
                if (read <= 0)
                {
                    throw new EndOfStreamException("The encoded 7z header ended unexpectedly.");
                }
                total += read;
            }

            if (folder.Crc is { } expectedCrc && Crc32.Compute(headerBytes) != expectedCrc)
            {
                throw new InvalidDataException("The decoded 7z header checksum does not match.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException &&
                                   ex is not SevenZipUnsupportedFeatureException &&
                                   ex is not ArchivePasswordRequiredException &&
                                   ex is not ArchiveWrongPasswordException)
        {
            if (folder.IsEncrypted)
            {
                if (string.IsNullOrEmpty(password))
                {
                    throw new ArchivePasswordRequiredException();
                }
                throw new ArchiveWrongPasswordException("Incorrect password or corrupt encrypted 7z header.", ex);
            }

            if (ex is InvalidDataException)
            {
                throw;
            }
            throw new InvalidDataException("The encoded 7z header is damaged or uses an unsupported feature.", ex);
        }

        if (headerBytes.Length == 0 || headerBytes[0] != SevenZipIds.Header)
        {
            if (folder.IsEncrypted)
            {
                throw new ArchiveWrongPasswordException();
            }
            throw new InvalidDataException("The encoded 7z header payload is invalid.");
        }

        try
        {
            return SevenZipHeaderParser.ParseHeader(headerBytes);
        }
        catch (SevenZipUnsupportedFeatureException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (folder.IsEncrypted)
            {
                throw new ArchiveWrongPasswordException("Incorrect password or corrupt encrypted 7z header.", ex);
            }
            throw;
        }
    }

    internal static Stream CreateFolderStream(
        SevenZipStreamsInfo streams,
        SevenZipFolder folder,
        VolumeStore store,
        long baseOffset,
        string? password,
        SevenZipKeyCache keys)
    {
        if (folder.IsEncrypted && string.IsNullOrEmpty(password))
        {
            throw new ArchivePasswordRequiredException();
        }

        var chain = folder.GetLinearChain();
        return CreateFolderStreamCore(chain, folder, store, baseOffset, password, keys);
    }

    private static Stream CreateFolderStreamCore(
        IReadOnlyList<SevenZipChainStep> chain,
        SevenZipFolder folder,
        VolumeStore store,
        long baseOffset,
        string? password,
        SevenZipKeyCache keys)
    {
        if (folder.PackSize < 0)
        {
            throw new InvalidDataException("The 7z folder has an invalid packed size.");
        }

        var packStart = checked(baseOffset + folder.PackOffset);
        if (folder.PackOffset < 0 || packStart > store.Length || folder.PackSize > store.Length - packStart)
        {
            throw new InvalidDataException("The 7z archive references packed data outside the archive bounds.");
        }

        Stream current = store.OpenSlice(packStart, folder.PackSize);
        long inputSize = folder.PackSize;
        try
        {
            for (var i = 0; i < chain.Count; i++)
            {
                var step = chain[i];
                var coder = step.Coder;
                var outputSize = step.OutputSize;
                if (outputSize < 0)
                {
                    throw new InvalidDataException("The 7z coder has a negative output size.");
                }

                if (coder.IsLzma1 || coder.IsLzma2)
                {
                    var expectedLength = coder.IsLzma2 ? 1 : 5;
                    if (coder.Properties is null || coder.Properties.Length != expectedLength)
                    {
                        throw new InvalidDataException($"The 7z {coder.Name} coder properties are invalid.");
                    }

                    List<NativeLzmaRawFilter>? postFilters = null;
                    while (i + 1 < chain.Count && chain[i + 1].Coder.IsPostFilter)
                    {
                        i++;
                        var filterStep = chain[i];
                        var filterCoder = filterStep.Coder;
                        if (filterStep.OutputSize != outputSize)
                        {
                            throw new InvalidDataException("The 7z filter coder has a mismatched output size.");
                        }

                        if (filterCoder.IsDelta)
                        {
                            if (filterCoder.Properties is null || filterCoder.Properties.Length != 1)
                            {
                                throw new InvalidDataException("The 7z Delta coder properties are invalid.");
                            }
                            postFilters ??= new List<NativeLzmaRawFilter>(3);
                            postFilters.Add(NativeLzmaRawFilter.Delta(filterCoder.Properties));
                        }
                        else
                        {
                            if (!filterCoder.TryGetBcjFilterId(out var filterId) ||
                                filterCoder.Properties is { Length: > 0 })
                            {
                                throw new SevenZipUnsupportedFeatureException($"The 7z coder '{filterCoder.Name}' uses unsupported properties.");
                            }
                            postFilters ??= new List<NativeLzmaRawFilter>(3);
                            postFilters.Add(NativeLzmaRawFilter.Bcj(filterId));
                        }
                    }

                    if (postFilters is null)
                    {
                        current = LzmaDecodeStream.Create(coder.Properties, current, inputSize, outputSize, coder.IsLzma2, leaveOpen: false);
                    }
                    else
                    {
                        if (!LzmaDecodeStream.TryCreateFiltered(coder.Properties, postFilters, current, inputSize, outputSize, coder.IsLzma2, leaveOpen: false, out var filtered))
                        {
                            throw new SevenZipUnsupportedFeatureException("The 7z archive uses a filtered coder chain that requires the native LZMA decoder.");
                        }
                        current = filtered!;
                    }
                }
                else if (coder.IsPostFilter)
                {
                    throw new SevenZipUnsupportedFeatureException($"The 7z coder '{coder.Name}' is not attached to a supported LZMA coder.");
                }
                else
                {
                    switch (coder)
                    {
                        case { IsCopy: true }:
                            if (outputSize != inputSize)
                            {
                                throw new InvalidDataException("The 7z Copy coder has mismatched input and output sizes.");
                            }
                            current = new BoundedReadStream(current, outputSize);
                            break;

                        case { IsAes: true }:
                        {
                            if (string.IsNullOrEmpty(password))
                            {
                                throw new ArchivePasswordRequiredException();
                            }
                            if (coder.Properties is null)
                            {
                                throw new InvalidDataException("The 7z AES coder is missing its properties.");
                            }
                            var parameters = SevenZipAesParameters.Parse(coder.Properties);
                            var key = keys.GetKey(password, parameters.Cycles, parameters.Salt);
                            current = new AesCbcDecryptStream(current, inputSize, outputSize, key, parameters.Iv);
                            break;
                        }

                        default:
                            throw new SevenZipUnsupportedFeatureException($"The 7z coder '{coder.Name}' is not supported by the built-in engine.");
                    }
                }

                inputSize = outputSize;
            }
        }
        catch
        {
            current.Dispose();
            throw;
        }

        return current;
    }

    private static bool TryFindSignature(VolumeStore store, out SignatureInfo signature)
    {
        if (TryReadSignatureAt(store, 0, out signature))
        {
            return true;
        }

        var scanLimit = Math.Min(store.Length, MaxSignatureScan);
        if (scanLimit <= 32)
        {
            return false;
        }

        const int chunkSize = 1024 * 1024;
        var buffer = new byte[chunkSize + Magic.Length - 1];
        var carry = 0;
        long position = 0;
        while (position < scanLimit)
        {
            var toRead = (int)Math.Min(chunkSize, scanLimit - position);
            var read = store.ReadAt(position, buffer.AsSpan(carry, toRead));
            if (read <= 0)
            {
                break;
            }

            var total = carry + read;
            var span = buffer.AsSpan(0, total);
            var searchFrom = 0;
            while (searchFrom <= total - Magic.Length)
            {
                var found = span[searchFrom..].IndexOf(Magic);
                if (found < 0)
                {
                    break;
                }

                var localIndex = searchFrom + found;
                var candidate = position - carry + localIndex;
                if (candidate > 0 && TryReadSignatureAt(store, candidate, out signature))
                {
                    return true;
                }
                searchFrom = localIndex + 1;
            }

            position += read;
            carry = Math.Min(Magic.Length - 1, total);
            if (total > carry)
            {
                Buffer.BlockCopy(buffer, total - carry, buffer, 0, carry);
            }
        }

        signature = default;
        return false;
    }

    private static bool TryReadSignatureAt(VolumeStore store, long offset, out SignatureInfo signature)
    {
        signature = default;
        if (offset < 0 || offset > store.Length - 32)
        {
            return false;
        }

        Span<byte> header = stackalloc byte[32];
        if (store.ReadAt(offset, header) != 32)
        {
            return false;
        }

        if (!header[..6].SequenceEqual(Magic))
        {
            return false;
        }

        var storedStartCrc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(8, 4));
        if (Crc32.Compute(header.Slice(12, 20)) != storedStartCrc)
        {
            return false;
        }

        var nextOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(12, 8));
        var nextSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(20, 8));
        var nextCrc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(28, 4));
        if (nextOffset > long.MaxValue || nextSize > int.MaxValue)
        {
            return false;
        }

        var baseOffset = checked(offset + 32);
        if (nextOffset > (ulong)(store.Length - baseOffset))
        {
            return false;
        }
        if (nextSize > (ulong)(store.Length - baseOffset - (long)nextOffset))
        {
            return false;
        }

        signature = new SignatureInfo(offset, baseOffset, (long)nextOffset, (int)nextSize, nextCrc);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _store.Dispose();
    }

    private readonly record struct SignatureInfo(long Offset, long BaseOffset, long NextHeaderOffset, int NextHeaderSize, uint NextHeaderCrc);

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _length;
        private long _position;

        public BoundedReadStream(Stream inner, long length)
        {
            _inner = inner;
            _length = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = _length - _position;
            if (remaining <= 0 || buffer.Length == 0)
            {
                return 0;
            }
            var take = (int)Math.Min(buffer.Length, remaining);
            var read = _inner.Read(buffer[..take]);
            _position += read;
            return read;
        }

        public override int ReadByte()
        {
            if (_position >= _length)
            {
                return -1;
            }
            var value = _inner.ReadByte();
            if (value >= 0)
            {
                _position++;
            }
            return value;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
