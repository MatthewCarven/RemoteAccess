using System.Text;

namespace Cra.Core;

public enum InputKind : byte { Move, Button, Wheel, Key, Text, Locks, ReleaseAll, Copied, Aim, Activate, Place, Minimise, Close }

/// <summary>
/// One thing a person did at the viewer. What A and B hold depends on the kind:
/// Move: a point on the host's desktop. Button: 0 left, 1 right, 2 middle, 3 and 4 the side buttons. Wheel: how far, 120 a
/// notch. Key: Windows' virtual key and scan code. Text: one UTF-16 unit typed without a key. Locks: caps 1, num 2, scroll 4,
/// sent when the viewer becomes the active window. ReleaseAll: sent when it no longer is. Copied: Text is on the viewer's
/// clipboard. Flag is "down" for buttons and keys, and "sideways" for the wheel.
/// The rest are for viewers with separate windows, and A is the window's id. Aim: from here on, buttons and the wheel are meant
/// for this window, whatever covers it there. The others are orders, which the host counts: make it the active window, put it
/// at Bounds, minimise it, or ask it to close.
/// </summary>
public readonly record struct InputEvent(InputKind Kind, int A = 0, int B = 0, bool Flag = false, bool Extended = false)
{
    /// <summary>The most one message of input may hold.</summary>
    public const int MaxMessage = 4096;
    const int MaxSize = 26;

    public string? Text { get; init; }
    public Rect Bounds { get; init; }
    public bool IsOrder => Kind is >= InputKind.Activate and <= InputKind.Close;

    public static byte[] Pack(List<InputEvent> waiting)
    {
        if (waiting[0] is { Kind: InputKind.Copied } copied)        // a message of its own, as it can be long
        {
            waiting.RemoveAt(0);
            return [(byte)InputKind.Copied, .. Encoding.UTF8.GetBytes(copied.Text!)];
        }
        var w = new ByteWriter();
        int taken = 0;
        while (taken < waiting.Count && w.Length <= MaxMessage - MaxSize && waiting[taken].Kind != InputKind.Copied)
        {
            var e = waiting[taken++];
            w.Byte((byte)((int)e.Kind | (e.Flag ? 0x40 : 0) | (e.Extended ? 0x80 : 0)));
            if (e.Kind == InputKind.ReleaseAll) continue;
            w.VarInt(e.A);
            if (e.Kind is InputKind.Move or InputKind.Key) w.VarInt(e.B);
            if (e.Kind != InputKind.Place) continue;
            w.VarInt(e.Bounds.X);
            w.VarInt(e.Bounds.Y);
            w.VarUInt((uint)e.Bounds.Width);
            w.VarUInt((uint)e.Bounds.Height);
        }
        waiting.RemoveRange(0, taken);
        return w.Written.ToArray();
    }

    public static List<InputEvent> Unpack(ReadOnlySpan<byte> message)
    {
        if (message is [(byte)InputKind.Copied, .. var text]) return [new(InputKind.Copied) { Text = Encoding.UTF8.GetString(text) }];
        if (message.Length > MaxMessage) throw new ProtocolException("the viewer sent too much input at once.");
        var r = new ByteReader(message);
        List<InputEvent> events = [];
        while (!r.AtEnd)
        {
            byte head = r.Byte();
            var kind = (InputKind)(head & 0x3F);
            int a = kind == InputKind.ReleaseAll ? 0 : r.VarInt(), b = kind is InputKind.Move or InputKind.Key ? r.VarInt() : 0;
            var bounds = kind == InputKind.Place ? new Rect(r.VarInt(), r.VarInt(), r.Count(1 << 20), r.Count(1 << 20)) : default;
            bool fits = kind switch
            {
                InputKind.Move => Math.Abs((long)a) < 1 << 20 && Math.Abs((long)b) < 1 << 20,
                InputKind.Button => a is >= 0 and <= 4,
                InputKind.Wheel => Math.Abs((long)a) <= 120 * 100,
                InputKind.Key => a is > 0 and < 255 && b is >= 0 and <= 0xFF,
                InputKind.Text => a is > 0 and <= 0xFFFF,
                InputKind.Locks => a is >= 0 and <= 7,
                InputKind.ReleaseAll => true,
                InputKind.Aim or InputKind.Activate or InputKind.Minimise or InputKind.Close => a > 0,
                InputKind.Place => a > 0 && !bounds.IsEmpty && Math.Abs((long)bounds.X) < 1 << 20 && Math.Abs((long)bounds.Y) < 1 << 20,
                _ => false,
            };
            if (!fits) throw new ProtocolException("the viewer sent input that makes no sense.");
            events.Add(new(kind, a, b, (head & 0x40) != 0, (head & 0x80) != 0) { Bounds = bounds });
        }
        return events;
    }
}

/// <summary>What the person at the viewer did and hasn't been sent yet. Safe to fill from the window's own thread.</summary>
public sealed class InputQueue
{
    readonly List<InputEvent> _waiting = [];
    readonly SemaphoreSlim _any = new(0);

    public void Add(InputEvent e)
    {
        lock (_waiting)
        {
            // Only where the mouse ended up matters, not every step on a slow link. A click in between keeps its place.
            if (e.Kind == InputKind.Move && _waiting is [.., { Kind: InputKind.Move }]) _waiting[^1] = e;
            else _waiting.Add(e);
            if (_any.CurrentCount == 0) _any.Release();
        }
    }

    /// <summary>Waits until there is something, and takes as much as one message holds.</summary>
    public async Task<byte[]> TakeAsync(CancellationToken stop)
    {
        while (true)
        {
            await _any.WaitAsync(stop);
            lock (_waiting)
            {
                if (_waiting.Count == 0) continue;
                byte[] message = InputEvent.Pack(_waiting);
                if (_waiting.Count > 0 && _any.CurrentCount == 0) _any.Release();
                return message;
            }
        }
    }
}

/// <summary>
/// Stands between a viewer and the host's own mouse and keyboard. It knows what the viewer is holding down, and lets go
/// of it when the viewer says so or is gone, so a lost connection never leaves a key stuck.
/// </summary>
public sealed class InputGate(Action<InputEvent> act) : IDisposable
{
    const int Alt = 0x12, LeftAlt = 0xA4, RightAlt = 0xA5, LeftWin = 0x5B, RightWin = 0x5C, Unassigned = 0xE8;
    readonly Dictionary<(InputKind, int), InputEvent> _held = [];

    public void Apply(InputEvent e)
    {
        switch (e.Kind)
        {
            case InputKind.ReleaseAll: ReleaseAll(); break;
            case InputKind.Button or InputKind.Key when e.Flag: _held[(e.Kind, e.A)] = e; break;
            // Let go of here, but pressed somewhere else: the far side never saw it go down.
            case InputKind.Button or InputKind.Key when !_held.Remove((e.Kind, e.A)): return;
        }
        act(e);
    }

    void ReleaseAll()
    {
        // Alt or the Windows key going down and up with nothing in between opens a menu. A key that means nothing prevents it.
        if (_held.Keys.Any(k => k is (InputKind.Key, Alt or LeftAlt or RightAlt or LeftWin or RightWin)))
        {
            act(new(InputKind.Key, Unassigned, Flag: true));
            act(new(InputKind.Key, Unassigned));
        }
        foreach (var e in _held.Values) act(e with { Flag = false });
        _held.Clear();
    }

    public void Dispose() => ReleaseAll();
}
