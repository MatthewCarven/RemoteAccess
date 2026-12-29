using System.Net;
using System.Net.Sockets;

namespace Cra.Core;

/// <summary>
/// The far end of a viewer that comes through SSH. SSH runs it on the host's computer, but outside the logged-on
/// person's session, where there is no desktop to see. So it joins its input and output to a host that runs inside
/// the session, and has that started when it isn't running.
/// The host leaves its port and token in a file only that user (and administrators) can read. They never leave the computer.
/// </summary>
public static class HostRelay
{
    public static void WriteKey(string file, int port, byte[] token) => File.WriteAllText(file, $"{port} {Convert.ToHexString(token)}");

    static (int Port, byte[] Token)? ReadKey(string file)
    {
        try
        {
            return File.ReadAllText(file).Split(' ') is [var port, { Length: Wire.TokenBytes * 2 } token]
                ? (int.Parse(port), Convert.FromHexString(token)) : null;
        }
        catch (Exception e) when (e is IOException or FormatException or OverflowException) { return null; }     // not there yet, or half written
    }

    /// <param name="start">Asks for the host to be started. It may take a while to be ready.</param>
    /// <exception cref="IOException">There is no host, or the viewer hung up.</exception>
    public static async Task RunAsync(string keyFile, Action start, Stream input, Stream output, CancellationToken stop, int waitMs = 20_000)
    {
        byte[] hello = await Wire.ReceiveAsync(input, 64, stop);
        if (hello.Length != Wire.Magic.Length + Wire.TokenBytes || !hello.AsSpan(0, Wire.Magic.Length).SequenceEqual(Wire.Magic))
            throw new ProtocolException("The viewer and the host are different versions. Update one of them.");

        var (client, token) = await ReachAsync(keyFile, start, stop, waitMs);
        using (client)
        {
            var host = client.GetStream();
            await Wire.SendAsync(host, (byte[])[.. Wire.Magic, .. token], stop);
            await Task.WhenAny(Task.Run(() => input.CopyToAsync(host, stop), stop), Task.Run(() => host.CopyToAsync(output, stop), stop));
            await output.FlushAsync(stop);
        }
    }

    static async Task<(TcpClient, byte[] Token)> ReachAsync(string keyFile, Action start, CancellationToken stop, int waitMs)
    {
        long end = Environment.TickCount64 + waitMs;
        for (bool asked = false; ; asked = true)
        {
            if (ReadKey(keyFile) is { } key)
            {
                var client = new TcpClient { NoDelay = true };
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, key.Port, stop);
                    return (client, key.Token);
                }
                catch (SocketException) { client.Dispose(); }       // left behind by a host that was killed
            }
            if (!asked) start();
            if (Environment.TickCount64 > end) throw new IOException("The host didn't start. Is anyone logged on there?");
            await Task.Delay(100, stop);
        }
    }
}
