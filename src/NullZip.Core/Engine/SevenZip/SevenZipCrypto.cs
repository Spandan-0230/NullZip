using System.Buffers.Binary;
using System.Security.Cryptography;

namespace NullZip.Core.Engine.SevenZip;

internal sealed class SevenZipAesParameters
{
    public required int Cycles { get; init; }
    public required byte[] Salt { get; init; }
    public required byte[] Iv { get; init; }

    public byte[] ToProperties()
    {
        var ivPresent = Iv.Length > 0 ? 1 : 0;
        var saltPresent = Salt.Length > 0 ? 1 : 0;
        var first = (byte)((Cycles & 0x3F) | (ivPresent << 6) | (saltPresent << 7));
        var ivExtra = Math.Max(0, Iv.Length - ivPresent);
        var saltExtra = Math.Max(0, Salt.Length - saltPresent);
        var second = (byte)((ivExtra & 0x0F) | ((saltExtra & 0x0F) << 4));
        var props = new byte[2 + Salt.Length + Iv.Length];
        props[0] = first;
        props[1] = second;
        Salt.CopyTo(props, 2);
        Iv.CopyTo(props, 2 + Salt.Length);
        return props;
    }

    public static SevenZipAesParameters CreateDefaults()
    {
        var iv = new byte[16];
        RandomNumberGenerator.Fill(iv);
        return new SevenZipAesParameters
        {
            Cycles = 19,
            Salt = [],
            Iv = iv
        };
    }

    public static SevenZipAesParameters Parse(byte[] properties)
    {
        if (properties.Length < 2)
        {
            throw new InvalidDataException("The 7z AES coder properties are invalid.");
        }

        var first = properties[0];
        var cycles = first & 0x3F;
        var ivPresent = (first >> 6) & 1;
        var saltPresent = (first >> 7) & 1;
        if ((first & 0xC0) == 0)
        {
            throw new SevenZipUnsupportedFeatureException("Unsupported 7z AES properties without IV or salt.");
        }

        var second = properties[1];
        var ivSize = ((second >> 0) & 0x0F) + ivPresent;
        var saltSize = ((second >> 4) & 0x0F) + saltPresent;
        if (properties.Length != 2 + saltSize + ivSize)
        {
            throw new InvalidDataException("The 7z AES coder properties have an unexpected size.");
        }

        if (cycles != 0x3F && cycles > 24)
        {
            throw new SevenZipUnsupportedFeatureException("The 7z AES key derivation strength is not supported.");
        }

        var salt = properties.AsSpan(2, saltSize).ToArray();
        var iv = new byte[16];
        properties.AsSpan(2 + saltSize, Math.Min(ivSize, 16)).CopyTo(iv);
        return new SevenZipAesParameters
        {
            Cycles = cycles,
            Salt = salt,
            Iv = iv
        };
    }
}

/// <summary>Caches expensive 7zAES keys for the duration of one archive operation.</summary>
internal sealed class SevenZipKeyCache
{
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    public byte[] GetKey(string password, int cycles, byte[] salt)
    {
        var cacheKey = cycles.ToString() + ":" + Convert.ToHexString(salt) + ":" + password;
        if (_keys.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var key = DeriveKey(password, cycles, salt);
        _keys[cacheKey] = key;
        return key;
    }

    internal static byte[] DeriveKey(string password, int cycles, byte[] salt)
    {
        var passwordBytes = System.Text.Encoding.Unicode.GetBytes(password); // UTF-16LE
        if (cycles == 0x3F)
        {
            var combined = new byte[salt.Length + passwordBytes.Length + 32];
            salt.CopyTo(combined, 0);
            passwordBytes.CopyTo(combined, salt.Length);
            return combined.AsSpan(0, 32).ToArray();
        }

        if (cycles < 0 || cycles > 24)
        {
            throw new SevenZipUnsupportedFeatureException("The 7z AES key derivation strength is not supported.");
        }

        var prefixLength = salt.Length + passwordBytes.Length;
        var blockLength = prefixLength + 8;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var rounds = 1UL << cycles;
        const int batchRounds = 4096;
        var batch = new byte[checked(blockLength * (int)Math.Min(rounds, (ulong)batchRounds))];
        var completed = 0UL;
        while (completed < rounds)
        {
            var count = (int)Math.Min((ulong)batchRounds, rounds - completed);
            var offset = 0;
            for (var i = 0; i < count; i++)
            {
                salt.CopyTo(batch, offset);
                passwordBytes.CopyTo(batch, offset + salt.Length);
                BinaryPrimitives.WriteUInt64LittleEndian(batch.AsSpan(offset + prefixLength, 8), completed + (ulong)i);
                offset += blockLength;
            }
            hash.AppendData(batch, 0, offset);
            completed += (ulong)count;
        }

        Span<byte> digest = stackalloc byte[32];
        hash.GetHashAndReset(digest);
        return digest.ToArray();
    }
}

/// <summary>
/// Streaming AES-256-CBC decryption matching the 7z AES coder: the ciphertext is padded to a
/// 16-byte boundary and the caller knows the unpadded plaintext length.
/// </summary>
internal sealed class AesCbcDecryptStream : Stream
{
    private const int BufferSize = 64 * 1024;
    private readonly Stream _input;
    private readonly Aes _aes;
    private readonly ICryptoTransform _transform;
    private readonly long _outputSize;
    private readonly byte[] _cipher = new byte[BufferSize + 16];
    private readonly byte[] _plain = new byte[BufferSize + 16];
    private int _cipherCount;
    private int _plainPos;
    private int _plainLen;
    private long _inputRemaining;
    private long _outputProduced;
    private bool _disposed;

