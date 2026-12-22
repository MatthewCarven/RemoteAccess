using System.Diagnostics;
using System.Text;
using Cra.Core;

namespace Cra.Consoles;

/// <summary>Ready: the program has put something on the screen and then gone quiet, or it has ended.</summary>
public enum WaitFor { Idle, Done, Text, Exit, Ready }

/// <summary>One shared console: the program, its screen, and everyone watching it.</summary>
public sealed class ConsoleSession : IDisposable
{
    const int MaxTyped = 200;
    readonly Lock _gate = new();
    readonly Pty _pty;
    readonly Screen _screen;
    readonly ByteWriter _forward = new();
    readonly List<Watcher> _watchers = [];
    readonly Queue<string> _typed = [];
    long _lastOutput = Stopwatch.GetTimestamp();
    int? _exitCode;
    bool _held, _ended;
    string? _lastCommand;
    TaskCompletionSource _changed = New();

    public string Name { get; }
    public string CommandLine { get; }
    public int ProcessId => _pty.ProcessId;
    public bool Held { get { lock (_gate) return _held; } }
    public bool Ended { get { lock (_gate) return _exitCode is not null; } }

    public ConsoleSession(string name, string commandLine, string? folder, int width, int height)
    {
        (Name, CommandLine) = (name, commandLine);
        _screen = new Screen(width, height);
        _pty = new Pty(commandLine, folder, width, height, Output);
        _ = _pty.Exited.ContinueWith(t =>
        {
            lock (_gate)
            {
                _exitCode = t.Result;
                FinishIfOver();
            }
        }, TaskScheduler.Default);
    }

    static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    void Output(ReadOnlySpan<byte> data)
    {
        byte[]? replies = null;
        lock (_gate)
        {
            if (data.IsEmpty) { _ended = true; FinishIfOver(); return; }
            _forward.Clear();
            string title = _screen.Title;
            _screen.Feed(data, _forward);
            _lastOutput = Stopwatch.GetTimestamp();
            foreach (var w in _watchers)
                if (w.Follows) w.Send(_forward.Written); else w.Redraw();
            if (title != _screen.Title) Announce();
            if (_screen.Replies.Count > 0) { replies = [.. _screen.Replies]; _screen.Replies.Clear(); }
            Changed();
        }
        if (replies is not null) _pty.Write(replies);
    }

    // The exit code and the last output arrive separately, in either order.
    void FinishIfOver()
    {
        if (_ended && _exitCode is { } code)
            foreach (var w in _watchers) w.End($"The program ended with exit code {code}.");
        Changed();
    }

    void Changed()
    {
        _changed.TrySetResult();
        _changed = New();
    }

    // ---- For commands

    /// <summary>Types for a command. Refused while a person holds the console.</summary>
    public bool TypeFromCommand(string text)
    {
        lock (_gate)
        {
            if (_held) return false;
            string shown = Keys.Describe(text);
            _typed.Enqueue($"{DateTime.Now:HH:mm:ss}  {shown}");
            while (_typed.Count > MaxTyped) _typed.Dequeue();
            _lastCommand = shown.Length > 60 ? shown[..60] + "…" : shown;
            _lastOutput = Stopwatch.GetTimestamp();              // so that waiting for quiet starts from here
            Announce();
        }
        _pty.Write(Encoding.UTF8.GetBytes(text));
        return true;
    }

    /// <summary>What commands have typed, newest last. A watching person's own typing is never recorded.</summary>
    public string Typed() { lock (_gate) return string.Join('\n', _typed); }

    public string Status()
    {
        var programs = Ended ? [] : _pty.RunningPrograms();
        lock (_gate)
        {
            string state = _exitCode is { } code ? $"ended, exit code {code}" : programs.Count > 0 ? "running " + string.Join(", ", programs) : "nothing running";
            return $"{Name}  {_screen.Width}x{_screen.Height}  cursor {_screen.CursorX + 1},{_screen.CursorY + 1}  {state}"
                + (_screen.OnOtherScreen ? "  full-screen program" : "") + (_held ? "  HELD by a person" : "")
                + (_watchers.Count > 0 ? $"  {_watchers.Count} watching" : "  nobody watching");
        }
    }

    /// <summary>The visible text, after up to <paramref name="history"/> lines that have scrolled off.</summary>
    public string Read(int history)
    {
        lock (_gate) return string.Join('\n', _screen.History.TakeLast(history).Concat(_screen.Text()));
    }

