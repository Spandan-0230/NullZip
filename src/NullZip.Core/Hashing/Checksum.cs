using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using NullZip.Core.Engine;

namespace NullZip.Core.Hashing;

public enum ChecksumAlgorithm
{
    Crc32,
    Crc64,
    XxHash64,
    Blake3,
    Blake2sp,
    Sha256,
    Sha512,
    Sha384,
    Sha1
}

/// <summary>Describes a checksum algorithm for catalogs, results, and UI.</summary>
public sealed record ChecksumDefinition(
    ChecksumAlgorithm Algorithm,
    string Id,
    string Name,
    string ShortName,
    int DigestBytes,
    string Category,
    string Description)
{
    public int BitLength => DigestBytes * 8;
}

public static class ChecksumCatalog
{
    /// <summary>All supported algorithms in display order.</summary>
    public static IReadOnlyList<ChecksumDefinition> All { get; } =
    [
        new(ChecksumAlgorithm.Crc32, "crc32", "CRC-32", "CRC32", 4, "Fast",
            "IEEE 802.3 CRC-32 — the classic integrity checksum used by ZIP archives."),
        new(ChecksumAlgorithm.Crc64, "crc64", "CRC-64", "CRC64", 8, "Fast",
            "CRC-64/ECMA-182 (polynomial 0x42F0E1EBA9EA3693) — a wider cyclic redundancy check."),
        new(ChecksumAlgorithm.XxHash64, "xxh64", "XXH64", "XXH64", 8, "Fast",
            "xxHash 64-bit with seed 0 — a very fast non-cryptographic hash."),
        new(ChecksumAlgorithm.Blake3, "blake3", "BLAKE3", "BLAKE3", 32, "Modern",
            "BLAKE3 (256-bit default output) — a fast modern hash based on a Merkle tree."),
        new(ChecksumAlgorithm.Blake2sp, "blake2sp", "BLAKE2sp", "BLAKE2sp", 32, "Modern",
            "BLAKE2sp (256-bit) — an 8-lane parallel variant of BLAKE2s."),
        new(ChecksumAlgorithm.Sha256, "sha256", "SHA-256", "SHA256", 32, "Cryptographic",
            "SHA-256 — the standard 256-bit cryptographic hash."),
        new(ChecksumAlgorithm.Sha512, "sha512", "SHA-512", "SHA512", 64, "Cryptographic",
            "SHA-512 — the standard 512-bit cryptographic hash."),
        new(ChecksumAlgorithm.Sha384, "sha384", "SHA-384", "SHA384", 48, "Cryptographic",
            "SHA-384 — a truncated variant of SHA-512."),
        new(ChecksumAlgorithm.Sha1, "sha1", "SHA-1", "SHA1", 20, "Legacy",
            "SHA-1 — legacy 160-bit hash kept for compatibility; not collision resistant.")
    ];

    private static readonly Dictionary<ChecksumAlgorithm, ChecksumDefinition> ByAlgorithm = All.ToDictionary(d => d.Algorithm);

    /// <summary>Algorithms selected by default in the checksum tool.</summary>
    public static IReadOnlyList<ChecksumAlgorithm> DefaultSelection { get; } =
    [
        ChecksumAlgorithm.Crc32,
        ChecksumAlgorithm.Sha256,
        ChecksumAlgorithm.Blake3
    ];

    public static ChecksumDefinition Get(ChecksumAlgorithm algorithm) =>
        ByAlgorithm.TryGetValue(algorithm, out var definition)
            ? definition
            : throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unsupported checksum algorithm.");

    public static ChecksumDefinition? Find(string? id) =>
        id is null ? null : All.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A single computed checksum value.</summary>
public sealed class ChecksumDigest
{
    public ChecksumDigest(ChecksumAlgorithm algorithm, byte[] bytes)
    {
        Algorithm = algorithm;
        Definition = ChecksumCatalog.Get(algorithm);
        Bytes = bytes;
        Hex = Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public ChecksumAlgorithm Algorithm { get; }
    public ChecksumDefinition Definition { get; }
    public byte[] Bytes { get; }
    public string Hex { get; }
    public string Name => Definition.Name;
}

/// <summary>Computes several checksum algorithms over a single pass of data.</summary>
public sealed class MultiHasher : IDisposable
{
    private readonly List<Entry> _entries = [];
    private bool _finished;

    public MultiHasher(IEnumerable<ChecksumAlgorithm> algorithms)
    {
        var requested = new HashSet<ChecksumAlgorithm>();
        foreach (var algorithm in algorithms)
        {
            _ = ChecksumCatalog.Get(algorithm); // validate
            requested.Add(algorithm);
        }

        if (requested.Count == 0)
        {
            throw new ArgumentException("Select at least one checksum algorithm.", nameof(algorithms));
        }

        // Keep catalog order so results are stable regardless of selection order.
        foreach (var definition in ChecksumCatalog.All)
        {
            if (requested.Contains(definition.Algorithm))
            {
                _entries.Add(new Entry(definition.Algorithm, CreateState(definition.Algorithm)));
            }
        }
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (_finished)
        {
            throw new InvalidOperationException("The checksums have already been finalized.");
        }

        foreach (var entry in _entries)
        {
            entry.State.Append(data);
        }
    }

