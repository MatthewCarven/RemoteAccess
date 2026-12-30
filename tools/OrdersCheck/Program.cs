// Whether the mouse and keyboard reach the window they are meant for, with real windows, real focus and the real mouse.
// It takes those over for some seconds, so it isn't part of check.ps1, and it won't run on a computer that someone used in the
// last five minutes. Its windows belong to a second program, as Windows makes it hard to activate those. Everything is put back.
//   OrdersCheck [--now]          the checks. --now doesn't wait for the computer to be left alone
//   OrdersCheck --windows        only the test windows, for a viewer to use. They say what they get
//   OrdersCheck --raise          only whether covered windows come to the top. This has no use for the mouse or the focus, so
//                                check.ps1 runs it, in a hidden window station:  ClipboardCheck --run OrdersCheck.exe --raise

using System.Diagnostics;
using System.Runtime.InteropServices;
using Cra.Core;
using Cra.Host;

Native.SetErrorMode(0x8003);
if (args is ["--windows"]) return SecondProgram.Run();
if (args is ["--raise"]) return Raise.Run();

int idle = Desk.IdleSeconds();
if (idle is < 300 && !args.Contains("--now")) { Console.WriteLine($"Someone used this computer {idle} s ago, or it can't be told. Nothing was done."); return 3; }