    /// <returns>True when it happened, false when time ran out or the program ended first.</returns>
    public async Task<bool> WaitAsync(WaitFor what, string text, TimeSpan quiet, TimeSpan timeout, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Task changed;
            TimeSpan again = TimeSpan.FromSeconds(1);
            bool over;
            lock (_gate)
            {
                changed = _changed.Task;
                over = _exitCode is not null && _ended;
                if (what == WaitFor.Exit && over) return true;
                if (what == WaitFor.Text && string.Join('\n', _screen.Text()).Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
                if (what is WaitFor.Idle or WaitFor.Done or WaitFor.Ready)
                {
                    if (over) return true;
                    // A program that hasn't drawn anything yet may still be starting, however quiet it is.
                    if (what != WaitFor.Ready || _screen.Text().Any(row => !string.IsNullOrWhiteSpace(row)))
                        again = quiet - Stopwatch.GetElapsedTime(_lastOutput);
                }
            }
            if (what is WaitFor.Idle or WaitFor.Done or WaitFor.Ready && again <= TimeSpan.Zero)
            {
                if (what != WaitFor.Done || _pty.RunningPrograms().Count == 0) return true;
                again = TimeSpan.FromMilliseconds(100);
            }
            if (over || clock.Elapsed >= timeout) return false;
            var left = timeout - clock.Elapsed;
            if (again > left) again = left;
            await Task.WhenAny(changed, Task.Delay(again < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : again, stop));
            stop.ThrowIfCancellationRequested();
        }
    }

    // ---- For a person watching

    public Watcher Join(int width, int height)
    {
        lock (_gate)
        {
            var w = new Watcher(_gate, _screen, width, height);
            Use(w);
            Announce();
            if (_ended && _exitCode is { } code) w.End($"The program ended with exit code {code}.");
            return w;
        }
    }

    public void Leave(Watcher w)
    {
        lock (_gate)
        {
            _watchers.Remove(w);
            if (_watchers.Count > 0) Use(_watchers[^1]);
        }
    }

    public void TypeFromPerson(Watcher w, ReadOnlySpan<byte> typed)
    {
        lock (_gate) Use(w);
        _pty.Write(typed);
    }

    public void Resize(Watcher w, int width, int height)
    {
        lock (_gate)
        {
            (w.Width, w.Height) = (width, height);
            Use(w);
        }
    }

    // The console has one size, and takes it from whichever watcher joined, typed or changed size last. That one gets the
    // program's output as it is. In a terminal of any other size it would land in the wrong places (Windows redraws every
    // row after a change of size, which scrolls a shorter terminal), so the others get pictures of the part that fits.
    void Use(Watcher used)
    {
        _watchers.Remove(used);
        _watchers.Add(used);
        long scrolled = _screen.Scrolled;
        ResizeLocked(used.Width, used.Height);
        foreach (var w in _watchers)
        {
            bool fits = w.Width == _screen.Width && w.Height == _screen.Height;
            if (fits && !w.Follows) w.Follow();
            else if (!fits && !w.ShowsPart) w.ShowPart(scrolled);
        }
    }

    void ResizeLocked(int width, int height)
    {
        width = Math.Clamp(width, 10, Screen.MaxSide);
        height = Math.Clamp(height, 2, Screen.MaxSide);
        if (width == _screen.Width && height == _screen.Height) return;
        _screen.Resize(width, height);
        _pty.Resize(width, height);
    }

    /// <summary>Only a watching person can do this. Commands have no way to let go of a held console.</summary>
    public void ToggleHold()
    {
        lock (_gate)
        {
            _held = !_held;
            Announce();
        }
    }

    // The tab's title says who typed last, so nothing a command types goes unseen even if the program doesn't echo it.
    // A tab shows about 25 letters of it, so what matters comes first.
    void Announce()
    {
        string title = _held ? $"{Name}: Claude can't type" : _lastCommand is not null ? $"{Name}: Claude typed {_lastCommand}"
            : Shorter(_screen.Title) is { Length: > 0 } theirs ? $"{Name}: {theirs}" : Name;
        byte[] bytes = Encoding.UTF8.GetBytes($"\x1b]2;{title}\x07");
        foreach (var w in _watchers) w.Send(bytes);
    }

    /// <summary>"Administrator: C:\Program Files\PowerShell\7\pwsh.exe" is what Windows calls a console, and a tab has no room for it.</summary>
    public static string Shorter(string title)
    {
        const string Elevated = "Administrator: ";
        if (title.StartsWith(Elevated, StringComparison.Ordinal)) title = title[Elevated.Length..];
        int end = title.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return end > 0 && Path.IsPathFullyQualified(title) ? title[(title.LastIndexOf('\\', end) + 1)..end] + title[(end + 4)..] : title;
    }

    public void Dispose()
    {
        _pty.Dispose();
        lock (_gate) foreach (var w in _watchers) w.End("The console was closed.");
    }
}

