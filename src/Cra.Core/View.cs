using System.Runtime.InteropServices;

namespace Cra.Core;

/// <summary>Where the far desktop sits inside the viewer's window: as large as fits, in the middle.</summary>
public readonly record struct Fit(Rect Desktop, int Width, int Height)
{
    double Scale => Math.Min((double)Width / Desktop.Width, (double)Height / Desktop.Height);

    public Rect Shown
    {
        get
        {
            if (Desktop.IsEmpty || Width <= 0 || Height <= 0) return default;
            int w = Math.Max(1, (int)Math.Round(Desktop.Width * Scale)), h = Math.Max(1, (int)Math.Round(Desktop.Height * Scale));
            return new((Width - w) / 2, (Height - h) / 2, w, h);
        }
    }

    /// <summary>The desktop's own pixel under a point in the window. Points beside the picture count as its nearest edge.</summary>
    public (int X, int Y) ToDesktop(int x, int y)
    {
        var s = Shown;
        if (s.IsEmpty) return (Desktop.X, Desktop.Y);
        return (Desktop.X + Along(x - s.X, s.Width, Desktop.Width), Desktop.Y + Along(y - s.Y, s.Height, Desktop.Height));

        static int Along(int at, int shown, int whole) => (int)Math.Clamp((at + 0.5) * whole / shown, 0, whole - 1);
    }
}

public static class Shrink
{
    /// <summary>
    /// Draws an opaque picture smaller, each new pixel being the average of all it covers, which keeps small text as
    /// readable as it can be. <paramref name="to"/> is tightly packed.
    /// </summary>
    public static void Average(Surface from, uint[] to, int width, int height)
    {
        if (width > from.Width || height > from.Height || to.Length < width * height) throw new ArgumentException("This only makes pictures smaller.");
        // Positions are in 256ths of a source pixel, so partly covered pixels count for their part.
        Parallel.For(0, height, y =>
        {
            var line = MemoryMarshal.Cast<byte, uint>(from.Pixels.AsSpan());
            long top = (long)y * from.Height * 256 / height, bottom = (long)(y + 1) * from.Height * 256 / height;
            for (int x = 0; x < width; x++)
            {
                long left = (long)x * from.Width * 256 / width, right = (long)(x + 1) * from.Width * 256 / width;
                ulong r = 0, g = 0, b = 0, weight = 0;
                for (long sy = top >> 8; sy << 8 < bottom; sy++)
                {
                    ulong tall = (ulong)(Math.Min(bottom, sy + 1 << 8) - Math.Max(top, sy << 8));
                    int row = (int)sy * from.Width;
                    for (long sx = left >> 8; sx << 8 < right; sx++)
                    {
                        ulong w = tall * (ulong)(Math.Min(right, sx + 1 << 8) - Math.Max(left, sx << 8));
                        uint p = line[row + (int)sx];
                        r += (p >> 16 & 255) * w; g += (p >> 8 & 255) * w; b += (p & 255) * w; weight += w;
                    }
                }
                ulong half = weight / 2;
                to[y * width + x] = 0xFF000000 | (uint)((r + half) / weight) << 16 | (uint)((g + half) / weight) << 8 | (uint)((b + half) / weight);
            }
        });
    }
}
