using System.Runtime.InteropServices;

namespace Cra.Viewer;

/// <summary>
/// Shows a window every key before Windows acts on it, which is the only way to keep the Windows key and Alt+Tab from it.
/// It is only in place while the viewer fills the screen and is the active window. Windows gives it a fraction of a second
/// per key, and then goes on without.
/// </summary>
sealed class KeyboardHook : IDisposable
{
    public record struct Key(int Code, int Scan, int Flags, int Time, nint Extra)
    {
        public readonly bool Extended => (Flags & 1) != 0;
        public readonly bool Alt => (Flags & 0x20) != 0;
        public readonly bool Down => (Flags & 0x80) == 0;
    }

    delegate nint Proc(int code, nint message, in Key key);
    readonly Proc _proc;                // kept here, or it would be collected while Windows still calls it
    nint _hook;

    /// <param name="take">Returns true to keep the key from Windows. Called on the thread that turned this on.</param>
    public KeyboardHook(Func<Key, bool> take) => _proc = (int code, nint message, in Key key) =>
        code == 0 && take(key) ? 1 : CallNextHookEx(0, code, message, in key);

    public bool On
    {
        get => _hook != 0;
        set
        {
            if (value == On) return;
            if (value) _hook = SetWindowsHookExW(13 /* WH_KEYBOARD_LL */, _proc, GetModuleHandleW(null), 0);
            else { UnhookWindowsHookEx(_hook); _hook = 0; }
        }
    }

    public void Dispose() => On = false;

    [DllImport("user32.dll")] static extern nint SetWindowsHookExW(int which, Proc proc, nint module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hook, int code, nint message, in Key key);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandleW(string? name);
}
