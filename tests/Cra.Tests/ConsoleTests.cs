using System.Diagnostics;
using System.Text;
using Cra.Consoles;
using Cra.Core;

namespace Cra.Tests;

/// <summary>A console server of the tests' own. Real consoles, but none of them has a window.</summary>
public sealed class ServerFixture : IDisposable
{
    readonly CancellationTokenSource _stop = new();
    readonly ConsoleServer _server;
    readonly Task _running;

    public ServerFixture()
    {
        Environment.SetEnvironmentVariable("CRA_PIPE", $"cra-tests-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable("CRA_LEAK", "leaked");
        _server = new ConsoleServer(ConsoleWire.PipeName);
        _running = _server.RunAsync(_stop.Token);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _running.Wait(5000);
        _server.Dispose();
    }
}

public sealed class ConsoleTests(ServerFixture fixture) : IClassFixture<ServerFixture>
{
    readonly ServerFixture _ = fixture;
    static int _names;

    static async Task<(byte Status, string Text)> Ask(params string[] request)
    {
        await using var server = await ConsoleClient.ConnectAsync(null, 5000);
        return await ConsoleClient.AskAsync(server, request);
    }

    static async Task<string> Start(string program = "cmd.exe /q", int width = 100, int height = 25)
    {
        string name = $"t{Interlocked.Increment(ref _names)}";
        var (status, text) = await Ask("start", name, program, "", width.ToString(), height.ToString());
        Assert.True(status == ConsoleWire.Ok, text);
        return name;
    }

    static Task<(byte Status, string Text)> Wait(string name, string what, string text = "", int quiet = 300, int timeout = 15000) =>
        Ask("wait", name, what, text, quiet.ToString(), timeout.ToString());

    static async Task<string> Run(string name, string command, int history = 0)
    {
        Assert.Equal(ConsoleWire.Ok, (await Ask("type", name, command + "\r")).Status);
        Assert.Equal(ConsoleWire.Ok, (await Wait(name, "Done")).Status);
        return (await Ask("read", name, history.ToString())).Text;
    }

    [Fact]
    public async Task A_command_runs_and_its_output_can_be_read()
    {
        string name = await Start();
        await Wait(name, "Text", ">");
        string screen = await Run(name, "set /a 6*7 & echo  and caf\u00e9 \u6f22\u5b57");
        Assert.Contains("42 and caf\u00e9 \u6f22\u5b57", screen);
        Assert.Contains("nothing running", screen);
        await Ask("close", name);
    }

    [Fact]
    public async Task Every_line_that_scrolled_past_is_there_once_and_in_order()
    {
        string name = await Start();
        await Wait(name, "Text", ">");
        string text = await Run(name, "for /l %i in (1,1,400) do @echo line %i.", history: 1000);
        var lines = text.Split('\n').Where(l => l.StartsWith("line ")).ToArray();
        Assert.Equal(Enumerable.Range(1, 400).Select(i => $"line {i}."), lines);
        await Ask("close", name);
    }

    [Fact]
    public async Task A_running_program_is_seen_and_ctrl_c_stops_it()
    {
        string name = await Start();
        await Wait(name, "Text", ">");
        await Ask("type", name, "ping -n 60 127.0.0.1\r");
        Assert.Equal(ConsoleWire.Ok, (await Wait(name, "Text", "Reply from")).Status);
        Assert.Contains("running PING.EXE", (await Ask("read", name, "0")).Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ConsoleWire.TimedOut, (await Wait(name, "Done", timeout: 1500)).Status);
        await Ask("type", name, Keys.Parse("ctrl+c")!);
        Assert.Equal(ConsoleWire.Ok, (await Wait(name, "Done", timeout: 8000)).Status);
        await Ask("close", name);
    }

    [Fact]
    public async Task A_console_starts_clean_and_not_with_our_environment()
    {
        string name = await Start();
        await Wait(name, "Text", ">");
        Assert.Contains("[%CRA_LEAK%]", await Run(name, "echo [%CRA_LEAK%]"));
        await Ask("close", name);
    }

    [Fact]
    public async Task An_ended_program_keeps_its_screen_and_exit_code()
    {
        string name = await Start("cmd.exe /c echo last words & exit 7");
        Assert.Equal(ConsoleWire.Ok, (await Wait(name, "Exit")).Status);
        string text = (await Ask("read", name, "0")).Text;
        Assert.Contains("ended, exit code 7", text);
        Assert.Contains("last words", text);
        Assert.Equal(ConsoleWire.Failed, (await Ask("type", name, "x")).Status);
        await Ask("close", name);
        Assert.Equal(ConsoleWire.Failed, (await Ask("read", name, "0")).Status);
    }

