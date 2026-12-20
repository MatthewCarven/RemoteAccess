using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Cra.Cli;
using Cra.Consoles;
using Cra.Core;

const string Help = """
    cra: consoles that stay open, shared between commands and people watching in a terminal tab.

      cra start NAME [-- PROGRAM ARGS]   open a console (PowerShell unless you say otherwise)
            --size 120x30   --in FOLDER   --tab (also open a Windows Terminal tab watching it,
            or go back to it if it is already open)
      cra watch NAME                     see it live in this tab, and type in it
      cra list                           every console and what it is doing

      cra read NAME [--lines N]          its screen as text, after N lines that scrolled off
      cra type NAME TEXT [--enter]       type into it. TEXT of - reads the text from standard input
      cra key NAME KEY...                press keys: enter, tab, esc, up, f5, ctrl+c, shift+tab ...
            --wait [MS]   then wait until it has been quiet for MS (500), and show the screen
            --done        the same, and wait for the command to finish too
            --timeout S   but no longer than S seconds (30)
      cra wait NAME --text T | --idle MS | --done | --exit   [--timeout S]
      cra typed NAME                     what commands have typed there
      cra close NAME                     end it

      cra serve                          run the server here. "cra start" does it for you when needed

    Put --on USER@COMPUTER first to do any of this on another computer through SSH.
    In a watch tab, Ctrl+] leaves and Ctrl+\ stops commands from typing until you press it again.
    Exit codes: 0 done, 1 failed, 2 wrong usage, 3 ran out of time.
    """;

Console.OutputEncoding = new UTF8Encoding(false);
string? on = null;
if (args is ["--on", var destination, ..]) (on, args) = (destination, args[2..]);
if (args.Length == 0 || args[0] is "--help" or "-h" or "/?" or "help") { Console.WriteLine(Help); return args.Length == 0 ? 2 : 0; }

try
{
    var a = new Arguments(args[1..]);
    switch (args[0])
    {
        case "serve": a.Only(null); return await ServeAsync();
        case "relay": await ConsoleClient.RelayAsync(); return 0;
        case "start": return await StartAsync(a);
        case "watch": return await Watch.RunAsync(on, a.Only("a console's name"));
        case "list": a.Only(null); return await AskAsync("list");
        case "read":
        {
            string lines = a.Number("--lines", 0);
            return await AskAsync("read", a.Only("a console's name"), lines);
        }
        case "typed" or "close": return await AskAsync(args[0], a.Only("a console's name"));
        case "wait": return await WaitAsync(a);
        case "type":
        {
            var waiting = Waiting.From(a);
            bool enter = a.Flag("--enter");
            var words = a.Rest();
            if (words.Count < 2 && !(enter && words.Count == 1)) throw new UsageException("cra type needs a console's name and some text.");
            string text = words.Count == 2 && words[1] == "-" ? await Console.In.ReadToEndAsync() : string.Join(' ', words.Skip(1));
            text = text.Replace("\r\n", "\r").Replace('\n', '\r');
            return await TypeAsync(words[0], enter ? text + "\r" : text, waiting);
        }
        case "key":
        {
            var waiting = Waiting.From(a);
            var words = a.Rest();
            if (words.Count < 2) throw new UsageException("cra key needs a console's name and at least one key.");
            var keys = words.Skip(1).Select(k => Keys.Parse(k) ?? throw new UsageException($"There is no key called \"{k}\"."));
            return await TypeAsync(words[0], string.Concat(keys), waiting);
        }
        default: throw new UsageException($"\"{args[0]}\" isn't something cra does.");
    }
}
catch (UsageException e) { Console.Error.WriteLine($"{e.Message} \"cra help\" explains it all."); return 2; }
catch (Exception e) when (e is IOException or ProtocolException or System.ComponentModel.Win32Exception) { Console.Error.WriteLine(e.Message); return 1; }

async Task<(byte Status, string Text)> RequestAsync(params string[] request)
{
    await using var server = await ConsoleClient.ConnectAsync(on);
    return await ConsoleClient.AskAsync(server, request);
}

async Task<int> AskAsync(params string[] request)
{
    var (status, text) = await RequestAsync(request);
    return Report(status, text);
}

static int Report(byte status, string text)
{
    if (text.Length > 0) (status == ConsoleWire.Failed ? Console.Error : Console.Out).WriteLine(text);
    return status switch { ConsoleWire.Ok => 0, ConsoleWire.TimedOut => 3, _ => 1 };
}

