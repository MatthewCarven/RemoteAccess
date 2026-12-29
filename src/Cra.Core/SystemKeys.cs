namespace Cra.Core;

/// <summary>
/// Picks out the keys that this computer would act on itself, so that they can go to the far side while the viewer fills
/// the screen: the Windows key, Alt+Tab, Alt+Esc and Ctrl+Esc. All others reach the viewer's window in the usual way.
/// </summary>
public sealed class SystemKeys(Action<InputEvent> send)
{
    const int Tab = 0x09, Escape = 0x1B, LeftWin = 0x5B, RightWin = 0x5C;
    readonly HashSet<int> _taken = [];

    /// <summary>True if the key was sent, and Windows shouldn't get to see it.</summary>
    /// <param name="alt">Whether Alt is held, and the same for <paramref name="ctrl"/>.</param>
    public bool Take(int key, int scan, bool down, bool extended, bool alt, bool ctrl)
    {
        bool take = down
            ? key is LeftWin or RightWin || key == Tab && alt || key == Escape && (alt || ctrl) || _taken.Contains(key)
            : _taken.Remove(key);                           // Alt may be up already, but what went down there must come up there
        if (!take) return false;
        if (down) _taken.Add(key);
        send(new(InputKind.Key, key, scan & 0xFF, down, extended));
        return true;
    }

    /// <summary>The viewer is no longer in front. The host lets go of everything by itself.</summary>
    public void Forget() => _taken.Clear();
}