    [Fact]
    public async Task Bad_requests_are_explained()
    {
        Assert.Contains("no console called", (await Ask("read", "nope", "0")).Text);
        Assert.Contains("name", (await Ask("start", "bad name;", "", "", "80", "25")).Text);
        Assert.Contains("Couldn't start", (await Ask("start", "missing", "no-such-program.exe", "", "80", "25")).Text);
        Assert.Equal(ConsoleWire.Failed, (await Ask("dance", await Start())).Status);
    }

    [Fact]
    public async Task Hanging_up_at_once_does_not_stop_the_server()
    {
        // "cra start" does this to see whether a server is there, and so does anyone who presses Ctrl+C early.
        for (int i = 0; i < 300; i++) await (await ConsoleClient.ConnectAsync(null, 5000)).DisposeAsync();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ => await (await ConsoleClient.ConnectAsync(null, 5000)).DisposeAsync()));
        Assert.Equal(ConsoleWire.Ok, (await Ask("list")).Status);
    }

    [Fact]
    public void Only_one_server_can_have_the_name() => Assert.Throws<IOException>(() => new ConsoleServer(ConsoleWire.PipeName));

    [Fact]
    public void Closing_ends_the_program()
    {
        var session = new ConsoleSession("x", "cmd.exe /q", null, 80, 25);
        using var process = Process.GetProcessById(session.ProcessId);
        session.Dispose();
        Assert.True(process.WaitForExit(1000));
    }

    /// <summary>A watcher that talks to the server directly and keeps its own copy of the screen.</summary>
    sealed class Watching : IAsyncDisposable
    {
        Stream _server = null!;
        Screen _screen = null!;
        Task _reading = null!;
        public string Title { get { lock (_screen) return _screen.Title; } }
        public string Text { get { lock (_screen) return string.Join('\n', _screen.Text()); } }

        public static async Task<Watching> Join(string name, int width, int height)
        {
            var w = new Watching { _server = await ConsoleClient.ConnectAsync(null, 5000), _screen = new Screen(width, height) };
            Assert.Equal(ConsoleWire.Ok, (await ConsoleClient.AskAsync(w._server, "watch", name, width.ToString(), height.ToString())).Status);
            w._reading = Task.Run(async () =>
            {
                while (true)
                {
                    byte[] m = await Wire.ReceiveAsync(w._server, ConsoleWire.MaxPiece, default);
                    if (m[0] == ConsoleWire.Output) lock (w._screen) w._screen.Feed(m.AsSpan(1));
                }
            });
            return w;
        }

        public Task Send(byte kind, params byte[] content) => Wire.SendAsync(_server, (byte[])[kind, .. content], default);

        public async Task Until(Func<Watching, bool> condition, string what)
        {
            for (var c = Stopwatch.StartNew(); c.ElapsedMilliseconds < 15000; await Task.Delay(10)) if (condition(this)) return;
            Assert.Fail($"{what} never happened. Title: {Title}\n{Text}");
        }

        public async ValueTask DisposeAsync()
        {
            await _server.DisposeAsync();
            try { await _reading; } catch { }
        }
    }

    [Fact]
    public async Task A_person_joins_late_types_holds_and_resizes()
    {
        string name = await Start();
        await Wait(name, "Text", ">");
        await Run(name, "echo before anyone watched");

        await using var person = await Watching.Join(name, 90, 20);
        await person.Until(p => p.Text.Contains("before anyone watched"), "Seeing what was there already");
        await person.Until(p => p.Title.Contains("echo before anyone watched"), "Seeing what a command typed last");

        await person.Send(ConsoleWire.Typed, "echo from a person\r"u8.ToArray());
        await person.Until(p => p.Text.Contains("\nfrom a person"), "The person's typing");
        Assert.DoesNotContain("from a person", (await Ask("typed", name)).Text);
        Assert.Contains("echo before anyone watched", (await Ask("typed", name)).Text);

        await person.Send(ConsoleWire.Hold);
        await person.Until(p => p.Title.Contains("HELD"), "Holding");
        var refused = await Ask("type", name, "echo sneaky\r");
        Assert.Equal(ConsoleWire.Failed, refused.Status);
        Assert.Contains("holding", refused.Text);
        await person.Send(ConsoleWire.Hold);
        await person.Until(p => !p.Title.Contains("HELD"), "Letting go");

        Assert.Contains("Columns:        90", await Run(name, "mode con"));
        await Wait(name, "Idle");
        await person.Until(p => p.Text == Ask("read", name, "0").Result.Text.Split('\n', 2)[1], "Both seeing the same screen");
        Assert.DoesNotContain("sneaky", person.Text);
        await Ask("close", name);
    }

    // ---- The real program, run the way people and commands run it

    static readonly string Cra = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Cra.Cli",
        "bin", new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net10.0-windows", "cra.exe"));

    static async Task<(int Code, string Output)> Command(string? ssh, params string[] args)
    {
        var start = new ProcessStartInfo(Cra) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (string a in args) start.ArgumentList.Add(a);
        if (ssh is not null) { start.Environment["CRA_SSH"] = ssh; start.Environment["CRA_TEST_EXE"] = Cra; }
        using var p = Process.Start(start)!;
        p.StandardInput.Close();
        var errors = p.StandardError.ReadToEndAsync();
        string output = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, output + await errors);
    }

    [Fact]
    public async Task The_command_line_works_from_start_to_close()
    {
        var started = await Command(null, "start", "cli", "--size", "100x25", "--", "cmd.exe", "/q");
        Assert.True(started.Code == 0, started.Output);
        Assert.Contains("watch cli", started.Output);
        Assert.Equal(0, (await Command(null, "wait", "cli", "--text", ">")).Code);

        var typed = await Command(null, "type", "cli", "set /a 6*7", "--enter", "--done");
        Assert.Equal(0, typed.Code);
        Assert.Contains("\n42", typed.Output);
        Assert.Equal(3, (await Command(null, "wait", "cli", "--text", "never appears", "--timeout", "1")).Code);
        Assert.Equal(2, (await Command(null, "type", "cli")).Code);
        Assert.Equal(2, (await Command(null, "key", "cli", "nonsense")).Code);
        Assert.Equal(1, (await Command(null, "read", "nobody")).Code);
        Assert.Contains("cli  100x25", (await Command(null, "list")).Output);
        Assert.Contains("set /a 6*7", (await Command(null, "typed", "cli")).Output);
        Assert.Equal(0, (await Command(null, "close", "cli")).Code);
    }

    [Fact]
    public async Task Another_computer_is_reached_through_ssh()
    {
        // Stands in for ssh: it ignores where to connect and runs the far end here.
        string folder = Directory.CreateTempSubdirectory("cra-test-").FullName;
        string ssh = Path.Combine(folder, "ssh.cmd"), broken = Path.Combine(folder, "broken.cmd");
        File.WriteAllText(ssh, "@\"%CRA_TEST_EXE%\" relay\r\n");
        File.WriteAllText(broken, "@echo Could not resolve hostname 1>&2\r\n@exit /b 255\r\n");
        try
        {
            string name = await Start();
            await Wait(name, "Text", ">");
            var typed = await Command(ssh, "--on", "me@far", "type", name, "echo over there caf\u00e9", "--enter", "--done");
            Assert.Equal(0, typed.Code);
            Assert.Contains("\nover there caf\u00e9", typed.Output);

            var failed = await Command(broken, "--on", "me@far", "list");
            Assert.Equal(1, failed.Code);
            Assert.Contains("Could not resolve hostname", failed.Output);
            Assert.Equal(1, (await Command(ssh, "--on", "-oProxyCommand=calc", "list")).Code);
            await Ask("close", name);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task The_watch_tab_shows_types_resizes_holds_and_leaves()
    {
        string name = await Start();
        await Wait(name, "Text", ">");
        await Run(name, "echo already here");

        // The tab is itself a pseudo console, so this is what Windows Terminal would be given to draw.
        var tab = new Screen(110, 28);
        // Consoles start with a clean environment, so the tests' server has to be named on the command line.
        using var pty = new Pty($"cmd.exe /c \"set CRA_PIPE={ConsoleWire.PipeName}&& \"{Cra}\" watch {name}\"", null, 110, 28, data => { lock (tab) tab.Feed(data); });
        string Text() { lock (tab) return string.Join('\n', tab.Text()); }
        string Title() { lock (tab) return tab.Title; }
        async Task Until(Func<bool> condition, string what)
        {
            for (var c = Stopwatch.StartNew(); c.ElapsedMilliseconds < 15000; await Task.Delay(10)) if (condition()) return;
            Assert.Fail($"{what} never happened. Title: {Title()}\n{Text()}");
        }

        await Until(() => Text().Contains("already here"), "Showing the console");
        pty.Write("echo typed in the tab\r"u8);
        await Until(() => Text().Contains("\ntyped in the tab"), "Typing");
        Assert.Contains("110x28", (await Ask("read", name, "0")).Text);

        lock (tab) tab.Resize(95, 22);
        pty.Resize(95, 22);
        for (var c = Stopwatch.StartNew(); c.ElapsedMilliseconds < 8000 && !(await Ask("read", name, "0")).Text.Contains("95x22"); await Task.Delay(20)) { }
        Assert.Contains("95x22", (await Ask("read", name, "0")).Text);

        pty.Write("\x1c"u8);
        await Until(() => Title().Contains("HELD"), "Holding");
        Assert.Equal(ConsoleWire.Failed, (await Ask("type", name, "x")).Status);
        pty.Write("\x1c"u8);
        await Until(() => !Title().Contains("HELD"), "Letting go");

        pty.Write("\x1d"u8);
        Assert.Equal(0, await pty.Exited.WaitAsync(TimeSpan.FromSeconds(10)));
        await Until(() => Text().Contains("It is still running."), "Saying goodbye");
        Assert.Contains("nobody watching", (await Ask("read", name, "0")).Text);
        await Ask("close", name);
    }
}