    public AesCbcDecryptStream(Stream input, long inputSize, long outputSize, byte[] key, byte[] iv)
    {
        if (inputSize < 0 || outputSize < 0)
        {
            throw new InvalidDataException("The 7z AES coder sizes are invalid.");
        }
        if ((inputSize & 0x0F) != 0)
        {
            throw new InvalidDataException("The encrypted 7z stream is not aligned to 16-byte blocks.");
        }

        _input = input;
        _inputRemaining = inputSize;
        _outputSize = outputSize;
        _aes = Aes.Create();
        _aes.KeySize = 256;
        _aes.Mode = CipherMode.CBC;
        _aes.Padding = PaddingMode.None;
        _aes.Key = key;
        _aes.IV = iv;
        _transform = _aes.CreateDecryptor(key, iv);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _outputSize;
    public override long Position
    {
        get => _outputProduced;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.Length == 0 || _outputProduced >= _outputSize)
        {
            return 0;
        }

        if (_plainPos >= _plainLen)
        {
            FillPlain();
            if (_plainLen <= 0)
            {
                return 0;
            }
        }

        var remaining = _outputSize - _outputProduced;
        var take = (int)Math.Min(buffer.Length, Math.Min(_plainLen - _plainPos, remaining));
        _plain.AsSpan(_plainPos, take).CopyTo(buffer);
        _plainPos += take;
        _outputProduced += take;
        return take;
    }

    public override int ReadByte()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_outputProduced >= _outputSize)
        {
            return -1;
        }

        if (_plainPos >= _plainLen)
        {
            FillPlain();
            if (_plainLen <= 0)
            {
                return -1;
            }
        }

