using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace NullZip.Core.Engine.SevenZip;

/// <summary>
/// Provides random-access reads over either a single archive file or a split 7z volume chain
/// (name.7z.001, name.7z.002, ...). All offsets are logical offsets in the concatenated stream.
/// </summary>
internal sealed class VolumeStore : IDisposable
{
    private static readonly Regex VolumeSuffix = new(@"^(?<base>.+)\.(?<index>\d{3,})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string[] _paths;
    private readonly SafeFileHandle[] _handles;
    private readonly long[] _starts;
    private readonly long[] _lengths;
    private bool _disposed;

    private VolumeStore(string[] paths, SafeFileHandle[] handles, long[] starts, long[] lengths, long totalLength)
    {
        _paths = paths;
        _handles = handles;
        _starts = starts;
        _lengths = lengths;
        Length = totalLength;
    }

    public long Length { get; }
    public int VolumeCount => _paths.Length;
    public IReadOnlyList<string> Paths => _paths;

    /// <summary>
    /// Returns the path that should be used to open a possibly split archive. If the supplied name
    /// ends in .002+ the matching .001 first volume is returned. If the supplied name does not exist
    /// but a ".001" volume exists next to it, the first volume is returned.
    /// </summary>
    public static string ResolveFirstVolume(string inputPath)
    {
        var full = Path.GetFullPath(inputPath);
        var directory = Path.GetDirectoryName(full) ?? string.Empty;
        var fileName = Path.GetFileName(full);
        var match = VolumeSuffix.Match(fileName);
        if (match.Success)
        {
            var index = match.Groups["index"].Value;
            var baseName = match.Groups["base"].Value;
            if (index == "001")
            {
                if (!File.Exists(full))
                {
                    throw new FileNotFoundException("The archive no longer exists.", full);
                }
                return full;
            }

            var first = Path.Combine(directory, baseName + ".001");
            if (File.Exists(first))
            {
                return first;
            }

            if (File.Exists(full))
            {
                // A single file whose name happens to end with digits; let the caller read it as-is.
                return full;
            }

            throw new FileNotFoundException("The first volume of this archive is missing.", first);
        }

        if (File.Exists(full))
        {
            return full;
        }

        var payloadFirstVolume = FindSfxPayloadFirstVolume(full);
        if (payloadFirstVolume is not null)
        {
            return payloadFirstVolume;
        }

        var numbered = full + ".001";
        if (File.Exists(numbered))
        {
            return numbered;
        }

        throw new FileNotFoundException("The archive no longer exists.", full);
    }

    /// <summary>
    /// Returns the first payload volume for a self-extracting archive stub. Multi-volume SFX
    /// archives keep a standalone <c>name.exe</c> stub next to <c>name.7z.001</c>, <c>.002</c>, ...
    /// </summary>
    public static string? FindSfxPayloadFirstVolume(string inputPath)
    {
        var full = Path.GetFullPath(inputPath);
        var fileName = Path.GetFileName(full);
        if (fileName.Length <= 4 || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var directory = Path.GetDirectoryName(full) ?? string.Empty;
        var payload = Path.Combine(directory, fileName[..^4] + ".7z.001");
        return File.Exists(payload) ? payload : null;
    }

    public static IReadOnlyList<string> ResolveVolumePaths(string inputPath)
    {
        var first = ResolveFirstVolume(inputPath);
        var directory = Path.GetDirectoryName(first) ?? string.Empty;
        var fileName = Path.GetFileName(first);
        var match = VolumeSuffix.Match(fileName);
        var paths = new List<string> { first };

        if (match.Success && match.Groups["index"].Value == "001")
        {
            var baseName = match.Groups["base"].Value;
            for (var i = 2; i <= 100_000; i++)
            {
                var next = Path.Combine(directory, baseName + "." + i.ToString("000"));
                if (!File.Exists(next))
                {
                    break;
                }
                paths.Add(next);
            }
        }

        return paths;
    }

    public static VolumeStore Open(string inputPath)
    {
        var paths = ResolveVolumePaths(inputPath);
        var handles = new SafeFileHandle[paths.Count];
        var starts = new long[paths.Count];
        var lengths = new long[paths.Count];
        long total = 0;
        try
        {
            for (var i = 0; i < paths.Count; i++)
            {
                var info = new FileInfo(paths[i]);
                if (!info.Exists)
                {
                    throw new FileNotFoundException("An archive volume is missing.", paths[i]);
                }

                var length = info.Length;
                starts[i] = total;
                lengths[i] = length;
                total = checked(total + length);
                handles[i] = File.OpenHandle(paths[i], FileMode.Open, FileAccess.Read, FileShare.Read);
            }

            return new VolumeStore(paths.ToArray(), handles, starts, lengths, total);
        }
        catch
        {
            foreach (var handle in handles)
            {
                handle?.Dispose();
            }
            throw;
        }
    }

    public int ReadAt(long offset, Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        if (buffer.Length == 0 || offset >= Length)
        {
            return 0;
        }

        var total = 0;
        while (buffer.Length > 0 && offset < Length)
        {
            var part = FindPart(offset);
            var local = offset - _starts[part];
            var available = _lengths[part] - local;
            var take = (int)Math.Min(buffer.Length, available);
            var read = RandomAccess.Read(_handles[part], buffer[..take], local);
            if (read <= 0)
            {
                throw new EndOfStreamException("The archive ended before the expected data was read.");
            }

            total += read;
            offset += read;
            buffer = buffer[read..];
        }

        return total;
    }

    public byte[] ReadExact(long offset, long count)
    {
        if (count < 0 || count > int.MaxValue || offset < 0 || offset > Length - count)
        {
            throw new InvalidDataException("The 7z archive is truncated or damaged.");
        }

        var buffer = new byte[(int)count];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = ReadAt(offset + read, buffer.AsSpan(read));
            if (n <= 0)
            {
                throw new EndOfStreamException("The archive ended before the expected data was read.");
            }
            read += n;
        }
        return buffer;
    }

    public Stream OpenSlice(long offset, long length)
    {
        if (offset < 0 || length < 0 || offset > Length - length)
        {
            throw new InvalidDataException("The 7z archive references data outside its bounds.");
        }
        return new SliceStream(this, offset, length);
    }

    public Stream AsStream() => new FullStream(this);

    private int FindPart(long offset)
    {
        // Volume counts are small in practice; a linear scan is cheap and avoids edge cases.
        for (var i = _starts.Length - 1; i >= 0; i--)
        {
            if (offset >= _starts[i])
            {
                return i;
            }
        }
        return 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (var handle in _handles)
        {
            handle.Dispose();
        }
    }

    private sealed class SliceStream : Stream
    {
        private readonly VolumeStore _store;
        private readonly long _start;
        private readonly long _length;
        private long _position;

        public SliceStream(VolumeStore store, long start, long length)
        {
            _store = store;
            _start = start;
            _length = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > _length) throw new ArgumentOutOfRangeException(nameof(value));
                _position = value;
            }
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
            var read = _store.ReadAt(_start + _position, buffer[..take]);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (target < 0 || target > _length) throw new IOException("Attempted to seek outside the stream.");
            _position = target;
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FullStream : Stream
    {
        private readonly VolumeStore _store;
        private long _position;

        public FullStream(VolumeStore store) => _store = store;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _store.Length;
        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
                _position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position >= _store.Length || buffer.Length == 0)
            {
                return 0;
            }
            var take = (int)Math.Min(buffer.Length, _store.Length - _position);
            var read = _store.ReadAt(_position, buffer[..take]);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _store.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (target < 0) throw new IOException("Attempted to seek before the start of the archive.");
            _position = target;
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
