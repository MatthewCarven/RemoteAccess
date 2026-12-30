using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Cra.Core;
using Cra.Host;
using Keys = System.Windows.Forms.Keys;

namespace Cra.Viewer;

/// <summary>What to look at, and how: another computer through SSH, or this one, which needs the port and token.</summary>
sealed record Address(string? Computer, int Port, byte[]? Token, bool ViewOnly)
{
    /// <summary>The command line that shows the same again.</summary>
    public string[] Arguments(bool separate) =>
        [.. Computer is null ? new[] { Convert.ToHexString(Token!), $"{Port}" } : ["--on", Computer], .. ViewOnly ? new[] { "--view-only" } : [], .. separate ? new[] { "--separate" } : []];
}

/// <summary>
/// The connection to a host, shared by however many windows show what is there. It passes on what the mouse, the keyboard and
/// the clipboard do. All of it is for the windows' thread, except where it says otherwise.
/// </summary>
sealed class FarDesktop : IDisposable
{
    readonly Address _address;
    readonly CancellationTokenSource _stop = new();
    long _received;
    int _updates, _copies;
    bool _ended, _typedWithoutKey;
    volatile bool _allowed;

    /// <summary>Where cra-host lives on the far computer, from the home folder SSH starts in. CRA_REMOTE_HOST overrides it.</summary>
    static string RemoteProgram => Environment.GetEnvironmentVariable("CRA_REMOTE_HOST") is { Length: > 0 } path ? path : @"cra\cra-host.exe";

    /// <param name="window">A window of this thread, once there is one. The clipboard needs it.</param>
    public FarDesktop(Address address, bool separate, Control window)
    {
        _address = address;
        Name = address.Computer ?? "cra-view";
        Scene = new() { Separate = separate };
        Copying = new(new WindowsClipboard(work => work(window.Handle)), Input);
        _window = window;
    }

    readonly Control _window;
    public string Name { get; }
    /// <summary>Lock it to read it. The connection's thread writes it.</summary>
    public Scene Scene { get; }
    public InputQueue Input { get; } = new();
    public ViewerCopying Copying { get; }
    public CancellationToken Stopped => _stop.Token;
    /// <summary>The mouse and keyboard may be used over there.</summary>
    public bool Control => _allowed && !_ended;
    public int Updates => _updates;
    public double Megabytes => Interlocked.Read(ref _received) / 1048576.0;

    /// <summary>After each update, on the connection's thread.</summary>
    public event Action? Updated;

    /// <summary>Connects, and keeps the scene current until the connection ends. Returns why it did, or null if it was closed here.</summary>
    public async Task<string?> RunAsync()
    {
        try
        {
            await Task.Run(async () =>
            {
                if (_address.Computer is null) { await ViewerClient.RunAsync(_address.Port, _address.Token!, Scene, Arrived, _stop.Token, Input); return; }
                await using var far = new SshStream(_address.Computer, RemoteProgram);
                await ViewerClient.RunAsync(far, null, Scene, Arrived, _stop.Token, Input);
            });
            return "disconnected";
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception e) when (e is IOException or ProtocolException or System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception) { return e.Message.ReplaceLineEndings(" "); }
        finally { _ended = true; }
    }

    void Arrived(int bytes)
    {
        Interlocked.Add(ref _received, bytes);
        Interlocked.Increment(ref _updates);
        Copied? copied = null;
        lock (Scene)
        {
            if (Scene.Copies != _copies) (_copies, copied) = (Scene.Copies, Scene.Copied);
            _allowed = Scene.Controllable && !_address.ViewOnly;
        }
        if (copied is { } c && !_address.ViewOnly)
            try { _window.BeginInvoke(() => Copying.Take(c)); } catch (InvalidOperationException) { /* closing */ }
        Updated?.Invoke();
    }

    // ---- Mouse, keyboard and clipboard

