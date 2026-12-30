// The viewer's own window against a pretend 4K host: what it paints, and what it makes of the mouse and keyboard.
// It would take over the screen, so it only runs in a hidden window station:  ClipboardCheck --run ViewerCheck.exe
// With "separate" after that, it checks the separate windows instead (SeparateCheck.cs).
// Nothing is really pointing at a window in there. Windows says at once that the mouse left, so a button is held instead.

using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Cra.Core;
using Cra.Viewer;

static class Program
{
    const int DesktopWidth = 3840, DesktopHeight = 2160, WmActivate = 0x6, WmKeyDown = 0x100, WmKeyUp = 0x101, WmSysCommand = 0x112, WmMouseMove = 0x200, WmButtonDown = 0x201, WmButtonUp = 0x202;
    const string PipeName = "CRA_CHECK_PIPE";
    static readonly List<InputEvent> Arrived = [];
    static DesktopForm _form = null!;
    static int _failures;

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("relay")) return PretendHost();
        if (!StationName().StartsWith("cra-check.")) { Console.WriteLine("Run this through ClipboardCheck --run, or it would take over the screen."); return 3; }

        Application.ThreadException += (_, e) => Check($"nothing goes wrong inside the viewer: {e.Exception}", false);     // instead of a dialog
        if (args.Contains("separate")) return SeparateCheck.Run();
        if (args is ["joined", var port, var token, var width, var height]) return JoinedCheck.Run(int.Parse(port), token, int.Parse(width), int.Parse(height));

        Environment.SetEnvironmentVariable("CRA_SSH", Environment.ProcessPath);
        Environment.SetEnvironmentVariable(PipeName, $"cra-check.{Environment.ProcessId}");
        new Thread(Listen) { IsBackground = true }.Start();
        _form = new DesktopForm(new("pretend@host", 0, null, ViewOnly: false));
        _form.Show();
        Resize(1600, 900);
        SendMessageW(_form.Handle, WmActivate, 1, 0);
        Check("it connects, and offers actual size", Until(() => _form.Text.Contains("Ctrl+Alt+Enter for actual size") && _form.Seen.Desktop.Width == DesktopWidth));

        Fit whole = _form.Seen;
        Mouse(WmMouseMove, 1000, 400);
        Check("whole desktop: the mouse is in the right place", Until(() => At() == whole.ToDesktop(1000, 400)));
        Mouse(WmButtonDown, 1000, 400);
        Mouse(WmMouseMove, 1000, 400);          // from now on it counts as being there
        Until(() => Has(new(InputKind.Button, 0, Flag: true)));
        Switch();
        Check("the title bar's menu switches to actual size", _form.Seen.Actual && Until(() => _form.Text.Contains("for the whole desktop")));
        Exact("every pixel painted is the desktop's own");
        var (x, y) = whole.ToDesktop(1000, 400);
        Check("what the mouse was pointing at is still under it", At() == (x, y) && _form.Seen.ToDesktop(1000, 400) == (x, y));
        Mouse(WmMouseMove, 1001, 402);
        Check("a step of one pixel is one pixel there", Until(() => At() == (x + 1, y + 2)));

        var before = _form.Seen;
        Until(() => false, 300);
        Check("with the mouse in the middle, the view stands still", _form.Seen == before);
        Mouse(WmMouseMove, 1598, 500);
        var clock = Stopwatch.StartNew();
        Check($"at the right edge it goes to the desktop's end, and the mouse there with it", Until(() => At()?.X == DesktopWidth - 2));
        Console.WriteLine($"        {DesktopWidth - before.Part.Right} pixels in {clock.Elapsed.TotalSeconds:0.00} s");
        Mouse(WmMouseMove, 1598, 1200);
        Check("dragging out below the window, it goes down", Until(() => At() == (DesktopWidth - 2, DesktopHeight - 1)));
        Exact("the last corner is exact");
        Mouse(WmMouseMove, -40, -40);
        Check("and out at the top left, all the way back", Until(() => At() == (0, 0)));
        Exact("the first corner is exact");
        Mouse(WmMouseMove, 1700, 500);
        Until(() => _form.Seen.X > 100);
        Mouse(WmButtonUp, 1700, 500);
        Until(() => false, 100);
        before = _form.Seen;
        Until(() => false, 300);
        Check("letting go outside the window ends it", _form.Seen == before && before.X < DesktopWidth - 1600);

        Resize(1003, 701);
        Exact("a smaller window shows less, and is exact");
        Resize(1600, 900);

        lock (Arrived) Arrived.Clear();
        Hold(0x11, 0x12);
        Key(WmKeyDown, 0x001C0001);
        Key(WmKeyDown, 0x401C0001);             // it repeats while held
        Key(WmKeyUp, unchecked((int)0xC01C0001));
        Check("Ctrl+Alt+Enter goes back to the whole desktop, once", Until(() => !_form.Seen.Actual) && !Until(() => _form.Seen.Actual, 200));
        Hold();
        Check("that Enter isn't typed there", !Has(new(InputKind.Key, 0x0D, 0x1C, true)));
        Key(WmKeyDown, 0x001C0001);
        Key(WmKeyUp, unchecked((int)0xC01C0001));
        Check("a plain Enter is", Until(() => Has(new(InputKind.Key, 0x0D, 0x1C, true))));
        Mouse(WmMouseMove, 300, 200);
        Check("the mouse is in the right place again", Until(() => At() == whole.ToDesktop(300, 200)));

        Rectangle windowed = _form.Bounds, screen = System.Windows.Forms.Screen.FromControl(_form).Bounds;
        Check("the Windows key is this computer's own until the viewer fills the screen", !_form.Hooked);
        Hold(0x10, 0x11, 0x12);
        Key(WmKeyDown, 0x001C0001);
        Hold();
        Check($"Ctrl+Alt+Shift+Enter fills the screen ({screen.Width}x{screen.Height})", _form.ClientRectangle.Size == screen.Size && _form.Bounds == screen && !_form.Seen.Actual);
        Check("and now that key belongs to the far side", _form.Hooked);
        Switch();
        Check("it says how to get out", !Painted(out _));
        Until(() => false, 4200);
        Exact("then that goes away, and all of the screen is exact");

        lock (Arrived) Arrived.Clear();
        const int Win = 0x5B, Tab = 0x09, E = 0x45, Up = 0x80, Alt = 0x20, Extended = 1;
        Check("Windows doesn't get to see the Windows key", _form.TakeSystemKey(new(Win, 0x5B, Extended, 0, 0)));
        PostMessageW(_form.Handle, WmKeyDown, E, 0x00120001);           // still waiting when the Windows key comes up
        PostMessageW(_form.Handle, WmKeyUp, E, unchecked((int)0xC0120001));
        _form.TakeSystemKey(new(Win, 0x5B, Extended | Up, 0, 0));
        Check("a quick Win+E arrives in order", Until(() => Keys() is
            [{ A: Win, B: 0x5B, Flag: true, Extended: true }, { A: E, B: 0x12, Flag: true }, { A: E, Flag: false }, { A: Win, Flag: false, Extended: true }]));
        Check("nor Alt+Tab, but it does see Tab", _form.TakeSystemKey(new(Tab, 0x0F, Alt, 0, 0)) && _form.TakeSystemKey(new(Tab, 0x0F, Alt | Up, 0, 0))
            && !_form.TakeSystemKey(new(Tab, 0x0F, 0, 0, 0)) && Until(() => Keys().Count == 6));

        SendMessageW(_form.Handle, WmActivate, 0, 0);
        Check("another window in front gets its Windows key back", !_form.Hooked);
        SendMessageW(_form.Handle, WmActivate, 1, 0);
        Check("until the viewer is in front again", _form.Hooked);
        SendMessageW(_form.Handle, WmSysCommand, DesktopForm.FillCommand, 0);
        Check("leaving gives the old window back", _form.Bounds == windowed && !_form.Hooked && Until(() => _form.Seen.Width == 1600));
        _form.WindowState = FormWindowState.Maximized;
        SendMessageW(_form.Handle, WmSysCommand, DesktopForm.FillCommand, 0);
        bool filled = _form.Bounds == screen;
        SendMessageW(_form.Handle, WmSysCommand, DesktopForm.FillCommand, 0);
        bool maximised = _form.WindowState == FormWindowState.Maximized;
        _form.WindowState = FormWindowState.Normal;
        Check("a maximised one too, which still knows its own size", filled && maximised && _form.Bounds == windowed);

        _form.Close();
        return Result();
    }

    internal static int Result()
    {
        Console.WriteLine(_failures == 0 ? "\nAll checks passed." : $"\n{_failures} FAILED.");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>Stands in for ssh and the host behind it: a wall as big as the desktop, on which every pixel says where it is.</summary>
    static int PretendHost()
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        using var tell = new NamedPipeClientStream(".", Environment.GetEnvironmentVariable(PipeName)!, PipeDirection.Out);
        tell.Connect(5000);
        Wire.ReceiveAsync(input, 64, default).GetAwaiter().GetResult();
        var wall = new Surface(DesktopWidth, DesktopHeight);
        var pixels = MemoryMarshal.Cast<byte, uint>(wall.Pixels.AsSpan());
        for (int i = 0; i < pixels.Length; i++) pixels[i] = 0xFF000000 | Pixel(i % DesktopWidth, i / DesktopWidth);
        var all = new Rect(0, 0, DesktopWidth, DesktopHeight);
        // Two windows that look just like what is behind them. At actual size they are often off to one side of the view.
        Rect left = new(40, 300, 900, 1500), right = new(2250, 570, 1110, 1000);
        byte[] update = new SceneEncoder { Controllable = true }.Encode(
            [new(2, "left", left, WindowState.Normal, 0, false), new(3, "right", right, WindowState.Normal, 0, true), new(1, "wall", all, WindowState.Normal, 0, false)],
            new Dictionary<uint, Picture> { [1] = new(wall.Pixels, DesktopWidth, DesktopHeight), [2] = Cut(left), [3] = Cut(right) }, all)!;
        Wire.SendAsync(output, update, default).GetAwaiter().GetResult();
        try
        {
            while (true)
            {
                byte[] message = Wire.ReceiveAsync(input, 1 + Copied.MaxBytes, default).GetAwaiter().GetResult();
                if (message.Length > 0) Wire.SendAsync(tell, message, default).GetAwaiter().GetResult();
            }
        }
        catch (IOException) { return 0; }

        Picture Cut(Rect from)
        {
            var cut = new Surface(from.Width, from.Height);
            for (int y = 0; y < from.Height; y++) wall.Row(from.X, from.Y + y, from.Width).CopyTo(cut.Row(0, y, from.Width));
            return new(cut.Pixels, cut.Width, cut.Height);
        }
    }

    static void Listen()
    {
        using var pipe = new NamedPipeServerStream(Environment.GetEnvironmentVariable(PipeName)!, PipeDirection.In);
        pipe.WaitForConnection();
        try
        {
            while (true)
            {
                var events = InputEvent.Unpack(Wire.ReceiveAsync(pipe, 1 + Copied.MaxBytes, default).GetAwaiter().GetResult());
                lock (Arrived) Arrived.AddRange(events);
            }
        }
        catch (IOException) { /* the viewer closed */ }
    }

    static uint Pixel(int x, int y) => (uint)(x >> 4 << 16 | y >> 4 << 8 | (x & 15) << 4 | y & 15);

    static (int X, int Y)? At() { lock (Arrived) return Arrived.FindLast(e => e.Kind == InputKind.Move) is { Kind: InputKind.Move } e ? (e.A, e.B) : null; }
    static List<InputEvent> Keys() { lock (Arrived) return Arrived.FindAll(e => e.Kind == InputKind.Key); }
    static bool Has(InputEvent e) { lock (Arrived) return Arrived.Contains(e); }

    static void Switch()
    {
        bool was = _form.Seen.Actual;
        SendMessageW(_form.Handle, WmSysCommand, DesktopForm.SwitchCommand, 0);
        Until(() => _form.Seen.Actual != was);
    }

    static void Resize(int width, int height)
    {
        _form.ClientSize = new(width, height);
        Until(() => (_form.Seen.Width, _form.Seen.Height) == (width, height));
    }

    static void Mouse(uint message, int x, int y) => PostMessageW(_form.Handle, message, message == WmButtonUp ? 0 : 1, y << 16 | x & 0xFFFF);
    static void Key(uint message, int details) => SendMessageW(_form.Handle, message, 0x0D, details);

    internal static void Hold(params int[] keys)
    {
        var state = new byte[256];
        foreach (int k in keys) state[k] = 0x80;
        SetKeyboardState(state);
    }

    // Compares the painted window with the pretend desktop, bars around it included.
    static void Exact(string what)
    {
        Until(() => false, 100);
        bool same = Painted(out int wrong);
        Rect part = _form.Seen.Part;
        Check($"{what} ({part.Width}x{part.Height} at {part.X},{part.Y}{(wrong > 0 ? $", {wrong} wrong" : "")})", same && _form.Seen.Actual);
    }

    static bool Painted(out int wrong)
    {
        using var bitmap = new Bitmap(_form.Width, _form.Height, PixelFormat.Format32bppRgb);
        _form.DrawToBitmap(bitmap, new(0, 0, bitmap.Width, bitmap.Height));
        var inside = _form.PointToScreen(default);
        inside.Offset(-_form.Left, -_form.Top);
        Rect part = _form.Seen.Part, shown = _form.Seen.Shown;
        wrong = 0;
        int width = _form.ClientSize.Width, height = _form.ClientSize.Height;
        var bits = bitmap.LockBits(new(inside.X, inside.Y, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<uint> row;
            unsafe { row = new((byte*)bits.Scan0 + y * bits.Stride, width); }
            for (int x = 0; x < width; x++)
            {
                bool on = x >= shown.X && x < shown.Right && y >= shown.Y && y < shown.Bottom;
                uint want = on ? Pixel(part.X + x - shown.X, part.Y + y - shown.Y) : 0;
                // GDI+ paints this one shade, nearly black, as if it were see-through.
                if ((row[x] & 0xFFFFFF) != want && want != 0x0D0B0C) wrong++;
            }
        }
        bitmap.UnlockBits(bits);
        return wrong == 0;
    }

    internal static bool Until(Func<bool> condition, int ms = 8000)
    {
        for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < ms; Thread.Sleep(2))
        {
            Application.DoEvents();
            if (condition()) return true;
        }
        return false;
    }

    internal static void Check(string what, bool ok)
    {
        if (!ok) _failures++;
        Console.WriteLine($"{(ok ? "ok    " : "FAILED")}  {what}");
    }

    static unsafe string StationName()
    {
        var name = stackalloc char[128];
        return GetUserObjectInformationW(GetProcessWindowStation(), 2 /* UOI_NAME */, name, 256, out _) ? new string(name) : "";
    }

    [DllImport("user32.dll")] static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")] static extern unsafe bool GetUserObjectInformationW(nint of, int which, char* into, int bytes, out int needed);
    [DllImport("user32.dll")] static extern nint SendMessageW(nint hwnd, uint message, nint w, nint l);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint hwnd, uint message, nint w, nint l);
    [DllImport("user32.dll")] static extern bool SetKeyboardState(byte[] state);
}
