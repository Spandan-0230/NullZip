using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace NullZip.Core.Engine.Native;

/// <summary>
/// Streaming decoder backed by the bundled liblzma. Raw 7z LZMA/LZMA2 streams have known
/// compressed and uncompressed lengths, so both are validated as soon as the final output byte
/// is produced. XZ and LZip containers are validated through their footers and require the
/// complete underlying input to be consumed with no trailing bytes.
/// </summary>
internal sealed unsafe class NativeLzmaStream : Stream
{
    private const int ContainerInputBufferSize = 256 * 1024;
    private const int MinimumRawInputBufferSize = 1;

    private readonly Stream _input;
    private readonly NativeLzmaApi _api;
    private readonly bool _leaveOpen;
    private readonly bool _isRaw;
    private readonly bool _isLZip;
    private readonly long _expectedOutputSize;
    private readonly int _inputBufferSize;

    private LzmaStreamNative* _stream;
    private LzmaFilterNative* _filters;
    private LzmaOptionsNative* _options;
    private byte* _inputBuffer;
    private long _inputRemaining;
    private bool _inputEof;
    private long _position;
    private bool _validated;
    private bool _completed;
    private bool _disposed;
    private bool _nativeReleased;
    private Exception? _fault;

    private NativeLzmaStream(
        NativeLzmaApi api,
        Stream input,
        bool leaveOpen,
        bool isRaw,
        bool isLZip,
        long inputSize,
        long expectedOutputSize,
        LzmaStreamNative* stream,
        LzmaFilterNative* filters,
        LzmaOptionsNative* options,
        byte* inputBuffer,
        int inputBufferSize)
    {
        _api = api;
        _input = input;
        _leaveOpen = leaveOpen;
        _isRaw = isRaw;
        _isLZip = isLZip;
        _expectedOutputSize = expectedOutputSize;
        _stream = stream;
        _filters = filters;
        _options = options;
        _inputBuffer = inputBuffer;
        _inputBufferSize = inputBufferSize;
        if (isRaw)
        {
            _inputRemaining = inputSize;
            _inputEof = inputSize == 0;
        }
    }

    internal static bool TryCreateRaw(
        NativeLzmaApi api,
        byte[] properties,
        Stream input,
        long inputSize,
        long outputSize,
        bool isLzma2,
        bool leaveOpen,
        out NativeLzmaStream? result) =>
        TryCreateRaw(api, properties, postFilters: null, input, inputSize, outputSize, isLzma2, leaveOpen, out result);