        _outputProduced++;
        return _plain[_plainPos++];
    }

    private void FillPlain()
    {
        _plainPos = 0;
        _plainLen = 0;
        while (_outputProduced + _plainLen < _outputSize)
        {
            var usable = _cipherCount & ~0x0F;
            if (usable > 0)
            {
                var transformed = _transform.TransformBlock(_cipher, 0, usable, _plain, 0);
                var leftover = _cipherCount - usable;
                if (leftover > 0)
                {
                    Buffer.BlockCopy(_cipher, usable, _cipher, 0, leftover);
                }
                _cipherCount = leftover;

                var remainingOutput = _outputSize - (_outputProduced + _plainLen);
                var take = (int)Math.Min(transformed, remainingOutput);
                if (take > 0)
                {
                    _plainLen += take;
                    return;
                }
                if (remainingOutput <= 0)
                {
                    return;
                }
                continue;
            }

            if (_inputRemaining <= 0)
            {
                break;
            }

            var space = _cipher.Length - _cipherCount;
            if (space <= 0)
            {
                // _cipherCount can never exceed 15 here, but keep the guard defensive.
                break;
            }
            var toRead = (int)Math.Min(space, _inputRemaining);
            var read = _input.Read(_cipher, _cipherCount, toRead);
            if (read <= 0)
            {
                throw new EndOfStreamException("The encrypted 7z stream ended unexpectedly.");
            }
            _cipherCount += read;
            _inputRemaining -= read;
        }

        if (_outputProduced + _plainLen < _outputSize && _cipherCount >= 16)
        {
            // One more transform iteration is needed on the next call.
            return;
        }
        if (_inputRemaining <= 0 && _cipherCount > 0)
        {
            throw new InvalidDataException("The encrypted 7z stream is truncated.");
        }
        if (_inputRemaining <= 0 && _cipherCount == 0 && _outputProduced + _plainLen < _outputSize)
        {
            throw new InvalidDataException("The encrypted 7z stream is truncated.");
        }
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _transform.Dispose();
            _aes.Dispose();
            _input.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>Streaming AES-256-CBC encryption with zero padding to a 16-byte boundary.</summary>
internal sealed class AesCbcEncryptStream : Stream
{
    private readonly Stream _sink;
    private readonly Aes _aes;
    private readonly ICryptoTransform _transform;
    private readonly byte[] _block = new byte[16];
    private readonly byte[] _output = new byte[64 * 1024];
    private int _outputCount;
    private int _blockCount;
    private long _plaintextLength;
    private bool _finished;
    private bool _disposed;

    public AesCbcEncryptStream(Stream sink, byte[] key, byte[] iv)
    {
        _sink = sink;
        _aes = Aes.Create();
        _aes.KeySize = 256;
        _aes.Mode = CipherMode.CBC;
        _aes.Padding = PaddingMode.None;
        _aes.Key = key;
        _aes.IV = iv;
        _transform = _aes.CreateEncryptor(key, iv);
    }

    public long PlaintextLength => _plaintextLength;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _plaintextLength;
    public override long Position
    {
        get => _plaintextLength;
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void WriteByte(byte value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finished)
        {
            throw new InvalidOperationException("The AES stream has already been finalized.");
        }

        _plaintextLength++;
        _block[_blockCount++] = value;
        if (_blockCount == 16)
        {
            EncryptBlock(_block);
            _blockCount = 0;
        }
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finished)
        {
            throw new InvalidOperationException("The AES stream has already been finalized.");
        }

        _plaintextLength += buffer.Length;
        if (_blockCount > 0 && !buffer.IsEmpty)
        {
            var need = Math.Min(16 - _blockCount, buffer.Length);
            buffer[..need].CopyTo(_block.AsSpan(_blockCount));
            _blockCount += need;
            buffer = buffer[need..];
            if (_blockCount == 16)
            {
                EncryptBlock(_block);
                _blockCount = 0;
            }
        }

        while (buffer.Length >= 16)
        {
            var blocks = Math.Min(buffer.Length / 16, (_output.Length - _outputCount) / 16);
            if (blocks <= 0)
            {
                FlushOutput();
                blocks = Math.Min(buffer.Length / 16, _output.Length / 16);
            }

            var bytes = blocks * 16;
            var written = _transform.TransformBlock(buffer[..bytes].ToArray(), 0, bytes, _output, _outputCount);
            _outputCount += written;
            buffer = buffer[bytes..];
        }

        if (!buffer.IsEmpty)
        {
            buffer.CopyTo(_block.AsSpan(_blockCount));
            _blockCount += buffer.Length;
        }
    }

    private void EncryptBlock(byte[] block)
    {
        if (_outputCount + 16 > _output.Length)
        {
            FlushOutput();
        }
        var written = _transform.TransformBlock(block, 0, 16, _output, _outputCount);
        _outputCount += written;
    }

    private void FlushOutput()
    {
        if (_outputCount > 0)
        {
            _sink.Write(_output, 0, _outputCount);
            _outputCount = 0;
        }
    }

    public void Finish()
    {
        if (_finished)
        {
            return;
        }
        _finished = true;

        if (_blockCount > 0)
        {
            Array.Clear(_block, _blockCount, 16 - _blockCount);
            var final = _transform.TransformFinalBlock(_block, 0, 16);
            if (final.Length > 0)
            {
                if (_outputCount + final.Length > _output.Length)
                {
                    FlushOutput();
                }
                Buffer.BlockCopy(final, 0, _output, _outputCount, final.Length);
                _outputCount += final.Length;
            }
            _blockCount = 0;
        }
        else
        {
            _transform.TransformFinalBlock([], 0, 0);
        }
        FlushOutput();
        _sink.Flush();
    }

    public override void Flush() => _sink.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            Finish();
            _transform.Dispose();
            _aes.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal static class SevenZipAesHelper
{
    public static byte[] EncryptBlock(byte[] plaintext, string password, SevenZipAesParameters parameters, SevenZipKeyCache keyCache)
    {
        var key = keyCache.GetKey(password, parameters.Cycles, parameters.Salt);
        using var output = new MemoryStream();
        using (var aes = new AesCbcEncryptStream(output, key, parameters.Iv))
        {
            aes.Write(plaintext);
            aes.Finish();
        }
        return output.ToArray();
    }
}
