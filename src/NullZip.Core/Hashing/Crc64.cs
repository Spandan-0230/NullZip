namespace NullZip.Core.Hashing;

/// <summary>
/// Incremental CRC-64/ECMA-182 (polynomial 0x42F0E1EBA9EA3693, initial value 0, no reflection, no final XOR).
/// </summary>
public sealed class Crc64
{
    private const ulong Polynomial = 0x42F0E1EBA9EA3693UL;
    private static readonly ulong[] Table = BuildTable();
    private ulong _state;

    private static ulong[] BuildTable()
    {
        var table = new ulong[256];
        for (var i = 0; i < table.Length; i++)
        {
            var value = (ulong)i << 56;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 0x8000000000000000UL) != 0
                    ? (value << 1) ^ Polynomial
                    : value << 1;
            }
            table[i] = value;
        }
        return table;
    }

    public void Reset() => _state = 0;

    public void Append(ReadOnlySpan<byte> data)
    {
        var state = _state;
        foreach (var value in data)
        {
            state = Table[((state >> 56) ^ value) & 0xFF] ^ (state << 8);
        }
        _state = state;
    }

    public ulong Value => _state;

    public static ulong Compute(ReadOnlySpan<byte> data)
    {
        var crc = new Crc64();
        crc.Append(data);
        return crc.Value;
    }
}
