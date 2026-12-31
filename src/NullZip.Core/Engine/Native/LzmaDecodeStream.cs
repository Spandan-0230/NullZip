using SharpCompress.Compressors.LZMA;

namespace NullZip.Core.Engine.Native;

/// <summary>
/// Creates a 7z raw LZMA/LZMA2 decoder, preferring the bundled native implementation and
/// falling back to SharpCompress for plain LZMA streams when the native library or coder
/// properties are unavailable. Filtered chains (Delta/BCJ) require the native decoder.
/// </summary>
internal static class LzmaDecodeStream
{
    public static Stream Create(
        byte[] properties,
        Stream input,
        long inputSize,
        long outputSize,
        bool isLzma2,
        bool leaveOpen = false)
    {
        TryCreate(properties, postFilters: null, input, inputSize, outputSize, isLzma2, leaveOpen, out var stream, allowManagedFallback: true);
        return stream!;
    }

    /// <summary>
    /// Creates a raw decoder chain with optional size-preserving post-filters in 7z decode order.
    /// Returns false without touching <paramref name="input"/> when a filtered chain cannot be
    /// decoded natively; callers can then fall back to the managed reader for the whole archive.
    /// </summary>
    public static bool TryCreateFiltered(
        byte[] properties,
        IReadOnlyList<NativeLzmaRawFilter> postFilters,
        Stream input,
        long inputSize,
        long outputSize,
        bool isLzma2,
        bool leaveOpen,
        out Stream? stream)
    {
        return TryCreate(properties, postFilters, input, inputSize, outputSize, isLzma2, leaveOpen, out stream, allowManagedFallback: false);
    }

    private static bool TryCreate(
        byte[] properties,
        IReadOnlyList<NativeLzmaRawFilter>? postFilters,
        Stream input,
        long inputSize,
        long outputSize,
        bool isLzma2,
        bool leaveOpen,
        out Stream? stream,
        bool allowManagedFallback)
    {
        stream = null;
        var api = NativeLzma.Api;
        if (api is not null &&
            NativeLzmaStream.TryCreateRaw(api, properties, postFilters, input, inputSize, outputSize, isLzma2, leaveOpen, out var native))
        {
            stream = native;
            return true;
        }

        if (!allowManagedFallback)
        {
            return false;
        }

        stream = CreateManaged(properties, input, inputSize, outputSize, isLzma2, leaveOpen);
        return true;
    }

    internal static Stream CreateManaged(
        byte[] properties,
        Stream input,
        long inputSize,
        long outputSize,
        bool isLzma2,
        bool leaveOpen = false)
    {
        return LzmaStream.Create(properties, input, inputSize, outputSize, null, isLzma2, leaveOpen);
    }
}
