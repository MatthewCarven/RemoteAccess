using System.Diagnostics;
using System.Runtime.InteropServices;
using Cra.Core;

namespace Cra.Host;

/// <summary>
/// For viewers with separate windows. It does what they ask of one window, and sees to it that the mouse and keyboard reach the
/// window they are meant for, whatever covers it here. If that can't be done, nothing gets them: never another window.
/// For one thread, except <see cref="Done"/>.
/// </summary>
/// <param name="find">The window with this id, or 0.</param>
/// <param name="act">Works the mouse and keyboard.</param>
/// <param name="at">The top-level window that a click at this point would go to. Checks in a hidden window station need another way to tell.</param>
public sealed unsafe class WindowOrders(Func<uint, nint> find, Action<InputEvent> act, Func<int, int, nint>? at = null) : IDisposable
{
    /// <summary>How long to wait for another program to do what it was asked. One that hangs mustn't hold up everything else.</summary>
    const int PatienceMs = 300;
    const int TopMost = -1, NotTopMost = -2, Gone = -1;

    readonly HashSet<int> _held = [], _dropped = [];
    nint _aim, _lifted;
    Point _mouse;
    bool _deaf;                 // the window that should get the keys isn't the active one
    int _done;

    /// <summary>How many orders have been carried out, or given up on.</summary>
    public int Done => Volatile.Read(ref _done);

    public void Act(InputEvent e)
    {
        switch (e.Kind)
        {
            case InputKind.Aim: Aim(find((uint)e.A) is var window and not 0 ? window : Gone); break;
            case InputKind.Move: _mouse = new() { X = e.A, Y = e.B }; act(e); break;
            case InputKind.Button when e.Flag:
                // With a button held, the mouse belongs to whatever got that press.
                if (_held.Count == 0 && !Reach()) { _dropped.Add(e.A); break; }
                _held.Add(e.A);
                _deaf = false;                                      // the click makes it active, if it can be
                act(e);
                break;
            case InputKind.Button:
                _held.Remove(e.A);
                if (!_dropped.Remove(e.A)) act(e);
                break;
            case InputKind.Wheel: if (_held.Count > 0 || Reach()) act(e); break;
            case InputKind.Key when e.Flag: if (!_deaf) act(e); break;
            case InputKind.Text: if (!_deaf) act(e); break;
            case InputKind.ReleaseAll: PutDown(); act(e); break;
            case InputKind.Activate: _deaf = !Activate(find((uint)e.A)); break;
            case InputKind.Place: Place(find((uint)e.A), e.Bounds); break;
            case InputKind.Minimise: Minimise(find((uint)e.A)); break;
            case InputKind.Close: Close(find((uint)e.A)); break;
            default: act(e); break;
        }
        if (e.IsOrder) Interlocked.Increment(ref _done);
    }

    void Aim(nint window)
    {
        if (window == _aim) return;
        PutDown();
        _aim = window;
    }

    /// <summary>Whether the mouse is over the window it is meant for, after bringing that to the top if need be.</summary>
    bool Reach()
    {
        if (_aim == 0 || IsUnderMouse()) return true;               // 0 for viewers that never aim
        if (!IsWindow(_aim)) return false;
        bool IsAbove() => (GetWindowLongW(_aim, -20) & 8 /* WS_EX_TOPMOST */) != 0;
        bool stays = IsAbove();
        // Only the active program may raise a window, but any may put one above all others, and take that back. The window's own
        // program does both, in its own time. What is under the mouse between the two may not be there when the click comes.
        Stack(_aim, TopMost);
        if (stays) return Until(IsUnderMouse);
        bool settled = Until(IsAbove);
        Stack(_aim, NotTopMost);
        if (!settled || !Until(() => !IsAbove())) return false;
        if (IsUnderMouse()) return true;
        // Something that is always on top covers it, such as the taskbar. So this one has to be too, for as long as it's in use.
        Stack(_lifted = _aim, TopMost);
        return Until(IsUnderMouse);
    }

    bool IsUnderMouse()
    {
        nint hit = at is null ? GetAncestor(WindowFromPoint(_mouse), Root) : at(_mouse.X, _mouse.Y);
        if (hit == _aim) return true;
        // Clicks fall through some tooltips, and are meant to.
        return (GetWindowLongW(_aim, -20) & 0x20 /* WS_EX_TRANSPARENT */) != 0 && GetAncestor(hit, RootOwner) == GetAncestor(_aim, RootOwner);
    }

    void PutDown()
    {
        if (_lifted != 0) Stack(_lifted, NotTopMost);
        _lifted = 0;
    }

