using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Cra.Consoles;
using Cra.Core;
using Microsoft.Win32.SafeHandles;

namespace Cra.Tests;

/// <summary>A console server of the tests' own. Real consoles, but none of them has a window.</summary>
public sealed class ServerFixture : IDisposable
{
    readonly CancellationTokenSource _stop = new();
    readonly ConsoleServer _server;
    readonly Task _running;
    readonly string _folder = Directory.CreateTempSubdirectory("cra-tests-").FullName;

    /// <summary>What Windows Terminal would have been asked to open. No test may open a real tab.</summary>
    public string Tabs => Path.Combine(_folder, "tabs.txt");

    public ServerFixture()
    {
        string terminal = Path.Combine(_folder, "terminal.cmd");
        File.WriteAllText(terminal, "@echo %*>> \"%~dp0tabs.txt\"\r\n");
        Environment.SetEnvironmentVariable("CRA_TERMINAL", terminal);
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
        Directory.Delete(_folder, true);
    }
}

public sealed class ConsoleTests(ServerFixture fixture) : IClassFixture<ServerFixture>
{
    static int _names;

    static async Task<(byte Status, string Text)> Ask(params string[] request)
    {
        await using var server = await ConsoleClient.ConnectAsync(null, 5000);
        return await ConsoleClient.AskAsync(server, request);
    }

    static async Task<string> Start(string program = "cmd.exe /q", int width = 100, int height = 25, string folder = "")
    {
        string name = $"t{Interlocked.Increment(ref _names)}";
        var (status, text) = await Ask("start", name, program, folder, width.ToString(), height.ToString());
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
    public async Task Programs_are_let_in_whichever_shell_started_them()
    {
        foreach (var owner in Owners())
        {
            using var shell = StartedWithOwner(owner);
            Assert.Equal(ConsoleWire.Ok, (await WindowsIdentity.RunImpersonatedAsync(shell, () => Ask("list"))).Status);
        }
    }

    [Fact]
    public async Task A_server_is_open_to_the_same_people_whichever_shell_started_it()
    {
        // As administrator that means administrators only, or the user's ordinary programs could type into its consoles.
        var expected = Owners().Last();
        foreach (var owner in Owners())
        {
            using var shell = StartedWithOwner(owner);
            string name = $"cra-tests-{Guid.NewGuid():N}";
            using var server = WindowsIdentity.RunImpersonated(shell, () => new ConsoleServer(name));
            await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000);

            var security = pipe.GetAccessControl();
            Assert.Equal(expected, security.GetOwner(typeof(SecurityIdentifier)));
            var rule = Assert.Single(security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>());
            Assert.Equal((expected, AccessControlType.Allow), (rule.IdentityReference, rule.AccessControlType));
        }
    }

