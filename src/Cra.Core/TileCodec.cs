using System.Runtime.InteropServices;

namespace Cra.Core;

/// <summary>
/// Lossless coding of one tile of up to 64x64 pixels. Flat tiles cost 5 bytes, tiles with up to 256 colours
/// (nearly all text and controls) become a colour list and packed indices, and anything else is stored as the
/// difference from the pixel to the left, one channel at a time. When only a small part of the tile changed,
/// as with a typed letter or a blinking caret, just that part is sent. The whole message is compressed afterwards.
/// </summary>
public static class TileCodec
{
    public const int Size = 64;
    const byte Solid = 0, Palette = 1, Delta24 = 2, Delta32 = 3, Part = 0x80;

    public static int Across(int width) => (width + Size - 1) / Size;

    public static Rect TileAt(int index, int width, int height)
    {
        int across = Across(width), x = index % across * Size, y = index / across * Size;
        return new(x, y, Math.Min(Size, width - x), Math.Min(Size, height - y));
    }

    /// <param name="changed">The part of the tile that differs. It must lie inside the tile.</param>
    public static void Write(ByteWriter output, ReadOnlySpan<byte> pixels, int stride, Rect tile, Rect changed)
    {
        if (changed.Width * changed.Height * 2 <= tile.Width * tile.Height)
        {
            int box = changed.X - tile.X | changed.Y - tile.Y << 6 | changed.Width - 1 << 12 | changed.Height - 1 << 18;
            output.Byte(Part);
            output.Byte((byte)box);
            output.Byte((byte)(box >> 8));
            output.Byte((byte)(box >> 16));
            tile = changed;
        }
        Span<uint> colours = stackalloc uint[256];
        Span<byte> indices = stackalloc byte[Size * Size];
        int count = BuildPalette(pixels, stride, tile, colours, indices, out bool opaque);

        if (count == 1)
        {
            output.Byte(Solid);
            output.UInt32(colours[0]);
        }
        else if (count > 1)
        {
            output.Byte(Palette);
            output.Byte((byte)(count - 1));
            for (int i = 0; i < count; i++) output.UInt32(colours[i]);
            WriteIndices(output, indices[..(tile.Width * tile.Height)], BitsFor(count));
        }
        else
        {
            output.Byte(opaque ? Delta24 : Delta32);
            for (int channel = 0; channel < (opaque ? 3 : 4); channel++)
            {
                var plane = output.Take(tile.Width * tile.Height);
                for (int y = 0, o = 0; y < tile.Height; y++)
                {
                    int i = (tile.Y + y) * stride + tile.X * 4 + channel;
                    byte left = 0;
                    for (int x = 0; x < tile.Width; x++, i += 4)
                    {
                        byte v = pixels[i];
                        plane[o++] = (byte)(v - left);
                        left = v;
                    }
                }
            }
        }
    }

    public static void Read(ref ByteReader input, Span<byte> pixels, int stride, Rect tile)
    {
        byte mode = input.Byte();
        if (mode == Part)
        {
            int box = input.Byte() | input.Byte() << 8 | input.Byte() << 16;
            var part = new Rect(tile.X + (box & 63), tile.Y + (box >> 6 & 63), (box >> 12 & 63) + 1, (box >> 18) + 1);
            if (part.Right > tile.Right || part.Bottom > tile.Bottom) throw new ProtocolException("Part of a tile is outside it.");
            tile = part;
            mode = input.Byte();
        }
        switch (mode)
        {
            case Solid:
                uint colour = input.UInt32();
                for (int y = 0; y < tile.Height; y++) RowOf(pixels, stride, tile, y).Fill(colour);
                break;

            case Palette:
                int count = input.Byte() + 1, bits = BitsFor(count);
                Span<uint> colours = stackalloc uint[count];
                for (int i = 0; i < count; i++) colours[i] = input.UInt32();
                int total = tile.Width * tile.Height;
                var packed = input.Take((total * bits + 7) / 8);
                int mask = (1 << bits) - 1;
                for (int y = 0, n = 0; y < tile.Height; y++)
                {
                    var row = RowOf(pixels, stride, tile, y);
                    for (int x = 0; x < row.Length; x++, n++)
                    {
                        int index = packed[n * bits >> 3] >> (n * bits & 7) & mask;
                        if (index >= count) throw new ProtocolException("A tile uses a colour it doesn't list.");
                        row[x] = colours[index];
                    }
                }
                break;

            case Delta24 or Delta32:
                for (int channel = 0; channel < 4; channel++)
                {
                    bool missing = channel == 3 && mode == Delta24;
                    var plane = missing ? default : input.Take(tile.Width * tile.Height);
                    for (int y = 0, o = 0; y < tile.Height; y++)
                    {
                        int i = (tile.Y + y) * stride + tile.X * 4 + channel;
                        byte value = 0;
                        for (int x = 0; x < tile.Width; x++, i += 4)
                            pixels[i] = missing ? (byte)255 : value += plane[o++];
                    }
                }
                break;

            default:
                throw new ProtocolException($"Unknown tile type {mode}.");
        }
    }

    static Span<uint> RowOf(Span<byte> pixels, int stride, Rect tile, int y) =>
        MemoryMarshal.Cast<byte, uint>(pixels.Slice((tile.Y + y) * stride + tile.X * 4, tile.Width * 4));

    static int BitsFor(int colours) => colours <= 2 ? 1 : colours <= 4 ? 2 : colours <= 16 ? 4 : 8;

    // The number of colours found, or 0 when there are too many for a palette to pay off.
    static int BuildPalette(ReadOnlySpan<byte> pixels, int stride, Rect tile, Span<uint> colours, Span<byte> indices, out bool opaque)
    {
        Span<short> table = stackalloc short[1024];
        table.Fill(-1);
        int count = 0, limit = Math.Min(256, Math.Max(2, tile.Width * tile.Height / 4)), n = 0;
        uint last = 0, allAlpha = 0xFF;
        int lastIndex = -1;
        bool tooMany = false;
        for (int y = 0; y < tile.Height; y++)
        {
            var row = MemoryMarshal.Cast<byte, uint>(pixels.Slice((tile.Y + y) * stride + tile.X * 4, tile.Width * 4));
            foreach (uint c in row)
            {
                allAlpha &= c >> 24;
                if (tooMany) continue;
                if (c != last || lastIndex < 0)
                {
                    int slot = (int)(c * 2654435761u >> 22);
                    while (table[slot] >= 0 && colours[table[slot]] != c) slot = slot + 1 & 1023;
                    if (table[slot] < 0)
                    {
                        if (count == limit) { tooMany = true; continue; }
                        colours[count] = c;
                        table[slot] = (short)count++;
                    }
                    (last, lastIndex) = (c, table[slot]);
                }
                indices[n++] = (byte)lastIndex;
            }
        }
        opaque = allAlpha == 0xFF;
        return tooMany ? 0 : count;
    }

    static void WriteIndices(ByteWriter output, ReadOnlySpan<byte> indices, int bits)
    {
        var packed = output.Take((indices.Length * bits + 7) / 8);
        packed.Clear();
        for (int n = 0; n < indices.Length; n++) packed[n * bits >> 3] |= (byte)(indices[n] << (n * bits & 7));
    }
}