async Task<int> TypeAsync(string name, string text, Waiting? waiting)
{
    int typed = await AskAsync("type", name, text);
    if (typed != 0 || waiting is null) return typed;
    int waited = await AskAsync("wait", name, waiting.What, "", waiting.QuietMs, waiting.TimeoutMs);
    if (waited == 1) return waited;
    int read = await AskAsync("read", name, "0");
    if (waited == 3) Console.Error.WriteLine("Still going when the time ran out.");
    return waited != 0 ? waited : read;
}

async Task<int> WaitAsync(Arguments a)
{
    string? text = a.Value("--text");
    bool done = a.Flag("--done"), exit = a.Flag("--exit");
    string idle = a.Number("--idle", -1), timeout = a.Seconds("--timeout", 30);
    if ((text is null ? 0 : 1) + (done ? 1 : 0) + (exit ? 1 : 0) + (idle == "-1" ? 0 : 1) != 1)
        throw new UsageException("cra wait needs one of --text, --idle, --done or --exit.");
    int result = await AskAsync("wait", a.Only("a console's name"), text is not null ? "Text" : done ? "Done" : exit ? "Exit" : "Idle", text ?? "", idle == "-1" ? "500" : idle, timeout);
    if (result == 3) Console.Error.WriteLine("It didn't happen in time.");
    return result;
}

async Task<int> StartAsync(Arguments a)
{
    string size = a.Value("--size") ?? "120x30";
    bool tab = a.Flag("--tab");
    string? folder = a.Value("--in");
    string commandLine = string.Join(' ', a.AfterDashes.Select(Quote));
    string name = a.Only("a name for the console");
    if (size.Split('x') is not [var w, var h] || !int.TryParse(w, out _) || !int.TryParse(h, out _)) throw new UsageException("A size looks like 120x30.");
    if (tab && on is null && !File.Exists(Environment.ProcessPath)) throw new UsageException("--tab needs cra to be run as a program.");

    // A far computer's folders aren't ours, so only our own are filled in.
    if (on is null)
    {
        folder = Path.GetFullPath(folder ?? Environment.CurrentDirectory);
        await EnsureServerAsync();
    }
    var (status, text) = await RequestAsync("start", name, commandLine, folder ?? "", w, h);
    // With no program asked for, "start work --tab" also means "let me back in".
    if (status == ConsoleWire.Failed && tab && commandLine.Length == 0 && (await RequestAsync("read", name, "0")).Status == ConsoleWire.Ok)
        (status, text) = (ConsoleWire.Ok, $"\"{name}\" is already open, so this goes back to it.");
    int result = Report(status, text);
    if (result != 0) return result;

    string[] watch = [Environment.ProcessPath!, .. on is null ? Array.Empty<string>() : ["--on", on], "watch", name];
    if (tab)
    {
        // Terminal's other editions have names of their own, such as wtd.exe for a development build.
        var terminal = new ProcessStartInfo(Environment.GetEnvironmentVariable("CRA_TERMINAL") is { Length: > 0 } other ? other : "wt.exe") { UseShellExecute = false };
        foreach (string part in (string[])["-w", "0", "new-tab", "--title", name, .. watch]) terminal.ArgumentList.Add(part);
        Process.Start(terminal)?.Dispose();
    }
    else Console.WriteLine($"To watch it, in a terminal tab:  & {string.Join(' ', watch.Select(p => p.Contains(' ') ? $"\"{p}\"" : p))}");
    return 0;
}

static string Quote(string arg)
{
    if (arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || c == '"')) return arg;
    // The rules programs use to split a command line: backslashes count only in front of a quote.
    var s = new StringBuilder("\"");
    int slashes = 0;
    foreach (char c in arg)
    {
        if (c == '\\') { slashes++; continue; }
        s.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
        slashes = 0;
    }
    return s.Append('\\', slashes * 2).Append('"').ToString();
}

// The server runs in a minimised window of its own, so whoever is at the computer can see it is there, and
// closing that window ends every shared console.
static async Task EnsureServerAsync()
{
    try { await using var already = await ConsoleClient.ConnectAsync(null, 200); return; }
    catch (IOException) { }
    ServerWindow.Start($"\"{Environment.ProcessPath}\" serve");
    await using var started = await ConsoleClient.ConnectAsync(null, 8000);
}

