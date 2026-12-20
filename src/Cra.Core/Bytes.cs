using System.Buffers.Binary;
using System.Text;

namespace Cra.Core;

/// <summary>The other end sent something that doesn't follow the protocol. Drop the connection.</summary>
public sealed class ProtocolException(string message) : Exception(message);

/// <summary>A growable byte buffer with the few encodings the protocol uses.</summary>
public sealed class ByteWriter
{
    byte[] _buffer = new byte[4096];
    public int Length { get; private set; }
    public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, Length);

    public void Clear() => Length = 0;

    /// <summary>Space for <paramref name="count"/> more bytes, already counted as written.</summary>
    public Span<byte> Take(int count)
    {
        if (_buffer.Length - Length < count)
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, checked(Length + count)));
        var span = _buffer.AsSpan(Length, count);
        Length += count;
        return span;
    }

    public void Byte(byte value) => Take(1)[0] = value;
    public void Bytes(ReadOnlySpan<byte> value) => value.CopyTo(Take(value.Length));
    public void UInt32(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Take(4), value);

    public void VarUInt(uint value)
    {
        while (value >= 0x80) { Byte((byte)(value | 0x80)); value >>= 7; }
        Byte((byte)value);
    }

    public void VarInt(int value) => VarUInt((uint)(value << 1 ^ value >> 31));

    public void Text(string value)
    {
        int count = Encoding.UTF8.GetByteCount(value);
        VarUInt((uint)count);
        Encoding.UTF8.GetBytes(value, Take(count));
    }
}

/// <summary>Reads what <see cref="ByteWriter"/> wrote. Every read is bounds-checked: the input is untrusted.</summary>
public ref struct ByteReader(ReadOnlySpan<byte> data)
{
    ReadOnlySpan<byte> _rest = data;
    public readonly bool AtEnd => _rest.IsEmpty;

    public ReadOnlySpan<byte> Take(int count)
    {
        if ((uint)count > (uint)_rest.Length) throw new ProtocolException("The message ends too early.");
        var span = _rest[..count];
        _rest = _rest[count..];
        return span;
    }

    public byte Byte() => Take(1)[0];
    public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    public uint VarUInt()
    {
        ulong value = 0;
        for (int shift = 0; shift < 35; shift += 7)
        {
            byte b = Byte();
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return value <= uint.MaxValue ? (uint)value : throw new ProtocolException("A number is too big.");
        }
        throw new ProtocolException("A number is too long.");
    }

    public int VarInt()
    {
        uint v = VarUInt();
        return (int)(v >> 1) ^ -(int)(v & 1);
    }

    /// <summary>A count or index that must not exceed <paramref name="max"/>.</summary>
    public int Count(int max)
    {
        uint v = VarUInt();
        return v <= (uint)max ? (int)v : throw new ProtocolException($"A count of {v} is over the limit of {max}.");
    }

    public string Text(int maxBytes) => Encoding.UTF8.GetString(Take(Count(maxBytes)));
}
