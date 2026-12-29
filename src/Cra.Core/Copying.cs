namespace Cra.Core;

/// <summary>What was found on a clipboard. Private means the program that put it there asks for it not to be passed on.</summary>
public enum Found : byte { Text, TooBig, Private, Nothing, Busy }

/// <summary>Something copied. The text is there only when text was found.</summary>
public readonly record struct Copied(Found Found, string? Text = null)
{
    /// <summary>The most text to pass on, as UTF-8.</summary>
    public const int MaxBytes = 1 << 20;
}

/// <summary>A computer's clipboard. The number changes whenever its contents do.</summary>
public interface IClipboard
{
    uint Number { get; }
    /// <summary>May take a while if the program that owns the contents is slow.</summary>
    Copied Read();
    bool Put(string text);
}

/// <summary>
/// The host's side of copy and paste. Something copied here goes to the viewer only if it was copied while the viewer was
/// in use, or just after: pressing Ctrl+C and switching away at once should work.
/// </summary>
public sealed class HostCopying(IClipboard clipboard, Func<long> now)
{
    const int GraceMs = 2000, MostTries = 20;
    readonly Lock _gate = new();
    uint _seen = clipboard.Number;
    bool _active;
    long _until = long.MinValue;
    int _tries;
    Task<Copied>? _reading;

    /// <summary>What the viewer did. Only some of it matters here.</summary>
    public void Act(InputEvent e)
    {
        lock (_gate)
            switch (e.Kind)
            {
                case InputKind.Locks:                       // the viewer has become the active window
                    if (!_active && now() >= _until) _seen = clipboard.Number;
                    _active = true;
                    break;
                case InputKind.ReleaseAll:
                    if (_active) _until = now() + GraceMs;
                    _active = false;
                    break;
                case InputKind.Copied when e.Text is { } text:
                    clipboard.Put(text);
                    (_seen, _reading) = (clipboard.Number, null);   // it came from there, so it needn't go back
                    break;
            }
    }

    /// <summary>What to send to the viewer, if anything. Never waits.</summary>
    public Copied? Poll()
    {
        lock (_gate)
        {
            if (_reading is { IsCompleted: true } read)
            {
                _reading = null;
                var copied = read.IsCompletedSuccessfully ? read.Result : new(Found.Busy);
                if (copied.Found == Found.Busy && --_tries > 0) { _reading = Task.Run(clipboard.Read); return null; }
                if (copied.Found < Found.Nothing) return copied;
            }
            if (_reading is null && (_active || now() < _until) && clipboard.Number is var number && number != _seen)
            {
                (_seen, _tries) = (number, MostTries);
                _reading = Task.Run(clipboard.Read);
            }
            return null;
        }
    }
}

/// <summary>
/// The viewer's side of copy and paste. What was copied on this computer goes over when the viewer is used, and not before.
/// For one thread: the window's.
/// </summary>
public sealed class ViewerCopying(IClipboard clipboard, InputQueue queue)
{
    uint _shared, _atLeaving;
    bool _active;

    /// <summary>Something the person should know about the last copy, or empty.</summary>
    public string Note { get; private set; } = "";

    public void Arrive() { _active = true; Offer(); }
    public void Leave() { _active = false; _atLeaving = clipboard.Number; }

    /// <summary>Sends what is on the clipboard if the host doesn't have it yet. Called before each click and key, which may be a paste.</summary>
    public void Offer()
    {
        uint number = clipboard.Number;
        if (number == _shared) return;
        var copied = clipboard.Read();
        if (copied.Found == Found.Busy) return;             // the next click or key tries again
        _shared = number;
        if (copied.Text is { } text) queue.Add(new(InputKind.Copied) { Text = text });
        Explain(copied.Found, "from here");
    }

    /// <summary>Something was copied on the host.</summary>
    public void Take(Copied copied)
    {
        // Whatever was copied here since the person left the viewer is newer, and wins.
        if (!_active && clipboard.Number != _atLeaving) return;
        if (copied.Text is { } text && !clipboard.Put(text)) { Note = "the clipboard here is busy, so copy it again"; return; }
        _shared = _atLeaving = clipboard.Number;
        Explain(copied.Found, "from there");
    }

    void Explain(Found found, string where) => Note = found switch
    {
        Found.TooBig => $"too much text to copy {where}: 1 MB is the most",
        Found.Private => $"not copied {where}: the program marked it as private",
        _ => "",
    };
}