static async Task<int> ServeAsync()
{
    using var server = new ConsoleServer(ConsoleWire.PipeName);
    // Selecting text in a console window freezes whoever writes to it. Only the log may wait for that, never the consoles.
    var lines = Channel.CreateUnbounded<string>();
    server.Log += line => lines.Writer.TryWrite($"{DateTime.Now:HH:mm:ss}  {line}");
    _ = Task.Run(async () => { await foreach (string line in lines.Reader.ReadAllAsync()) Console.WriteLine(line); });
    if (!Console.IsOutputRedirected) Console.Title = "cra: shared consoles (close this to end them all)";
    Console.WriteLine("Sharing consoles with this user's own programs. Close this window, or press Ctrl+C, to end them all.");
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    await server.RunAsync(stop.Token);
    return 0;
}

sealed class UsageException(string message) : Exception(message);

/// <summary>Options in any order, anything after -- kept aside.</summary>
sealed class Arguments
{
    readonly List<string> _left;
    public string[] AfterDashes { get; }

    public Arguments(string[] args)
    {
        int dashes = Array.IndexOf(args, "--");
        _left = [.. dashes < 0 ? args : args[..dashes]];
        AfterDashes = dashes < 0 ? [] : args[(dashes + 1)..];
    }

    public bool Flag(string name) => _left.Remove(name);

    public string? Value(string name)
    {
        int i = _left.IndexOf(name);
        if (i < 0) return null;
        if (i + 1 >= _left.Count) throw new UsageException($"{name} needs a value.");
        string value = _left[i + 1];
        _left.RemoveRange(i, 2);
        return value;
    }

    public string Number(string name, int missing)
    {
        string? value = Value(name);
        if (value is null) return missing.ToString();
        return int.TryParse(value, out int n) && n >= 0 ? n.ToString() : throw new UsageException($"{name} needs a number.");
    }

    public string Seconds(string name, int missing) => Math.Min(int.Parse(Number(name, missing)), 86_400) is var s ? (s * 1000).ToString() : "";

    /// <summary>--name with a number after it or not. Null when it isn't there.</summary>
    public string? MaybeNumber(string name, string missing)
    {
        int i = _left.IndexOf(name);
        if (i < 0) return null;
        bool given = i + 1 < _left.Count && int.TryParse(_left[i + 1], out _);
        return given ? Number(name, 0) : Flag(name) ? missing : null;
    }

    /// <summary>What isn't an option. Text that starts with -- goes after a separate --.</summary>
    public List<string> Rest()
    {
        if (_left.Find(x => x.StartsWith("--")) is { } unknown) throw new UsageException($"There is no option {unknown} here.");
        return [.. _left, .. AfterDashes];
    }

    public string Only(string? what)
    {
        if (_left.Find(x => x.StartsWith("--")) is { } unknown) throw new UsageException($"There is no option {unknown} here.");
        if (_left.Count != (what is null ? 0 : 1)) throw new UsageException(what is null ? "That takes nothing more." : $"That needs {what}, and nothing more.");
        return what is null ? "" : _left[0];
    }
}

sealed record Waiting(string What, string QuietMs, string TimeoutMs)
{
    public static Waiting? From(Arguments a)
    {
        string? quiet = a.MaybeNumber("--wait", "500");
        bool done = a.Flag("--done");
        string timeout = a.Seconds("--timeout", 30);
        return quiet is null && !done ? null : new(done ? "Done" : "Idle", quiet ?? "500", timeout);
    }
}

/// <summary>
/// Gets the server a minimised window without taking the keyboard from whoever is typing. Windows also keeps such a
/// window out of Windows Terminal, so closing Terminal doesn't end the consoles. Don't start it through conhost.exe:
/// that drops the request to open minimised, and the window takes focus.
/// </summary>
static unsafe class ServerWindow
{
    public static void Start(string commandLine)
    {
        var start = new StartupInfo { Size = sizeof(StartupInfo), Flags = 1 /* USESHOWWINDOW */, Show = 7 /* SHOWMINNOACTIVE */ };
        ProcessInfo info;
        fixed (char* line = commandLine + '\0')
            if (!CreateProcessW(null, line, 0, 0, false, 0x10 /* NEW_CONSOLE */, 0, null, in start, out info)) throw new System.ComponentModel.Win32Exception();
        CloseHandle(info.Process);
        CloseHandle(info.Thread);
    }

    struct StartupInfo
    {
        public int Size; public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags; public short Show, Reserved2; public nint Reserved3, Input, Output, Error;
    }
    struct ProcessInfo { public nint Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessW(string? application, char* commandLine, nint process, nint thread, bool inherit, uint flags, nint environment, string? folder, in StartupInfo start, out ProcessInfo info);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
}
