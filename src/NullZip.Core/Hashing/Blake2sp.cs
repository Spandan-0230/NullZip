namespace NullZip.Core.Hashing;

/// <summary>
/// Incremental BLAKE2sp (parallel 8-lane BLAKE2s, 256-bit output) as described by the public
/// BLAKE2 specification. Keys are supported for test-vector compatibility; checksums are unkeyed.
/// </summary>
public sealed class Blake2sp
{
    private const int Parallelism = 8;
    private const int BlockSize = 64;
    private const int StripeSize = Parallelism * BlockSize;
    private const int MaxKeySize = 32;
    private const int DigestSize = 32;

    private readonly Blake2sState[] _leaves;
    private readonly Blake2sState _root;
    private readonly byte[] _buffer = new byte[StripeSize];
    private int _buffered;
    private bool _finished;

    public Blake2sp() : this(ReadOnlySpan<byte>.Empty)
    {
    }

    public Blake2sp(ReadOnlySpan<byte> key)
    {
        if (key.Length > MaxKeySize)
        {
            throw new ArgumentException("A BLAKE2sp key may be at most 32 bytes long.", nameof(key));
        }

        _leaves = new Blake2sState[Parallelism];
        for (var i = 0; i < Parallelism; i++)
        {
            _leaves[i] = Blake2sState.CreateLeaf(DigestSize, key.Length, (uint)i, lastNode: i == Parallelism - 1);
        }
        _root = Blake2sState.CreateRoot(DigestSize, key.Length, lastNode: true);

        if (!key.IsEmpty)
        {
            Span<byte> keyBlock = stackalloc byte[BlockSize];
            key.CopyTo(keyBlock);
            foreach (var leaf in _leaves)
            {
                leaf.Update(keyBlock);
            }
        }
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (_finished)
        {
            throw new InvalidOperationException("The hash has already been finalized.");
        }
        if (data.IsEmpty)
        {
            return;
        }

        var offset = 0;
        if (_buffered > 0)
        {
            var fill = StripeSize - _buffered;
            if (data.Length < fill)
            {
                data.CopyTo(_buffer.AsSpan(_buffered));
                _buffered += data.Length;
                return;
            }

            data[..fill].CopyTo(_buffer.AsSpan(_buffered));
            DistributeStripe(_buffer);
            _buffered = 0;
            offset = fill;
        }

        while (data.Length - offset >= StripeSize)
        {
            DistributeStripe(data.Slice(offset, StripeSize));
            offset += StripeSize;
        }

        var remaining = data.Length - offset;
        if (remaining > 0)
        {
            data[offset..].CopyTo(_buffer);
            _buffered = remaining;
        }
    }

    private void DistributeStripe(ReadOnlySpan<byte> stripe)
    {
        for (var i = 0; i < Parallelism; i++)
        {
            _leaves[i].Update(stripe.Slice(i * BlockSize, BlockSize));
        }
    }

    public byte[] Finish()
    {
        if (_finished)
        {
            throw new InvalidOperationException("The hash has already been finalized.");
        }
        _finished = true;

        Span<byte> leafHash = stackalloc byte[DigestSize];
        for (var i = 0; i < Parallelism; i++)
        {
            var start = i * BlockSize;
            if (_buffered > start)
            {
                var take = Math.Min(BlockSize, _buffered - start);
                _leaves[i].Update(_buffer.AsSpan(start, take));
            }

            _leaves[i].Finish(leafHash);
            _root.Update(leafHash);
        }

        return _root.Finish();
    }

    public static byte[] Compute(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key = default)
    {
        var hasher = new Blake2sp(key);
        hasher.Append(data);
        return hasher.Finish();
    }
}
