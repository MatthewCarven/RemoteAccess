using System.Runtime.InteropServices;
using Cra.Host;

// Shared with tools/LiveCheck and tools/OrdersCheck.

sealed unsafe class TestWindow : IDisposable
{
    public const byte Marker = 0xA5;
    static readonly Native.WndProc Proc = Dispatch;
    static readonly Dictionary<nint, TestWindow> All = [];
    readonly Thread _thread;
    readonly bool _animate;
    readonly Action<string>? _tell;
    int _painted;
    public nint Handle { get; private set; }
    public string Title { get; }
    public int Painted => Volatile.Read(ref _painted) & 0xFFFF;

    /// <param name="menuLike">Gives it the styles menus and tooltips have, which Windows refuses to capture directly.</param>
    /// <param name="tell">Gets a line for each thing the mouse and keyboard do in it. Positions count from its corner, the title bar included.</param>
    /// <param name="glass">See-through: either FillGlass gives it pixels with their own transparency, or Fade sets one opacity for all of it. It shows nothing before that.</param>
    public TestWindow(string title, bool animate, bool menuLike = false, bool glass = false, TestWindow? owner = null, Action<string>? tell = null, bool clickThrough = false)
    {
        _animate = animate;
        _tell = tell;
        Title = title;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            string cls = "cra-probe-" + title.GetHashCode();
            fixed (char* name = cls)
            {
                var wc = new Native.WndClass { Proc = Marshal.GetFunctionPointerForDelegate(Proc), Name = (nint)name };
                Native.RegisterClassW(in wc);
                // An ordinary top-level window, created hidden. ShowAtBottom reveals it behind everything else.
                Handle = Native.CreateWindowExW((menuLike ? 0x08000080u : 0) | (glass || clickThrough ? 0x00080000u : 0) | (clickThrough ? 0x20u : 0), cls, title, menuLike ? 0x80000000 : 0x00CF0000, 0, 0, 100, 100, owner?.Handle ?? 0, 0, 0, 0);
            }
            lock (All) All[Handle] = this;
            if (clickThrough) Native.SetLayeredWindowAttributes(Handle, 0, 255, 2);
            if (_animate) Native.SetTimer(Handle, 1, 15, 0);
            ready.Set();
            while (Native.GetMessageW(out var msg, 0, 0, 0) > 0) Native.DispatchMessageW(in msg);
        }) { IsBackground = true };
        _thread.Start();
        ready.Wait();
        if (Handle == 0) throw new InvalidOperationException("The test window could not be created.");
    }

    static nint Dispatch(nint hwnd, uint msg, nint w, nint l)
    {
        TestWindow? me;
        lock (All) All.TryGetValue(hwnd, out me);
        me?.Tell(msg, w, l);
        switch (msg)
        {
            case 0x0205 when me?._tell is not null: me.OpenMenu(); return 0;    // WM_RBUTTONUP
            case 0x0047 when me is { Slow: true }: Thread.Sleep(60); break;     // WM_WINDOWPOSCHANGED
            case 0x0010 when me?.Asks is { } asked: asked.Enabled = true; break; // WM_CLOSE: answered, so its window can be used again
            case 0x0113: Native.InvalidateRect(hwnd, 0, false); return 0;       // WM_TIMER
            case 0x0005: Native.InvalidateRect(hwnd, 0, false); return 0;       // WM_SIZE: lay out again, as real programs do
            case 0x0014: return 1;                                              // WM_ERASEBKGND
            case 0x000F when me is not null: me.Paint(hwnd); return 0;          // WM_PAINT
            case 0x0010: Native.DestroyWindow(hwnd); return 0;                  // WM_CLOSE
            case 0x0002: Native.PostQuitMessage(0); return 0;                   // WM_DESTROY
        }
        return Native.DefWindowProcW(hwnd, msg, w, l);
    }

    /// <summary>The window that can't be used until this one, a dialog, is closed.</summary>
    public TestWindow? Asks { get; init; }

    /// <summary>Takes its time after each change of its place, like a busy program.</summary>
    public bool Slow { get; set; }

    void Tell(uint msg, nint w, nint l)
    {
        if (_tell is null) return;
        if (msg is 0x0201 or 0x0204)                                            // WM_LBUTTONDOWN, WM_RBUTTONDOWN
        {
            var at = new Native.Point { X = (short)(l & 0xFFFF), Y = (short)(l >> 16) };
            Native.ClientToScreen(Handle, ref at);
            Native.DwmGetWindowAttribute(Handle, 9, out Native.Rect frame, sizeof(Native.Rect));
            _tell($"{Title} down {at.X - frame.Left} {at.Y - frame.Top}");
        }
        else if (msg == 0x020A) _tell($"{Title} wheel {(short)(w >> 16)}");     // WM_MOUSEWHEEL
        else if (msg == 0x0100) _tell($"{Title} key {w}");                      // WM_KEYDOWN
        else if (msg == 0x0211) _tell($"{Title} menu");                         // WM_ENTERMENULOOP
    }

    void OpenMenu()
    {
        nint menu = Native.CreatePopupMenu();
        Native.AppendMenuW(menu, 0, 1, "First choice");
        Native.AppendMenuW(menu, 0, 2, "Second choice");
        Native.GetWindowRect(Handle, out var r);
        int picked = Native.TrackPopupMenu(menu, 0x0100 /* TPM_RETURNCMD */, r.Left + 120, r.Top + 120, 0, Handle, 0);
        Native.DestroyMenu(menu);
        _tell?.Invoke($"{Title} picked {picked}");
    }

    void Paint(nint hwnd)
    {
        int n = _animate ? (Interlocked.Increment(ref _painted) & 0xFFFF) : 0;
        nint dc = Native.BeginPaint(hwnd, out var ps);
        // COLORREF is 0x00BBGGRR: blue marks it as ours, red and green hold the counter.
        nint brush = Native.CreateSolidBrush((uint)(Marker << 16 | (n & 0xFF) << 8 | n >> 8));
        Native.GetClientRect(hwnd, out var r);
        Native.FillRect(dc, in r, brush);
        Native.DeleteObject(brush);
        // A red square top left and a green one bottom right show whether a picture is shifted, sheared or flipped.
        Corner(dc, new() { Right = Square, Bottom = Square }, 0x000000FF);
        Corner(dc, new() { Left = r.Right - Square, Top = r.Bottom - Square, Right = r.Right, Bottom = r.Bottom }, 0x0000FF00);
        Native.EndPaint(hwnd, in ps);
    }

    public const int Square = 20;
    static void Corner(nint dc, Native.Rect r, uint colour)
    {
        nint brush = Native.CreateSolidBrush(colour);
        Native.FillRect(dc, in r, brush);
        Native.DeleteObject(brush);
    }

    /// <summary>Gives a glass window the ordinary picture, at one opacity.</summary>
    public void Fade(byte opacity) => Native.SetLayeredWindowAttributes(Handle, 0, opacity, 2);

    /// <summary>Fills a glass window with one premultiplied colour, 0xAARRGGBB.</summary>
    public void FillGlass(int w, int h, uint colour)
    {
        nint dc = Native.CreateCompatibleDC(0);
        var bi = new Native.BitmapInfo { Size = 40, Width = w, Height = -h, Planes = 1, Bits = 32 };
        nint bmp = Native.CreateDIBSection(dc, in bi, 0, out nint bits, 0, 0), old = Native.SelectObject(dc, bmp);
        new Span<uint>((void*)bits, w * h).Fill(colour);
        const uint PerPixel = 1 << 24 | 255 << 16;                              // AC_SRC_ALPHA, at full strength
        bool ok = Native.UpdateLayeredWindow(Handle, 0, 0, new Native.Point { X = w, Y = h }, dc, default, 0, PerPixel, 2);
        Native.SelectObject(dc, old); Native.DeleteObject(bmp); Native.DeleteDC(dc);
        if (!ok) throw new InvalidOperationException("The glass window could not be filled.");
    }

    const uint NoActivate = 0x10, ShowWindow = 0x40, NoSize = 0x1, NoZOrder = 0x4;
    public void ShowAtBottom(int x, int y, int w, int h) => Native.SetWindowPos(Handle, 1, x, y, w, h, NoActivate | ShowWindow);
    public void ShowAtTop(int x, int y, int w, int h, bool always = false)
    {
        Native.SetWindowPos(Handle, 0, x, y, w, h, NoActivate | ShowWindow);
        // Asked for in the call that first shows it, this had no effect on a real desktop.
        if (always) Native.SetWindowPos(Handle, -1, 0, 0, 0, 0, NoActivate | NoSize | 0x2);
    }
    public void Resize(int w, int h) => Native.SetWindowPos(Handle, 0, 0, 0, w, h, NoActivate | NoZOrder | 0x2);
    public void Move(int x, int y) => Native.SetWindowPos(Handle, 0, x, y, 0, 0, NoActivate | NoSize | NoZOrder);
    /// <summary>Restores behind everything else, cloaked on the way so it never flashes up in front.</summary>
    public void RestoreAtBottom()
    {
        Cloak(true);
        Native.ShowWindow(Handle, 4);                                           // SW_SHOWNOACTIVATE
        Native.SetWindowPos(Handle, 1, 0, 0, 0, 0, NoActivate | NoSize | 0x2);
        Cloak(false);
    }
    /// <summary>A 32x32 icon, one colour in the top half and another in the bottom half.</summary>
    public void GiveIcon(uint top, uint bottom)
    {
        var pixels = new uint[32 * 32];
        pixels.AsSpan(0, 16 * 32).Fill(top);
        pixels.AsSpan(16 * 32).Fill(bottom);
        fixed (uint* p = pixels)
        fixed (byte* mask = new byte[32 * 4])
        {
            nint colour = Native.CreateBitmap(32, 32, 1, 32, p), and = Native.CreateBitmap(32, 32, 1, 1, mask);
            var info = new Native.IconInfo { Icon = 1, Mask = and, Colour = colour };
            Native.PostMessageW(Handle, 0x0080 /* WM_SETICON */, 1, Native.CreateIconIndirect(in info));
            Native.DeleteObject(colour); Native.DeleteObject(and);
        }
    }

    public bool Enabled { set => Native.EnableWindow(Handle, value); }
    public bool Exists => Native.IsWindow(Handle);
    public void Minimise() => Native.ShowWindow(Handle, 7);                     // SW_SHOWMINNOACTIVE
    public void Cloak(bool on) { int v = on ? 1 : 0; Marshal.ThrowExceptionForHR(Native.DwmSetWindowAttribute(Handle, 13, in v, 4)); }
    public void Dispose() { Native.PostMessageW(Handle, 0x0010, 0, 0); _thread.Join(2000); }
}

