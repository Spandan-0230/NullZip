using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NullZip.Core.Engine.Native;

internal static unsafe class NativeLzma
{
    internal const string DisableEnvironmentVariable = "NULLZIP_DISABLE_NATIVE_LZMA";
    private const string DllFileName = "NullZip.Lzma.dll";
    private const string ResourcePrefix = "NullZip.Core.Native.";

    private static readonly long PhysicalMemoryBytes = DetectPhysicalMemory();
    private static readonly Lazy<NativeLzmaApi?> LazyApi = new(LoadApi, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static NativeLzmaApi? Api => LazyApi.Value;
    internal static bool IsAvailable => Api is not null;

    internal static long DictionaryLimit => Math.Clamp(PhysicalMemoryBytes / 4, 64L << 20, 1L << 30);
    internal static ulong ContainerMemoryLimit => (ulong)Math.Clamp(PhysicalMemoryBytes / 2, 256L << 20, 4L << 30);

    internal static bool IsDisabledByEnvironment() =>
        IsDisabledEnvironmentValue(Environment.GetEnvironmentVariable(DisableEnvironmentVariable));

    internal static bool IsDisabledEnvironmentValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        value = value.Trim();
        return value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    private static long DetectPhysicalMemory()
    {
        try
        {
            var total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (total > 0)
            {
                return total;
            }
        }
        catch
        {
            // Use the conservative fallback below.
        }
        return 1L << 30;
    }

    private static string? GetRuntimeIdentifier()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "win-x64",
            Architecture.Arm64 => "win-arm64",
            _ => null
        };
    }

    private static NativeLzmaApi? LoadApi()
    {
        if (IsDisabledByEnvironment())
        {
            return null;
        }

        var rid = GetRuntimeIdentifier();
        if (rid is null)
        {
            return null;
        }

        byte[]? payload;
        try
        {
            payload = ReadEmbeddedPayload(rid);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }

        if (payload is null || payload.Length == 0)
        {
            return null;
        }

        var expectedHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        foreach (var candidate in GetSidecarCandidates())
        {
            if (TryLoadVerified(candidate, expectedHash, out var sidecarApi))
            {
                return sidecarApi;
            }
        }

        var materialized = TryMaterialize(payload, rid, expectedHash);
        if (materialized is not null && TryLoadVerified(materialized, expectedHash, out var materializedApi))
        {
            return materializedApi;
        }

        return null;
    }

    private static byte[]? ReadEmbeddedPayload(string rid)
    {
        var resourceName = ResourcePrefix + rid + "." + DllFileName;
        using var stream = typeof(NativeLzma).Assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return null;
        }

        using var copy = new MemoryStream(checked((int)stream.Length));
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static IEnumerable<string> GetSidecarCandidates()
    {
        var directory = AppContext.BaseDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            return [];
        }

        try
        {
            return [Path.GetFullPath(Path.Combine(directory, DllFileName))];
        }
        catch
        {
            return [];
        }
    }

    private static bool TryLoadVerified(string path, string expectedHash, out NativeLzmaApi? api)
    {
        api = null;
        FileStream? guard = null;
        nint handle = 0;
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            // Keep the verified file open without write/delete sharing while the loader maps it.
            // This closes the verify-then-load window without preventing LoadLibrary from reading.
            guard = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                FileOptions.SequentialScan);
            var actualHash = Convert.ToHexString(SHA256.HashData(guard));
            if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!NativeLibrary.TryLoad(path, out handle) || handle == 0)
            {
                handle = 0;
                return false;
            }

            if (!NativeLibrary.TryGetExport(handle, "lzma_raw_decoder", out var rawDecoder) ||
                !NativeLibrary.TryGetExport(handle, "lzma_stream_decoder", out var streamDecoder) ||
                !NativeLibrary.TryGetExport(handle, "lzma_lzip_decoder", out var lzipDecoder) ||
                !NativeLibrary.TryGetExport(handle, "lzma_code", out var code) ||
                !NativeLibrary.TryGetExport(handle, "lzma_end", out var end))
            {
                return false;
            }

            api = new NativeLzmaApi(rawDecoder, streamDecoder, lzipDecoder, code, end);
            handle = 0;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
        finally
        {
            if (api is null && handle != 0)
            {
                try
                {
                    NativeLibrary.Free(handle);
                }
                catch
                {
                    // Best-effort cleanup after a failed optional load.
                }
            }
            guard?.Dispose();
        }
    }

    private static string? TryMaterialize(byte[] payload, string rid, string expectedHash)
    {
        var roots = new List<string>(2);
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local))
            {
                roots.Add(Path.Combine(local, "NullZip", "native"));
            }
        }
        catch
        {
            // Fall through to the temp directory root.
        }

        try
        {
            roots.Add(Path.Combine(Path.GetTempPath(), "NullZip", "native"));
        }
        catch
        {
            // No temp-directory fallback available.
        }

        foreach (var root in roots)
        {
            if (TryMaterializeIn(root, rid, expectedHash, payload, out var path))
            {
                return path;
            }
        }

        return null;
    }

    private static bool TryMaterializeIn(string root, string rid, string expectedHash, byte[] payload, out string? path)
    {
        path = null;
        string? tempPath = null;
        try
        {
            var directory = Path.Combine(root, rid, expectedHash);
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, DllFileName);
            if (FileMatchesHash(target, expectedHash))
            {
                path = target;
                return true;
            }

            tempPath = Path.Combine(directory, $"NullZip.Lzma.{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(
                       tempPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       81920,
                       FileOptions.SequentialScan))
            {
                stream.Write(payload, 0, payload.Length);
                stream.Flush(flushToDisk: true);
            }

            if (!FileMatchesHash(tempPath, expectedHash))
            {
                return false;
            }

            var moved = false;
            try
            {
                File.Move(tempPath, target, overwrite: true);
                moved = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another process may have populated the cache concurrently.
            }

            if (moved)
            {
                tempPath = null;
            }

            if (!FileMatchesHash(target, expectedHash))
            {
                return false;
            }

            path = target;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
        finally
        {
            if (tempPath is not null)
            {
                TryDelete(tempPath);
            }
        }
    }

    internal static bool FileMatchesHash(string path, string expectedHash)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.SequentialScan);
            var actualHash = Convert.ToHexString(SHA256.HashData(stream));
            return actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of temporary extraction files.
        }
    }
}