int failures = 0;
List<string> heard = [];
var start = new ProcessStartInfo(Environment.ProcessPath!, "--windows") { RedirectStandardOutput = true, RedirectStandardInput = true, CreateNoWindow = true };
nint activeBefore = Desk.GetForegroundWindow();
Desk.GetCursorPos(out var mouseBefore);
using var other = Process.Start(start)!;
try
{
    other.OutputDataReceived += (_, e) => { if (e.Data is { } line) lock (heard) heard.Add(line); };
    other.BeginOutputReadLine();
    var handles = new Dictionary<uint, nint>();
    using var orders = new WindowOrders(id => handles.GetValueOrDefault(id), MouseAndKeyboard.Act);

    LiveWindow? Find(string title) => WindowList.Read(other.Id).Find(w => w.Title == title) is { Handle: not 0 } w ? w : null;
    bool Heard(string what) { lock (heard) return heard.Contains(what); }
    int Presses() { lock (heard) return heard.Count(h => h.Contains(" down ")); }
    void Forget() { lock (heard) heard.Clear(); }
    void Aim(uint id) => orders.Act(new(InputKind.Aim, (int)id));
    void Move(Rect window, int x, int y) => orders.Act(new(InputKind.Move, window.X + x, window.Y + y));
    void Button(bool down, int which = 0) => orders.Act(new(InputKind.Button, which, Flag: down));
    bool IsActive(uint id) => Desk.GetForegroundWindow() == handles[id];
    const uint Low = 1, High = 2, Top = 3, Dialog = 4, Menu = 5;

    Check("the test windows are there", Until(() => Find("low") is not null && Find("high") is not null && Find("top") is not null, 5000));
    foreach (var (id, title) in new[] { (Low, "low"), (High, "high"), (Top, "top") }) handles[id] = Find(title)!.Value.Handle;
    Check("and one of them is always on top", Until(() => Desk.IsTopMost(handles[Top])));
    Rect low = Find("low")!.Value.Bounds;

    var clock = Stopwatch.StartNew();
    orders.Act(new(InputKind.Activate, (int)Low));
    Check($"a background program's order makes a window active ({clock.ElapsedMilliseconds} ms)", IsActive(Low));
    clock.Restart();
    orders.Act(new(InputKind.Activate, (int)High));
    Check($"and then another ({clock.ElapsedMilliseconds} ms)", IsActive(High));
    Check("without opening a menu on the way", !Heard("low menu") && !Heard("high menu"));

    // High is as big as low and right above it.
    Forget();
    Aim(Low);
    Move(low, 200, 150);
    Button(true);
    Button(false);
    Check("a click for a covered window reaches it, on the right spot", Until(() => Heard("low down 200 150")) && Presses() == 1);
    Check("and makes it active, as clicks do", Until(() => IsActive(Low)));

    orders.Act(new(InputKind.Activate, (int)High));
    Forget();
    Move(low, 210, 160);
    // Now and then the first turn since this program started reaches no window at all, though the right one is under the mouse.
    // Never seen with a later turn. The reason isn't known, so this says how many it took.
    int turns = 0;
    do orders.Act(new(InputKind.Wheel, -120)); while (++turns < 3 && !Until(() => Heard("low wheel -120"), 700));
    Check($"the wheel too, but that leaves the other one active ({turns - 1} turns lost)", Until(() => Heard("low wheel -120")) && IsActive(High));

    // Top covers the lower right corner, and is always on top.
    Rect top = Find("top")!.Value.Bounds;
    int tx = top.X - low.X + 20, ty = top.Y - low.Y + 60;
    orders.Act(new(InputKind.Activate, (int)High));
    Forget();
    Aim(Low);
    Move(low, tx, ty);
    Button(true);
    Button(false);
    Check("under one that is always on top as well", Until(() => Heard($"low down {tx} {ty}")) && Presses() == 1);
    Check("for which it has to be on top itself", Desk.IsTopMost(handles[Low]));
    Aim(High);
    Check("but no longer than it is used", Until(() => !Desk.IsTopMost(handles[Low])));

    orders.Act(new(InputKind.Activate, (int)Low));
    Forget();
    const int F24 = 0x87;
    orders.Act(new(InputKind.Key, F24, 0x76, true));
    orders.Act(new(InputKind.Key, F24, 0x76));
    Check("a key goes to the active one", Until(() => Heard($"low key {F24}")));

    Forget();
    Aim(Low);
    Move(low, 200, 12);
    Button(true);
    for (int i = 1; i <= 20; i++) { Move(low, 200 + i * 4, 12 + i * 2); Thread.Sleep(8); }
    Button(false);
    Check("dragged by its title bar, it goes exactly as far as the mouse", Until(() => Find("low")!.Value.Bounds == low with { X = low.X + 80, Y = low.Y + 40 }));
    orders.Act(new(InputKind.Place, (int)Low) { Bounds = low });
    Check("and back where it was by order", Find("low")!.Value.Bounds == low);

    // A real menu of Windows, opened by a right click.
    Forget();
    Move(low, 100, 100);
    Button(true, 1);
    Button(false, 1);
    LiveWindow? menu = null;
    Check("a right click opens a menu", Until(() => (menu = WindowList.Read(other.Id).FirstOrDefault(w => w.Kind == WindowKind.Popup)) is { Handle: not 0 }));
    Check("which is known as a menu, and whose it is", menu!.Value.Owner == handles[Low]);
    handles[Menu] = menu.Value.Handle;
    Aim(Menu);
    Move(menu.Value.Bounds, 30, menu.Value.Bounds.Height - 15);
    Button(true);
    Button(false);
    Check("a click on its last line picks that", Until(() => Heard("low picked 2")));

    // "low" opens a dialog that has to be answered first.
    other.StandardInput.WriteLine("ask");
    Check("a dialog comes up", Until(() => Find("question") is not null));
    handles[Dialog] = Find("question")!.Value.Handle;
    Check("and is known as one, and whose it is", Find("question") is { Kind: WindowKind.Dialog } q && q.Owner == handles[Low]);
    orders.Act(new(InputKind.Activate, (int)High));
    orders.Act(new(InputKind.Activate, (int)Low));
    Check("activating its window gets the dialog instead", IsActive(Dialog));
    Forget();
    orders.Act(new(InputKind.Close, (int)Low));
    Aim(Low);
    Move(low, 60, 320);
    Button(true);
    Button(false);
    Check("and that window can't be closed or clicked meanwhile, nor does anything else get the click", !Until(() => Find("low") is null || Presses() > 0, 500));
    orders.Act(new(InputKind.Close, (int)Dialog));
    Check("the dialog can", Until(() => Find("question") is null));

    orders.Act(new(InputKind.Minimise, (int)Low));
    Check("minimised", Find("low")?.State == WindowState.Minimised);
    orders.Act(new(InputKind.Activate, (int)Low));
    Check("and back, as the active one", IsActive(Low) && Find("low") is { State: WindowState.Normal } w && w.Bounds == low);
    orders.Act(new(InputKind.Close, (int)High));
    Check("closed", Until(() => Find("high") is null));
}
finally
{
    if (!other.HasExited) other.Kill();
    Desk.SetCursorPos(mouseBefore.X, mouseBefore.Y);
    if (activeBefore != 0)
        using (var last = new WindowOrders(_ => activeBefore, MouseAndKeyboard.Act)) last.Act(new(InputKind.Activate, 1));
}
Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} FAILED.");
return failures == 0 ? 0 : 1;

