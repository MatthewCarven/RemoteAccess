using System.Runtime.InteropServices;

namespace Cra.Core;

/// <summary>
/// Where the far desktop sits inside the viewer's window: all of it, as large as fits, or only a part at actual size.
/// Either way it is in the middle if there is room to spare.
/// </summary>
/// <param name="X">At actual size, the desktop's column at the window's left edge, counted from the desktop's own.</param>
/// <param name="Y">The same for the row at the top.</param>
public readonly record struct Fit(Rect Desktop, int Width, int Height, bool Actual = false, int X = 0, int Y = 0)
{
    double Scale => Math.Min((double)Width / Desktop.Width, (double)Height / Desktop.Height);

    /// <summary>The part of the desktop on show, in the desktop's own pixels.</summary>
    public Rect Part
    {
        get
        {
            if (Desktop.IsEmpty || Width <= 0 || Height <= 0) return default;
            if (!Actual) return Desktop;
            int w = Math.Min(Width, Desktop.Width), h = Math.Min(Height, Desktop.Height);
            return new(Desktop.X + Math.Clamp(X, 0, Desktop.Width - w), Desktop.Y + Math.Clamp(Y, 0, Desktop.Height - h), w, h);
        }
    }

    /// <summary>Where that part goes in the window.</summary>
    public Rect Shown
    {
        get
        {
            var part = Part;
            if (part.IsEmpty) return default;
            int w = Actual ? part.Width : Math.Max(1, (int)Math.Round(Desktop.Width * Scale));
            int h = Actual ? part.Height : Math.Max(1, (int)Math.Round(Desktop.Height * Scale));
            return new((Width - w) / 2, (Height - h) / 2, w, h);
        }
    }

    /// <summary>The desktop is too big to be seen whole at actual size.</summary>
    public bool Cramped => Width < Desktop.Width || Height < Desktop.Height;

    /// <summary>The desktop's own pixel under a point in the window. Points beside the picture count as its nearest edge.</summary>
    public (int X, int Y) ToDesktop(int x, int y)
    {
        Rect s = Shown, part = Part;
        if (s.IsEmpty) return (Desktop.X, Desktop.Y);
        return (part.X + Along(x - s.X, s.Width, part.Width), part.Y + Along(y - s.Y, s.Height, part.Height));

        static int Along(int at, int shown, int whole) => (int)Math.Clamp((at + 0.5) * whole / shown, 0, whole - 1);
    }

    /// <summary>The other way of looking. Going to actual size, what is under this point of the window stays there if it can.</summary>
    public Fit Switched(int x, int y)
    {
        if (Actual) return this with { Actual = false };
        var (dx, dy) = ToDesktop(x, y);
        return (this with { Actual = true, X = dx - Desktop.X - x, Y = dy - Desktop.Y - y }).Moved(0, 0);
    }

    /// <summary>At actual size, the view moved over the desktop, but never past its edges.</summary>
    public Fit Moved(int right, int down)
    {
        var part = Part;
        if (!Actual || part.IsEmpty) return this;
        part = (this with { X = part.X - Desktop.X + right, Y = part.Y - Desktop.Y + down }).Part;
        return this with { X = part.X - Desktop.X, Y = part.Y - Desktop.Y };
    }

    /// <summary>
    /// How fast the view should follow a pointer at this point, in pixels a second. In the middle it stands still. Near an
    /// edge it goes that way, slowly at first, so that a small target there can still be hit.
    /// </summary>
    public (double Right, double Down) Pull(int x, int y)
    {
        const int Edge = 64, Fastest = 3000;
        return Actual && !Part.IsEmpty ? (Along(x, Width), Along(y, Height)) : default;

        static double Along(int at, int length)
        {
            double edge = Math.Min(Edge, length / 6.0), deep = at < edge ? at - edge : Math.Max(0, at - (length - 1 - edge));
            deep = Math.Clamp(deep / edge, -1, 1);
            return deep * Math.Abs(deep) * Fastest;
        }
    }
}

public static class Shrink
{
    /// <summary>
    /// Draws a picture smaller, each new pixel being the average of all it covers, which keeps small text as
    /// readable as it can be. <paramref name="to"/> is tightly packed.
    /// </summary>
    /// <param name="seeThrough">Keeps the pixels' transparency. Otherwise the picture counts as solid.</param>
    public static void Average(Surface from, uint[] to, int width, int height, bool seeThrough = false)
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
                ulong r = 0, g = 0, b = 0, a = 0, weight = 0;
                for (long sy = top >> 8; sy << 8 < bottom; sy++)
                {
                    ulong tall = (ulong)(Math.Min(bottom, sy + 1 << 8) - Math.Max(top, sy << 8));
                    int row = (int)sy * from.Width;
                    for (long sx = left >> 8; sx << 8 < right; sx++)
                    {
                        ulong w = tall * (ulong)(Math.Min(right, sx + 1 << 8) - Math.Max(left, sx << 8));
                        uint p = line[row + (int)sx];
                        r += (p >> 16 & 255) * w; g += (p >> 8 & 255) * w; b += (p & 255) * w; a += (p >> 24) * w; weight += w;
                    }
                }
                ulong half = weight / 2;
                to[y * width + x] = (seeThrough ? (uint)((a + half) / weight) : 255) << 24 | (uint)((r + half) / weight) << 16 | (uint)((g + half) / weight) << 8 | (uint)((b + half) / weight);
            }
        });
    }
}