internal sealed unsafe class NativeLzmaApi
{
    internal readonly delegate* unmanaged[Cdecl]<LzmaStreamNative*, LzmaFilterNative*, int> RawDecoder;
    internal readonly delegate* unmanaged[Cdecl]<LzmaStreamNative*, ulong, uint, int> StreamDecoder;
    internal readonly delegate* unmanaged[Cdecl]<LzmaStreamNative*, ulong, uint, int> LZipDecoder;
    internal readonly delegate* unmanaged[Cdecl]<LzmaStreamNative*, int, int> Code;
    internal readonly delegate* unmanaged[Cdecl]<LzmaStreamNative*, void> End;

    internal NativeLzmaApi(nint rawDecoder, nint streamDecoder, nint lzipDecoder, nint code, nint end)
    {
        RawDecoder = (delegate* unmanaged[Cdecl]<LzmaStreamNative*, LzmaFilterNative*, int>)rawDecoder;
        StreamDecoder = (delegate* unmanaged[Cdecl]<LzmaStreamNative*, ulong, uint, int>)streamDecoder;
        LZipDecoder = (delegate* unmanaged[Cdecl]<LzmaStreamNative*, ulong, uint, int>)lzipDecoder;
        Code = (delegate* unmanaged[Cdecl]<LzmaStreamNative*, int, int>)code;
        End = (delegate* unmanaged[Cdecl]<LzmaStreamNative*, void>)end;
    }
}

