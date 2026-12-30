// Separate windows against a pretend far desktop, which does as it is told a moment later. Every pixel of its windows says where
// it belongs. Like the rest, only in a hidden window station:  ClipboardCheck --run ViewerCheck.exe separate

using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Cra.Core;
using Cra.Tests;
using Cra.Viewer;
using static Program;

static class SeparateCheck
{
    const int WmActivate = 0x6, WmMouseActivate = 0x21, WmKeyDown = 0x100, WmSysKeyDown = 0x104, WmKeyUp = 0x101, WmSysCommand = 0x112, WmMouseMove = 0x200, WmButtonDown = 0x201, WmButtonUp = 0x202, WmMouseWheel = 0x20A;
    const int ScMinimise = 0xF020, ScClose = 0xF060;
    static readonly PretendDesktop There = new();
    static PanelForm _panel = null!;

    static LocalForm Form(uint id) => _panel.Windows.Forms[id];
    static bool Shows(uint id) => _panel.Windows.Forms.ContainsKey(id);
    static WindowInfo Far(uint id) { lock (There) return There.Side[id]; }

    public static int Run()
    {
        lock (There)
        {
            There.Side.Open(1, new(200, 100, 700, 500));
            There.Side.Open(2, new(300, 200, 640, 480));
            There.Side.Open(3, new(320, 220, 640, 480));                    // covers most of 2
            There.Side.Open(4, new(1000, 900, 500, 400), state: WindowState.Minimised, active: false);
        }
        byte[] token = new byte[Wire.TokenBytes];
        using var stop = new CancellationTokenSource();
        var server = new HostServer(0, token, separate => (() => There.Tick(separate), There.Act, new Nothing()));
        server.Listen();
        Task serving = Task.Run(() => server.RunAsync(stop.Token));

        _panel = new PanelForm(new(null, server.Port, token, ViewOnly: false));
        _panel.Show();
        Check("each far window gets a window here", Until(() => Shows(1) && Shows(2) && Shows(3) && Shows(4) && Form(3).Picture is not null && Form(1).Picture is not null));
        Check($"and the panel counts them (\"{_panel.Status}\")", Until(() => _panel.Status.StartsWith("4 windows. ")));
        Check("with its title, its size, and a taskbar button of its own", Enumerable.Range(1, 3).All(i => Form((uint)i) is { ShowInTaskbar: true, Owner: null } f && f.Text == $"Window {i}" && f.Size == new Size(Far((uint)i).Bounds.Width, Far((uint)i).Bounds.Height)));
        Check("a minimised one is minimised here", IsIconic(Form(4).Handle) && !IsIconic(Form(3).Handle));
        string?[] names = [.. Enumerable.Range(1, 4).Select(i => TaskbarButton.NameOf(Form((uint)i).Handle))];
        Check("which the taskbar won't put together with the others", names.All(n => n is { Length: > 0 }) && names.Distinct().Count() == 4);
        Check("and the far window's icon", Until(() => Form(2).Icon is { Width: 32 } icon && icon.ToBitmap().GetPixel(9, 20) == PretendDesktop.IconColour(2, 9, 20)) && Form(3).Icon!.ToBitmap().GetPixel(9, 20) == PretendDesktop.IconColour(3, 9, 20));
        Exact(1, "every pixel of a window is right");
        Exact(3, "of another one too");

        // Using a window that is covered over there.
        Activate(2);
        Check("a window made active here is made active there", Until(() => Far(2).Active));
        lock (There) There.Side.MakeActive(3);                              // someone there has other ideas
        Until(() => _panel.Windows.Plan.Active == 3);
        There.Forget();
        Click(2, 50, 60);
        Check("a click reaches the covered window, on the right spot", Until(() => There.Heard(e => e.Kind == InputKind.Button && !e.Flag))
            && There.Presses is [(2, 50, 60)] && There.Heard(e => e == new InputEvent(InputKind.Aim, 2)));
        Activate(2);
        There.Forget();
        SendMessageW(Form(2).Handle, WmKeyDown, 0x41, 0x001E0001);
        SendMessageW(Form(2).Handle, WmKeyUp, 0x41, unchecked((int)0xC01E0001));
        SendMessageW(Form(2).Handle, WmSysKeyDown, 0x73, 0x203E0001);       // Alt+F4 closes the far window, not this one
        Check("typing goes there, Alt+F4 included", Until(() => There.Heard(e => e.Kind == InputKind.Key && e.A == 0x73)) && There.Heard(e => e == new InputEvent(InputKind.Key, 0x41, 0x1E, true)) && Shows(2));
        var at = Form(1).PointToScreen(new(30, 40));
        SendMessageW(Form(1).Handle, WmMouseWheel, unchecked((nint)0xFF880000), at.Y << 16 | at.X & 0xFFFF);
        Check("the wheel turns in the window under the mouse, not the active one", Until(() => There.Heard(e => e == new InputEvent(InputKind.Wheel, -120)))
            && There.Heard(e => e == new InputEvent(InputKind.Aim, 1)) && There.Mouse == (Far(1).Bounds.X + 30, Far(1).Bounds.Y + 40));

        // Dragging by the far title bar.
        Activate(1);
        Until(() => Far(1).Active);
        There.Forget();
        Point before = Form(1).Location;
        Rect farBefore = Far(1).Bounds;
        Mouse(1, WmButtonDown, 200, 10);
        for (int step = 1; step <= 40; step++)
        {
            // The mouse goes steadily over the screen, whatever the window does meanwhile.
            var on = Form(1).PointToClient(new(before.X + 200 + step * 5, before.Y + 10 + step * 3));
            Mouse(1, WmMouseMove, on.X, on.Y);
            Until(() => false, 8);
        }
        Until(() => Far(1).Bounds.X == farBefore.X + 200);
        var end = Form(1).PointToClient(new(before.X + 400, before.Y + 130));
        Mouse(1, WmButtonUp, end.X, end.Y);
        Check("dragged by its far title, it goes exactly as far as the mouse, here and there", Until(() => Form(1).Location == new Point(before.X + 200, before.Y + 120))
            && Far(1).Bounds == farBefore with { X = farBefore.X + 200, Y = farBefore.Y + 120 });
        Until(() => false, 200);
        Check("and then stays, with no orders given", Form(1).Location == new Point(before.X + 200, before.Y + 120) && !There.Heard(e => e.IsOrder));

        // Moved by Windows, as with Win+Shift+arrow.
        SetWindowPos(Form(1).Handle, 0, 90, 80, 0, 0, 0x1 | 0x4 | 0x10);
        Check("moved another way, the far one follows", Until(() => There.Heard(e => e.Kind == InputKind.Place)) && Until(() => There.Side.Done > 0 && Far(1).Bounds.X == farBefore.X + 200 + 90 - (before.X + 200)));
        Until(() => false, 200);
        Check("once, and neither side moves the other again", There.Count(e => e.IsOrder) == 1 && Form(1).Location == new Point(90, 80));
        lock (There) There.Side[1] = There.Side[1] with { Title = "Renamed", Bounds = There.Side[1].Bounds with { Width = 620, Height = 410 } };
        Check("renamed and resized there, so is this one", Until(() => Form(1).Text == "Renamed" && Form(1).Size == new Size(620, 410) && Form(1).Picture?.Size == new Size(620, 410)));
        Exact(1, "with the right picture");

        // Menus and dialogs.
        lock (There) There.Side.Open(10, new(Far(1).Bounds.X + 15, Far(1).Bounds.Y + 45, 180, 220), WindowKind.Popup, 1);
        Check("a menu opens where it belongs", Until(() => Shows(10) && Form(10).Picture is not null) && Form(10).Bounds == new Rectangle(90 + 15, 80 + 45, 180, 220));
        Check("above its window, without a button", Form(10).Owner == Form(1) && !Form(10).ShowInTaskbar);
        Check("and never takes the keyboard", SendMessageW(Form(10).Handle, WmMouseActivate, Form(10).Handle, 1) == 3 && _panel.Windows.Plan.Active == 1);
        There.Forget();
        Click(10, 20, 100);
        Check("a click on it lands on it", Until(() => There.Heard(e => e.Kind == InputKind.Button && !e.Flag)) && There.Presses is [(10, 20, 100)]);
        lock (There) There.Side.Open(11, new(Far(1).Bounds.X + 200, Far(1).Bounds.Y + 100, 300, 160), WindowKind.Dialog, 1);
        Check("a dialog belongs to its window, and becomes the active one", Until(() => Shows(11)) && Form(11).Owner == Form(1) && !Form(11).ShowInTaskbar && _panel.Windows.Plan.Active == 11);
        // A press can close what was pressed, as with a drop-down list. The button still has to come up.
        There.Forget();
        Mouse(10, WmButtonDown, 5, 5);
        Until(() => There.Heard(e => e.Kind == InputKind.Button && e.Flag));
        var wasMenu = Form(10);
        lock (There) There.Side.Remove(10);
        Check("closed there, gone here", Until(() => !Shows(10)) && wasMenu.IsDisposed);
        Mouse(1, WmButtonUp, 5, 5);
        Check("a button held in something that closes still comes up", Until(() => There.Heard(e => e == new InputEvent(InputKind.Button))));

        // Closing and minimising.
        There.Forget();
        There.KeepOpen = true;
        SendMessageW(Form(11).Handle, WmSysCommand, ScClose, 0);
        Check("closing one here asks the far program", Until(() => There.Heard(e => e == new InputEvent(InputKind.Close, 11))));
        Until(() => false, 200);
        Check("which may say no, and then it stays", Shows(11) && Form(11).Visible);
        There.KeepOpen = false;
        SendMessageW(Form(11).Handle, WmSysCommand, ScClose, 0);
        Check("or yes", Until(() => !Shows(11)));
        There.Forget();
        SendMessageW(Form(3).Handle, WmSysCommand, ScMinimise, 0);
        Check("minimised here, minimised there", Until(() => Far(3).State == WindowState.Minimised) && IsIconic(Form(3).Handle));
        lock (There) There.Side.MakeActive(4);
        Check("back there, back here", Until(() => !IsIconic(Form(4).Handle)) && Until(() => Form(4).Picture?.Size == new Size(500, 400) && Form(4).Size == new Size(500, 400)));
        ShowWindow(Form(3).Handle, 4);
        Check("and the other way round", Until(() => Far(3).State == WindowState.Normal) && !IsIconic(Form(3).Handle));

        // One that is too big for this screen.
        var screen = System.Windows.Forms.Screen.FromControl(_panel).WorkingArea;
        lock (There) There.Side.Open(5, new(0, 0, 3840, 2120), state: WindowState.Maximised);
        Check($"a maximised 4K window is shrunk to fit ({screen.Width}x{screen.Height})", Until(() => Shows(5) && Form(5).Picture is not null) && screen.Contains(Form(5).Bounds) && Form(5).Height == screen.Height && Form(5).Picture!.Size == Form(5).Size);
        Activate(5);
        There.Forget();
        Click(5, Form(5).Width - 10, 6);
        Check("its far corner is still under this one's", Until(() => There.Presses.Count == 1) && There.Presses[0] is (5, >= 3815 and <= 3825, >= 10 and <= 15));
        Hold(0x11, 0x12);
        SendMessageW(Form(5).Handle, WmSysKeyDown, 0x0D, 0x201C0001);
        Hold();
        Check("Ctrl+Alt+Enter makes it fit, at actual size", Until(() => Far(5).Bounds.Width == screen.Width && Form(5).Picture?.Size == screen.Size) && Form(5).Bounds == screen);
        Exact(5, "and then every pixel is right");
        Check("that Enter isn't typed there", !There.Heard(e => e.Kind == InputKind.Key));

        // Leaving.
        There.Forget();
        SendMessageW(Form(5).Handle, WmActivate, 0, 0);
        Check("for a program of this computer, everything is let go of", Until(() => There.Heard(e => e.Kind == InputKind.ReleaseAll)));
        _panel.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>().First().PerformClick();
        Check("the panel opens the far Start menu", Until(() => There.Count(e => e.Kind == InputKind.Key && e.A == 0x5B) == 2));
        var all = _panel.Windows.Forms.Values.ToArray();
        stop.Cancel();
        Check($"when the connection ends, the windows go", Until(() => all.All(f => f.IsDisposed)) && Until(() => !_panel.Status.Contains("windows")));
        Check($"and the panel says so (\"{_panel.Status}\")", _panel is { Visible: true, IsDisposed: false });
        serving.Wait(5000);
        _panel.Close();
        return Result();
    }

