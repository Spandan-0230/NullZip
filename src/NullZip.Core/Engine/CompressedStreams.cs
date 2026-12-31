using NullZip.Core.Engine.Native;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.LZMA;
using SharpCompress.Compressors.Xz;
using SharpCompress.Compressors.ZStandard;

namespace NullZip.Core.Engine;

public enum CompressedStreamKind
{
    BZip2,
    Xz,
    Zstd,
    LZip
}

/// <summary>
/// Helpers for single-file compressed formats (BZip2, XZ, Zstandard, LZip) that wrap one stream
/// rather than a container of named entries. Reading is delegated to the streaming decoders
/// shipped with SharpCompress; creation is offered for the codecs that expose an encoder.
/// </summary>
public static class CompressedStreams
{
    /// <summary>
    /// Single-stream files above this size are listed without decoding them when their format
    /// doesn't record the uncompressed length, so opening a multi-gigabyte stream never looks frozen.
    /// </summary>
    internal const long FullInspectScanLimitBytes = 32 * 1024 * 1024;

    private static readonly string[] CompoundExtensions =
    [
        ".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst", ".tar.lz",
        ".tgz", ".tbz2", ".tbz", ".txz", ".tzst"
    ];

    public static bool IsSingleStreamFileName(string path)
    {
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        foreach (var compound in CompoundExtensions)
        {
            if (name.EndsWith(compound, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return KindFromExtension(name) is not null;
    }

    public static string EntryNameFor(string archivePath)
    {
        var name = Path.GetFileName(archivePath);
        var extension = Path.GetExtension(name);
        var stem = extension.Length > 0 ? name[..^extension.Length] : name;
        return string.IsNullOrWhiteSpace(stem) ? "data" : stem;
    }

    public static CompressedStreamKind? KindFromExtension(string path)
    {
        var name = path.ToLowerInvariant();
        if (name.EndsWith(".bz2") || name.EndsWith(".bzip2"))
        {
            return CompressedStreamKind.BZip2;
        }
        if (name.EndsWith(".xz"))
        {
            return CompressedStreamKind.Xz;
        }
        if (name.EndsWith(".zst") || name.EndsWith(".zstd"))
        {
            return CompressedStreamKind.Zstd;
        }
        if (name.EndsWith(".lz"))
        {
            return CompressedStreamKind.LZip;
        }
        return null;
    }

    public static CompressedStreamKind? KindFromMagic(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 3 && header[0] == 0x42 && header[1] == 0x5A && header[2] == 0x68)
        {
            return CompressedStreamKind.BZip2;
        }
        if (header.Length >= 6 &&
            header[0] == 0xFD && header[1] == 0x37 && header[2] == 0x7A &&
            header[3] == 0x58 && header[4] == 0x5A && header[5] == 0x00)
        {
            return CompressedStreamKind.Xz;
        }
        if (header.Length >= 4 && header[0] == 0x28 && header[1] == 0xB5 && header[2] == 0x2F && header[3] == 0xFD)
        {
            return CompressedStreamKind.Zstd;
        }
        if (header.Length >= 4 && (header[0] & 0xF0) == 0x50 && header[1] == 0x2A && header[2] == 0x4D && header[3] == 0x18)
        {
            // Zstandard skippable frame (magic 0x184D2A50..0x184D2A5F, little endian).
            return CompressedStreamKind.Zstd;
        }
        if (header.Length >= 4 && header[0] == 0x4C && header[1] == 0x5A && header[2] == 0x49 && header[3] == 0x50)
        {
            return CompressedStreamKind.LZip;
        }
        return null;
    }

    public static CompressedStreamKind? KindFromFormatId(string? formatId) => formatId?.ToLowerInvariant() switch
    {
        "bz2" or "bzip2" => CompressedStreamKind.BZip2,
        "zst" or "zstd" => CompressedStreamKind.Zstd,
        "lz" or "lzip" => CompressedStreamKind.LZip,
        _ => null
    };

    /// <summary>Throws when the file is empty or doesn't start with a recognized stream signature.</summary>
    internal static void ValidateHeader(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        Span<byte> header = stackalloc byte[8];
        var read = file.Read(header);
        if (KindFromMagic(header[..read]) is null)
        {
            throw new InvalidDataException("The file is empty, damaged, or not a recognized compressed stream.");
        }
    }

    /// <summary>
    /// Returns the uncompressed length when the stream's headers or trailers record it. BZip2 and
    /// streaming Zstandard frames omit the length; callers can then decode or defer.
    /// </summary>
    internal static bool TryGetUncompressedLength(string path, out long length)
    {
        length = 0;
        try
        {
            // Unbuffered so walking Zstandard block headers reads only the few bytes it asks for
            // instead of refilling a block-sized buffer at every frame-seek position.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
            Span<byte> header = stackalloc byte[8];
            var read = file.Read(header);
            var kind = KindFromMagic(header[..read]);
            return kind is not null && CompressedStreamMetadata.TryGetUncompressedLength(file, kind.Value, out length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Opens a decoder over the file; disposing the returned stream closes the file too.</summary>
    public static Stream OpenDecompression(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, FileOptions.SequentialScan);
        try
        {
            Span<byte> header = stackalloc byte[8];
            var read = file.Read(header);
            file.Position = 0;
            // Require a known stream signature so empty or mislabeled files fail instead of
            // decoding as an empty payload.
            var kind = KindFromMagic(header[..read])
                       ?? throw new InvalidDataException("The file is empty, damaged, or not a recognized compressed stream.");

            if (kind is CompressedStreamKind.Xz or CompressedStreamKind.LZip &&
                NativeLzma.Api is { } nativeApi &&
                NativeLzmaStream.TryCreateContainer(
                    nativeApi,
                    file,
                    isLZip: kind == CompressedStreamKind.LZip,
                    leaveOpen: false,
                    out var nativeStream))
            {
                return nativeStream!;
            }

            Stream decoder = kind switch
            {
                CompressedStreamKind.BZip2 => BZip2Stream.Create(file, CompressionMode.Decompress, false, false, false),
                CompressedStreamKind.Xz => new XZStream(file),
                CompressedStreamKind.Zstd => new DecompressionStream(file, 0, checkEndOfStream: true, leaveOpen: false),
                CompressedStreamKind.LZip => LZipStream.Create(file, CompressionMode.Decompress, false),
                _ => throw new NotSupportedException($"Unsupported compressed stream: {kind}")
            };
            return new OwnedReadStream(decoder, file);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>Opens an encoder that writes into <paramref name="destination"/> without closing it.</summary>
    public static Stream OpenCompression(Stream destination, CompressedStreamKind kind, int level)
    {
        return kind switch
        {
            CompressedStreamKind.BZip2 => BZip2Stream.Create(destination, CompressionMode.Compress, false, leaveOpen: true, tolerateTruncatedStream: false),
            CompressedStreamKind.Zstd => new CompressionStream(destination, MapZstdLevel(level), 0, leaveOpen: true),
            CompressedStreamKind.LZip => LZipStream.Create(destination, CompressionMode.Compress, leaveOpen: true),
            _ => throw new NotSupportedException($"{kind} creation is not available.")
        };
    }

    public static int MapZstdLevel(int level)
    {
        int[] levels = [1, 2, 3, 4, 6, 8, 10, 14, 19];
        return levels[Math.Clamp(level, 1, 9) - 1];
    }

    private sealed class OwnedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly Stream _owner;
        private bool _disposed;

        public OwnedReadStream(Stream inner, Stream owner)
        {
            _inner = inner;
            _owner = owner;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override int ReadByte() => _inner.ReadByte();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                try
                {
                    _inner.Dispose();
                }
                finally
                {
                    _owner.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }
}
