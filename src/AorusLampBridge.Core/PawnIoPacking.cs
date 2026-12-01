using System.Buffers.Binary;

namespace AorusLampBridge.Core;

/// <summary>
/// Argument encoding for the signed PawnIO SmbusPIIX4 module's ioctl_smbus_xfer:
/// in[0]=address, in[1]=read/write (0=write), in[2]=command, in[3]=transaction size, in[4..]=data.
/// Block data is a length byte followed by up to 32 bytes, packed little-endian into five 64-bit cells.
/// </summary>
public static class PawnIoPacking
{
    public const ulong SmbusWrite = 0;
    public const ulong SmbusRead = 1;
    public const ulong SizeWordData = 3;
    public const ulong SizeBlockData = 5;

    public static ulong[] WordWrite(byte address, byte command, ushort value) =>
        [address, SmbusWrite, command, SizeWordData, value];

    public static ulong[] BlockRead(byte address, byte command) => [address, SmbusRead, command, SizeBlockData];

    /// <summary>Unpacks the five output cells of a block read: byte 0 = length, then the data.</summary>
    public static byte[] UnpackBlock(ReadOnlySpan<ulong> cells)
    {
        if (cells.Length != 5) throw new ArgumentException("Block read returns 5 cells.", nameof(cells));
        Span<byte> data = stackalloc byte[40];
        for (int i = 0; i < 5; i++) BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(i * 8, 8), cells[i]);
        int len = data[0];
        if (len is < 1 or > 32) throw new InvalidDataException($"Invalid SMBus block length {len}.");
        return data.Slice(1, len).ToArray();
    }

    public static ulong[] BlockWrite(byte address, byte command, ReadOnlySpan<byte> values)
    {
        if (values.Length is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(values));
        ulong[] input = new ulong[9];
        input[0] = address;
        input[1] = SmbusWrite;
        input[2] = command;
        input[3] = SizeBlockData;
        Span<byte> data = stackalloc byte[40];
        data.Clear();
        data[0] = (byte)values.Length;
        values.CopyTo(data[1..]);
        for (int i = 0; i < 5; i++) input[4 + i] = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(i * 8, 8));
        return input;
    }
}
