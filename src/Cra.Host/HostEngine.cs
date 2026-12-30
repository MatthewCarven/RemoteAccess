using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Cra.Core;

namespace Cra.Host;

/// <summary>
/// A top-level window as Windows reports it right now. Opacity is for the whole window. Captured pictures leave it out,
/// so it has to be applied to them. Transparency of single pixels is already in the picture.
/// Wallpaper means the window behind all others, with the wallpaper and the desktop icons. Shell means that, the taskbar, and
/// layers that only decorate the screen: things that belong to a desktop, and aren't windows on it.
/// Owner is the window it belongs to, if that is in the list too.
/// </summary>
public readonly record struct LiveWindow(nint Handle, nint Owner, string Title, Rect Bounds, WindowState State, bool Active, byte Opacity, bool Wallpaper, WindowKind Kind, bool Shell);

public static unsafe class WindowList
{
    /// <summary>The windows a person would count as open, from the top of the stack down.</summary>
    public static List<LiveWindow> Read(int? onlyProcess = null)
    {
        List<LiveWindow> found = [];
        nint active = GetForegroundWindow(), shell = GetShellWindow();
        GetWindowThreadProcessId(shell, out int shellPid);
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetPropW(hwnd, Wire.ViewerMark) != 0) return true;
            GetWindowThreadProcessId(hwnd, out int pid);
            if (pid == Environment.ProcessId && onlyProcess != pid || onlyProcess is { } only && pid != only) return true;
            // Cloaked means Windows is hiding it: another virtual desktop, or a suspended Store app.
            if (DwmGetWindowAttribute(hwnd, 14, out int cloaked, 4) >= 0 && cloaked != 0) return true;

            // Overlays such as NVIDIA's cover the whole screen all the time, at opacity 0.
            byte opacity = 255;
            int style = GetWindowLongW(hwnd, -16), extra = GetWindowLongW(hwnd, -20);
            if ((extra & 0x00080000) != 0 && GetLayeredWindowAttributes(hwnd, out uint _, out byte set, out uint uses) && (uses & 2) != 0) opacity = set;
            if (opacity == 0) return true;

            bool minimised = IsIconic(hwnd);
            RawRect r;
            if (minimised)
            {
                var place = new Placement { Length = sizeof(Placement) };
                if (!GetWindowPlacement(hwnd, ref place)) return true;
                r = place.Normal;
            }
            // The visible frame, which is also what capture returns. GetWindowRect adds invisible resize borders.
            else if (DwmGetWindowAttribute(hwnd, 9, out r, sizeof(RawRect)) < 0 && !GetWindowRect(hwnd, out r)) return true;
            var bounds = r.ToRect();
            if (bounds.IsEmpty) return true;
            bool maximised = !minimised && IsZoomed(hwnd);
            var screen = new MonitorInfo { Size = sizeof(MonitorInfo) };
            if (maximised && GetMonitorInfoW(MonitorFromWindow(hwnd, 2), ref screen))
                bounds = bounds.WhenMaximised(screen.Monitor.ToRect(), screen.Work.ToRect());

            // The wallpaper and icons are in Progman, or, after Task View or Show Desktop, in WorkerW windows of the same program.
            var name = stackalloc char[32];
            var type = new ReadOnlySpan<char>(name, GetClassNameW(hwnd, name, 32));
            bool wallpaper = hwnd == shell || pid == shellPid && type is "WorkerW";

            // The taskbar goes by the same rules when it decides what gets a button.
            const int Caption = 0x00C00000, AppWindow = 0x00040000, Tool = 0x80, NoActivate = 0x08000000, ClickThrough = 0x20;
            nint owner = GetWindow(hwnd, 4);
            var kind = (extra & AppWindow) != 0 || owner == 0 && (extra & (Tool | NoActivate)) == 0 && type is not "Windows.UI.Core.CoreWindow" ? WindowKind.Window     // that one is the Start menu and the like
                : (extra & (NoActivate | ClickThrough)) == 0 && ((style & Caption) == Caption || hwnd == active) ? WindowKind.Dialog : WindowKind.Popup;
            bool decor = wallpaper || type is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" || owner == 0 && kind == WindowKind.Popup && (extra & ClickThrough) != 0;

