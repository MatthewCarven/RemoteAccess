using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Cra.Core;
using Keys = System.Windows.Forms.Keys;

namespace Cra.Viewer;

/// <summary>
/// One far window as a window of this computer. It has no frame of its own, as the far window's title bar and buttons are in its
/// picture. It does what it is told by <see cref="SeparateWindows"/>, and tells that what the person does with it.
/// </summary>
sealed class LocalForm : Form
{
    readonly SeparateWindows _all;
    Bitmap? _picture;
    bool _placing, _inMoveLoop, _rounded;
    Surface? _shownIcon;
    nint _icon;

    public uint Id { get; }
    public WindowKind Kind { get; }
    public uint OwnerId { get; }

    public LocalForm(SeparateWindows all, LocalWindow w, LocalForm? owner)
    {
        (_all, Id, Kind, OwnerId) = (all, w.Id, w.Kind, w.Owner);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        // One that belongs to a window we don't show would be lost behind the others without a button.
        ShowInTaskbar = Kind == WindowKind.Window || Kind == WindowKind.Dialog && owner is null;
        DoubleBuffered = Kind != WindowKind.Popup;
        BackColor = Color.FromArgb(32, 32, 32);
        ImeMode = ImeMode.Disable;
        Bounds = new(w.Bounds.X, w.Bounds.Y, w.Bounds.Width, w.Bounds.Height);
        Owner = owner;
    }