    // Nothing here can be the active window, so the windows are told that they are, as Windows would tell them.
    static void Activate(uint id)
    {
        nint now = Form(id).Handle, before = _panel.Windows.Plan.Active is var a && a != id && Shows(a) ? Form(a).Handle : 0;
        if (before != 0) SendMessageW(before, WmActivate, 0, now);
        SendMessageW(now, WmActivate, 1, before);
    }

    // Sent, not posted: a posted one says where in the window it was, and that is wrong if the window moves before it is read.
    // Windows works that out for real ones only when they are read.
    static void Mouse(uint id, uint message, int x, int y) => SendMessageW(Form(id).Handle, message, message == WmButtonUp ? 0 : 1, y << 16 | x & 0xFFFF);
    static void Click(uint id, int x, int y) { Mouse(id, WmButtonDown, x, y); Mouse(id, WmButtonUp, x, y); }

    static void Exact(uint id, string what)
    {
        Until(() => Form(id).Picture?.Size == Form(id).Size);
        Until(() => false, 50);
        var form = Form(id);
        using var bitmap = new Bitmap(form.Width, form.Height, PixelFormat.Format32bppRgb);
        form.DrawToBitmap(bitmap, new(0, 0, bitmap.Width, bitmap.Height));
        var bits = bitmap.LockBits(new(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        int wrong = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            ReadOnlySpan<uint> row;
            unsafe { row = new((byte*)bits.Scan0 + y * bits.Stride, bitmap.Width); }
            for (int x = 0; x < bitmap.Width; x++)
                if ((row[x] & 0xFFFFFF) != (PretendDesktop.Pixel(id, x, y) & 0xFFFFFF)) wrong++;
        }
        bitmap.UnlockBits(bits);
        Check($"{what} ({bitmap.Width}x{bitmap.Height}{(wrong > 0 ? $", {wrong} wrong" : "")})", wrong == 0);
    }

    sealed class Nothing : IDisposable { public void Dispose() { } }

    [DllImport("user32.dll")] static extern nint SendMessageW(nint hwnd, uint message, nint w, nint l);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint hwnd, int how);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
}