    /// <summary>One of our windows has become the active one, after something else was.</summary>
    public void Arrive()
    {
        static int Lit(Keys key, int bit) => System.Windows.Forms.Control.IsKeyLocked(key) ? bit : 0;
        Input.Add(new(InputKind.Locks, Lit(Keys.CapsLock, 1) | Lit(Keys.NumLock, 2) | Lit(Keys.Scroll, 4)));
        Copying.Arrive();
    }

    public void Leave()
    {
        Copying.Leave();
        Input.Add(new(InputKind.ReleaseAll));
    }

    public void Move((int X, int Y) at) => Input.Add(new(InputKind.Move, at.X, at.Y));

    /// <summary>False for a button that means nothing over there.</summary>
    public bool Press(MouseButtons which, bool down, (int X, int Y) at)
    {
        int button = which switch { MouseButtons.Left => 0, MouseButtons.Right => 1, MouseButtons.Middle => 2, MouseButtons.XButton1 => 3, MouseButtons.XButton2 => 4, _ => -1 };
        if (!Control || button < 0) return false;
        if (down) Copying.Offer();
        Move(at);
        Input.Add(new(InputKind.Button, button, Flag: down));
        return true;
    }

    /// <summary>Passes on a window's message if it is about the keyboard or the sideways wheel. True if it needs nothing more.</summary>
    public bool Take(in Message m)
    {
        if (!Control) return false;
        switch (m.Msg)
        {
            case 0x0100 or 0x0104: return SendKey(m, true);                         // WM_KEYDOWN, WM_SYSKEYDOWN
            case 0x0101 or 0x0105: return SendKey(m, false);                        // WM_KEYUP, WM_SYSKEYUP
            case 0x0102 or 0x0106:                                                  // WM_CHAR, WM_SYSCHAR
                if (_typedWithoutKey && (int)m.WParam is > 0 and <= 0xFFFF and var unit) Input.Add(new(InputKind.Text, unit));
                return true;
            case 0x020E:                                                            // WM_MOUSEHWHEEL
                Input.Add(new(InputKind.Wheel, (short)((long)m.WParam >> 16), Flag: true));
                return true;
            default: return false;
        }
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
        if (down) Copying.Offer();
        Input.Add(new(InputKind.Key, key, scan, down, extended));
        return true;
    }

    public void Dispose() => _stop.Cancel();

    // ---- For the windows

    /// <summary>Puts the mark on a window that tells hosts to leave it out, or this computer could end up showing itself for ever.</summary>
    public static void Mark(nint window) => SetPropW(window, Wire.ViewerMark, 1);
    public static void Unmark(nint window) => RemovePropW(window, Wire.ViewerMark);

    public static Cursor CursorFor(PointerShape pointer) => pointer switch
    {
        PointerShape.Text => Cursors.IBeam, PointerShape.Wait => Cursors.WaitCursor, PointerShape.Cross => Cursors.Cross,
        PointerShape.Up => Cursors.UpArrow, PointerShape.DiagonalDown => Cursors.SizeNWSE, PointerShape.DiagonalUp => Cursors.SizeNESW,
        PointerShape.Sideways => Cursors.SizeWE, PointerShape.UpDown => Cursors.SizeNS, PointerShape.Move => Cursors.SizeAll,
        PointerShape.No => Cursors.No, PointerShape.Hand => Cursors.Hand, PointerShape.Busy => Cursors.AppStarting,
        PointerShape.Help => Cursors.Help, _ => Cursors.Default,
    };

    public static Bitmap ToBitmap(ReadOnlySpan<byte> pixels, int width, int height, PixelFormat format = PixelFormat.Format32bppRgb)
    {
        var bitmap = new Bitmap(width, height, format);
        var bits = bitmap.LockBits(new(0, 0, width, height), ImageLockMode.WriteOnly, format);
        for (int y = 0; y < height; y++)
            unsafe { pixels.Slice(y * width * 4, width * 4).CopyTo(new((byte*)bits.Scan0 + y * bits.Stride, width * 4)); }
        bitmap.UnlockBits(bits);
        return bitmap;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetPropW(nint hwnd, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint RemovePropW(nint hwnd, string name);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint code, uint how);
}