    static void Stack(nint window, nint where) => SetWindowPos(window, where, 0, 0, 0, 0, NoSize | NoMove | NoActivate | NoOwner | DontWait);

    bool Activate(nint window)
    {
        if (!IsWindow(window)) return false;
        if (IsIconic(window))
        {
            ShowWindowAsync(window, 9 /* SW_RESTORE */);
            Until(() => !IsIconic(window));
        }
        nint front = Usable(window);
        bool IsFront() => GetForegroundWindow() == front;
        if (IsFront()) return true;
        SetForegroundWindow(front);
        if (Until(IsFront, PatienceMs / 3)) return true;
        // Windows keeps background programs from doing this, unless Alt is down. The key that means nothing keeps Alt from opening a menu.
        const int LeftAlt = 0xA4, Unassigned = 0xE8;
        act(new(InputKind.Key, LeftAlt, 0x38, true));
        act(new(InputKind.Key, Unassigned, Flag: true));
        act(new(InputKind.Key, Unassigned));
        SetForegroundWindow(front);
        act(new(InputKind.Key, LeftAlt, 0x38));
        // A program may hand on the keyboard to another window of its own.
        return Until(IsFront) || GetForegroundWindow() is var active and not 0 && GetAncestor(active, RootOwner) == GetAncestor(window, RootOwner);
    }

    /// <summary>The window itself, or, if it waits for an answer to its dialog and can't be used, that dialog.</summary>
    public static nint Usable(nint window)
    {
        if (IsWindowEnabled(window)) return window;
        // The first way also finds the dialog of a dialog, but only one that has been active. The second finds any.
        if (GetLastActivePopup(window) is var last && last != window && IsWindowEnabled(last)) return last;
        return GetWindow(window, 6 /* GW_ENABLEDPOPUP */) is var popup and not 0 ? popup : window;
    }

    static void Place(nint window, Rect to)
    {
        if (!IsWindow(window)) return;
        if (IsZoomed(window) || IsIconic(window))
        {
            ShowWindowAsync(window, 4 /* SW_SHOWNOACTIVATE */);
            if (!Until(() => !IsZoomed(window) && !IsIconic(window))) return;
        }
        if (Frame(window) is not { } frame || !GetWindowRect(window, out var all)) return;
        // Windows are listed, and seen, without the invisible borders that they are resized by.
        SetWindowPos(window, 0, to.X - (frame.X - all.Left), to.Y - (frame.Y - all.Top),
            to.Width + (all.Right - all.Left - frame.Width), to.Height + (all.Bottom - all.Top - frame.Height),
            NoOrder | NoActivate | NoOwner | DontWait | ((frame.Width, frame.Height) == (to.Width, to.Height) ? NoSize : 0));
        Until(() => Frame(window) == to);
    }

    static void Minimise(nint window)
    {
        if (!IsWindow(window) || IsIconic(window)) return;
        PostMessageW(window, SysCommand, 0xF020 /* SC_MINIMIZE */, 0);
        Until(() => IsIconic(window));
    }

    /// <summary>What the X in its corner does. The program may ask what to do with unsaved work, or refuse.</summary>
    void Close(nint window)
    {
        if (!IsWindow(window)) return;
        if (IsWindowEnabled(window)) PostMessageW(window, SysCommand, 0xF060 /* SC_CLOSE */, 0);
        else Activate(window);                                      // it is waiting for an answer, and its X wouldn't work either
    }

    static Rect? Frame(nint window) =>
        DwmGetWindowAttribute(window, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out var r, sizeof(RawRect)) >= 0 ? new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top) : null;

    static bool Until(Func<bool> done) => Until(done, PatienceMs);
    static bool Until(Func<bool> done, int ms)
    {
        for (var clock = Stopwatch.StartNew(); !done(); Thread.Sleep(2))
            if (clock.ElapsedMilliseconds > ms) return false;
        return true;
    }

    public void Dispose() => PutDown();

    const uint NoSize = 0x1, NoMove = 0x2, NoOrder = 0x4, NoActivate = 0x10, NoOwner = 0x200, DontWait = 0x4000 /* SWP_ASYNCWINDOWPOS */;
    const uint SysCommand = 0x0112, Root = 2, RootOwner = 3;
    struct Point { public int X, Y; }
    struct RawRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] static extern int GetWindowLongW(nint hwnd, int which);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out RawRect r);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Point at);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint hwnd, uint which);
    [DllImport("user32.dll")] static extern nint GetLastActivePopup(nint hwnd);
    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, uint which);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(nint hwnd, int how);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint hwnd, uint message, nint w, nint l);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, uint attr, out RawRect value, int size);
}