internal static class NativeLzmaReturn
{
    internal const int Ok = 0;
    internal const int StreamEnd = 1;
    internal const int NoCheck = 2;
    internal const int UnsupportedCheck = 3;
    internal const int GetCheck = 4;
    internal const int MemError = 5;
    internal const int MemLimitError = 6;
    internal const int FormatError = 7;
    internal const int OptionsError = 8;
    internal const int DataError = 9;
    internal const int BufError = 10;
    internal const int ProgError = 11;
}

internal static class NativeLzmaFilter
{
    internal const ulong Lzma1Ext = 0x4000000000000002UL;
    internal const ulong Lzma2 = 0x21UL;
    internal const ulong Delta = 0x03UL;
    internal const ulong X86 = 0x04UL;
    internal const ulong PowerPc = 0x05UL;
    internal const ulong Ia64 = 0x06UL;
    internal const ulong Arm = 0x07UL;
    internal const ulong ArmThumb = 0x08UL;
    internal const ulong Sparc = 0x09UL;
    internal const ulong Arm64 = 0x0AUL;
    internal const ulong RiscV = 0x0BUL;
    internal const ulong VliUnknown = ulong.MaxValue;
    internal const int MaxFilters = 4;
    internal const uint Lzma1ExtAllowEopm = 0x01;
    internal const int ActionRun = 0;
    internal const int ActionFinish = 3;
    internal const uint DecoderFlags = 0x08 | 0x02; // LZMA_CONCATENATED | LZMA_TELL_UNSUPPORTED_CHECK
}

internal enum NativeLzmaFilterKind
{
    Delta,
    Bcj
}

internal readonly struct NativeLzmaRawFilter
{
    private NativeLzmaRawFilter(NativeLzmaFilterKind kind, byte[]? properties, ulong filterId)
    {
        Kind = kind;
        Properties = properties;
        FilterId = filterId;
    }

    public NativeLzmaFilterKind Kind { get; }
    public byte[]? Properties { get; }
    public ulong FilterId { get; }

    public static NativeLzmaRawFilter Delta(byte[]? properties) =>
        new(NativeLzmaFilterKind.Delta, properties, NativeLzmaFilter.Delta);

    public static NativeLzmaRawFilter Bcj(ulong filterId) =>
        new(NativeLzmaFilterKind.Bcj, null, filterId);

    public static bool IsSupportedBcjFilterId(ulong filterId) =>
        filterId is >= NativeLzmaFilter.X86 and <= NativeLzmaFilter.RiscV;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct LzmaStreamNative
{
    public byte* next_in;
    public nuint avail_in;
    public ulong total_in;
    public byte* next_out;
    public nuint avail_out;
    public ulong total_out;
    public void* allocator;
    public void* @internal;
    public void* reserved_ptr1;
    public void* reserved_ptr2;
    public void* reserved_ptr3;
    public void* reserved_ptr4;
    public ulong seek_pos;
    public ulong reserved_int2;
    public nuint reserved_int3;
    public nuint reserved_int4;
    public int reserved_enum1;
    public int reserved_enum2;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct LzmaFilterNative
{
    public ulong id;
    public void* options;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct LzmaOptionsNative
{
    public uint dict_size;
    public byte* preset_dict;
    public uint preset_dict_size;
    public uint lc;
    public uint lp;
    public uint pb;
    public int mode;
    public uint nice_len;
    public int mf;
    public uint depth;
    public uint ext_flags;
    public uint ext_size_low;
    public uint ext_size_high;
    public uint reserved_int4;
    public uint reserved_int5;
    public uint reserved_int6;
    public uint reserved_int7;
    public uint reserved_int8;
    public int reserved_enum1;
    public int reserved_enum2;
    public int reserved_enum3;
    public int reserved_enum4;
    public void* reserved_ptr1;
    public void* reserved_ptr2;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct LzmaOptionsDeltaNative
{
    public int type;
    public uint dist;
    public uint reservedInt1;
    public uint reservedInt2;
    public uint reservedInt3;
    public uint reservedInt4;
    public void* reservedPtr1;
    public void* reservedPtr2;
}
