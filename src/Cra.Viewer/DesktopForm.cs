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
    Bitmap? _picture;
    Fit _fit;
    long _view;                 // the window's size, for the drawing thread: width in the high half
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
        Text = $"{_name}: connecting";
        ClientSize = new Size(1280, 720);
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Color.Black;
        ImeMode = ImeMode.Disable;
        Shown += async (_, _) =>
        {
            _ = Task.Run(DrawAsync);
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
            _name = $"{_name}: {ending.ReplaceLineEndings(" ")}";
            if (!IsDisposed) Text = _name;
        };
        FormClosed += (_, _) => _stop.Cancel();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetPropW(Handle, Wire.ViewerMark, 1);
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
        Interlocked.Exchange(ref _view, (long)ClientSize.Width << 32 | (uint)ClientSize.Height);
        if (IsHandleCreated) Changed();
    }

    async Task DrawAsync()
    {
        Surface? whole = null;
        uint[] small = [];
        try
        {
            while (true)
            {
                await _changed.WaitAsync(_stop.Token);
                long view = Interlocked.Read(ref _view);
                Fit fit;
                PointerShape pointer;
                bool controllable;
                lock (_scene)
                {
                    var area = _scene.Desktop;
                    (pointer, controllable) = (_scene.Pointer, _scene.Controllable);
                    fit = new Fit(area, (int)(view >> 32), (int)view);
                    if (!fit.Shown.IsEmpty)
                    {
                        if (whole is null || whole.Width != area.Width || whole.Height != area.Height) whole = new Surface(area.Width, area.Height);
                        _scene.Compose(whole, area.X, area.Y);
                    }
                }
                Bitmap? picture = null;
                if (!fit.Shown.IsEmpty)             // it is while minimised
                {
                    int w = fit.Shown.Width, h = fit.Shown.Height;
                    if (w < whole!.Width && h < whole.Height)
                    {
                        if (small.Length < w * h) small = new uint[w * h];
                        Shrink.Average(whole, small, w, h);
                        picture = ToBitmap(MemoryMarshal.AsBytes(small.AsSpan(0, w * h)), w, h);
                    }
                    else picture = ToBitmap(whole.Pixels, whole.Width, whole.Height);       // enlarged while painting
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
            _picture?.Dispose();
            (_picture, _fit) = (picture, fit);
            Invalidate();
        }
        if (controllable && !_viewOnly && !_control)
        {
            _control = true;
            if (_inFront) Arrive();
        }
        Cursor = !_control ? Cursors.Default : pointer switch
        {
            PointerShape.Text => Cursors.IBeam, PointerShape.Wait => Cursors.WaitCursor, PointerShape.Cross => Cursors.Cross,
            PointerShape.Up => Cursors.UpArrow, PointerShape.DiagonalDown => Cursors.SizeNWSE, PointerShape.DiagonalUp => Cursors.SizeNESW,
            PointerShape.Sideways => Cursors.SizeWE, PointerShape.UpDown => Cursors.SizeNS, PointerShape.Move => Cursors.SizeAll,
            PointerShape.No => Cursors.No, PointerShape.Hand => Cursors.Hand, PointerShape.Busy => Cursors.AppStarting,
            PointerShape.Help => Cursors.Help, _ => Cursors.Default,
        };
        Text = $"{_name}{(_control ? "" : " (view-only)")}: {_updates:n0} updates, {_received / 1048576.0:n1} MB received{(_copying.Note.Length > 0 ? $" - {_copying.Note}" : "")}";
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_picture is null) return;
        var at = new Fit(_fit.Desktop, ClientSize.Width, ClientSize.Height).Shown;
        e.Graphics.InterpolationMode = at.Width < _picture.Width ? InterpolationMode.Bilinear : InterpolationMode.NearestNeighbor;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
        e.Graphics.DrawImage(_picture, new Rectangle(at.X, at.Y, at.Width, at.Height));
    }

    // ---- Mouse and keyboard

    void SendMouse(MouseEventArgs e)
    {
        var (x, y) = new Fit(_fit.Desktop, ClientSize.Width, ClientSize.Height).ToDesktop(e.X, e.Y);
        _input.Add(new(InputKind.Move, x, y));
    }

    void SendButton(MouseEventArgs e, bool down)
    {
        int button = e.Button switch { MouseButtons.Left => 0, MouseButtons.Right => 1, MouseButtons.Middle => 2, MouseButtons.XButton1 => 3, MouseButtons.XButton2 => 4, _ => -1 };
        if (!_control || button < 0) return;
        if (down) _copying.Offer();
        SendMouse(e);
        _input.Add(new(InputKind.Button, button, Flag: down));
    }

    // Passing over the window on the way to something else shouldn't move anything there.
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (_control && _inFront) SendMouse(e); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); SendButton(e, true); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); SendButton(e, false); }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!_control) return;
        SendMouse(e);
        _input.Add(new(InputKind.Wheel, e.Delta));
    }

    protected override void OnActivated(EventArgs e) { base.OnActivated(e); _inFront = true; if (_control) Arrive(); }
    protected override void OnDeactivate(EventArgs e) 
    {
        base.OnDeactivate(e);
        _inFront = false;
        if (!_control) return;
        _copying.Leave();
        _input.Add(new(InputKind.ReleaseAll));
    }

    void Arrive()
    {
        _input.Add(new(InputKind.Locks, (IsKeyLocked(Keys.CapsLock) ? 1 : 0) | (IsKeyLocked(Keys.NumLock) ? 2 : 0) | (IsKeyLocked(Keys.Scroll) ? 4 : 0)));
        _copying.Arrive();
    }

    // Tab, the arrows, Alt+F4 and the rest mean something over there, so they mean nothing to this window.
    public override bool PreProcessMessage(ref Message msg) => !_control && base.PreProcessMessage(ref msg);

    protected override void WndProc(ref Message m)
    {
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
        if (disposing) { _stop.Cancel(); _picture?.Dispose(); }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetPropW(nint hwnd, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint RemovePropW(nint hwnd, string name);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint code, uint how);
}