/// <summary>The far side: windows with a title bar of 30 pixels to drag them by. Orders take a few looks to come through.</summary>
sealed class PretendDesktop
{
    const int Late = 3;
    readonly SceneEncoder _separate = new() { Controllable = true, Separate = true };
    readonly Dictionary<uint, (int, int)> _drawn = [];
    readonly List<InputEvent> _heard = [];
    readonly Queue<(int At, InputEvent Order)> _orders = [];
    int _looks;
    uint _aim;
    (uint Id, int X, int Y)? _dragging;

    public readonly FarSide Side = new();
    public bool KeepOpen;
    public (int X, int Y) Mouse;
    public List<(uint Id, int X, int Y)> Presses = [];

    public static uint Pixel(uint id, int x, int y) => 0xFF000000 | (id * 40 + (uint)(x >> 8) * 7 + (uint)(y >> 8) * 3 & 0xFF | 0x10) << 16 | (uint)(y & 0xFF) << 8 | (uint)(x & 0xFF);

    public static Color IconColour(uint id, int x, int y) => Color.FromArgb(255, (int)id * 40 & 255, y * 7, x * 7);

    public byte[]? Tick(bool separate)
    {
        if (!separate) throw new InvalidOperationException("The viewer didn't ask for separate windows.");
        lock (this)
        {
            _looks++;
            while (_orders.Count > 0 && _orders.Peek().At <= _looks)
                if (_orders.Dequeue().Order is var order && KeepOpen && order.Kind == InputKind.Close) Side.Done++;
                else Side.Do(order);
            Dictionary<uint, Picture> pictures = [], icons = [];
            foreach (var w in Side.Windows)
            {
                var size = (w.Bounds.Width, w.Bounds.Height);
                if (_drawn.GetValueOrDefault(w.Id) == size) continue;
                if (!_drawn.ContainsKey(w.Id))
                {
                    var icon = new byte[32 * 32 * 4];
                    for (int i = 0; i < 32 * 32; i++) BitConverter.TryWriteBytes(icon.AsSpan(i * 4), IconColour(w.Id, i % 32, i / 32).ToArgb());
                    icons[w.Id] = new(icon, 32, 32);
                }
                _drawn[w.Id] = size;
                var pixels = new byte[size.Width * size.Height * 4];
                var words = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
                for (int i = 0; i < words.Length; i++) words[i] = Pixel(w.Id, i % size.Width, i / size.Width);
                pictures[w.Id] = new(pixels, size.Width, size.Height);
            }
            return _separate.Encode([.. Side.Windows], pictures, Side.Desktop, done: Side.Done, icons: icons);
        }
    }

