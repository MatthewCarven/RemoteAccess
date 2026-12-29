using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Cra.Core;
using Cra.Host;
using Keys = System.Windows.Forms.Keys;

namespace Cra.Viewer;

/// <summary>
/// Shows the host's desktop, drawn here from the windows' own pictures, and passes on the mouse and keyboard while it is
/// the active window. The drawing happens on another thread: a 4K desktop would hold up the mouse.
/// It shows the whole desktop, or a part at actual size that follows the mouse. Ctrl+Alt+Enter switches. With Shift, it fills
/// the screen, and then the Windows key and Alt+Tab go to the far side too.
/// </summary>
sealed class DesktopForm : Form
{
    readonly Scene _scene = new();
    readonly InputQueue _input = new();
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _changed = new(0);
    string _name;
    readonly bool _viewOnly;
    readonly ViewerCopying _copying;
    readonly SystemKeys _systemKeys;
    readonly KeyboardHook _hook;
    readonly System.Windows.Forms.Timer _follow = new() { Interval = 15 };
    readonly Stopwatch _followed = new();
    readonly Lock _looking = new();
    Bitmap? _picture;
    Fit _fit;                   // what the picture shows
    Fit _wanted;                // what the drawing thread should show next. Its desktop may be out of date
    double _leftOverX, _leftOverY;
    Point? _mouse;              // where in this window, while it is there
    (FormWindowState State, Rectangle Bounds)? _windowed;      // how it was before it filled the screen, while it does
    readonly System.Windows.Forms.Timer _hint = new() { Interval = 4000 };
    long _received;
    int _updates, _copies;
    bool _control, _inFront, _typedWithoutKey;

    /// <summary>Where cra-host lives on the far computer, from the home folder SSH starts in. CRA_REMOTE_HOST overrides it.</summary>
    static string RemoteProgram => Environment.GetEnvironmentVariable("CRA_REMOTE_HOST") is { Length: > 0 } path ? path : @"cra\cra-host.exe";

    /// <param name="computer">user@computer to reach through SSH, or null for this computer, which needs the port and token.</param>
    public DesktopForm(string? computer, int port, byte[]? token, bool viewOnly)
    {
        _name = computer ?? "cra-view";
        _viewOnly = viewOnly;
        _copying = new(new WindowsClipboard(work => work(Handle)), _input);
        _systemKeys = new(_input.Add);
        _hook = new(TakeSystemKey);
        Text = $"{_name}: connecting";
        ClientSize = new Size(1280, 720);
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Color.Black;
        ImeMode = ImeMode.Disable;
        Shown += async (_, _) => await Task.Run(DrawAsync);     // awaited, so that a failure is shown and not just a picture that stands still
        Shown += async (_, _) =>
        {
            string ending;
            try
            {
                await Task.Run(async () =>
                {
                    if (computer is null) { await ViewerClient.RunAsync(port, token!, _scene, Updated, _stop.Token); return; }
                    await using var far = new SshStream(computer, RemoteProgram);
                    await ViewerClient.RunAsync(far, null, _scene, Updated, _stop.Token, _input);
                });
                ending = "disconnected";
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is IOException or ProtocolException or System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception) { ending = e.Message; }
            _control = false;
            if (FillsScreen) FillScreen(false);                 // the title says what happened
            _name = $"{_name}: {ending.ReplaceLineEndings(" ")}";
            if (!IsDisposed) Text = _name;
        };
        FormClosed += (_, _) => _stop.Cancel();
        _follow.Tick += (_, _) => Follow();
        _hint.Tick += (_, _) => { _hint.Stop(); Invalidate(); };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetPropW(Handle, Wire.ViewerMark, 1);
        nint menu = GetSystemMenu(Handle, false);
        AppendMenuW(menu, 0x800 /* MF_SEPARATOR */, 0, null);
        AppendMenuW(menu, 0, SwitchCommand, "Actual size\tCtrl+Alt+Enter");
        AppendMenuW(menu, 0, FillCommand, "Full screen\tCtrl+Alt+Shift+Enter");
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        RemovePropW(Handle, Wire.ViewerMark);
        base.OnHandleDestroyed(e);
    }

    // ---- Drawing

    // Runs on the connection's thread. Several updates between two drawings are drawn once.
    void Updated(int bytes)
    {
        Interlocked.Add(ref _received, bytes);
        Interlocked.Increment(ref _updates);
        Copied? copied = null;
        lock (_scene) if (_scene.Copies != _copies) (_copies, copied) = (_scene.Copies, _scene.Copied);
        if (copied is { } c && !_viewOnly)
            try { BeginInvoke(() => _copying.Take(c)); } catch (InvalidOperationException) { /* closing */ }
        Changed();
    }

