using System.Buffers.Binary;
using System.Numerics;

namespace NullZip.Core.Hashing;

/// <summary>
/// Incremental XXH64 (64-bit xxHash) as described by the public xxHash specification.
/// Seed defaults to 0; the digest is the 64-bit hash value.
/// </summary>
public sealed class XxHash64
{
    private const ulong Prime1 = 0x9E3779B185EBCA87UL;
    private const ulong Prime2 = 0xC2B2AE3D27D4EB4FUL;
    private const ulong Prime3 = 0x165667B19E3779F9UL;
    private const ulong Prime4 = 0x85EBCA77C2B2AE63UL;
    private const ulong Prime5 = 0x27D4EB2F165667C5UL;

    private const int StripeLength = 32;

    private readonly ulong _seed;
    private readonly byte[] _buffer = new byte[StripeLength];
    private ulong _v1;
    private ulong _v2;
    private ulong _v3;
    private ulong _v4;
    private ulong _totalLength;
    private int _buffered;

    public XxHash64(ulong seed = 0)
    {
        _seed = seed;
        Reset();
    }

    public void Reset()
    {
        _v1 = _seed + Prime1 + Prime2;
        _v2 = _seed + Prime2;
        _v3 = _seed;
        _v4 = _seed - Prime1;
        _totalLength = 0;
        _buffered = 0;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        _totalLength += (ulong)data.Length;
        var offset = 0;

        if (_buffered > 0)
        {
            var fill = StripeLength - _buffered;
            if (data.Length < fill)
            {
                data.CopyTo(_buffer.AsSpan(_buffered));
                _buffered += data.Length;
                return;
            }

            data[..fill].CopyTo(_buffer.AsSpan(_buffered));
            ProcessStripe(_buffer);
            _buffered = 0;
            offset = fill;
        }

        while (data.Length - offset >= StripeLength)
        {
            ProcessStripe(data.Slice(offset, StripeLength));
            offset += StripeLength;
        }

        var remaining = data.Length - offset;
        if (remaining > 0)
        {
            data[offset..].CopyTo(_buffer);
            _buffered = remaining;
        }
    }

    private void ProcessStripe(ReadOnlySpan<byte> stripe)
    {
        _v1 = Round(_v1, BinaryPrimitives.ReadUInt64LittleEndian(stripe));
        _v2 = Round(_v2, BinaryPrimitives.ReadUInt64LittleEndian(stripe[8..]));
        _v3 = Round(_v3, BinaryPrimitives.ReadUInt64LittleEndian(stripe[16..]));
        _v4 = Round(_v4, BinaryPrimitives.ReadUInt64LittleEndian(stripe[24..]));
    }

    private static ulong Round(ulong accumulator, ulong input)
    {
        accumulator += input * Prime2;
        accumulator = BitOperations.RotateLeft(accumulator, 31);
        return accumulator * Prime1;
    }

    private static ulong MergeRound(ulong accumulator, ulong value)
    {
        accumulator ^= Round(0, value);
        return accumulator * Prime1 + Prime4;
    }

    /// <summary>Computes the 64-bit digest without changing the accumulated state.</summary>
    public ulong GetHash()
    {
        ulong hash;
        if (_totalLength >= StripeLength)
        {
            hash = BitOperations.RotateLeft(_v1, 1)
                   + BitOperations.RotateLeft(_v2, 7)
                   + BitOperations.RotateLeft(_v3, 12)
                   + BitOperations.RotateLeft(_v4, 18);
            hash = MergeRound(hash, _v1);
            hash = MergeRound(hash, _v2);
            hash = MergeRound(hash, _v3);
            hash = MergeRound(hash, _v4);
        }
        else
        {
            hash = _seed + Prime5;
        }

        hash += _totalLength;

        var offset = 0;
        var remaining = _buffered;
        var buffer = _buffer.AsSpan();
        while (remaining >= 8)
        {
            hash ^= Round(0, BinaryPrimitives.ReadUInt64LittleEndian(buffer[offset..]));
            hash = BitOperations.RotateLeft(hash, 27) * Prime1 + Prime4;
            offset += 8;
            remaining -= 8;
        }

        if (remaining >= 4)
        {
            hash ^= (ulong)BinaryPrimitives.ReadUInt32LittleEndian(buffer[offset..]) * Prime1;
            hash = BitOperations.RotateLeft(hash, 23) * Prime2 + Prime3;
            offset += 4;
            remaining -= 4;
        }

        while (remaining > 0)
        {
            hash ^= buffer[offset] * Prime5;
            hash = BitOperations.RotateLeft(hash, 11) * Prime1;
            offset++;
            remaining--;
        }

        hash ^= hash >> 33;
        hash *= Prime2;
        hash ^= hash >> 29;
        hash *= Prime3;
        hash ^= hash >> 32;
        return hash;
    }

    public static ulong Compute(ReadOnlySpan<byte> data, ulong seed = 0)
    {
        var hasher = new XxHash64(seed);
        hasher.Append(data);
        return hasher.GetHash();
    }
}