    /// <summary>
    /// Who owns the things a program creates. Windows picks the Administrators group for an administrator, but Git Bash
    /// changes that to the user for every program it starts. Not an administrator: there is only the user.
    /// </summary>
    static SecurityIdentifier[] Owners()
    {
        using var me = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator) ? [me.User!, new(WellKnownSidType.BuiltinAdministratorsSid, null)] : [me.User!];
    }

    static SafeAccessTokenHandle StartedWithOwner(SecurityIdentifier owner)
    {
        const uint Duplicate = 0x2, Query = 0x8, AllAccess = 0xF01FF;
        byte[] sid = new byte[owner.BinaryLength];
        owner.GetBinaryForm(sid, 0);
        Assert.True(OpenProcessToken(Process.GetCurrentProcess().Handle, Duplicate | Query, out var mine));
        using (mine)
        {
            Assert.True(DuplicateTokenEx(mine, AllAccess, 0, 2 /* impersonation level */, 2 /* impersonation token */, out var copy));
            var pinned = GCHandle.Alloc(sid, GCHandleType.Pinned);
            try { Assert.True(SetTokenInformation(copy, 4 /* TokenOwner */, pinned.AddrOfPinnedObject(), nint.Size), Marshal.GetLastPInvokeErrorMessage()); }
            finally { pinned.Free(); }
            return copy;
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, nint attributes, int level, int type, out SafeAccessTokenHandle copy);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetTokenInformation(SafeAccessTokenHandle token, int what, in nint sid, int size);

    [Fact]
    public async Task Start_answers_once_a_slow_program_is_ready_for_typing()
    {
        // Like pwsh on a slow computer: seconds of nothing, then a prompt. Typing straight after starting used to
        // find it quiet with nothing running, so "done" came back at once with an empty screen.
        var clock = Stopwatch.StartNew();
        string name = await Start("powershell.exe -NoLogo -NoProfile -NoExit -Command Start-Sleep -Milliseconds 2500");
        Assert.True(clock.ElapsedMilliseconds >= 2500, $"answered after {clock.ElapsedMilliseconds} ms");
        Assert.Contains("ready at last", await Run(name, "Write-Output ('ready' + ' at last')"));
        await Ask("close", name);
    }

    [Fact]
    public async Task A_name_can_be_used_again_once_its_program_has_ended()
    {
        string name = await Start("cmd.exe /c echo the first one");
        Assert.Equal(ConsoleWire.Ok, (await Wait(name, "Exit")).Status);
        var again = await Ask("start", name, "cmd.exe /q", "", "80", "25");
        Assert.True(again.Status == ConsoleWire.Ok, again.Text);
        Assert.Contains("had ended", again.Text);
        Assert.DoesNotContain("the first one", await Run(name, "echo the second one"));

        var running = await Ask("start", name, "cmd.exe /q", "", "80", "25");
        Assert.Equal(ConsoleWire.Failed, running.Status);
        Assert.Contains($"cra watch {name}", running.Text);
        await Ask("close", name);
    }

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
        public string[] History { get { lock (_screen) return [.. _screen.History]; } }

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
        await person.Until(p => p.Title.Contains("Claude can't type"), "Holding");
        var refused = await Ask("type", name, "echo sneaky\r");
        Assert.Equal(ConsoleWire.Failed, refused.Status);
        Assert.Contains("holding", refused.Text);
        await person.Send(ConsoleWire.Hold);
        await person.Until(p => !p.Title.Contains("Claude can't type"), "Letting go");

        Assert.Contains("Columns:        90", await Run(name, "mode con"));
        await Wait(name, "Idle");
        await person.Until(p => p.Text == Ask("read", name, "0").Result.Text.Split('\n', 2)[1], "Both seeing the same screen");
        Assert.DoesNotContain("sneaky", person.Text);
        await Ask("close", name);
    }

    [Fact]
    public async Task Watchers_of_different_sizes_all_see_it_right()
    {
        string name = await Start(folder: @"C:\");              // a prompt that fits in the small one
        await Wait(name, "Text", ">");
        async Task<string> Truth() => (await Ask("read", name, "0")).Text.Split('\n', 2)[1];
        async Task Size(string size) => Assert.Contains($"{name}  {size} ", (await Ask("read", name, "0")).Text);

        await using var small = await Watching.Join(name, 70, 12);
        await Run(name, "echo both of us");
        await small.Until(p => p.Text.Contains("\nboth of us"), "Watching alone");
        var big = await Watching.Join(name, 160, 40);
        await Size("160x40");
        // Windows redraws all 40 rows now. Sent as it is, that would scroll everything out of the small one.
        await Wait(name, "Idle", quiet: 500);
        await big.Send(ConsoleWire.Typed, "echo from the big one\r"u8.ToArray());
        await Wait(name, "Text", "\nfrom the big one");
        await Wait(name, "Idle");
        string truth = await Truth();
        await big.Until(p => p.Text == truth, "The big one being right");
        await small.Until(p => p.Text == truth, "The small one being right");

        // More than the small one has room for: it shows the end.
        await Run(name, "for /l %i in (1,1,60) do @echo line %i.");
        truth = await Truth();
        await big.Until(p => p.Text == truth, "The big one after scrolling");
        await small.Until(p => p.Text == string.Join('\n', truth.Split('\n')[^12..]), "The small one showing the end");

        // Typing in the small one makes the console its size, and it gets the lines it missed, once each.
        await small.Send(ConsoleWire.Typed, "echo from the small one\r"u8.ToArray());
        await Wait(name, "Text", "\nfrom the small one");
        await Wait(name, "Idle");
        await Size("70x12");
        truth = await Truth();
        await small.Until(p => p.Text == truth, "The small one after typing");
        await big.Until(p => p.Text == truth, "The big one while the console is small");
        Assert.Equal(Enumerable.Range(1, 60).Select(i => $"line {i}."), small.History.Concat(small.Text.Split('\n')).Where(l => l.StartsWith("line ")));

        // When the small one goes, the console grows back.
        await small.DisposeAsync();
        for (var c = Stopwatch.StartNew(); c.ElapsedMilliseconds < 5000 && !(await Ask("read", name, "0")).Text.Contains("160x40"); await Task.Delay(20)) { }
        await Size("160x40");
        await big.DisposeAsync();
        await Ask("close", name);
    }

    [Theory]
    [InlineData(@"Administrator: C:\Program Files\PowerShell\7\pwsh.exe", "pwsh")]
    [InlineData(@"C:\Windows\System32\cmd.exe - ping -t here", "cmd - ping -t here")]
    [InlineData("Administrator: my own title", "my own title")]
    [InlineData("about setup.exe", "about setup.exe")]
    [InlineData("", "")]
    public void Long_titles_are_cut_to_what_matters(string title, string shorter) => Assert.Equal(shorter, ConsoleSession.Shorter(title));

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
    public async Task Starting_with_a_tab_again_goes_back_to_the_same_console()
    {
        string[] Tabs() => File.Exists(fixture.Tabs) ? [.. File.ReadAllLines(fixture.Tabs).Where(l => l.Contains("watch back"))] : [];
        async Task Opened(int count)
        {
            for (var c = Stopwatch.StartNew(); c.ElapsedMilliseconds < 10000 && Tabs().Length < count; await Task.Delay(20)) { }
            Assert.Equal(count, Tabs().Length);
        }

        Assert.Equal(0, (await Command(null, "start", "back", "--tab", "--", "cmd.exe", "/q")).Code);
        await Opened(1);
        await Run("back", "echo still me");

        var again = await Command(null, "start", "back", "--tab");
        Assert.True(again.Code == 0, again.Output);
        Assert.Contains("already open", again.Output);
        await Opened(2);
        Assert.Contains("still me", (await Ask("read", "back", "0")).Text);

        // Asking for a program, or for no tab, means a new console was wanted.
        Assert.Equal(1, (await Command(null, "start", "back", "--tab", "--", "cmd.exe", "/q")).Code);
        Assert.Equal(1, (await Command(null, "start", "back")).Code);
        Assert.Equal(2, Tabs().Length);
        await Ask("close", "back");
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
        await Until(() => Title().Contains("Claude can't type"), "Holding");
        Assert.Equal(ConsoleWire.Failed, (await Ask("type", name, "x")).Status);
        pty.Write("\x1c"u8);
        await Until(() => !Title().Contains("Claude can't type"), "Letting go");

        pty.Write("\x1d"u8);
        Assert.Equal(0, await pty.Exited.WaitAsync(TimeSpan.FromSeconds(10)));
        await Until(() => Text().Contains("It is still running."), "Saying goodbye");
        Assert.Contains("nobody watching", (await Ask("read", name, "0")).Text);
        await Ask("close", name);
    }
}