            var text = stackalloc char[512];
            int length = InternalGetWindowText(hwnd, text, 512);                // never sends a message, so a hung app can't block us
            found.Add(new(hwnd, owner, new string(text, 0, length), bounds,
                minimised ? WindowState.Minimised : maximised ? WindowState.Maximised : WindowState.Normal, hwnd == active, opacity, wallpaper, kind, decor));
            return true;
        }, 0);

        for (int i = 0; i < found.Count; i++)
            if (found[i] is { Kind: not WindowKind.Window } w)
            {
                var owner = OwnerOf(w, found);
                // The Start button is a window of its own, on the taskbar.
                found[i] = w with { Owner = owner.Handle, Shell = w.Shell || owner.Shell && w.Bounds.Intersect(owner.Bounds) == w.Bounds };
            }
        return found;
    }

    static LiveWindow OwnerOf(LiveWindow w, List<LiveWindow> all)
    {
        nint owner = w.Owner;
        for (int steps = 0; steps < 16 && owner != 0; steps++, owner = GetWindow(owner, 4))         // some belong to a hidden window, which belongs to a visible one
            if (all.Find(o => o.Handle == owner) is { Handle: not 0 } found) return found;
        if (w.Kind != WindowKind.Popup) return default;
        // Menus often don't say whose they are, but their thread knows.
        var thread = new ThreadInfo { Size = sizeof(ThreadInfo) };
        if (!GetGUIThreadInfo(GetWindowThreadProcessId(w.Handle, out int _), ref thread)) return default;
        nint root = GetAncestor(thread.MenuOwner != 0 ? thread.MenuOwner : thread.Active, 2 /* GA_ROOT */);
        return root == w.Handle ? default : all.Find(o => o.Handle == root);
    }

    /// <summary>Whether someone used the mouse or keyboard within the last second, with this window active or under the pointer.</summary>
    public static bool InUse(LiveWindow w)
    {
        var last = new LastInput { Size = sizeof(LastInput) };
        return GetLastInputInfo(ref last) && Environment.TickCount - last.Time < 1000
            && (w.Active || GetCursorPos(out var at) && GetAncestor(WindowFromPoint(at), 2 /* GA_ROOT */) == w.Handle);
    }

    /// <summary>The area covered by all monitors together.</summary>
    public static Rect Desktop() => new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

    delegate bool EnumProc(nint hwnd, nint l);
    struct RawRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rect ToRect() => new(Left, Top, Right - Left, Bottom - Top);
    }
    struct LastInput { public int Size, Time; }
    struct ThreadInfo { public int Size, Flags; public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret; public RawRect CaretAt; }
    struct Point { public int X, Y; }
    struct MonitorInfo { public int Size; public RawRect Monitor, Work; public uint Flags; }
    struct Placement { public int Length, Flags, Show, MinX, MinY, MaxX, MaxY; public RawRect Normal; }

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, nint l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern int GetWindowLongW(nint hwnd, int which);
    [DllImport("user32.dll")] static extern bool GetLayeredWindowAttributes(nint hwnd, out uint key, out byte opacity, out uint uses);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint GetPropW(nint hwnd, string name);
    [DllImport("user32.dll")] static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint hwnd, uint otherwise);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput last);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point at);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Point at);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint hwnd, uint which);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int which);
    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, uint which);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref ThreadInfo info);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out RawRect r);
    [DllImport("user32.dll")] static extern bool GetWindowPlacement(nint hwnd, ref Placement p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint hwnd, char* name, int max);
    [DllImport("user32.dll")] static extern int InternalGetWindowText(nint hwnd, char* text, int max);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, uint attr, out int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, uint attr, out RawRect value, int size);
}

/// <summary>Watches the windows and turns what changed into updates. One per connected viewer.</summary>
/// <param name="controllable">Whether the viewer may use the mouse, the keyboard and the clipboard.</param>
/// <param name="separate">For a viewer with separate windows. It gets no wallpaper or taskbar, and may give orders to single windows.</param>
public sealed class HostEngine : IDisposable
{
    /// <summary>New pictures per update. Connecting sends the top windows first and the buried ones after.</summary>
    const long PixelBudget = 8 << 20;
    /// <summary>
    /// Ticks from one look at the wallpaper and icons to the next, when they are in use and when they aren't. They rarely
    /// change, and each look at a 4K desktop moves 33 MB.
    /// </summary>
    const int WallpaperInUse = 2, WallpaperIdle = 8;
    /// <summary>Ticks from one look at a window's icon to the next.</summary>
    const int IconEvery = 60;

    sealed class Tracked
    {
        public uint Id;
        public WindowCapture? Capture;
        public WindowMirror? Mirror;
        public readonly WindowFrame Frame = new();
        public bool Fresh;
        public byte Opacity = 255;
        public WindowKind Kind;
        public byte[] Faded = [];
        public int RetryIn, Waited, IconIn;
        public nint Icon;

        public void Stop()
        {
            Capture?.Dispose();
            Mirror?.Dispose();
            (Capture, Mirror) = (null, null);
        }
    }

    readonly D3D _d3d = new();
    readonly HelperWindows _helpers = new();
    readonly SceneEncoder _encoder;
    readonly HostCopying? _copying;
    readonly WindowOrders? _orders;
    readonly int? _onlyProcess;
    readonly bool _separate;
    readonly ConcurrentDictionary<uint, nint> _handles = [];        // orders arrive on another thread
    readonly Dictionary<nint, Tracked> _tracked = [];
    uint _nextId = 1;

    public HostEngine(int? onlyProcess = null, bool controllable = false, bool separate = false)
    {
        (_onlyProcess, _separate) = (onlyProcess, separate);
        _encoder = new() { Controllable = controllable, Separate = separate };
        if (!controllable) return;
        var copying = _copying = new(new WindowsClipboard(_helpers.With), () => Environment.TickCount64);
        var orders = _orders = new(id => _handles.GetValueOrDefault(id), MouseAndKeyboard.Act);
        Act = e => { copying.Act(e); orders.Act(e); };
    }

