using System.Buffers.Binary;

namespace NullZip.Core.Engine;

public sealed class Crc32
{
    // Slicing-by-8 tables keep large archives (tens of gigabytes) from spending seconds
    // in the checksum loop on every create, test and extract pass.
    private static readonly uint[][] Tables = BuildTables();
    private uint _state = 0xFFFFFFFFu;

    private static uint[][] BuildTables()
    {
        var tables = new uint[8][];
        for (var tableIndex = 0; tableIndex < tables.Length; tableIndex++)
        {
            tables[tableIndex] = new uint[256];
        }

        for (uint i = 0; i < 256; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }
            tables[0][i] = value;
        }

        for (var tableIndex = 1; tableIndex < tables.Length; tableIndex++)
        {
            var previous = tables[tableIndex - 1];
            var current = tables[tableIndex];
            for (uint i = 0; i < 256; i++)
            {
                var value = previous[i];
                current[i] = tables[0][value & 0xFF] ^ (value >> 8);
            }
        }

        return tables;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        var state = _state;
        var t0 = Tables[0];
        var t1 = Tables[1];
        var t2 = Tables[2];
        var t3 = Tables[3];
        var t4 = Tables[4];
        var t5 = Tables[5];
        var t6 = Tables[6];
        var t7 = Tables[7];

        var offset = 0;
        var length = data.Length;
        var limit = length - 8;
        while (offset <= limit)
        {
            var first = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)) ^ state;
            var second = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
            state = t7[first & 0xFF]
                    ^ t6[(first >> 8) & 0xFF]
                    ^ t5[(first >> 16) & 0xFF]
                    ^ t4[first >> 24]
                    ^ t3[second & 0xFF]
                    ^ t2[(second >> 8) & 0xFF]
                    ^ t1[(second >> 16) & 0xFF]
                    ^ t0[second >> 24];
            offset += 8;
        }

        for (; offset < length; offset++)
        {
            state = t0[(state ^ data[offset]) & 0xFF] ^ (state >> 8);
        }

        _state = state;
    }

    public uint Value => ~_state;

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = new Crc32();
        crc.Append(data);
        return crc.Value;
    }
}
