using System.Buffers.Binary;
using System.Numerics;

namespace NullZip.Core.Hashing;

/// <summary>
/// Single BLAKE2s lane used internally by BLAKE2sp. Implements the BLAKE2s compression
/// function and tree parameter block from the public BLAKE2 specification.
/// </summary>
internal sealed class Blake2sState
{
    private const int BlockSize = 64;

    private static readonly uint[] Iv =
    [
        0x6A09E667u, 0xBB67AE85u, 0x3C6EF372u, 0xA54FF53Au,
        0x510E527Fu, 0x9B05688Cu, 0x1F83D9ABu, 0x5BE0CD19u
    ];

    private static readonly byte[] Sigma =
    [
         0,  1,  2,  3,  4,  5,  6,  7,  8,  9, 10, 11, 12, 13, 14, 15,
        14, 10,  4,  8,  9, 15, 13,  6,  1, 12,  0,  2, 11,  7,  5,  3,
        11,  8, 12,  0,  5,  2, 15, 13, 10, 14,  3,  6,  7,  1,  9,  4,
         7,  9,  3,  1, 13, 12, 11, 14,  2,  6,  5, 10,  4,  0, 15,  8,
         9,  0,  5,  7,  2,  4, 10, 15, 14,  1, 11, 12,  6,  8,  3, 13,
         2, 12,  6, 10,  0, 11,  8,  3,  4, 13,  7,  5, 15, 14,  1,  9,
        12,  5,  1, 15, 14, 13,  4, 10,  0,  7,  6,  3,  9,  2,  8, 11,
        13, 11,  7, 14, 12,  1,  3,  9,  5,  0, 15,  4,  8,  6,  2, 10,
         6, 15, 14,  9, 11,  3,  0,  8, 12,  2, 13,  7,  1,  4, 10,  5,
        10,  2,  8,  4,  7,  6,  1,  5, 15, 11,  9, 14,  3, 12, 13,  0
    ];

    private readonly uint[] _h = new uint[8];
    private readonly byte[] _buffer = new byte[BlockSize];
    private readonly bool _lastNode;
    private readonly int _outputLength;
    private ulong _counter;
    private int _buffered;
    private bool _finished;

    private Blake2sState(int digestLength, int keyLength, byte fanout, byte depth, uint nodeOffset, byte nodeDepth, byte innerLength, bool lastNode)
    {
        _outputLength = digestLength;
        _lastNode = lastNode;

        // BLAKE2s parameter block: 32 bytes, little-endian words.
        var param0 = (uint)digestLength | ((uint)keyLength << 8) | ((uint)fanout << 16) | ((uint)depth << 24);
        const uint param1 = 0; // leaf_length
        var param2 = nodeOffset;
        var param3 = (uint)nodeDepth << 16 | (uint)innerLength << 24; // xof_length is 0

        _h[0] = Iv[0] ^ param0;
        _h[1] = Iv[1] ^ param1;
        _h[2] = Iv[2] ^ param2;
        _h[3] = Iv[3] ^ param3;
        _h[4] = Iv[4];
        _h[5] = Iv[5];
        _h[6] = Iv[6];
        _h[7] = Iv[7];
    }

    public static Blake2sState CreateLeaf(int digestLength, int keyLength, uint nodeOffset, bool lastNode) =>
        new(digestLength, keyLength, fanout: 8, depth: 2, nodeOffset, nodeDepth: 0, innerLength: 32, lastNode);

    public static Blake2sState CreateRoot(int digestLength, int keyLength, bool lastNode) =>
        new(digestLength, keyLength, fanout: 8, depth: 2, nodeOffset: 0, nodeDepth: 1, innerLength: 32, lastNode);

    public void Update(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        var offset = 0;
        if (_buffered > 0)
        {
            var fill = BlockSize - _buffered;
            if (data.Length <= fill)
            {
                data.CopyTo(_buffer.AsSpan(_buffered));
                _buffered += data.Length;
                return;
            }

            data[..fill].CopyTo(_buffer.AsSpan(_buffered));
            _counter += BlockSize;
            Compress(_buffer, isFinal: false);
            _buffered = 0;
            offset = fill;
        }

        // Keep at least one byte buffered so the final block can be compressed with the
        // last-block flag in Finish.
        while (data.Length - offset > BlockSize)
        {
            _counter += BlockSize;
            Compress(data.Slice(offset, BlockSize), isFinal: false);
            offset += BlockSize;
        }

        var remaining = data.Length - offset;
        if (remaining > 0)
        {
            data[offset..].CopyTo(_buffer);
            _buffered = remaining;
        }
    }

    public byte[] Finish()
    {
        if (_finished)
        {
            throw new InvalidOperationException("The hash has already been finalized.");
        }
        _finished = true;

        _counter += (ulong)_buffered;
        Span<byte> block = stackalloc byte[BlockSize];
        _buffer.AsSpan(0, _buffered).CopyTo(block);
        Compress(block, isFinal: true);

        var output = new byte[_outputLength];
        for (var i = 0; i < _outputLength / 4; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(i * 4, 4), _h[i]);
        }
        return output;
    }

    public void Finish(Span<byte> destination)
    {
        var hash = Finish();
        hash.AsSpan(0, Math.Min(hash.Length, destination.Length)).CopyTo(destination);
    }

    private void Compress(ReadOnlySpan<byte> block, bool isFinal)
    {
        Span<uint> m = stackalloc uint[16];
        for (var i = 0; i < 16; i++)
        {
            m[i] = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(i * 4, 4));
        }

        Span<uint> v = stackalloc uint[16];
        for (var i = 0; i < 8; i++)
        {
            v[i] = _h[i];
            v[i + 8] = Iv[i];
        }
        v[12] = (uint)_counter ^ Iv[4];
        v[13] = (uint)(_counter >> 32) ^ Iv[5];
        v[14] = (isFinal ? 0xFFFFFFFFu : 0u) ^ Iv[6];
        v[15] = (isFinal && _lastNode ? 0xFFFFFFFFu : 0u) ^ Iv[7];

        for (var round = 0; round < 10; round++)
        {
            var s = Sigma.AsSpan(round * 16, 16);
            Mix(v, 0, 4, 8, 12, m[s[0]], m[s[1]]);
            Mix(v, 1, 5, 9, 13, m[s[2]], m[s[3]]);
            Mix(v, 2, 6, 10, 14, m[s[4]], m[s[5]]);
            Mix(v, 3, 7, 11, 15, m[s[6]], m[s[7]]);
            Mix(v, 0, 5, 10, 15, m[s[8]], m[s[9]]);
            Mix(v, 1, 6, 11, 12, m[s[10]], m[s[11]]);
            Mix(v, 2, 7, 8, 13, m[s[12]], m[s[13]]);
            Mix(v, 3, 4, 9, 14, m[s[14]], m[s[15]]);
        }

        for (var i = 0; i < 8; i++)
        {
            _h[i] ^= v[i] ^ v[i + 8];
        }
    }

    private static void Mix(Span<uint> v, int a, int b, int c, int d, uint x, uint y)
    {
        v[a] = v[a] + v[b] + x;
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
        v[c] += v[d];
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 12);
        v[a] = v[a] + v[b] + y;
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 8);
        v[c] += v[d];
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 7);
    }
}