    void Changed() { if (_changed.CurrentCount == 0) _changed.Release(); }

    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        lock (_looking) _wanted = _wanted with { Width = ClientSize.Width, Height = ClientSize.Height };
        if (IsHandleCreated) Changed();
    }

    void Switch()
    {
        var at = _mouse ?? new(ClientSize.Width / 2, ClientSize.Height / 2);
        lock (_looking) _wanted = Seen.Switched(at.X, at.Y);
        CheckMenuItem(GetSystemMenu(Handle, false), SwitchCommand, _wanted.Actual ? 8u : 0);
        _follow.Enabled = _wanted.Actual;
        Changed();
    }

    internal bool FillsScreen => _windowed is not null;

    void FillScreen(bool fill)
    {
        if (fill == FillsScreen) return;
        if (fill)
        {
            var screen = System.Windows.Forms.Screen.FromControl(this).Bounds;
            _windowed = (WindowState == FormWindowState.Maximized ? WindowState : FormWindowState.Normal, WindowState == FormWindowState.Normal ? Bounds : RestoreBounds);
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = screen;
            Hint();
        }
        else
        {
            var (state, bounds) = _windowed!.Value;
            _windowed = null;
            FormBorderStyle = FormBorderStyle.Sizable;
            Bounds = bounds;
            WindowState = state;
        }
        UseHook();
    }

    // There is no title bar to say how to get out again.
    void Hint()
    {
        _hint.Stop();
        _hint.Start();
        Invalidate();
    }

    // At actual size, a pointer near an edge pulls the view along, also while it rests there or drags something.
    void Follow()
    {
        double seconds = Math.Min(0.1, _followed.Elapsed.TotalSeconds);
        _followed.Restart();
        if (!_inFront || _mouse is not { } at) return;
        lock (_looking)
        {
            var from = _wanted with { Desktop = _fit.Desktop };
            var (right, down) = from.Pull(at.X, at.Y);
            (_leftOverX, _leftOverY) = (right == 0 ? 0 : _leftOverX + right * seconds, down == 0 ? 0 : _leftOverY + down * seconds);
            var to = from.Moved((int)_leftOverX, (int)_leftOverY);
            (_leftOverX, _leftOverY) = (_leftOverX - (int)_leftOverX, _leftOverY - (int)_leftOverY);
            if (to.Part == from.Part) return;
            _wanted = to;
        }
        Changed();
    }

    async Task DrawAsync()
    {
        Surface? part = null;
        uint[] small = [];
        try
        {
            while (true)
            {
                await _changed.WaitAsync(_stop.Token);
                Fit fit;
                lock (_looking) fit = _wanted;
                PointerShape pointer;
                bool controllable;
                lock (_scene)
                {
                    var area = _scene.Desktop;
                    (pointer, controllable) = (_scene.Pointer, _scene.Controllable);
                    fit = fit with { Desktop = area };
                    if (fit.Part is { IsEmpty: false } p)
                    {
                        if (part is null || part.Width != p.Width || part.Height != p.Height) part = new Surface(p.Width, p.Height);
                        _scene.Compose(part, p.X, p.Y);
                    }
                }
                Bitmap? picture = null;
                if (!fit.Shown.IsEmpty)             // it is while minimised
                {
                    int w = fit.Shown.Width, h = fit.Shown.Height;
                    if (w < part!.Width && h < part.Height)
                    {
                        if (small.Length < w * h) small = new uint[w * h];
                        Shrink.Average(part, small, w, h);
                        picture = ToBitmap(MemoryMarshal.AsBytes(small.AsSpan(0, w * h)), w, h);
                    }
                    else picture = ToBitmap(part.Pixels, part.Width, part.Height);          // enlarged while painting, if need be
                }
                try { BeginInvoke(() => Show(picture, fit, pointer, controllable)); }
                catch (InvalidOperationException) { picture?.Dispose(); return; }           // closing
            }
        }
        catch (OperationCanceledException) { }
    }

    static Bitmap ToBitmap(ReadOnlySpan<byte> pixels, int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        var bits = bitmap.LockBits(new(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        for (int y = 0; y < height; y++)
            unsafe { pixels.Slice(y * width * 4, width * 4).CopyTo(new((byte*)bits.Scan0 + y * bits.Stride, width * 4)); }
        bitmap.UnlockBits(bits);
        return bitmap;
    }

    void Show(Bitmap? picture, Fit fit, PointerShape pointer, bool controllable)
    {
        if (IsDisposed || _stop.IsCancellationRequested) { picture?.Dispose(); return; }
        if (picture is not null)
        {
            var before = Seen.Part;
            _picture?.Dispose();
            (_picture, _fit) = (picture, fit);
            Invalidate();
            // The mouse stood still, but something else is under it now.
            if (_control && _inFront && _mouse is { } at && Seen.Part != before) SendMouse(at);
        }
        if (controllable && !_viewOnly && !_control)
        {
            _control = true;
            if (_inFront) Arrive();
            UseHook();
        }
        Cursor = !_control ? Cursors.Default : pointer switch
        {
            PointerShape.Text => Cursors.IBeam, PointerShape.Wait => Cursors.WaitCursor, PointerShape.Cross => Cursors.Cross,
            PointerShape.Up => Cursors.UpArrow, PointerShape.DiagonalDown => Cursors.SizeNWSE, PointerShape.DiagonalUp => Cursors.SizeNESW,
            PointerShape.Sideways => Cursors.SizeWE, PointerShape.UpDown => Cursors.SizeNS, PointerShape.Move => Cursors.SizeAll,
            PointerShape.No => Cursors.No, PointerShape.Hand => Cursors.Hand, PointerShape.Busy => Cursors.AppStarting,
            PointerShape.Help => Cursors.Help, _ => Cursors.Default,
        };
        string size = _fit.Actual ? " - Ctrl+Alt+Enter for the whole desktop, with Shift for full screen"
            : _fit.Cramped ? " - Ctrl+Alt+Enter for actual size, with Shift for full screen" : " - Ctrl+Alt+Shift+Enter for full screen";
        Text = $"{_name}{(_control ? "" : " (view-only)")}: {_updates:n0} updates, {_received / 1048576.0:n1} MB received{size}{(_copying.Note.Length > 0 ? $" - {_copying.Note}" : "")}";
    }

    /// <summary>How the picture is on the window now. A resize stretches it until the next one, but not at actual size.</summary>
    internal Fit Seen => _fit.Actual ? _fit : _fit with { Width = ClientSize.Width, Height = ClientSize.Height };

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_picture is null) return;
        var at = Seen.Shown;
        e.Graphics.InterpolationMode = at.Width < _picture.Width ? InterpolationMode.Bilinear : InterpolationMode.NearestNeighbor;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
        e.Graphics.DrawImage(_picture, new Rectangle(at.X, at.Y, at.Width, at.Height));
        if (!FillsScreen || !_hint.Enabled) return;
        const string how = "Ctrl+Alt+Shift+Enter leaves full screen";
        using var font = new Font(Font.FontFamily, 14);
        var size = TextRenderer.MeasureText(how, font) + new Size(40, 20);
        var box = new Rectangle((ClientSize.Width - size.Width) / 2, 40, size.Width, size.Height);
        e.Graphics.FillRectangle(Brushes.Black, box);
        e.Graphics.DrawRectangle(Pens.Gray, box);
        TextRenderer.DrawText(e.Graphics, how, font, box, Color.White);
    }

    // ---- Mouse and keyboard

    void SendMouse(Point at)
    {
        var (x, y) = Seen.ToDesktop(at.X, at.Y);
        _input.Add(new(InputKind.Move, x, y));
    }

    void SendButton(MouseEventArgs e, bool down)
    {
        int button = e.Button switch { MouseButtons.Left => 0, MouseButtons.Right => 1, MouseButtons.Middle => 2, MouseButtons.XButton1 => 3, MouseButtons.XButton2 => 4, _ => -1 };
        if (!_control || button < 0) return;
        if (down) _copying.Offer();
        SendMouse(e.Location);
        _input.Add(new(InputKind.Button, button, Flag: down));
    }

    // Passing over the window on the way to something else shouldn't move anything there.
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _mouse = e.Location;
        if (_control && _inFront) SendMouse(e.Location);
    }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (!Capture) _mouse = null; }       // a drag may go outside
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); SendButton(e, true); }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        SendButton(e, false);
        if (MouseButtons == MouseButtons.None && !ClientRectangle.Contains(e.Location)) _mouse = null;
    }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!_control) return;
        SendMouse(e.Location);
        _input.Add(new(InputKind.Wheel, e.Delta));
    }

    protected override void OnActivated(EventArgs e) { base.OnActivated(e); _inFront = true; if (_control) Arrive(); UseHook(); }
    protected override void OnDeactivate(EventArgs e) 
    {
        base.OnDeactivate(e);
        _inFront = false;
        UseHook();
        if (!_control) return;
        _copying.Leave();
        _input.Add(new(InputKind.ReleaseAll));
    }

    void Arrive()
    {
        _input.Add(new(InputKind.Locks, (IsKeyLocked(Keys.CapsLock) ? 1 : 0) | (IsKeyLocked(Keys.NumLock) ? 2 : 0) | (IsKeyLocked(Keys.Scroll) ? 4 : 0)));
        _copying.Arrive();
    }

    internal bool Hooked => _hook.On;

    void UseHook()
    {
        _hook.On = FillsScreen && _inFront && _control;
        if (!_hook.On) _systemKeys.Forget();
    }

    internal bool TakeSystemKey(KeyboardHook.Key key)
    {
        // Keys pressed before this one may still be waiting for this window, such as the E of a quick Win+E when Win comes
        // up. They have to go first.
        while (PeekMessageW(out var earlier, Handle, 0x0100, 0x0109, 1))
        {
            TranslateMessage(in earlier);
            DispatchMessageW(in earlier);
        }
        return _systemKeys.Take(key.Code, key.Scan, key.Down, key.Extended, key.Alt, GetAsyncKeyState(0x11) < 0);
    }

    // Tab, the arrows, Alt+F4 and the rest mean something over there, so they mean nothing to this window.
    public override bool PreProcessMessage(ref Message msg) => !_control && base.PreProcessMessage(ref msg);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg is 0x0100 or 0x0104 && (int)m.WParam == 0x0D && (ModifierKeys & (Keys.Control | Keys.Alt)) == (Keys.Control | Keys.Alt))
        {
            if (((long)m.LParam >> 30 & 1) != 0) return;                                // not again while it is held
            if ((ModifierKeys & Keys.Shift) != 0) FillScreen(!FillsScreen);
            else Switch();
            return;
        }
        // Someone looking for the way out tends to hold these two.
        if (FillsScreen && m.Msg is 0x0100 or 0x0104 && (int)m.WParam is 0x11 or 0x12 && ((long)m.LParam >> 30 & 1) != 0
            && (ModifierKeys & (Keys.Control | Keys.Alt)) == (Keys.Control | Keys.Alt)) Hint();
        if (m.Msg == 0x0112 && ((int)m.WParam & 0xFFF0) == SwitchCommand) { Switch(); return; }     // WM_SYSCOMMAND
        if (m.Msg == 0x0112 && ((int)m.WParam & 0xFFF0) == FillCommand) { FillScreen(!FillsScreen); return; }
        if (_control)
            switch (m.Msg)
            {
                case 0x0100 or 0x0104: if (SendKey(m, true)) return; break;             // WM_KEYDOWN, WM_SYSKEYDOWN
                case 0x0101 or 0x0105: if (SendKey(m, false)) return; break;            // WM_KEYUP, WM_SYSKEYUP
                case 0x0102 or 0x0106:                                                  // WM_CHAR, WM_SYSCHAR
                    if (_typedWithoutKey && (int)m.WParam is > 0 and <= 0xFFFF and var unit) _input.Add(new(InputKind.Text, unit));
                    return;
                case 0x020E:                                                            // WM_MOUSEHWHEEL
                    _input.Add(new(InputKind.Wheel, (short)((long)m.WParam >> 16), Flag: true));
                    return;
            }
        base.WndProc(ref m);
    }

    bool SendKey(Message m, bool down)
    {
        const int Shift = 0x10, Ctrl = 0x11, Alt = 0x12, PrintScreen = 0x2C, LeftWin = 0x5B, RightWin = 0x5C, FirstMedia = 0xA6, LastMedia = 0xB7, Packet = 0xE7;
        int key = (int)m.WParam, scan = (int)((long)m.LParam >> 16) & 0xFF;
        bool extended = ((long)m.LParam >> 24 & 1) != 0;
        if (down) _typedWithoutKey = key == Packet;                                     // emoji and dictation: the character follows
        // This computer acts on these itself, whichever window is active. Doing it on both would be a surprise.
        if (key is Packet or PrintScreen or LeftWin or RightWin or >= FirstMedia and <= LastMedia or <= 0 or >= 255) return false;
        key = key switch
        {
            Shift => MapVirtualKeyW((uint)scan, 3) is var side and not 0 ? (int)side : 0xA0,
            Ctrl => extended ? 0xA3 : 0xA2,
            Alt => extended ? 0xA5 : 0xA4,
            _ => key,
        };
        if (down) _copying.Offer();
        _input.Add(new(InputKind.Key, key, scan, down, extended));
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _stop.Cancel(); _hook.Dispose(); _follow.Dispose(); _hint.Dispose(); _picture?.Dispose(); }
        base.Dispose(disposing);
    }

    internal const int SwitchCommand = 0x10, FillCommand = 0x20;
    struct Msg { public nint Hwnd; public uint Message; public nint W, L; public uint Time; public int X, Y; public uint Private; }
    [DllImport("user32.dll")] static extern bool PeekMessageW(out Msg msg, nint hwnd, uint min, uint max, uint how);
    [DllImport("user32.dll")] static extern bool TranslateMessage(in Msg msg);
    [DllImport("user32.dll")] static extern nint DispatchMessageW(in Msg msg);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern nint GetSystemMenu(nint hwnd, bool reset);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenuW(nint menu, uint flags, nint id, string? text);
    [DllImport("user32.dll")] static extern uint CheckMenuItem(nint menu, uint id, uint check);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetPropW(nint hwnd, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint RemovePropW(nint hwnd, string name);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint code, uint how);
}
