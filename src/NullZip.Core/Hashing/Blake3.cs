using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace NullZip.Core.Hashing;

/// <summary>
/// Incremental BLAKE3 (default 256-bit output, extendable output supported) per the public BLAKE3
/// specification. Supports the regular hash, keyed hash, and key-derivation modes.
/// </summary>
public sealed class Blake3
{
    private const int ChunkLength = 1024;
    private const int BlockLength = 64;

    private const uint ChunkStartFlag = 1u << 0;
    private const uint ChunkEndFlag = 1u << 1;
    private const uint ParentFlag = 1u << 2;
    private const uint RootFlag = 1u << 3;
    private const uint KeyedHashFlag = 1u << 4;
    private const uint DeriveKeyContextFlag = 1u << 5;
    private const uint DeriveKeyMaterialFlag = 1u << 6;

    private static readonly uint[] InitialVector =
    [
        0x6A09E667u, 0xBB67AE85u, 0x3C6EF372u, 0xA54FF53Au,
        0x510E527Fu, 0x9B05688Cu, 0x1F83D9ABu, 0x5BE0CD19u
    ];

    private static ReadOnlySpan<byte> MessagePermutation => [2, 6, 3, 10, 7, 0, 4, 13, 1, 11, 12, 5, 9, 14, 15, 8];

    private readonly Words8 _keyWords;
    private readonly uint[] _cvStack = new uint[54 * 8];
    private readonly uint _flags;
    private int _cvStackCount;
    private ChunkState _chunkState;

    public Blake3() : this(IvWords(), flags: 0)
    {
    }

    /// <summary>Creates a keyed BLAKE3 hasher (32-byte key).</summary>
    public Blake3(ReadOnlySpan<byte> key) : this(LoadKeyWords(key), KeyedHashFlag)
    {
    }

    private Blake3(Words8 keyWords, uint flags)
    {
        _keyWords = keyWords;
        _flags = flags;
        _chunkState = ChunkState.Create(keyWords, chunkCounter: 0, flags);
    }