    const int MinimiseBox = 0x20000, SystemMenu = 0x80000, TopMostStyle = 0x8, ToolWindow = 0x80, Layered = 0x80000, NoActivate = 0x08000000;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            // Without these two, clicking the taskbar button of the active window doesn't minimise it, and its menu can't close it.
            if (Kind != WindowKind.Popup) p.Style |= SystemMenu | (Kind == WindowKind.Window ? MinimiseBox : 0);
            // Menus and tooltips never take the keyboard from their window, and may be partly see-through.
            else p.ExStyle |= ToolWindow | NoActivate | Layered | (OwnerId == 0 ? TopMostStyle : 0);
            return p;
        }
    }

    protected override bool ShowWithoutActivation => true;
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        FarDesktop.Mark(Handle);
        if (ShowInTaskbar) TaskbarButton.Name(Handle, $"RemoteAccess.{Environment.ProcessId}.{Id}");
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (ShowInTaskbar) TaskbarButton.Name(Handle, null);
        FarDesktop.Unmark(Handle);
        base.OnHandleDestroyed(e);
    }

    /// <summary>Goes where it should be, without becoming the active window.</summary>
    public void Take(LocalWindow w, string name)
    {
        string title = w.Title.Length > 0 || Kind == WindowKind.Popup ? w.Title : name;
        if (Text != title) Text = title;
        _placing = true;
        try
        {
            if (w.Minimised)
            {
                if (!IsIconic(Handle)) ShowWindow(Handle, 7 /* SW_SHOWMINNOACTIVE */);
                return;
            }
            if (IsIconic(Handle)) ShowWindow(Handle, 4 /* SW_SHOWNOACTIVATE */);
            if (Bounds != new Rectangle(w.Bounds.X, w.Bounds.Y, w.Bounds.Width, w.Bounds.Height))
                SetWindowPos(Handle, 0, w.Bounds.X, w.Bounds.Y, w.Bounds.Width, w.Bounds.Height, 0x4 | 0x10 | 0x200 /* NOZORDER, NOACTIVATE, NOOWNERZORDER */);
            if (!Visible) Show();
        }
        finally { _placing = false; }
    }

    /// <summary>Shows the far window's icon on the taskbar and in Alt+Tab.</summary>
    public void TakeIcon(Surface? icon)
    {
        if (icon is null || icon == _shownIcon) return;
        _shownIcon = icon;
        using var bitmap = FarDesktop.ToBitmap(icon.Pixels, icon.Width, icon.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        nint before = _icon;
        Icon = Icon.FromHandle(_icon = bitmap.GetHicon());
        if (before != 0) DestroyIcon(before);
    }

    // ---- Drawing

    internal Bitmap? Picture => _picture;

    /// <param name="rounded">The far window has round corners.</param>
    public void Show(Bitmap picture, bool rounded)
    {
        _picture?.Dispose();
        _picture = picture;
        if (Kind == WindowKind.Popup) { Lay(picture); return; }
        if (rounded != _rounded)
        {
            // Windows then cuts this one's corners as well, and draws its shadow. Older versions of Windows don't know this and do nothing.
            int how = rounded ? 2 /* DWMWCP_ROUND */ : 1 /* DWMWCP_DONOTROUND */;
            DwmSetWindowAttribute(Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, in how, 4);
            _rounded = rounded;
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_picture is null) return;
        // While a resize is under way, the picture isn't as big as the window yet. It isn't stretched.
        e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
        e.Graphics.CompositingMode = CompositingMode.SourceCopy;
        e.Graphics.DrawImage(_picture, new Rectangle(0, 0, _picture.Width, _picture.Height));
    }

    // Gives a see-through window its picture, each pixel with its own transparency. Clicks go through where there is nothing.
    unsafe void Lay(Bitmap picture)
    {
        nint screen = GetDC(0), dc = CreateCompatibleDC(screen), bitmap = picture.GetHbitmap(Color.FromArgb(0)), old = SelectObject(dc, bitmap);
        var size = new Size2 { X = picture.Width, Y = picture.Height };
        var from = default(Size2);
        uint blend = 255 << 16 | 1 << 24;                       // the whole at full strength, with AC_SRC_ALPHA
        UpdateLayeredWindow(Handle, screen, 0, &size, dc, &from, 0, &blend, 2 /* ULW_ALPHA */);
        SelectObject(dc, old);
        DeleteObject(bitmap);
        DeleteDC(dc);
        ReleaseDC(0, screen);
    }

    // ---- What the person does with it

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); _all.MouseMoved(this, PointToScreen(e.Location)); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); _all.Pressed(this, e.Button, PointToScreen(e.Location)); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _all.LetGo(this, e.Button, PointToScreen(e.Location)); }
    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); _all.Turned(this, e.Delta, false, PointToScreen(e.Location)); }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        TellPlace();
    }

    void TellPlace()
    {
        if (!_placing && !_inMoveLoop && IsHandleCreated && Visible && !IsIconic(Handle)) _all.Moved(this);
    }

    // Closing it here asks the far program to close. It may have a question first, so this window stays until that one is gone.
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; _all.Close(this); }
        base.OnFormClosing(e);
    }

    // Tab, the arrows, Alt+F4 and the rest mean something over there, so they mean nothing to this window.
    public override bool PreProcessMessage(ref Message msg) => !_all.Control && base.PreProcessMessage(ref msg);

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case 0x0005:                                                                // WM_SIZE
                base.WndProc(ref m);
                if (!_placing && Visible) _all.Iconised(this, (int)m.WParam == 1 /* SIZE_MINIMIZED */);
                return;
            case 0x0006:                                                                // WM_ACTIVATE
                base.WndProc(ref m);
                _all.Activation(this, ((long)m.WParam & 0xFFFF) != 0, m.LParam);
                return;
            case 0x0021 when Kind == WindowKind.Popup: m.Result = 3; return;            // WM_MOUSEACTIVATE: MA_NOACTIVATE
            case 0x02E0: return;                                                        // WM_DPICHANGED: its size is the far window's business
            case 0x0231: _inMoveLoop = true; break;                                     // WM_ENTERSIZEMOVE
            case 0x0232: _inMoveLoop = false; base.WndProc(ref m); TellPlace(); return; // WM_EXITSIZEMOVE
            case 0x0100 or 0x0104 when (int)m.WParam == 0x0D && (ModifierKeys & (Keys.Control | Keys.Alt | Keys.Shift)) == (Keys.Control | Keys.Alt):
                if (((long)m.LParam >> 30 & 1) == 0) _all.Fit(this);                    // not again while it is held
                return;
            case 0x020E:                                                                // WM_MOUSEHWHEEL
                _all.Turned(this, (short)((long)m.WParam >> 16), true, new((short)(long)m.LParam, (short)((long)m.LParam >> 16)));
                return;
        }
        if (_all.Take(m)) return;
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _picture?.Dispose();
        base.Dispose(disposing);
        if (_icon != 0) DestroyIcon(_icon);
        _icon = 0;
    }

    struct Size2 { public int X, Y; }
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint hwnd, int how);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] static extern unsafe bool UpdateLayeredWindow(nint hwnd, nint screen, nint at, Size2* size, nint dc, Size2* from, uint key, uint* blend, uint flags);
    [DllImport("user32.dll")] static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint hwnd, uint attr, in int value, int size);
}