static unsafe class Native
{
    /// <summary>A w x h patch of screen that a single visible window entirely covers, checked with hit tests.</summary>
    public static (int X, int Y)? FindCoveredSpot(int w, int h)
    {
        (int, int)? found = null;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            if (DwmGetWindowAttribute(hwnd, 14, out int cloaked, 4) >= 0 && cloaked != 0) return true;
            int ex = GetWindowLongW(hwnd, -20);
            if ((ex & 0x20) != 0) return true;                                            // click-through
            // Layered windows may be see-through, but some, like the Claude app, are layered and wholly solid.
            if ((ex & 0x00080000) != 0 && !(GetLayeredWindowAttributes(hwnd, out uint _, out byte opacity, out uint uses) && uses == 2 && opacity == 255)) return true;
            if (hwnd == GetShellWindow() || !GetWindowRect(hwnd, out var r)) return true;
            int x = r.Left + (r.Right - r.Left - w) / 2, y = r.Top + (r.Bottom - r.Top - h) / 2;
            if (r.Right - r.Left < w + 40 || r.Bottom - r.Top < h + 40) return true;
            var cls = new char[64];
            int n = GetClassNameW(hwnd, cls, cls.Length);
            if (new string(cls, 0, n) is "WorkerW" or "Progman") return true;             // the desktop itself
            for (int i = 0; i <= 8; i++)
                for (int j = 0; j <= 8; j++)
                    if (GetAncestor(WindowFromPoint(new Point { X = x + w * i / 8, Y = y + h * j / 8 }), 2) is var top
                        && (top == 0 || top == GetShellWindow())) return true;
            found = (x, y);
            return false;
        }, 0);
        return found;
    }

    public static bool Print(nint hwnd, WindowFrame f)
    {
        if (!GetWindowRect(hwnd, out var r)) return false;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) return false;
        nint screen = GetDC(0), dc = CreateCompatibleDC(screen);
        var bi = new BitmapInfo { Size = 40, Width = w, Height = -h, Planes = 1, Bits = 32 };
        nint bmp = CreateDIBSection(dc, in bi, 0, out nint bits, 0, 0), old = SelectObject(dc, bmp);
        bool ok = PrintWindow(hwnd, dc, 2);
        GdiFlush();
        if (f.Pixels.Length != w * h * 4) f.Pixels = new byte[w * h * 4];
        (f.Width, f.Height) = (w, h);
        new ReadOnlySpan<byte>((void*)bits, w * h * 4).CopyTo(f.Pixels);
        SelectObject(dc, old); DeleteObject(bmp); DeleteDC(dc); ReleaseDC(0, screen);
        return ok;
    }

    public delegate nint WndProc(nint hwnd, uint msg, nint w, nint l);
    public delegate bool EnumProc(nint hwnd, nint l);
    public struct Rect { public int Left, Top, Right, Bottom; }
    public struct Point { public int X, Y; }
    public struct IconInfo { public int Icon, X, Y; public nint Mask, Colour; }
    public struct Msg { public nint Hwnd; public uint Message; public nint W, L; public uint Time; public Point Pt; public uint Private; }
    public struct PaintStruct { public nint Dc; public int Erase; public Rect Paint; public int Restore, IncUpdate; public fixed byte Reserved[32]; }
    public struct WndClass { public uint Style; public nint Proc; public int ClsExtra, WndExtra; public nint Instance, Icon, Cursor, Background, Menu, Name; }
    public struct BitmapInfo { public int Size, Width, Height; public short Planes, Bits; public int Compression, SizeImage, Xppm, Yppm, Used, Important, Color; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct ThumbProps { public uint Flags; public int Left, Top, Right, Bottom; public int SLeft, STop, SRight, SBottom; public byte Opacity; public int Visible, ClientOnly; }

    [DllImport("kernel32.dll")] public static extern uint SetErrorMode(uint mode);
    [DllImport("user32.dll")] public static extern ushort RegisterClassW(in WndClass wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern nint CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte opacity, uint flags);
    [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(nint hwnd, nint screen, nint at, in Point size, nint dc, in Point from, uint key, in uint blend, uint flags);
    [DllImport("user32.dll")] public static extern bool GetLayeredWindowAttributes(nint hwnd, out uint key, out byte opacity, out uint uses);
    [DllImport("user32.dll")] public static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] public static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] public static extern nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll")] public static extern int GetMessageW(out Msg msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] public static extern nint DispatchMessageW(in Msg msg);
    [DllImport("user32.dll")] public static extern bool PostMessageW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll")] public static extern nint SetTimer(nint hwnd, nint id, uint ms, nint proc);
    [DllImport("user32.dll")] public static extern bool InvalidateRect(nint hwnd, nint rect, bool erase);
    [DllImport("user32.dll")] public static extern nint BeginPaint(nint hwnd, out PaintStruct ps);
    [DllImport("user32.dll")] public static extern bool EndPaint(nint hwnd, in PaintStruct ps);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(nint hwnd, ref Point p);
    [DllImport("user32.dll")] public static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] public static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool AppendMenuW(nint menu, uint flags, nint id, string text);
    [DllImport("user32.dll")] public static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32.dll")] public static extern bool GetClientRect(nint hwnd, out Rect r);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(nint hwnd, out Rect r);
    [DllImport("user32.dll")] public static extern int FillRect(nint dc, in Rect r, nint brush);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc proc, nint l);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] public static extern bool EnableWindow(nint hwnd, bool on);
    [DllImport("user32.dll")] public static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll")] public static extern nint GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(nint hwnd, char[] name, int max);
    [DllImport("user32.dll")] public static extern nint WindowFromPoint(Point p);
    [DllImport("user32.dll")] public static extern nint ChildWindowFromPointEx(nint parent, Point p, uint flags);
    [DllImport("user32.dll")] public static extern nint GetDesktopWindow();
    [DllImport("user32.dll")] public static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] public static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32.dll")] public static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("user32.dll")] public static extern nint CreateIconIndirect(in IconInfo info);
    [DllImport("gdi32.dll")] public static extern nint CreateBitmap(int w, int h, uint planes, uint bits, void* pixels);
    [DllImport("gdi32.dll")] public static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] public static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] public static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] public static extern nint CreateDIBSection(nint dc, in BitmapInfo bi, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] public static extern bool GdiFlush();
    [DllImport("dwmapi.dll")] public static extern int DwmRegisterThumbnail(nint dest, nint source, out nint thumb);
    [DllImport("dwmapi.dll")] public static extern int DwmUnregisterThumbnail(nint thumb);
    [DllImport("dwmapi.dll")] public static extern int DwmQueryThumbnailSourceSize(nint thumb, out Point size);
    [DllImport("dwmapi.dll")] public static extern int DwmUpdateThumbnailProperties(nint thumb, in ThumbProps props);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(nint hwnd, uint attr, in int value, int size);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(nint hwnd, uint attr, out int value, int size);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(nint hwnd, uint attr, out Rect value, int size);
}
