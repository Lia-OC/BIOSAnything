using System.Buffers.Binary;
using System.Text;

namespace BiosStudio.Core.Common.Primitives;

/// <summary>
/// Bounds-checked cursor over a byte buffer for safe binary firmware parsing,
/// plus static little-endian / big-endian read &amp; write helpers.
/// </summary>
public sealed class BinaryCursor
{
    private readonly byte[] _buffer;
    private readonly int _end;

    public BinaryCursor(byte[] buffer, int start = 0, int? length = null)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        int end = length.HasValue ? start + length.Value : buffer.Length;
        if (start < 0 || end < start || end > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(start), $"Invalid cursor range [{start}, {end}) for buffer of length {buffer.Length}.");
        _buffer = buffer;
        Position = start;
        _end = end;
    }

    public byte[] Buffer => _buffer;
    public int Position { get; set; }
    public int End => _end;
    public int Remaining => _end - Position;
    public bool AtEnd => Position >= _end;

    public byte ReadU8()
    {
        EnsureAvailable(1);
        return _buffer[Position++];
    }

    public ushort ReadU16LE()
    {
        EnsureAvailable(2);
        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(Position, 2));
        Position += 2;
        return v;
    }

    public ushort ReadU16BE()
    {
        EnsureAvailable(2);
        ushort v = BinaryPrimitives.ReadUInt16BigEndian(_buffer.AsSpan(Position, 2));
        Position += 2;
        return v;
    }

    public int ReadU24LE()
    {
        EnsureAvailable(3);
        int v = _buffer[Position] | (_buffer[Position + 1] << 8) | (_buffer[Position + 2] << 16);
        Position += 3;
        return v;
    }

    public uint ReadU32LE()
    {
        EnsureAvailable(4);
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(Position, 4));
        Position += 4;
        return v;
    }

    public uint ReadU32BE()
    {
        EnsureAvailable(4);
        uint v = BinaryPrimitives.ReadUInt32BigEndian(_buffer.AsSpan(Position, 4));
        Position += 4;
        return v;
    }

    public ulong ReadU64LE()
    {
        EnsureAvailable(8);
        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(_buffer.AsSpan(Position, 8));
        Position += 8;
        return v;
    }

    public Guid ReadGuid()
    {
        EnsureAvailable(16);
        var g = new Guid(_buffer.AsSpan(Position, 16));
        Position += 16;
        return g;
    }

    public byte[] ReadBytes(int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        EnsureAvailable(count);
        var dst = new byte[count];
        System.Buffer.BlockCopy(_buffer, Position, dst, 0, count);
        Position += count;
        return dst;
    }

    public ReadOnlySpan<byte> ReadSpan(int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        EnsureAvailable(count);
        var span = _buffer.AsSpan(Position, count);
        Position += count;
        return span;
    }

    public string ReadAscii(int length)
    {
        var span = ReadSpan(length);
        return Encoding.ASCII.GetString(span);
    }

    public string ReadNullTerminatedAscii()
    {
        int start = Position;
        while (Position < _end && _buffer[Position] != 0) Position++;
        if (Position >= _end) throw new EndOfStreamException($"Unterminated ASCII string starting at 0x{start:X}.");
        string s = Encoding.UTF8.GetString(_buffer, start, Position - start);
        Position++;
        return s;
    }

    public string ReadNullTerminatedUcs2()
    {
        int start = Position;
        while (Position + 1 < _end)
        {
            if (_buffer[Position] == 0 && _buffer[Position + 1] == 0)
            {
                string s = Encoding.Unicode.GetString(_buffer, start, Position - start);
                Position += 2;
                return s;
            }
            Position += 2;
        }
        throw new EndOfStreamException($"Unterminated UCS-2 string starting at 0x{start:X}.");
    }

    public void Skip(int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        EnsureAvailable(count);
        Position += count;
    }

    private void EnsureAvailable(int count)
    {
        if (Position + count > _end)
            throw new EndOfStreamException($"Need {count} byte(s) at 0x{Position:X}, only {Remaining} remaining.");
    }

    // ---- Static little-endian helpers ----

    public static ushort ReadU16LE(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));

    public static int ReadU24LE(ReadOnlySpan<byte> data, int offset) =>
        data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16);

    public static uint ReadU32LE(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));

    public static ulong ReadU64LE(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));

    public static void WriteU16LE(Span<byte> data, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(data.Slice(offset, 2), value);

    public static void WriteU24LE(Span<byte> data, int offset, int value)
    {
        data[offset] = (byte)(value & 0xFF);
        data[offset + 1] = (byte)((value >> 8) & 0xFF);
        data[offset + 2] = (byte)((value >> 16) & 0xFF);
    }

    public static void WriteU32LE(Span<byte> data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(offset, 4), value);

    public static void WriteU64LE(Span<byte> data, int offset, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(offset, 8), value);

    public static int AlignUp(int value, int alignment) =>
        alignment <= 1 ? value : (value + alignment - 1) & ~(alignment - 1);
}