    public IReadOnlyList<ChecksumDigest> Finish()
    {
        if (_finished)
        {
            throw new InvalidOperationException("The checksums have already been finalized.");
        }
        _finished = true;

        var digests = new List<ChecksumDigest>(_entries.Count);
        foreach (var entry in _entries)
        {
            digests.Add(new ChecksumDigest(entry.Algorithm, entry.State.Finish()));
        }
        return digests;
    }

    public void Dispose()
    {
        foreach (var entry in _entries)
        {
            if (entry.State is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        _entries.Clear();
    }

    private static IHashState CreateState(ChecksumAlgorithm algorithm) => algorithm switch
    {
        ChecksumAlgorithm.Crc32 => new Crc32State(),
        ChecksumAlgorithm.Crc64 => new Crc64State(),
        ChecksumAlgorithm.XxHash64 => new XxHash64State(),
        ChecksumAlgorithm.Blake3 => new Blake3State(),
        ChecksumAlgorithm.Blake2sp => new Blake2spState(),
        ChecksumAlgorithm.Sha256 => new CryptoHashState(HashAlgorithmName.SHA256),
        ChecksumAlgorithm.Sha512 => new CryptoHashState(HashAlgorithmName.SHA512),
        ChecksumAlgorithm.Sha384 => new CryptoHashState(HashAlgorithmName.SHA384),
        ChecksumAlgorithm.Sha1 => new CryptoHashState(HashAlgorithmName.SHA1),
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unsupported checksum algorithm.")
    };

    private sealed record Entry(ChecksumAlgorithm Algorithm, IHashState State);

    private interface IHashState
    {
        void Append(ReadOnlySpan<byte> data);
        byte[] Finish();
    }

    private sealed class Crc32State : IHashState
    {
        private readonly Crc32 _crc = new();

        public void Append(ReadOnlySpan<byte> data) => _crc.Append(data);

        public byte[] Finish()
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, _crc.Value);
            return bytes;
        }
    }

    private sealed class Crc64State : IHashState
    {
        private readonly Crc64 _crc = new();

        public void Append(ReadOnlySpan<byte> data) => _crc.Append(data);

        public byte[] Finish()
        {
            var bytes = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(bytes, _crc.Value);
            return bytes;
        }
    }

    private sealed class XxHash64State : IHashState
    {
        private readonly XxHash64 _hash = new();

        public void Append(ReadOnlySpan<byte> data) => _hash.Append(data);

        public byte[] Finish()
        {
            var bytes = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(bytes, _hash.GetHash());
            return bytes;
        }
    }

    private sealed class Blake3State : IHashState
    {
        private readonly Blake3 _hash = new();

        public void Append(ReadOnlySpan<byte> data) => _hash.Append(data);

        public byte[] Finish() => _hash.Finish();
    }

    private sealed class Blake2spState : IHashState
    {
        private readonly Blake2sp _hash = new();

        public void Append(ReadOnlySpan<byte> data) => _hash.Append(data);

        public byte[] Finish() => _hash.Finish();
    }

    private sealed class CryptoHashState : IHashState, IDisposable
    {
        private readonly IncrementalHash _hash;

        public CryptoHashState(HashAlgorithmName name) => _hash = IncrementalHash.CreateHash(name);

        public void Append(ReadOnlySpan<byte> data) => _hash.AppendData(data);

        public byte[] Finish() => _hash.GetHashAndReset();

        public void Dispose() => _hash.Dispose();
    }
}

/// <summary>Streaming checksum helpers shared by the UI, CLI, and tests.</summary>
public static class ChecksumService
{
    public const int DefaultBufferSize = 1024 * 1024;

    /// <summary>Computes checksums over an in-memory buffer.</summary>
    public static IReadOnlyList<ChecksumDigest> Compute(ReadOnlySpan<byte> data, IEnumerable<ChecksumAlgorithm> algorithms)
    {
        using var hasher = new MultiHasher(algorithms);
        hasher.Append(data);
        return hasher.Finish();
    }

    /// <summary>
    /// Reads a file asynchronously in large sequential chunks and reports cumulative bytes processed.
    /// </summary>
    public static async Task<IReadOnlyList<ChecksumDigest>> ComputeFileAsync(
        string path,
        IEnumerable<ChecksumAlgorithm> algorithms,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var hasher = new MultiHasher(algorithms);
        await using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = DefaultBufferSize
        });

        var buffer = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
        long total = 0;
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, DefaultBufferSize), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                hasher.Append(buffer.AsSpan(0, read));
                total += read;
                progress?.Report(total);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return hasher.Finish();
    }
}

/// <summary>Normalizes and compares user-supplied checksum strings against computed digests.</summary>
public static class ChecksumMatcher
{
    /// <summary>Strips whitespace, dashes, and colons and lowercases the remaining characters.</summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || ch == '-' || ch == ':')
            {
                continue;
            }
            builder.Append(char.ToLowerInvariant(ch));
        }
        return builder.ToString();
    }

    public static bool IsWellFormed(string? value)
    {
        var normalized = Normalize(value);
        if (normalized.Length == 0)
        {
            return false;
        }

        foreach (var ch in normalized)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }
        return true;
    }

    public static bool Matches(string? expected, ChecksumDigest digest)
    {
        var normalized = Normalize(expected);
        return normalized.Length > 0 && string.Equals(normalized, digest.Hex, StringComparison.Ordinal);
    }
}