    /// <summary>
    /// Creates a raw 7z decoder chain. <paramref name="postFilters"/> are the size-preserving
    /// post-compression filters in 7z decode order (after the LZMA/LZMA2 coder); liblzma takes
    /// filters in the reverse order.
    /// </summary>
    internal static bool TryCreateRaw(
        NativeLzmaApi api,
        byte[] properties,
        IReadOnlyList<NativeLzmaRawFilter>? postFilters,
        Stream input,
        long inputSize,
        long outputSize,
        bool isLzma2,
        bool leaveOpen,
        out NativeLzmaStream? result)
    {
        result = null;
        var postCount = postFilters?.Count ?? 0;
        if (inputSize < 0 || outputSize < 0 ||
            postCount > NativeLzmaFilter.MaxFilters - 1 ||
            !TryParseRawProperties(properties, isLzma2, out var dictionarySize, out var lc, out var lp, out var pb) ||
            dictionarySize < 4096 ||
            dictionarySize > NativeLzma.DictionaryLimit)
        {
            return false;
        }

        for (var i = 0; i < postCount; i++)
        {
            var post = postFilters![i];
            switch (post.Kind)
            {
                case NativeLzmaFilterKind.Delta:
                    if (post.Properties is null || post.Properties.Length != 1)
                    {
                        return false;
                    }
                    break;

                case NativeLzmaFilterKind.Bcj:
                    if ((post.Properties is not null && post.Properties.Length != 0) ||
                        !NativeLzmaRawFilter.IsSupportedBcjFilterId(post.FilterId))
                    {
                        return false;
                    }
                    break;

                default:
                    return false;
            }
        }

        LzmaStreamNative* stream = null;
        LzmaFilterNative* filters = null;
        LzmaOptionsNative* options = null;
        byte* inputBuffer = null;
        try
        {
            var filterCount = postCount + 1;
            stream = (LzmaStreamNative*)NativeMemory.AllocZeroed((nuint)sizeof(LzmaStreamNative));
            filters = (LzmaFilterNative*)NativeMemory.AllocZeroed((nuint)(sizeof(LzmaFilterNative) * (filterCount + 1)));
            options = (LzmaOptionsNative*)NativeMemory.AllocZeroed((nuint)(sizeof(LzmaOptionsNative) * filterCount));
            var inputBufferSize = inputSize > 0
                ? (int)Math.Min(ContainerInputBufferSize, inputSize)
                : MinimumRawInputBufferSize;
            inputBufferSize = Math.Max(MinimumRawInputBufferSize, inputBufferSize);
            inputBuffer = (byte*)NativeMemory.AllocZeroed((nuint)inputBufferSize);
            if (stream is null || filters is null || options is null || inputBuffer is null)
            {
                return false;
            }

            // liblzma lists filters from the final output stage down to the compressed input.
            for (var libIndex = 0; libIndex < postCount; libIndex++)
            {
                var post = postFilters![postCount - 1 - libIndex];
                if (post.Kind == NativeLzmaFilterKind.Delta)
                {
                    var delta = (LzmaOptionsDeltaNative*)(options + libIndex);
                    delta->type = 0;
                    delta->dist = (uint)post.Properties![0] + 1u;
                    filters[libIndex].id = NativeLzmaFilter.Delta;
                    filters[libIndex].options = delta;
                }
                else
                {
                    filters[libIndex].id = post.FilterId;
                    filters[libIndex].options = null;
                }
            }

            var lzmaIndex = postCount;
            var lzmaOptions = options + lzmaIndex;
            lzmaOptions->dict_size = dictionarySize;
            if (isLzma2)
            {
                filters[lzmaIndex].id = NativeLzmaFilter.Lzma2;
                filters[lzmaIndex].options = lzmaOptions;
            }
            else
            {
                lzmaOptions->lc = lc;
                lzmaOptions->lp = lp;
                lzmaOptions->pb = pb;
                lzmaOptions->ext_flags = NativeLzmaFilter.Lzma1ExtAllowEopm;
                lzmaOptions->ext_size_low = (uint)outputSize;
                lzmaOptions->ext_size_high = (uint)((ulong)outputSize >> 32);
                filters[lzmaIndex].id = NativeLzmaFilter.Lzma1Ext;
                filters[lzmaIndex].options = lzmaOptions;
            }
            filters[filterCount].id = NativeLzmaFilter.VliUnknown;
            filters[filterCount].options = null;

            var init = api.RawDecoder(stream, filters);
            if (init != NativeLzmaReturn.Ok)
            {
                api.End(stream);
                return false;
            }

            result = new NativeLzmaStream(
                api,
                input,
                leaveOpen,
                isRaw: true,
                isLZip: false,
                inputSize,
                outputSize,
                stream,
                filters,
                options,
                inputBuffer,
                inputBufferSize);
            stream = null;
            filters = null;
            options = null;
            inputBuffer = null;
            return true;
        }
        finally
        {
            if (stream is not null)
            {
                NativeMemory.Free(stream);
            }
            if (filters is not null)
            {
                NativeMemory.Free(filters);
            }
            if (options is not null)
            {
                NativeMemory.Free(options);
            }
            if (inputBuffer is not null)
            {
                NativeMemory.Free(inputBuffer);
            }
        }
    }

    internal static bool TryCreateContainer(
        NativeLzmaApi api,
        Stream input,
        bool isLZip,
        bool leaveOpen,
        out NativeLzmaStream? result)
    {
        result = null;
        LzmaStreamNative* stream = null;
        byte* inputBuffer = null;
        try
        {
            stream = (LzmaStreamNative*)NativeMemory.AllocZeroed((nuint)sizeof(LzmaStreamNative));
            inputBuffer = (byte*)NativeMemory.AllocZeroed((nuint)ContainerInputBufferSize);
            if (stream is null || inputBuffer is null)
            {
                return false;
            }

            var init = isLZip
                ? api.LZipDecoder(stream, NativeLzma.ContainerMemoryLimit, 0)
                : api.StreamDecoder(stream, NativeLzma.ContainerMemoryLimit, NativeLzmaFilter.DecoderFlags);
            if (init != NativeLzmaReturn.Ok)
            {
                api.End(stream);
                return false;
            }

            result = new NativeLzmaStream(
                api,
                input,
                leaveOpen,
                isRaw: false,
                isLZip,
                inputSize: 0,
                expectedOutputSize: -1,
                stream,
                filters: null,
                options: null,
                inputBuffer,
                ContainerInputBufferSize);
            stream = null;
            inputBuffer = null;
            return true;
        }
        finally
        {
            if (stream is not null)
            {
                NativeMemory.Free(stream);
            }
            if (inputBuffer is not null)
            {
                NativeMemory.Free(inputBuffer);
            }
        }
    }