    /// <summary>What does the things the viewer did, or null if it may only look.</summary>
    public Action<InputEvent>? Act { get; }

    public int Watching => _tracked.Count;

    /// <summary>One look at the desktop. Returns the update to send, or null if nothing changed.</summary>
    public byte[]? Tick()
    {
        int done = _orders?.Done ?? 0;                      // before looking, so that what we see is no older
        var live = WindowList.Read(_onlyProcess);
        if (_separate) live.RemoveAll(w => w.Shell);
        var present = live.Select(w => w.Handle).ToHashSet();
        foreach (nint gone in _tracked.Where(t => !present.Contains(t.Key) || t.Value.Capture is { Closed: true }).Select(t => t.Key).ToArray())
        {
            _tracked[gone].Stop();
            _handles.TryRemove(_tracked[gone].Id, out _);
            _tracked.Remove(gone);
        }

        foreach (var w in live)
        {
            if (!_tracked.TryGetValue(w.Handle, out var t)) _handles[(_tracked[w.Handle] = t = new Tracked { Id = _nextId++ }).Id] = w.Handle;
            if (w.Kind != WindowKind.Popup || t.Kind != WindowKind.Dialog) t.Kind = w.Kind;         // once it has been the active window, it can be
            if (t.RetryIn > 0) { t.RetryIn--; continue; }
            try { Look(t, w); }
            catch (Exception e) when (e is COMException or ArgumentException)
            {
                // It vanished since it was listed, or Windows won't show it to us. Either way the rest carry on.
                t.Stop();
                t.RetryIn = 60;
            }
        }

        var infos = live.Select(w => new WindowInfo(_tracked[w.Handle].Id, w.Title, w.Bounds, w.State,
            _tracked.TryGetValue(w.Owner, out var owner) ? owner.Id : 0, w.Active, _tracked[w.Handle].Kind)).ToArray();

        Dictionary<uint, Picture> pictures = [];
        long pixels = 0;
        foreach (var w in live)
        {
            var t = _tracked[w.Handle];
            if (w.Opacity != t.Opacity) (t.Opacity, t.Fresh) = (w.Opacity, true);
            if (!t.Fresh || !Surface.IsValidSize(t.Frame.Width, t.Frame.Height)) continue;
            long size = (long)t.Frame.Width * t.Frame.Height;
            if (w.Wallpaper) size = Math.Min(size, SceneEncoder.Piece);
            if (pictures.Count > 0 && pixels + size > PixelBudget) continue;
            byte[] picture = t.Frame.Pixels;
            if (t.Opacity < 255)
            {
                if (t.Faded.Length != picture.Length) t.Faded = new byte[picture.Length];
                Surface.Fade(picture, t.Faded, t.Opacity);
                picture = t.Faded;
            }
            pictures[t.Id] = new(picture, t.Frame.Width, t.Frame.Height, InPieces: w.Wallpaper);
            pixels += size;
            t.Fresh = false;
        }
        Dictionary<uint, Picture> icons = [];
        if (_separate)
            foreach (var w in live)
            {
                var t = _tracked[w.Handle];
                if (t.Kind == WindowKind.Popup || t.IconIn-- > 0) continue;
                t.IconIn = IconEvery;
                if (WindowIcon.Find(w.Handle) is var icon && (icon == 0 || icon == t.Icon) || WindowIcon.Read(icon) is not { } image) continue;
                t.Icon = icon;
                icons[t.Id] = image;
            }
        var update = _encoder.Encode(infos, pictures, WindowList.Desktop(), Pointer.Now(), _copying?.Poll(), done, icons);
        foreach (var t in _tracked.Values) t.Fresh |= _encoder.IsUnfinished(t.Id);
        return update;
    }

    void Look(Tracked t, LiveWindow w)
    {
        if (w.State == WindowState.Minimised)
        {
            // Nothing new is drawn while minimised, so one picture is enough, and often we already have it.
            if (t.Frame.Width > 0) return;
            t.Mirror ??= new WindowMirror(_d3d, _helpers, w.Handle);
            if (!t.Mirror.TryGetFrame(t.Frame)) return;
            t.Fresh = true;
            t.Stop();
            return;
        }
        if (t.Capture is null && t.Mirror is null)
        {
            try { t.Capture = new WindowCapture(_d3d, w.Handle); }
            catch (ArgumentException) { t.Mirror = new WindowMirror(_d3d, _helpers, w.Handle); }    // menus, tooltips, the taskbar
        }
        bool fetch = !w.Wallpaper || ++t.Waited >= (WindowList.InUse(w) ? WallpaperInUse : WallpaperIdle);
        if (!(t.Capture?.TryGetFrame(t.Frame, fetch) ?? t.Mirror!.TryGetFrame(t.Frame, fetch))) return;
        t.Fresh = true;
        t.Waited = 0;
    }

    public void Dispose()
    {
        _orders?.Dispose();
        foreach (var t in _tracked.Values) t.Stop();
        _tracked.Clear();
        _helpers.Dispose();
        _d3d.Dispose();
    }
}