void Check(string what, bool ok)
{
    if (!ok) failures++;
    Console.WriteLine($"{(ok ? "ok    " : "FAILED")}  {what}");
    if (!ok) lock (heard) Console.WriteLine($"        heard: {string.Join(", ", heard)}");
}

static bool Until(Func<bool> condition, int ms = 2000)
{
    for (var clock = Stopwatch.StartNew(); !condition(); Thread.Sleep(5))
        if (clock.ElapsedMilliseconds > ms) return false;
    return true;
}

/// <summary>Bringing covered windows to the top, with a list in place of the mouse.</summary>
static class Raise
{
    public static int Run()
    {
        int failures = 0;
        using var low = new TestWindow("low", animate: false);
        using var high = new TestWindow("high", animate: false);
        using var top = new TestWindow("top", animate: false);
        using var tip = new TestWindow("tip", animate: false, menuLike: true, owner: high, clickThrough: true);
        TestWindow[] all = [low, high, top, tip];
        low.ShowAtTop(100, 100, 600, 400);
        high.ShowAtTop(100, 100, 600, 400);
        top.ShowAtTop(500, 350, 300, 200, always: true);
        tip.ShowAtTop(150, 150, 100, 40);
        // Windows' own way to ask this, WindowFromPoint, sees nothing in a hidden station.
        static nint At(int x, int y) => Native.ChildWindowFromPointEx(Native.GetDesktopWindow(), new() { X = x, Y = y }, 1 | 4 /* not hidden, not click-through */);
        if (At(300, 300) != high.Handle || At(600, 400) != top.Handle) { Console.WriteLine("Windows here can't be told apart by their place, so there is nothing to check."); return 3; }

        List<InputEvent> done = [];
        using var orders = new WindowOrders(id => id >= 1 && id <= all.Length ? all[id - 1].Handle : 0, done.Add, At);
        void Press(int id, int x, int y)
        {
            done.Clear();
            orders.Act(new(InputKind.Aim, id));
            orders.Act(new(InputKind.Move, x, y));
            orders.Act(new(InputKind.Button, 0, Flag: true));
        }
        void LetGo() => orders.Act(new(InputKind.Button, 0));
        bool Pressed() => done.Any(e => e is { Kind: InputKind.Button, Flag: true });

        Press(2, 300, 300);
        Check("a window that is on top is left as it is", Pressed() && At(300, 300) == high.Handle);
        LetGo();
        Press(1, 300, 300);
        Check("a covered one is on top by the time it is pressed", Pressed() && At(300, 300) == low.Handle);
        Check("and isn't always on top from then on", !Desk.IsTopMost(low.Handle));
        // The mouse is over another window now, but the button belongs to the one that was pressed.
        orders.Act(new(InputKind.Move, 750, 500));
        orders.Act(new(InputKind.Button, 1, Flag: true));
        Check("another button during a drag raises nothing", done.Any(e => e is { Kind: InputKind.Button, A: 1, Flag: true }) && !Desk.IsTopMost(low.Handle) && At(750, 500) == top.Handle);
        orders.Act(new(InputKind.Button, 1));
        LetGo();
        Check("and both come up again", done.Count(e => e is { Kind: InputKind.Button, Flag: false }) == 2);

        Press(1, 600, 400);
        Check("one covered by a window that is always on top gets there too", Pressed() && At(600, 400) == low.Handle && Desk.IsTopMost(low.Handle));
        LetGo();
        orders.Act(new(InputKind.ReleaseAll));
        Check("and is put back when the viewer leaves", Until(() => !Desk.IsTopMost(low.Handle)) && At(600, 400) == top.Handle);
        Press(3, 600, 400);
        LetGo();
        orders.Act(new(InputKind.Aim, 1));
        Check("one that is always on top by itself stays so", Pressed() && Desk.IsTopMost(top.Handle));

        // Both halves of raising a window are requests to its program, which may take its time over the first.
        Press(2, 300, 300);
        LetGo();
        low.Slow = true;
        Press(1, 600, 400);
        Thread.Sleep(200);
        Check("a slow program's window stays on top once it has been pressed", Pressed() && At(600, 400) == low.Handle && Desk.IsTopMost(low.Handle));
        LetGo();
        orders.Act(new(InputKind.ReleaseAll));
        Until(() => !Desk.IsTopMost(low.Handle));
        low.Slow = false;

        using (var question = new TestWindow("question", animate: false, owner: low) { Asks = low })
        {
            question.ShowAtTop(200, 200, 300, 150);
            Check("a window is used itself", WindowOrders.Usable(low.Handle) == low.Handle);
            low.Enabled = false;
            Check("while it waits for a dialog, that is used instead, even if it never was the active one", WindowOrders.Usable(low.Handle) == question.Handle);
        }
        Check("and once that is answered, the window again", WindowOrders.Usable(low.Handle) == low.Handle);

        Press(2, 300, 300);
        LetGo();
        Press(4, 170, 160);
        Check("a click on a tooltip that clicks fall through goes to its window", Pressed());
        LetGo();
        Press(1, 720, 520);
        Check("a place outside the window gets nothing", !Pressed());
        LetGo();
        Check("not even the button coming up", !done.Any(e => e.Kind == InputKind.Button));
        orders.Act(new(InputKind.ReleaseAll));
        done.Clear();
        orders.Act(new(InputKind.Aim, 1));
        orders.Act(new(InputKind.Move, 300, 300));
        orders.Act(new(InputKind.Wheel, 120));
        Check("the wheel gets to a covered window as well", done.Any(e => e.Kind == InputKind.Wheel) && At(300, 300) == low.Handle);
        Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} FAILED.");
        return failures == 0 ? 0 : 1;