    /// <summary>
    /// Parses 7z LZMA/LZMA2 coder properties without applying the runtime dictionary limit.
    /// Returns false when the property bytes themselves are malformed.
    /// </summary>
    internal static bool TryParseRawProperties(
        byte[]? properties,
        bool isLzma2,
        out uint dictionarySize,
        out uint lc,
        out uint lp,
        out uint pb)
    {
        dictionarySize = 0;
        lc = 3;
        lp = 0;
        pb = 2;

        if (properties is null)
        {
            return false;
        }

        if (isLzma2)
        {
            if (properties.Length != 1 || properties[0] > 40)
            {
                return false;
            }

            var prop = properties[0];
            dictionarySize = prop == 40
                ? uint.MaxValue
                : (uint)(2 | (prop & 1)) << ((prop / 2) + 11);
            return true;
        }

        if (properties.Length != 5 || properties[0] > 224)
        {
            return false;
        }

        var lzmaProp = properties[0];
        lc = (uint)(lzmaProp % 9);
        var remainder = lzmaProp / 9;
        lp = (uint)(remainder % 5);
        pb = (uint)(remainder / 5);
        dictionarySize = BinaryPrimitives.ReadUInt32LittleEndian(properties.AsSpan(1, 4));
        return lc + lp <= 4 && pb <= 4;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_isRaw)
            {
                throw new NotSupportedException();
            }
            return _expectedOutputSize;
        }
    }

    public override long Position
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_isRaw)
            {
                throw new NotSupportedException();
            }
            return _position;
        }
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfFaulted();
        if (buffer.Length == 0 || _completed)
        {
            return 0;
        }

        try
        {
            return ReadCore(buffer);
        }
        catch (Exception ex)
        {
            _fault ??= ex;
            throw;
        }
    }

    public override int ReadByte()
    {
        Span<byte> single = stackalloc byte[1];
        var read = Read(single);
        return read == 0 ? -1 : single[0];
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<int>(cancellationToken);
        }

        try
        {
            return new ValueTask<int>(Read(buffer.Span));
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<int>(ex);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private int ReadCore(Span<byte> buffer)
    {
        if (_isRaw)
        {
            var remaining = _expectedOutputSize - _position;
            if (remaining <= 0)
            {
                if (!_validated)
                {
                    ValidateRawCompletion();
                }
                _completed = true;
                return 0;
            }

            var capacity = (int)Math.Min(buffer.Length, remaining);
            fixed (byte* output = &MemoryMarshal.GetReference(buffer))
            {
                return Decode(output, capacity);
            }
        }

        fixed (byte* output = &MemoryMarshal.GetReference(buffer))
        {
            return Decode(output, buffer.Length);
        }
    }

    private int Decode(byte* output, int outputCapacity)
    {
        var producedTotal = 0;
        while (true)
        {
            if (_stream->avail_in == 0 && !_inputEof)
            {
                FillInput();
            }

            var available = outputCapacity - producedTotal;
            _stream->next_out = output + producedTotal;
            _stream->avail_out = (nuint)available;
            var action = _inputEof ? NativeLzmaFilter.ActionFinish : NativeLzmaFilter.ActionRun;
            var beforeIn = _stream->avail_in;
            var result = _api.Code(_stream, action);
            var producedNow = available - (int)_stream->avail_out;
            var consumed = beforeIn - _stream->avail_in;
            producedTotal += producedNow;

            if (result == NativeLzmaReturn.StreamEnd)
            {
                if (_isRaw)
                {
                    if (_position + producedTotal != _expectedOutputSize)
                    {
                        throw new InvalidDataException("The 7z LZMA stream ended before the expected size.");
                    }
                    EnsureRawInputConsumed();
                    _validated = true;
                    _completed = true;
                    _position += producedTotal;
                    return producedTotal;
                }

                if (_isLZip)
                {
                    FinishLZipMember();
                    if (_completed || producedTotal > 0)
                    {
                        _position += producedTotal;
                        return producedTotal;
                    }
                    continue;
                }

                // Marking EOF requires a zero-byte read from the underlying stream. If the
                // decoder finished exactly at a buffer boundary, probe once before judging
                // the trailing bytes so a clean EOF isn't mistaken for trailing input.
                if (_stream->avail_in == 0 && !_inputEof)
                {
                    FillInput();
                }
                if (!_inputEof || _stream->avail_in != 0)
                {
                    throw new InvalidDataException("The XZ stream has trailing or unconsumed input.");
                }
                _completed = true;
                _position += producedTotal;
                return producedTotal;
            }

            if (result != NativeLzmaReturn.Ok)
            {
                throw CreateDecodeException(result);
            }

            if (_isRaw)
            {
                var remaining = _expectedOutputSize - (_position + producedTotal);
                if (remaining == 0)
                {
                    ValidateRawCompletion();
                    _completed = true;
                    _position += producedTotal;
                    return producedTotal;
                }
                if (producedTotal > 0)
                {
                    _position += producedTotal;
                    return producedTotal;
                }
                if (consumed == 0)
                {
                    throw new InvalidDataException("The 7z LZMA stream is truncated or damaged.");
                }
                continue;
            }

            if (producedTotal > 0)
            {
                _position += producedTotal;
                return producedTotal;
            }
            if (consumed == 0)
            {
                throw new InvalidDataException(_inputEof
                    ? "The compressed stream is truncated or damaged."
                    : "The native decompressor made no progress.");
            }
        }
    }

    private void ValidateRawCompletion()
    {
        if (_validated)
        {
            return;
        }

        while (true)
        {
            if (_stream->avail_in == 0 && !_inputEof)
            {
                FillInput();
            }

            byte scratch = 0;
            _stream->next_out = &scratch;
            _stream->avail_out = 1;
            var action = _inputEof ? NativeLzmaFilter.ActionFinish : NativeLzmaFilter.ActionRun;
            var beforeIn = _stream->avail_in;
            var result = _api.Code(_stream, action);
            var produced = 1 - (int)_stream->avail_out;
            var consumed = beforeIn - _stream->avail_in;

            if (result == NativeLzmaReturn.StreamEnd)
            {
                if (produced != 0)
                {
                    throw new InvalidDataException("The 7z LZMA stream produced more data than expected.");
                }
                EnsureRawInputConsumed();
                _validated = true;
                return;
            }

            if (result != NativeLzmaReturn.Ok)
            {
                throw CreateDecodeException(result);
            }
            if (produced != 0)
            {
                throw new InvalidDataException("The 7z LZMA stream produced more data than expected.");
            }
            if (consumed == 0)
            {
                throw new InvalidDataException("The 7z LZMA stream is truncated or damaged.");
            }
        }
    }

    private void EnsureRawInputConsumed()
    {
        if (_stream->avail_in != 0 || _inputRemaining != 0)
        {
            throw new InvalidDataException("The 7z LZMA stream has trailing compressed data.");
        }
    }

    private void FillInput()
    {
        if (_inputEof)
        {
            return;
        }

        int toRead;
        if (_isRaw)
        {
            if (_inputRemaining <= 0)
            {
                _inputEof = true;
                return;
            }
            toRead = (int)Math.Min(_inputBufferSize, _inputRemaining);
        }
        else
        {
            toRead = _inputBufferSize;
        }

        var read = _input.Read(new Span<byte>(_inputBuffer, toRead));
        if (read <= 0)
        {
            if (_isRaw)
            {
                throw new InvalidDataException("The compressed stream ended unexpectedly.");
            }
            _inputEof = true;
            return;
        }

        _stream->next_in = _inputBuffer;
        _stream->avail_in = (nuint)read;
        if (_isRaw)
        {
            _inputRemaining -= read;
            if (_inputRemaining == 0)
            {
                _inputEof = true;
            }
        }
    }

    private void FinishLZipMember()
    {
        EnsureBuffered(4);
        var available = _stream->avail_in;
        if (available == 0)
        {
            if (!_inputEof)
            {
                throw new InvalidDataException("The LZip stream ended unexpectedly.");
            }
            _completed = true;
            return;
        }

        if (available < 4)
        {
            throw new InvalidDataException("The LZip stream has trailing or truncated data.");
        }

        var next = _stream->next_in;
        if (next[0] != (byte)'L' || next[1] != (byte)'Z' || next[2] != (byte)'I' || next[3] != (byte)'P')
        {
            throw new InvalidDataException("The LZip stream has trailing data.");
        }

        // lzma_end() frees the decoder state but leaves next_in/avail_in/next_out/avail_out
        // untouched, so the buffered first bytes of the next member stay valid across re-init.
        _api.End(_stream);
        var result = _api.LZipDecoder(_stream, NativeLzma.ContainerMemoryLimit, 0);
        if (result != NativeLzmaReturn.Ok)
        {
            throw CreateDecodeException(result);
        }
    }

    private void EnsureBuffered(int needed)
    {
        if (_stream->avail_in >= (nuint)needed)
        {
            return;
        }

        var count = (int)_stream->avail_in;
        if (count > 0)
        {
            var source = _stream->next_in;
            if (source != _inputBuffer)
            {
                new ReadOnlySpan<byte>(source, count).CopyTo(new Span<byte>(_inputBuffer, count));
                _stream->next_in = _inputBuffer;
            }
        }
        else
        {
            _stream->next_in = _inputBuffer;
        }

        while (count < needed && !_inputEof)
        {
            var space = _inputBufferSize - count;
            if (space <= 0)
            {
                break;
            }
            var read = _input.Read(new Span<byte>(_inputBuffer + count, space));
            if (read <= 0)
            {
                _inputEof = true;
                break;
            }
            count += read;
            _stream->next_in = _inputBuffer;
            _stream->avail_in = (nuint)count;
        }
    }

    private static InvalidDataException CreateDecodeException(int result) => result switch
    {
        NativeLzmaReturn.UnsupportedCheck => new InvalidDataException("The compressed stream uses an unsupported integrity check."),
        NativeLzmaReturn.MemError => new InvalidDataException("There is not enough memory to decode the compressed stream."),
        NativeLzmaReturn.MemLimitError => new InvalidDataException("The compressed stream requires more memory than the configured decoder limit."),
        NativeLzmaReturn.FormatError => new InvalidDataException("The compressed stream has an invalid header or format."),
        NativeLzmaReturn.OptionsError => new InvalidDataException("The compressed stream uses unsupported decoder options."),
        NativeLzmaReturn.DataError => new InvalidDataException("The compressed stream data is corrupt."),
        NativeLzmaReturn.BufError => new InvalidDataException("The compressed stream is truncated or damaged."),
        NativeLzmaReturn.ProgError => new InvalidDataException("The native decompressor encountered an internal error."),
        _ => new InvalidDataException($"The native decompressor failed with result code {result}.")
    };

    private void ThrowIfFaulted()
    {
        if (_fault is not null)
        {
            throw new InvalidDataException("The compressed stream is in a faulted state after an earlier read error.", _fault);
        }
    }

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
                if (!_leaveOpen)
                {
                    _input.Dispose();
                }
            }
            finally
            {
                ReleaseNative();
                GC.SuppressFinalize(this);
            }
        }
        base.Dispose(disposing);
    }

    ~NativeLzmaStream()
    {
        ReleaseNative();
    }

    private void ReleaseNative()
    {
        if (_nativeReleased)
        {
            return;
        }
        _nativeReleased = true;

        if (_stream is not null)
        {
            try
            {
                _api.End(_stream);
            }
            catch
            {
                // Native cleanup is best-effort during disposal or finalization.
            }
            NativeMemory.Free(_stream);
            _stream = null;
        }
        if (_filters is not null)
        {
            NativeMemory.Free(_filters);
            _filters = null;
        }
        if (_options is not null)
        {
            NativeMemory.Free(_options);
            _options = null;
        }
        if (_inputBuffer is not null)
        {
            NativeMemory.Free(_inputBuffer);
            _inputBuffer = null;
        }
    }
}
