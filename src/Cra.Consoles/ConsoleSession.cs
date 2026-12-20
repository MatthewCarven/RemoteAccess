using System.Diagnostics;
using System.Text;
using Cra.Core;

namespace Cra.Consoles;

public enum WaitFor { Idle, Done, Text, Exit }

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
            foreach (var w in _watchers) w.Send(_forward.Written);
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
                if (what is WaitFor.Idle or WaitFor.Done)
                {
                    if (over) return true;
                    again = quiet - Stopwatch.GetElapsedTime(_lastOutput);
                }
            }
            if (what is WaitFor.Idle or WaitFor.Done && again <= TimeSpan.Zero)
            {
                if (what == WaitFor.Idle || _pty.RunningPrograms().Count == 0) return true;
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
            var w = new Watcher(Repaint);
            ResizeLocked(width, height);
            // Older lines first, pushed up into the terminal's own scroll-back, then the screen as it is now.
            var start = new StringBuilder("\x1b[2J\x1b[H");
            foreach (string line in _screen.History) start.Append(line).Append("\r\n");
            if (_screen.History.Count > 0) start.Insert(start.Length, "\r\n", _screen.Height);
            w.Send(Encoding.UTF8.GetBytes(start.ToString()));
            w.Send(Repaint());
            _watchers.Add(w);
            Announce();
            if (_ended && _exitCode is { } code) w.End($"The program ended with exit code {code}.");
            return w;
        }
    }

    byte[] Repaint()
    {
        var paint = new ByteWriter();
        _screen.Paint(paint);
        return paint.Written.ToArray();
    }

    public void Leave(Watcher w) { lock (_gate) _watchers.Remove(w); }
    public void TypeFromPerson(ReadOnlySpan<byte> typed) => _pty.Write(typed);

    /// <summary>The console takes the size of whichever watcher changed size last.</summary>
    public void Resize(int width, int height) { lock (_gate) ResizeLocked(width, height); }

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
        string title = _held ? $"{Name}: Claude can't type" : _lastCommand is null ? $"{Name}: {_screen.Title}" : $"{Name}: Claude typed {_lastCommand}";
        byte[] bytes = Encoding.UTF8.GetBytes($"\x1b]2;{title}\x07");
        foreach (var w in _watchers) w.Send(bytes);
    }

    public void Dispose()
    {
        _pty.Dispose();
        lock (_gate) foreach (var w in _watchers) w.End("The console was closed.");
    }
}

/// <summary>Output waiting to go to one watching terminal.</summary>
public sealed class Watcher(Func<byte[]> repaint)
{
    const int MaxWaiting = 4 << 20;
    readonly Queue<byte[]> _queue = [];
    readonly SemaphoreSlim _ready = new(0);
    int _waiting;
    string? _ending;

    /// <summary>Called with the session locked. Every piece ends between sequences.</summary>
    internal void Send(ReadOnlySpan<byte> output)
    {
        if (output.IsEmpty) return;
        lock (_queue)
        {
            byte[] piece = output.ToArray();
            if (_waiting + piece.Length > MaxWaiting)
            {
                // It can't keep up. Skip to how the screen looks now; the screen already has this piece.
                _queue.Clear();
                _waiting = 0;
                piece = [.. "\x1b[?1049l"u8, .. repaint()];
            }
            _queue.Enqueue(piece);
            _waiting += piece.Length;
        }
        _ready.Release();
    }

    internal void End(string why)
    {
        lock (_queue) _ending ??= why;
        _ready.Release();
    }

    /// <summary>The next output, or the reason there will be no more.</summary>
    public async Task<(byte[]? Output, string? Ending)> NextAsync(CancellationToken stop)
    {
        while (true)
        {
            lock (_queue)
            {
                if (_queue.TryDequeue(out var piece)) { _waiting -= piece.Length; return (piece, null); }
                if (_ending is not null) return (null, _ending);
            }
            await _ready.WaitAsync(stop);
        }
    }
}
