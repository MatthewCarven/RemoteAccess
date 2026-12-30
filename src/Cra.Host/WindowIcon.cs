using System.Runtime.InteropServices;
using Cra.Core;

namespace Cra.Host;

/// <summary>The picture a window has on the taskbar.</summary>
public static unsafe class WindowIcon
{
    public const int Side = 32;

    /// <summary>The window's icon as Windows knows it, or 0. The number changes when the program sets another.</summary>
    public static nint Find(nint window)
    {
        const uint GetIcon = 0x007F, AbortIfHung = 2;
        foreach (int size in new[] { 1 /* big */, 2 /* small, or what Windows made of it */, 0 /* small */ })
        {
            // A program that hangs doesn't get to hang us.
            if (SendMessageTimeoutW(window, GetIcon, size, 0, AbortIfHung, 50, out nint icon) == 0) break;
            if (icon != 0) return icon;
        }
        return GetClassLongPtrW(window, -14 /* GCLP_HICON */) is var big and not 0 ? big : GetClassLongPtrW(window, -34 /* GCLP_HICONSM */);
    }

    /// <summary>Its pixels, premultiplied BGRA, or null if Windows can't draw it.</summary>
    public static Picture? Read(nint icon)
    {
        if (Draw(icon, 0) is not { } black) return null;
        var pixels = MemoryMarshal.Cast<byte, uint>(black.AsSpan());
        bool own = false;
        foreach (uint p in pixels) own |= p >> 24 != 0;
        if (!own)
        {
            // An old one, without transparency of its own. Where it looks the same on black and on white, it is solid.
            if (Draw(icon, 0x00FFFFFF) is not { } white) return null;
            var other = MemoryMarshal.Cast<byte, uint>(white.AsSpan());
            for (int i = 0; i < pixels.Length; i++) pixels[i] = ((pixels[i] ^ other[i]) & 0xFFFFFF) == 0 ? pixels[i] | 0xFF000000 : 0;
        }
        return new(black, Side, Side);
    }

    static byte[]? Draw(nint icon, uint background)
    {
        nint dc = CreateCompatibleDC(0);
        var info = new BitmapInfo { Size = 40, Width = Side, Height = -Side, Planes = 1, Bits = 32 };
        nint bitmap = CreateDIBSection(dc, in info, 0, out nint bits, 0, 0), old = SelectObject(dc, bitmap);
        try
        {
            if (bitmap == 0) return null;
            var pixels = new Span<byte>((void*)bits, Side * Side * 4);
            MemoryMarshal.Cast<byte, uint>(pixels).Fill(background);
            if (!DrawIconEx(dc, 0, 0, icon, Side, Side, 0, 0, 3 /* DI_NORMAL */)) return null;
            GdiFlush();
            return pixels.ToArray();
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }

    struct BitmapInfo { public int Size, Width, Height; public short Planes, Bits; public int Compression, SizeImage, Xppm, Yppm, Used, Important, Color; }
    [DllImport("user32.dll")] static extern nint SendMessageTimeoutW(nint hwnd, uint message, nint w, nint l, uint how, uint ms, out nint result);
    [DllImport("user32.dll")] static extern nint GetClassLongPtrW(nint hwnd, int which);
    [DllImport("user32.dll")] static extern bool DrawIconEx(nint dc, int x, int y, nint icon, int w, int h, uint step, nint brush, uint flags);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, in BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
}
