using System.Diagnostics;
using System.Security.Cryptography;
using Cra.Core;
using Cra.Host;

const string Help = """
    cra-host [--port N] [--pid N] [--limit MB]
      --port N     listen on this port (default 47800), on this computer only
      --pid N      share only the windows of one process
      --limit MB   send at most this many megabytes a second
    cra-host --behind-ssh [--limit MB] [--view-only]
      for viewers on other computers, who come in through SSH. They can use the mouse and
      keyboard, and copy and paste text, unless --view-only. Sends at most 6 MB a second
      unless told otherwise, and ends 15 seconds after the last viewer has left
    cra-host relay
      what "cra-view --on" runs through SSH. It has the host started by the scheduled task
      "cra shared windows" when it isn't running
    A viewer on this same computer can only look. Press Ctrl+C to stop sharing.
    """;
string keyFile = Path.Combine(AppContext.BaseDirectory, "cra-host.key");

if (args is ["relay"])
{
    try
    {
        using Stream input = Console.OpenStandardInput(), output = Console.OpenStandardOutput();
        await HostRelay.RunAsync(keyFile, StartHost, input, output, default);
        return 0;
    }
    catch (Exception e) when (e is IOException or ProtocolException or System.ComponentModel.Win32Exception) { Console.Error.WriteLine(e.Message); return 1; }
}

int port = Wire.DefaultPort, limit = 0;
int? onlyProcess = null;
bool behindSsh = args.Contains("--behind-ssh"), control = behindSsh && !args.Contains("--view-only");
if (behindSsh) (port, limit) = (0, 6);
for (int i = 0; i < args.Length; i++)
{
    if (args[i] is "--behind-ssh" or "--view-only") { }
    else if (args[i] == "--port" && !behindSsh && i + 1 < args.Length && int.TryParse(args[++i], out int p)) port = p;
    else if (args[i] == "--pid" && i + 1 < args.Length && int.TryParse(args[++i], out int pid)) onlyProcess = pid;
    else if (args[i] == "--limit" && i + 1 < args.Length && int.TryParse(args[++i], out int mb) && mb is > 0 and <= 1000) limit = mb;
    else
    {
        Console.WriteLine(Help);
        return args[i] is "--help" or "-h" or "/?" ? 0 : 2;
    }
}

byte[] token = RandomNumberGenerator.GetBytes(Wire.TokenBytes);
var server = new HostServer(port, token, separate =>
{
    var engine = new HostEngine(onlyProcess, control, separate);
    return (engine.Tick, engine.Act, engine);
}) { Limit = limit * 1_000_000, LeaveAfter = behindSsh ? TimeSpan.FromSeconds(15) : null };
server.Log += line => Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {line}");
try { server.Listen(); }
catch (System.Net.Sockets.SocketException e) { Console.WriteLine($"Can't listen on port {port}: {e.Message}"); return 1; }

if (!Console.IsOutputRedirected) Console.Title = control ? "cra: a viewer can see and use this desktop (close this to stop)" : "cra: a viewer can see this desktop (close this to stop)";
Console.WriteLine(onlyProcess is null ? "Sharing every open window on this desktop." : $"Sharing the windows of process {onlyProcess}.");
Console.WriteLine(control ? "The viewer can use the mouse and keyboard, and copy and paste text." : "The viewer can only look.");
if (behindSsh) Console.WriteLine("Only for this user's own viewers, through SSH. Ends by itself when they have left.");
else
{
    Console.WriteLine("Only this computer can connect. To view it:");
    Console.WriteLine($"  cra-view {Convert.ToHexString(token)} {server.Port}");
}
Console.WriteLine("Close this window, or press Ctrl+C, to stop sharing.");

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
if (behindSsh)
{
    HostRelay.WriteKey(keyFile, server.Port, token);
    AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { File.Delete(keyFile); } catch (IOException) { } };     // closing the window counts too
}
await server.RunAsync(stop.Token);
return 0;

// SSH's own session has no desktop, and ends whatever was started in it. The task runs in the logged-on session.
static void StartHost()
{
    var start = new ProcessStartInfo("schtasks.exe") { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
    foreach (string a in new[] { "/run", "/tn", "cra shared windows" }) start.ArgumentList.Add(a);
    using var task = Process.Start(start)!;
    var output = task.StandardOutput.ReadToEndAsync();                      // ours carries pictures, so nothing else may write there
    string complaint = task.StandardError.ReadToEnd();
    task.WaitForExit();
    if (task.ExitCode != 0) throw new IOException($"The task \"cra shared windows\" can't be run there. {complaint.Trim()}");
}