    public void Act(InputEvent e)
    {
        lock (this)
        {
            _heard.Add(e);
            if (e.IsOrder) _orders.Enqueue((_looks + Late, e));
            else if (e.Kind == InputKind.Aim) _aim = (uint)e.A;
            else if (e.Kind == InputKind.Move)
            {
                Mouse = (e.A, e.B);
                if (_dragging is { } d) Side[d.Id] = Side[d.Id] with { Bounds = Side[d.Id].Bounds with { X = Mouse.X - d.X, Y = Mouse.Y - d.Y } };
            }
            else if (e is { Kind: InputKind.Button, Flag: true } && Side[_aim] is { } w)
            {
                var (x, y) = (Mouse.X - w.Bounds.X, Mouse.Y - w.Bounds.Y);
                Presses.Add((_aim, x, y));
                if (y < 30 && w is { State: WindowState.Normal, Kind: WindowKind.Window }) _dragging = (_aim, x, y);
            }
            else if (e.Kind == InputKind.Button) _dragging = null;
        }
    }

    public void Forget() { lock (this) { _heard.Clear(); Presses = []; } }
    public bool Heard(Func<InputEvent, bool> what) => Count(what) > 0;
    public int Count(Func<InputEvent, bool> what) { lock (this) return _heard.Count(what); }
}
