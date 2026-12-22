using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Cra.Core;

namespace Cra.Consoles;

/// <summary>
/// What the two ends say to each other. A request is a list of texts and the answer is a status byte and a text.
/// After a "watch" request both sides keep talking: output one way, typing and size changes the other.
/// </summary>
public static class ConsoleWire
{
    public const string Version = "1";
    public const int MaxRequest = 4 << 20, MaxAnswer = 64 << 20, MaxPiece = 8 << 20;
    public const byte Failed = 0, Ok = 1, TimedOut = 2;
    public const byte Output = 0, Ended = 1;                    // server to watcher
    public const byte Typed = 0, Resized = 1, Hold = 2;         // watcher to server

    /// <summary>One server per user. CRA_PIPE gives tests a server of their own.</summary>
    public static string PipeName => Environment.GetEnvironmentVariable("CRA_PIPE") is { Length: > 0 } name ? name : $"cra-consoles-{Environment.UserName}";

    /// <summary>
    /// Who owns the pipe and may open it: administrators when running as one, otherwise only this user. Windows' own
    /// choice of owner won't do, because Git Bash changes it for every program it starts. Those programs would be turned
    /// away, and a server they started as administrator would be open to programs that aren't.
    /// </summary>
    internal static SecurityIdentifier Keeper()
    {
        using var me = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator) ? new(WellKnownSidType.BuiltinAdministratorsSid, null) : me.User!;
    }

    public static byte[] Pack(params string[] parts)
    {
        var w = new ByteWriter();
        w.VarUInt((uint)parts.Length);
        foreach (string p in parts) w.Text(p);
        return w.Written.ToArray();
    }

    public static string[] Unpack(byte[] message)
    {
        var r = new ByteReader(message);
        var parts = new string[r.Count(64)];
        for (int i = 0; i < parts.Length; i++) parts[i] = r.Text(MaxRequest);
        return parts;
    }
}

/// <summary>
/// Keeps the shared consoles and answers requests for them. It listens on a named pipe that Windows opens only
/// to the same user at the same elevation, and never on the network. Reaching it from another computer goes
/// through SSH, which brings its own login and encryption.
/// </summary>
public sealed class ConsoleServer : IDisposable
{
    const int MaxConsoles = 32;
    static readonly TimeSpan ReadyQuiet = TimeSpan.FromMilliseconds(300), ReadyLimit = TimeSpan.FromSeconds(15);
    readonly string _pipe;
    readonly ConcurrentDictionary<string, ConsoleSession> _consoles = new(StringComparer.OrdinalIgnoreCase);
    NamedPipeServerStream _next;

    public event Action<string>? Log;

    /// <exception cref="IOException">A server is already running for this user.</exception>
    public ConsoleServer(string pipe)
    {
        _pipe = pipe;
        // Started by a program that ignores Ctrl+C, we would pass that on to every console. This undoes it.
        SetConsoleCtrlHandler(0, false);
        try { _next = Open(first: true); }
        catch (UnauthorizedAccessException) { throw new IOException("A console server is already running."); }
    }