        void Check(string what, bool ok)
        {
            if (!ok) failures++;
            Console.WriteLine($"{(ok ? "ok    " : "FAILED")}  {what}");
        }
        static bool Until(Func<bool> condition)
        {
            for (var clock = Stopwatch.StartNew(); !condition(); Thread.Sleep(5))
                if (clock.ElapsedMilliseconds > 2000) return false;
            return true;
        }
    }
}

/// <summary>The second program: its windows, which say on its output what they get.</summary>
static class SecondProgram
{
    public static int Run()
    {
        void Say(string what) { lock (Console.Out) { Console.WriteLine(what); Console.Out.Flush(); } }
        using var low = new TestWindow("low", animate: false, tell: Say);
        using var high = new TestWindow("high", animate: false, tell: Say);
        using var top = new TestWindow("top", animate: false, tell: Say);
        low.ShowAtTop(300, 250, 600, 400);
        high.ShowAtTop(300, 250, 600, 400);
        top.ShowAtTop(700, 500, 300, 200, always: true);
        TestWindow? question = null;
        while (Console.ReadLine() is { } order)             // ends with whoever started it
        {
            if (order != "ask") continue;
            question?.Dispose();
            question = new TestWindow("question", animate: false, owner: low, tell: Say) { Asks = low };
            low.Enabled = false;
            question.ShowAtTop(450, 350, 300, 150);
        }
        question?.Dispose();
        return 0;
    }
}

static class Desk
{
    /// <summary>Seconds since the mouse or keyboard was last used. Negative if Windows gives a time that makes no sense.</summary>
    public static int IdleSeconds()
    {
        var last = new LastInput { Size = 8 };
        return GetLastInputInfo(ref last) ? (Environment.TickCount - last.Time) / 1000 : -1;
    }

    public static bool IsTopMost(nint hwnd) => (Native.GetWindowLongW(hwnd, -20) & 8) != 0;

    struct LastInput { public int Size, Time; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput last);
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out Native.Point at);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
}
