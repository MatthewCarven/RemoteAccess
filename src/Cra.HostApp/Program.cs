using System.Security.Cryptography;
using Cra.Core;
using Cra.Host;

int port = Wire.DefaultPort;
int? onlyProcess = null;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[++i], out int p)) port = p;
    else if (args[i] == "--pid" && i + 1 < args.Length && int.TryParse(args[++i], out int pid)) onlyProcess = pid;
    else
    {
        Console.WriteLine("""
            cra-host [--port N] [--pid N]
              --port N   listen on this port (default 47800), on this computer only
              --pid N    share only the windows of one process
            View-only. Press Ctrl+C to stop sharing.
            """);
        return args[i] is "--help" or "-h" or "/?" ? 0 : 2;
    }
}

byte[] token = RandomNumberGenerator.GetBytes(Wire.TokenBytes);
var server = new HostServer(port, token, () =>
{
    var engine = new HostEngine(onlyProcess);
    return (engine.Tick, engine);
});
server.Log += line => Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {line}");
try { server.Listen(); }
catch (System.Net.Sockets.SocketException e) { Console.WriteLine($"Can't listen on port {port}: {e.Message}"); return 1; }

Console.WriteLine(onlyProcess is null ? "Sharing every open window on this desktop, view-only." : $"Sharing the windows of process {onlyProcess}, view-only.");
Console.WriteLine("Only this computer can connect. To view it:");
Console.WriteLine($"  cra-view {Convert.ToHexString(token)} {server.Port}");
Console.WriteLine("Press Ctrl+C to stop sharing.");

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
await server.RunAsync(stop.Token);
return 0;
