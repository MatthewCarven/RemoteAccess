using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Cra.Host;

/// <summary>
/// Reads a window the way the taskbar previews it: Windows draws it as a thumbnail inside a helper window of
/// ours, and we capture the helper. The helper is cloaked, so it is never visible.
/// Some windows need this, because direct capture gives nothing for them:
///   - one that was minimised before we first saw it: the mirror shows its last picture;
///   - tool and no-activate windows, which include menus, tooltips, the taskbar and the desktop: the mirror is live.
/// </summary>
public sealed class WindowMirror : IDisposable
{
    readonly HelperWindows _helpers;
    readonly nint _helper, _thumb;
    readonly WindowCapture? _capture;
    Size _size;

    /// <exception cref="COMException">Windows won't show this window as a thumbnail, or it has no picture.</exception>
    public WindowMirror(D3D d3d, HelperWindows helpers, nint source)
    {
        _helpers = helpers;
        _helper = helpers.Create();
        try
        {
            int hr = DwmRegisterThumbnail(_helper, source, out _thumb);
            if (hr < 0) throw new COMException("This window can't be mirrored.", hr);
            if (!Fit()) throw new COMException("This window has nothing to mirror.");
            for (int tries = 1; _capture is null; tries++)
            {
                DwmFlush();                         // the helper must be on the (cloaked) desktop before it can be captured
                try { _capture = new WindowCapture(d3d, _helper); }
                catch (ArgumentException) when (tries < 5) { }      // about one in 90 isn't there yet after a single refresh
            }
        }
        catch { Dispose(); throw; }
    }

    /// <summary>Mirrors often report a new frame when nothing changed, so for a big one <paramref name="fetch"/> matters.</summary>
    public bool TryGetFrame(WindowFrame into, bool fetch = true) => Fit() && _capture!.TryGetFrame(into, fetch);

    // Keeps the helper the size of the window it mirrors, so the thumbnail is never scaled.
    bool Fit()
    {
        if (DwmQueryThumbnailSourceSize(_thumb, out var size) < 0 || size.X <= 0 || size.Y <= 0) return false;
        if (size == _size) return true;
        const uint NoActivate = 0x10, Show = 0x40;
        SetWindowPos(_helper, 1 /* HWND_BOTTOM */, 0, 0, size.X, size.Y, NoActivate | Show);
        var props = new ThumbProps { Flags = 0x1 | 0x8, Right = size.X, Bottom = size.Y, Visible = 1 };
        if (DwmUpdateThumbnailProperties(_thumb, in props) < 0) return false;
        _size = size;
        return true;
    }

    public void Dispose()
    {
        _capture?.Dispose();
        if (_thumb != 0) DwmUnregisterThumbnail(_thumb);
        _helpers.Destroy(_helper);
    }

    record struct Size(int X, int Y);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct ThumbProps
    {
        public uint Flags;
        public int Left, Top, Right, Bottom, SourceLeft, SourceTop, SourceRight, SourceBottom;
        public byte Opacity;
        public int Visible, ClientOnly;
    }

    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(nint dest, nint source, out nint thumb);
    [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(nint thumb);
    [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(nint thumb, out Size size);
    [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(nint thumb, in ThumbProps props);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();
}

/// <summary>
/// Owns the mirrors' helper windows on a thread that keeps pumping messages. A top-level window whose thread
/// doesn't pump can hold up every program that broadcasts a message, and only its own thread may destroy it.
/// </summary>
public sealed class HelperWindows : IDisposable
{
    readonly ConcurrentQueue<Action> _work = new();
    readonly Thread _thread;
    uint _threadId;
    nint _owner;

    public HelperWindows()
    {
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            // A hidden owner keeps the helpers out of the taskbar. Creating it also gives this thread a message queue.
            _owner = CreateWindowExW(0, "Static", "", Popup, 0, 0, 1, 1, 0, 0, 0, 0);
            ready.Set();
            while (GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                while (_work.TryDequeue(out var action)) action();
                DispatchMessageW(in msg);
            }
        }) { IsBackground = true, Name = "Mirror windows" };
        _thread.Start();
        ready.Wait();
    }

    /// <summary>
    /// A new cloaked, not yet shown window. It has no tool or no-activate style, since capture refuses those, and no
    /// surface of its own: that would be opaque, and its grey would show through a see-through taskbar or menu.
    /// </summary>
    internal nint Create()
    {
        var made = new TaskCompletionSource<nint>();
        Run(() =>
        {
            nint hwnd = CreateWindowExW(NoSurface, "Static", "", Popup, 0, 0, 1, 1, _owner, 0, 0, 0);
            int on = 1;
            if (hwnd != 0 && DwmSetWindowAttribute(hwnd, 13 /* DWMWA_CLOAK */, in on, 4) < 0)
            {
                DestroyWindow(hwnd);                // better no mirror than a visible one
                hwnd = 0;
            }
            made.SetResult(hwnd);
        });
        nint result = made.Task.GetAwaiter().GetResult();
        return result != 0 ? result : throw new COMException("No helper window could be made.");
    }

    /// <summary>Runs something on this thread with a window that belongs to it. False if it says so, or takes too long.</summary>
    public bool With(Func<nint, bool> work)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Run(() => { try { done.SetResult(work(_owner)); } catch (Exception e) { done.SetException(e); } });
        return done.Task.Wait(1000) && done.Task.Result;
    }

    internal void Destroy(nint hwnd) => Run(() => DestroyWindow(hwnd));

    void Run(Action action)
    {
        _work.Enqueue(action);
        PostThreadMessageW(_threadId, 0x8000 /* WM_APP */, 0, 0);
    }

    public void Dispose()
    {
        Run(() => { DestroyWindow(_owner); PostQuitMessage(0); });
        _thread.Join(2000);
    }

    const uint Popup = 0x80000000, NoSurface = 0x00200000 /* WS_EX_NOREDIRECTIONBITMAP */;
    struct Msg { public nint Hwnd; public uint Message; public nint W, L; public uint Time; public int X, Y; public uint Private; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] static extern int GetMessageW(out Msg msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern nint DispatchMessageW(in Msg msg);
    [DllImport("user32.dll")] static extern bool PostThreadMessageW(uint thread, uint msg, nint w, nint l);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint hwnd, uint attr, in int value, int size);
}
