using System.Runtime.InteropServices;
using Cra.Core;

namespace Cra.Host;

/// <summary>
/// Works this computer's own mouse and keyboard for a viewer. Windows ignores it on the lock screen and at UAC prompts,
/// and in windows that run as administrator when we don't.
/// </summary>
public static unsafe class MouseAndKeyboard
{
    /// <summary>Does one thing the viewer did. What is held down is <see cref="InputGate"/>'s business.</summary>
    public static void Act(InputEvent e)
    {
        switch (e.Kind)
        {
            case InputKind.Move:
                // Windows wants 65536ths of the whole desktop. Rounding up lands on exactly the pixel meant.
                Mouse(0x0001 | 0x4000 | 0x8000 /* MOVE, VIRTUALDESK, ABSOLUTE */, 0, Along(e.A, 76, 78), Along(e.B, 77, 79));
                break;
            case InputKind.Button:
                // Left and right are what the person meant. If this computer swaps its buttons, it will swap ours too.
                int button = e.A < 2 && GetSystemMetrics(23) != 0 ? 1 - e.A : e.A;
                uint down = button switch { 0 => 0x0002u, 1 => 0x0008, 2 => 0x0020, _ => 0x0080 };
                Mouse(e.Flag ? down : down << 1, button switch { 3 => 1, 4 => 2, _ => 0 });
                break;
            case InputKind.Wheel: Mouse(e.Flag ? 0x1000u : 0x0800, e.A); break;
            case InputKind.Key: Key(e.A, e.B, (e.Flag ? 0u : 2) | (e.Extended ? 1u : 0)); break;
            case InputKind.Text: Key(0, e.A, 4); Key(0, e.A, 4 | 2); break;
            case InputKind.Locks:
                Lock(0x14, 0x3A, false, (e.A & 1) != 0);
                Lock(0x90, 0x45, true, (e.A & 2) != 0);
                Lock(0x91, 0x46, false, (e.A & 4) != 0);
                break;
        }
    }

    static int Along(int at, int startMetric, int sizeMetric)
    {
        int start = GetSystemMetrics(startMetric), size = Math.Max(1, GetSystemMetrics(sizeMetric));
        return (int)((Math.Clamp((long)at - start, 0, size - 1) * 65536 + size - 1) / size);
    }

    static void Lock(int key, int scan, bool extended, bool on)
    {
        if ((GetKeyState(key) & 1) != 0 == on) return;
        Key(key, scan, extended ? 1u : 0);
        Key(key, scan, extended ? 3u : 2);
    }

    static void Mouse(uint flags, int data, int x = 0, int y = 0) =>
        Send(new() { Type = 0, Mouse = new() { X = x, Y = y, Data = data, Flags = flags } });
    static void Key(int key, int scan, uint flags) =>
        Send(new() { Type = 1, Key = new() { Virtual = (ushort)key, Scan = (ushort)scan, Flags = flags } });
    static void Send(Input input) => SendInput(1, &input, sizeof(Input));

    struct MouseInput { public int X, Y, Data; public uint Flags, Time; public nint Extra; }
    struct KeyInput { public ushort Virtual, Scan; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Explicit)]
    struct Input
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public MouseInput Mouse;
        [FieldOffset(8)] public KeyInput Key;
    }

    [DllImport("user32.dll")] static extern uint SendInput(uint count, Input* inputs, int size);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int which);
    [DllImport("user32.dll")] static extern short GetKeyState(int key);
}

public static class Pointer
{
    // Windows' own pointers have the same handle in every program.
    static readonly (int Id, PointerShape Shape)[] Known =
    [
        (32513, PointerShape.Text), (32514, PointerShape.Wait), (32515, PointerShape.Cross), (32516, PointerShape.Up),
        (32642, PointerShape.DiagonalDown), (32643, PointerShape.DiagonalUp), (32644, PointerShape.Sideways), (32645, PointerShape.UpDown),
        (32646, PointerShape.Move), (32648, PointerShape.No), (32649, PointerShape.Hand), (32650, PointerShape.Busy), (32651, PointerShape.Help),
    ];

    /// <summary>The pointer's shape now. One that is hidden, or a program's own, counts as an arrow, so the viewer always has one.</summary>
    public static PointerShape Now()
    {
        var info = new Info { Size = Marshal.SizeOf<Info>() };
        if (!GetCursorInfo(ref info) || info.Cursor == 0) return PointerShape.Arrow;
        foreach (var (id, shape) in Known)
            if (LoadCursorW(0, id) == info.Cursor) return shape;
        return PointerShape.Arrow;
    }

    struct Info { public int Size, Flags; public nint Cursor; public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorInfo(ref Info info);
    [DllImport("user32.dll")] static extern nint LoadCursorW(nint instance, nint id);
}