    /// <summary>Creates a BLAKE3 key-derivation hasher for the given context string.</summary>
    public static Blake3 CreateDeriveKeyHasher(string context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var contextHasher = new Blake3(IvWords(), DeriveKeyContextFlag);
        contextHasher.Append(Encoding.UTF8.GetBytes(context));
        Span<byte> contextKey = stackalloc byte[32];
        contextHasher.Finish(contextKey);
        return new Blake3(LoadKeyWords(contextKey), DeriveKeyMaterialFlag);
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            if (_chunkState.Length == ChunkLength)
            {
                var chunkOutput = _chunkState.GetOutput();
                chunkOutput.ChainingValue(out var chunkCv);
                var totalChunks = _chunkState.ChunkCounter + 1;
                AddChunkChainingValue(chunkCv, totalChunks);
                _chunkState = ChunkState.Create(_keyWords, totalChunks, _flags);
            }

            var want = ChunkLength - _chunkState.Length;
            var take = Math.Min(want, data.Length);
            _chunkState.Update(data[..take]);
            data = data[take..];
        }
    }

    /// <summary>Writes the final digest of any length to <paramref name="destination"/>.</summary>
    public void Finish(Span<byte> destination)
    {
        var output = _chunkState.GetOutput();
        for (var i = _cvStackCount - 1; i >= 0; i--)
        {
            Words8 left = default;
            for (var j = 0; j < 8; j++)
            {
                left[j] = _cvStack[i * 8 + j];
            }

            output.ChainingValue(out var rightCv);
            output = MakeParentOutput(left, rightCv);
        }

        output.RootBytes(destination);
    }

    /// <summary>Returns the default 32-byte digest.</summary>
    public byte[] Finish()
    {
        var hash = new byte[32];
        Finish(hash);
        return hash;
    }

    private void AddChunkChainingValue(Words8 newCv, ulong totalChunks)
    {
        while ((totalChunks & 1) == 0)
        {
            Words8 left = default;
            _cvStackCount--;
            for (var i = 0; i < 8; i++)
            {
                left[i] = _cvStack[_cvStackCount * 8 + i];
            }

            newCv = ParentChainingValue(left, newCv);
            totalChunks >>= 1;
        }

        for (var i = 0; i < 8; i++)
        {
            _cvStack[_cvStackCount * 8 + i] = newCv[i];
        }
        _cvStackCount++;
    }

    private Words8 ParentChainingValue(in Words8 left, in Words8 right)
    {
        var output = MakeParentOutput(left, right);
        output.ChainingValue(out var cv);
        return cv;
    }

    private Output MakeParentOutput(in Words8 left, in Words8 right)
    {
        Output parent = default;
        parent.InputCv = _keyWords;
        for (var i = 0; i < 8; i++)
        {
            parent.BlockWords[i] = left[i];
            parent.BlockWords[i + 8] = right[i];
        }
        parent.Counter = 0;
        parent.BlockLen = BlockLength;
        parent.Flags = ParentFlag | _flags;
        return parent;
    }

    public static byte[] Compute(ReadOnlySpan<byte> data)
    {
        var hasher = new Blake3();
        hasher.Append(data);
        return hasher.Finish();
    }

    private static Words8 IvWords()
    {
        Words8 words = default;
        for (var i = 0; i < 8; i++)
        {
            words[i] = InitialVector[i];
        }
        return words;
    }

    private static Words8 LoadKeyWords(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 32)
        {
            throw new ArgumentException("A BLAKE3 key must be exactly 32 bytes long.", nameof(bytes));
        }

        Words8 words = default;
        for (var i = 0; i < 8; i++)
        {
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(i * 4, 4));
        }
        return words;
    }

    private struct Output
    {
        public Words8 InputCv;
        public Words16 BlockWords;
        public ulong Counter;
        public uint BlockLen;
        public uint Flags;

        public void ChainingValue(out Words8 cv)
        {
            Compress(InputCv, BlockWords, Counter, BlockLen, Flags, out var compressed);
            cv = default;
            for (var i = 0; i < 8; i++)
            {
                cv[i] = compressed[i];
            }
        }

        public void RootBytes(Span<byte> destination)
        {
            ulong outputBlockCounter = 0;
            Span<byte> tail = stackalloc byte[4];
            while (!destination.IsEmpty)
            {
                Compress(InputCv, BlockWords, outputBlockCounter, BlockLen, Flags | RootFlag, out var compressed);
                var take = Math.Min(64, destination.Length);
                for (var i = 0; i * 4 < take; i++)
                {
                    var wordOffset = i * 4;
                    var remaining = take - wordOffset;
                    if (remaining >= 4)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(wordOffset, 4), compressed[i]);
                    }
                    else
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(tail, compressed[i]);
                        tail[..remaining].CopyTo(destination[wordOffset..]);
                    }
                }

                destination = destination[take..];
                outputBlockCounter++;
            }
        }
    }

    private struct ChunkState
    {
        public Words8 ChainingValue;
        public Words16 BlockWords;
        public ulong ChunkCounter;
        public int BlockLen;
        public int BlocksCompressed;
        public uint Flags;

        public readonly int Length => BlocksCompressed * BlockLength + BlockLen;

        private readonly uint StartFlag => BlocksCompressed == 0 ? ChunkStartFlag : 0u;

        public static ChunkState Create(Words8 keyWords, ulong chunkCounter, uint flags) =>
            new()
            {
                ChainingValue = keyWords,
                ChunkCounter = chunkCounter,
                BlocksCompressed = 0,
                BlockLen = 0,
                Flags = flags
            };

        public void Update(ReadOnlySpan<byte> input)
        {
            while (!input.IsEmpty)
            {
                if (BlockLen == BlockLength)
                {
                    Compress(ChainingValue, BlockWords, ChunkCounter, BlockLength, Flags | StartFlag, out var compressed);
                    for (var i = 0; i < 8; i++)
                    {
                        ChainingValue[i] = compressed[i];
                    }
                    BlocksCompressed++;
                    BlockWords = default;
                    BlockLen = 0;
                }

                var want = BlockLength - BlockLen;
                var take = Math.Min(want, input.Length);
                var blockBytes = MemoryMarshal.AsBytes((Span<uint>)BlockWords);
                input[..take].CopyTo(blockBytes[BlockLen..]);
                BlockLen += take;
                input = input[take..];
            }
        }

        public readonly Output GetOutput()
        {
            Output output = default;
            output.InputCv = ChainingValue;
            output.BlockWords = BlockWords;
            output.Counter = ChunkCounter;
            output.BlockLen = (uint)BlockLen;
            output.Flags = Flags | StartFlag | ChunkEndFlag;
            return output;
        }
    }

    private static void Compress(ReadOnlySpan<uint> chainingValue, ReadOnlySpan<uint> blockWords, ulong counter, uint blockLen, uint flags, out Words16 output)
    {
        Span<uint> state = stackalloc uint[16];
        for (var i = 0; i < 8; i++)
        {
            state[i] = chainingValue[i];
        }
        state[8] = InitialVector[0];
        state[9] = InitialVector[1];
        state[10] = InitialVector[2];
        state[11] = InitialVector[3];
        state[12] = (uint)counter;
        state[13] = (uint)(counter >> 32);
        state[14] = blockLen;
        state[15] = flags;

        Span<uint> message = stackalloc uint[16];
        for (var i = 0; i < 16; i++)
        {
            message[i] = blockWords[i];
        }

        Span<uint> permuted = stackalloc uint[16];
        var permutation = MessagePermutation;
        for (var round = 0; round < 7; round++)
        {
            Mix(state, 0, 4, 8, 12, message[0], message[1]);
            Mix(state, 1, 5, 9, 13, message[2], message[3]);
            Mix(state, 2, 6, 10, 14, message[4], message[5]);
            Mix(state, 3, 7, 11, 15, message[6], message[7]);
            Mix(state, 0, 5, 10, 15, message[8], message[9]);
            Mix(state, 1, 6, 11, 12, message[10], message[11]);
            Mix(state, 2, 7, 8, 13, message[12], message[13]);
            Mix(state, 3, 4, 9, 14, message[14], message[15]);

            if (round < 6)
            {
                for (var i = 0; i < 16; i++)
                {
                    permuted[i] = message[permutation[i]];
                }
                permuted.CopyTo(message);
            }
        }

        output = default;
        for (var i = 0; i < 8; i++)
        {
            output[i] = state[i] ^ state[i + 8];
            output[i + 8] = state[i + 8] ^ chainingValue[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Mix(Span<uint> state, int a, int b, int c, int d, uint mx, uint my)
    {
        state[a] = state[a] + state[b] + mx;
        state[d] = BitOperations.RotateRight(state[d] ^ state[a], 16);
        state[c] += state[d];
        state[b] = BitOperations.RotateRight(state[b] ^ state[c], 12);
        state[a] = state[a] + state[b] + my;
        state[d] = BitOperations.RotateRight(state[d] ^ state[a], 8);
        state[c] += state[d];
        state[b] = BitOperations.RotateRight(state[b] ^ state[c], 7);
    }

    [InlineArray(8)]
    private struct Words8
    {
        public uint Element0;
    }

    [InlineArray(16)]
    private struct Words16
    {
        public uint Element0;
    }
}