/// <summary>
/// Output waiting to go to one watching terminal. One of the console's own size follows the program's output. Any other
/// shows part of the screen, painted for it on its other screen so that its own history stays as it was.
/// The session's lock guards everything here, and is held by whoever calls the internal methods.
/// </summary>
public sealed class Watcher
{
    const int MaxWaiting = 4 << 20;
    static readonly TimeSpan BetweenPaints = TimeSpan.FromMilliseconds(30);
    // What the program may have switched on goes off again. Painting switches on what it needs.
    const string Plain = "\x1b[r\x1b[0m\x1b[?7h\x1b[?1l\x1b[?9001l\x1b[?1000l\x1b[?1002l\x1b[?1003l\x1b[?1004l\x1b[?1005l\x1b[?1006l\x1b[?2004l";
    const string OwnScreen = "\x1b[?1049l" + Plain, PartScreen = "\x1b[?1049h" + Plain + "\x1b[H\x1b[J";

    readonly Lock _gate;
    readonly Screen _screen;
    readonly Queue<byte[]> _queue = [];
    readonly SemaphoreSlim _ready = new(0);
    int _waiting;
    long _scrolled, _lastPaint;
    PartShown? _part;
    bool _redraw;
    string? _ending;

    internal int Width, Height;
    internal bool Follows { get; private set; }
    internal bool ShowsPart => _part is { } p && p.Width == Width && p.Height == Height;

    internal Watcher(Lock gate, Screen screen, int width, int height) => (_gate, _screen, Width, Height) = (gate, screen, width, height);

    /// <summary>Lines it hasn't seen go up into the terminal's own history first, then comes the screen as it is now.</summary>
    internal void Follow()
    {
        (Follows, _part, _redraw) = (true, null, false);
        int missed = (int)Math.Min(_screen.Scrolled - _scrolled, _screen.History.Count);
        var start = new StringBuilder(OwnScreen + "\x1b[H\x1b[J");
        foreach (string line in _screen.History.TakeLast(missed)) start.Append(line).Append("\r\n");
        if (missed > 0) start.Insert(start.Length, "\r\n", _screen.Height - 1);
        Add([.. Encoding.UTF8.GetBytes(start.ToString()), .. Repaint()]);
    }

    /// <param name="scrolled">How many lines had scrolled off when it last followed.</param>
    internal void ShowPart(long scrolled)
    {
        if (Follows) _scrolled = scrolled;
        Follows = false;
        _part = new PartShown(Math.Clamp(Width, 1, Screen.MaxSide), Math.Clamp(Height, 1, Screen.MaxSide));
        Add(Encoding.UTF8.GetBytes(PartScreen));
        Redraw();
    }

    internal void Redraw()
    {
        if (_redraw) return;
        _redraw = true;
        _ready.Release();
    }

    /// <summary>Every piece ends between sequences.</summary>
    internal void Send(ReadOnlySpan<byte> output)
    {
        if (output.IsEmpty) return;
        if (_waiting + output.Length <= MaxWaiting) { Add(output.ToArray()); return; }
        // It can't keep up. Skip to how the screen looks now; the screen already has this piece.
        _queue.Clear();
        _waiting = 0;
        if (Follows) Add([.. Encoding.UTF8.GetBytes(OwnScreen), .. Repaint()]);
        else ShowPart(_scrolled);
    }

    void Add(byte[] piece)
    {
        _queue.Enqueue(piece);
        _waiting += piece.Length;
        _ready.Release();
    }

    byte[] Repaint()
    {
        var paint = new ByteWriter();
        _screen.Paint(paint);
        return paint.Written.ToArray();
    }

    internal void End(string why)
    {
        _ending ??= why;
        _ready.Release();
    }

    /// <summary>The next output, or the reason there will be no more.</summary>
    public async Task<(byte[]? Output, string? Ending)> NextAsync(CancellationToken stop)
    {
        while (true)
        {
            var tooSoon = TimeSpan.Zero;
            lock (_gate)
            {
                if (_queue.TryDequeue(out var piece)) { _waiting -= piece.Length; return (piece, null); }
                if (_redraw)
                {
                    tooSoon = BetweenPaints - Stopwatch.GetElapsedTime(_lastPaint);
                    if (tooSoon <= TimeSpan.Zero || _ending is not null)
                    {
                        (_redraw, _lastPaint, tooSoon) = (false, Stopwatch.GetTimestamp(), TimeSpan.Zero);
                        var paint = new ByteWriter();
                        _screen.PaintPart(paint, _part!);
                        if (paint.Length > 0) return (paint.Written.ToArray(), null);
                    }
                }
                if (_ending is not null) return (null, _ending);
            }
            if (tooSoon > TimeSpan.Zero) await Task.Delay(tooSoon, stop); else await _ready.WaitAsync(stop);
        }
    }
}
