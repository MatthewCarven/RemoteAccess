using System.Runtime.InteropServices;
using Cra.Core;

namespace Cra.Host;

/// <summary>
/// A top-level window as Windows reports it right now. Opacity is for the whole window. Captured pictures leave it out,
/// so it has to be applied to them. Transparency of single pixels is already in the picture.
/// </summary>
public readonly record struct LiveWindow(nint Handle, nint Owner, string Title, Rect Bounds, WindowState State, bool Active, byte Opacity);

public static unsafe class WindowList
{
    /// <summary>The windows a person would count as open, from the top of the stack down.</summary>
    public static List<LiveWindow> Read(int? onlyProcess = null)
    {
        List<LiveWindow> found = [];
        nint active = GetForegroundWindow(), shell = GetShellWindow();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || hwnd == shell || GetPropW(hwnd, Wire.ViewerMark) != 0) return true;
            GetWindowThreadProcessId(hwnd, out int pid);
            if (pid == Environment.ProcessId && onlyProcess != pid || onlyProcess is { } only && pid != only) return true;
            // Cloaked means Windows is hiding it: another virtual desktop, or a suspended Store app.
            if (DwmGetWindowAttribute(hwnd, 14, out int cloaked, 4) >= 0 && cloaked != 0) return true;

            // Overlays such as NVIDIA's cover the whole screen all the time, at opacity 0.
            byte opacity = 255;
            if ((GetWindowLongW(hwnd, -20) & 0x00080000) != 0 && GetLayeredWindowAttributes(hwnd, out uint _, out byte set, out uint uses) && (uses & 2) != 0) opacity = set;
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

            var text = stackalloc char[512];
            int length = InternalGetWindowText(hwnd, text, 512);                // never sends a message, so a hung app can't block us
            found.Add(new(hwnd, GetWindow(hwnd, 4), new string(text, 0, length), bounds,
                minimised ? WindowState.Minimised : maximised ? WindowState.Maximised : WindowState.Normal, hwnd == active, opacity));
            return true;
        }, 0);
        return found;
    }

    /// <summary>The area covered by all monitors together.</summary>
    public static Rect Desktop() => new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

    delegate bool EnumProc(nint hwnd, nint l);
    struct RawRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rect ToRect() => new(Left, Top, Right - Left, Bottom - Top);
    }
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
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int which);
    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, uint which);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out RawRect r);
    [DllImport("user32.dll")] static extern bool GetWindowPlacement(nint hwnd, ref Placement p);
    [DllImport("user32.dll")] static extern int InternalGetWindowText(nint hwnd, char* text, int max);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, uint attr, out int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, uint attr, out RawRect value, int size);
}

/// <summary>Watches the windows and turns what changed into updates. One per connected viewer.</summary>
/// <param name="controllable">Whether the viewer may use the mouse, the keyboard and the clipboard.</param>
public sealed class HostEngine : IDisposable
{
    /// <summary>New pictures per update. Connecting sends the top windows first and the buried ones after.</summary>
    const long PixelBudget = 8 << 20;

    sealed class Tracked
    {
        public uint Id;
        public WindowCapture? Capture;
        public WindowMirror? Mirror;
        public readonly WindowFrame Frame = new();
        public bool Fresh;
        public byte Opacity = 255;
        public byte[] Faded = [];
        public int RetryIn;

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
    readonly int? _onlyProcess;
    readonly Dictionary<nint, Tracked> _tracked = [];
    uint _nextId = 1;

    public HostEngine(int? onlyProcess = null, bool controllable = false)
    {
        _onlyProcess = onlyProcess;
        _encoder = new() { Controllable = controllable };
        if (!controllable) return;
        var copying = _copying = new(new WindowsClipboard(_helpers.With), () => Environment.TickCount64);
        Act = e => { copying.Act(e); MouseAndKeyboard.Act(e); };
    }

    /// <summary>What does the things the viewer did, or null if it may only look.</summary>
    public Action<InputEvent>? Act { get; }

    public int Watching => _tracked.Count;

    /// <summary>One look at the desktop. Returns the update to send, or null if nothing changed.</summary>
    public byte[]? Tick()
    {
        var live = WindowList.Read(_onlyProcess);
        var present = live.Select(w => w.Handle).ToHashSet();
        foreach (nint gone in _tracked.Where(t => !present.Contains(t.Key) || t.Value.Capture is { Closed: true }).Select(t => t.Key).ToArray())
        {
            _tracked[gone].Stop();
            _tracked.Remove(gone);
        }

        foreach (var w in live)
        {
            if (!_tracked.TryGetValue(w.Handle, out var t)) _tracked[w.Handle] = t = new Tracked { Id = _nextId++ };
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
            _tracked.TryGetValue(w.Owner, out var owner) ? owner.Id : 0, w.Active)).ToArray();

        Dictionary<uint, Picture> pictures = [];
        long pixels = 0;
        foreach (var w in live)
        {
            var t = _tracked[w.Handle];
            if (w.Opacity != t.Opacity) (t.Opacity, t.Fresh) = (w.Opacity, true);
            if (!t.Fresh || !Surface.IsValidSize(t.Frame.Width, t.Frame.Height)) continue;
            long size = (long)t.Frame.Width * t.Frame.Height;
            if (pictures.Count > 0 && pixels + size > PixelBudget) continue;
            byte[] picture = t.Frame.Pixels;
            if (t.Opacity < 255)
            {
                if (t.Faded.Length != picture.Length) t.Faded = new byte[picture.Length];
                Surface.Fade(picture, t.Faded, t.Opacity);
                picture = t.Faded;
            }
            pictures[t.Id] = new(picture, t.Frame.Width, t.Frame.Height);
            pixels += size;
            t.Fresh = false;
        }
        return _encoder.Encode(infos, pictures, WindowList.Desktop(), Pointer.Now(), _copying?.Poll());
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
        if (t.Capture?.TryGetFrame(t.Frame) ?? t.Mirror!.TryGetFrame(t.Frame)) t.Fresh = true;
    }

    public void Dispose()
    {
        foreach (var t in _tracked.Values) t.Stop();
        _tracked.Clear();
        _helpers.Dispose();
        _d3d.Dispose();
    }
}