    NamedPipeServerStream Open(bool first)
    {
        var keeper = ConsoleWire.Keeper();
        var security = new PipeSecurity();
        security.SetOwner(keeper);
        security.AddAccessRule(new PipeAccessRule(keeper, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(_pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : 0), 0, 0, security);
    }

    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            while (true)
            {
                bool there = true;
                try { await _next.WaitForConnectionAsync(stop); }
                catch (IOException) { there = false; }          // someone connected and hung up before we got to it
                var connected = _next;
                _next = Open(first: false);                     // before letting go of this one, so the name is always ours
                if (!there) { connected.Dispose(); continue; }
                _ = Task.Run(() => ServeAsync(connected, stop), CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        using (pipe)
            try
            {
                string[] request = ConsoleWire.Unpack(await Wire.ReceiveAsync(pipe, ConsoleWire.MaxRequest, stop));
                if (request.Length < 2 || request[0] != ConsoleWire.Version)
                {
                    await AnswerAsync(pipe, ConsoleWire.Failed, "This cra and the console server are different versions. Restart the server.", stop);
                    return;
                }
                if (request is [_, "watch", var name, var w, var h])
                {
                    if (Find(name) is { } console) await WatchAsync(pipe, console, int.Parse(w), int.Parse(h), stop);
                    else await AnswerAsync(pipe, ConsoleWire.Failed, Missing(name), stop);
                    return;
                }
                var (status, text) = await DoAsync(request[1], request[2..], stop);
                await AnswerAsync(pipe, status, text, stop);
            }
            catch (Exception e) when (e is IOException or ProtocolException or OperationCanceledException or FormatException or OverflowException)
            {
                // The other end went away, or isn't one of ours.
            }
    }

    static Task AnswerAsync(Stream pipe, byte status, string text, CancellationToken stop)
    {
        var w = new ByteWriter();
        w.Byte(status);
        w.Text(text);
        return Wire.SendAsync(pipe, w.Written.ToArray(), stop);
    }

    ConsoleSession? Find(string name) => _consoles.GetValueOrDefault(name);
    static string Missing(string name) => $"There is no console called \"{name}\". \"cra list\" shows the ones there are.";

    async Task<(byte, string)> DoAsync(string verb, string[] a, CancellationToken stop)
    {
        if (verb == "list")
            return (ConsoleWire.Ok, _consoles.IsEmpty ? "No consoles." : string.Join('\n', _consoles.Values.OrderBy(c => c.Name).Select(c => $"{c.Status()}  [{c.CommandLine}]")));
        if (verb == "start" && a.Length == 5)
        {
            var (status, text) = Start(a[0], a[1], a[2], int.Parse(a[3]), int.Parse(a[4]));
            // Answer once the program is ready for typing: a shell can take seconds to start on a slow computer, and
            // until it has drawn its prompt, "type --done" straight after would find it quiet and call it done.
            if (status == ConsoleWire.Ok && Find(a[0]) is { } started && !await started.WaitAsync(WaitFor.Ready, "", ReadyQuiet, ReadyLimit, stop))
                text += " It hasn't shown anything yet.";
            return (status, text);
        }

        if (a.Length == 0 || Find(a[0]) is not { } console) return (ConsoleWire.Failed, a.Length == 0 ? "Which console?" : Missing(a[0]));
        switch (verb)
        {
            case "read" when a.Length == 2:
                return (ConsoleWire.Ok, $"[{console.Status()}]\n{console.Read(Math.Max(0, int.Parse(a[1])))}");
            case "typed":
                return (ConsoleWire.Ok, console.Typed() is { Length: > 0 } typed ? typed : "No command has typed here.");
            case "type" when a.Length == 2:
                if (console.Ended) return (ConsoleWire.Failed, "The program in that console has ended.");
                if (!console.TypeFromCommand(a[1])) return (ConsoleWire.Failed, "A person is holding that console. Only they can let go, from their tab.");
                Log?.Invoke($"{console.Name}: a command typed {Keys.Describe(a[1])}");
                return (ConsoleWire.Ok, "");
            case "wait" when a.Length == 5 && Enum.TryParse(a[1], true, out WaitFor what):
                bool happened = await console.WaitAsync(what, a[2], TimeSpan.FromMilliseconds(int.Parse(a[3])), TimeSpan.FromMilliseconds(int.Parse(a[4])), stop);
                return (happened ? ConsoleWire.Ok : ConsoleWire.TimedOut, "");
            case "close":
                _consoles.TryRemove(console.Name, out _);
                await Task.Run(console.Dispose, CancellationToken.None);
                Log?.Invoke($"{console.Name}: closed");
                return (ConsoleWire.Ok, $"Closed \"{console.Name}\".");
        }
        return (ConsoleWire.Failed, $"The server doesn't know the request \"{verb}\".");
    }

    static string DefaultShell()
    {
        bool modern = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Any(folder =>
        {
            // File.Exists is false for a Store app's alias, so look the name up in the folder instead.
            try { return folder.Length > 0 && Directory.EnumerateFiles(folder, "pwsh.exe").Any(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        });
        return modern ? "pwsh.exe -NoLogo" : "powershell.exe -NoLogo";
    }

    readonly Lock _starting = new();
    (byte, string) Start(string name, string commandLine, string folder, int width, int height)
    {
        if (name.Length is 0 or > 40 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            return (ConsoleWire.Failed, "A console's name is 1 to 40 letters, digits, dots, dashes or underscores.");
        if (width is < 10 or > Screen.MaxSide || height is < 2 or > Screen.MaxSide) return (ConsoleWire.Failed, "That size isn't usable.");
        if (commandLine.Length == 0) commandLine = DefaultShell();
        lock (_starting)
        {
            // One whose program has ended is only kept so that its last words can be read.
            var old = Find(name);
            if (old is { Ended: false }) return (ConsoleWire.Failed, $"There is already a console called \"{name}\". \"cra watch {name}\" shows it.");
            if (old is null && _consoles.Count >= MaxConsoles) return (ConsoleWire.Failed, $"There are already {MaxConsoles} consoles. Close one first.");
            try { _consoles[name] = new ConsoleSession(name, commandLine, folder.Length > 0 ? folder : null, width, height); }
            catch (Exception e) when (e is Win32Exception or COMException) { return (ConsoleWire.Failed, $"Couldn't start {commandLine}: {e.Message}"); }
            old?.Dispose();
            Log?.Invoke($"{name}: started {commandLine}");
            return (ConsoleWire.Ok, old is null ? $"Started \"{name}\"." : $"Started \"{name}\" afresh. The last one had ended.");
        }
    }

    async Task WatchAsync(Stream pipe, ConsoleSession console, int width, int height, CancellationToken stop)
    {
        await AnswerAsync(pipe, ConsoleWire.Ok, "", stop);
        var watcher = console.Join(width, height);
        Log?.Invoke($"{console.Name}: someone is watching");
        using var left = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Task typing = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    byte[] message = await Wire.ReceiveAsync(pipe, ConsoleWire.MaxPiece, left.Token);
                    if (message.Length == 0) continue;
                    switch (message[0])
                    {
                        case ConsoleWire.Typed: console.TypeFromPerson(watcher, message.AsSpan(1)); break;
                        case ConsoleWire.Resized when message.Length == 5:
                            console.Resize(watcher, BitConverter.ToUInt16(message, 1), BitConverter.ToUInt16(message, 3)); break;
                        case ConsoleWire.Hold:
                            console.ToggleHold();
                            Log?.Invoke($"{console.Name}: {(console.Held ? "held" : "let go")} by a person");
                            break;
                    }
                }
            }
            finally { left.Cancel(); }
        }, CancellationToken.None);
        try
        {
            while (true)
            {
                var (output, ending) = await watcher.NextAsync(left.Token);
                if (output is null)
                {
                    await Wire.SendAsync(pipe, (byte[])[ConsoleWire.Ended, .. System.Text.Encoding.UTF8.GetBytes(ending!)], left.Token);
                    return;
                }
                await Wire.SendAsync(pipe, (byte[])[ConsoleWire.Output, .. output], left.Token);
            }
        }
        finally
        {
            console.Leave(watcher);
            left.Cancel();
            try { await typing; } catch { /* that is how it ends */ }
            Log?.Invoke($"{console.Name}: a watcher left");
        }
    }

    public void Dispose()
    {
        _next.Dispose();
        Parallel.ForEach(_consoles.Values, c => c.Dispose());
        _consoles.Clear();
    }

    [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(nint handler, bool add);
}
