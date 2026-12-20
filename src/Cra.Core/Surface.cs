namespace Cra.Core;

public readonly record struct Rect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public Rect Intersect(Rect o)
    {
        int x = Math.Max(X, o.X), y = Math.Max(Y, o.Y);
        return new(x, y, Math.Max(0, Math.Min(Right, o.Right) - x), Math.Max(0, Math.Min(Bottom, o.Bottom) - y));
    }
}

/// <summary>A picture held by both ends: tightly packed premultiplied BGRA, starting out fully transparent.</summary>
public sealed class Surface
{
    public const int MaxSide = 16384, MaxPixels = 64 << 20;

    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }
    public int Stride => Width * 4;

    public Surface(int width, int height)
    {
        if (!IsValidSize(width, height)) throw new ProtocolException($"{width}x{height} is not a usable surface size.");
        (Width, Height, Pixels) = (width, height, new byte[width * height * 4]);
    }

    public static bool IsValidSize(int width, int height) =>
        width is > 0 and <= MaxSide && height is > 0 and <= MaxSide && (long)width * height <= MaxPixels;

    public Span<byte> Row(int x, int y, int width) => Pixels.AsSpan(y * Stride + x * 4, width * 4);

    /// <summary>A new size that keeps whatever still fits at the top left, since resizing a window rarely changes that part.</summary>
    public Surface Resized(int width, int height)
    {
        var result = new Surface(width, height);
        int w = Math.Min(Width, width), h = Math.Min(Height, height);
        for (int y = 0; y < h; y++) Row(0, y, w).CopyTo(result.Row(0, y, w));
        return result;
    }
}
