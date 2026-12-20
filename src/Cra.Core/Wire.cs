using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Cra.Core;

/// <summary>
/// The connection: length-prefixed messages over TCP. There is NO ENCRYPTION yet, so both ends refuse any
/// address but this computer's own loopback. Don't lift that before TLS with pinned keys is in place.
/// </summary>
public static class Wire
{
    public const int DefaultPort = 47800, TokenBytes = 16;
    /// <summary>Updates the host may send ahead of the viewer's replies. Past that it waits, then sends the newest state.</summary>
    public const int MaxUnanswered = 2;
    /// <summary>A window property the viewer sets on itself. The host skips such windows, or a viewer on the same computer would show itself for ever.</summary>
    public const string ViewerMark = "cra-viewer";
    internal static ReadOnlySpan<byte> Magic => "CRA\x01"u8;

    public static async Task SendAsync(Stream stream, ReadOnlyMemory<byte> message, CancellationToken stop)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, message.Length);
        await stream.WriteAsync(header, stop);
        await stream.WriteAsync(message, stop);
    }

    public static async Task<byte[]> ReceiveAsync(Stream stream, int limit, CancellationToken stop)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, stop);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 0 || length > limit) throw new ProtocolException($"A message of {length} bytes is over the limit of {limit}.");
        var message = new byte[length];
        await stream.ReadExactlyAsync(message, stop);
        return message;
    }
}

/// <summary>Serves one viewer at a time. <paramref name="start"/> makes a fresh source of updates for each viewer.</summary>
public sealed class HostServer(int port, byte[] token, Func<(Func<byte[]?> Tick, IDisposable Owner)> start)
{
    readonly TcpListener _listener = new(IPAddress.Loopback, port);
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public event Action<string>? Log;

    public void Listen() => _listener.Start(1);

    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync(stop);
                client.NoDelay = true;
                try { await ServeAsync(client.GetStream(), stop); }
                catch (Exception e) when (e is IOException or ProtocolException or OperationCanceledException)
                {
                    Log?.Invoke($"Viewer gone: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
        finally { _listener.Stop(); }
    }

    async Task ServeAsync(Stream stream, CancellationToken stop)
    {
        using (var patience = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            patience.CancelAfter(5000);
            byte[] hello = await Wire.ReceiveAsync(stream, 64, patience.Token);
            int m = Wire.Magic.Length;
            if (hello.Length != m + Wire.TokenBytes || !hello.AsSpan(0, m).SequenceEqual(Wire.Magic)
                || !CryptographicOperations.FixedTimeEquals(hello.AsSpan(m), token))
                throw new ProtocolException("wrong version or token.");
        }
        Log?.Invoke("Viewer connected.");

        using var done = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var credit = new SemaphoreSlim(Wire.MaxUnanswered, Wire.MaxUnanswered);
        Task answers = ReadAnswersAsync(stream, credit, done);
        var (tick, owner) = start();
        try
        {
            using var clock = new PeriodicTimer(TimeSpan.FromMilliseconds(33));
            while (await clock.WaitForNextTickAsync(done.Token))
            {
                await credit.WaitAsync(done.Token);
                byte[]? update = tick();
                if (update is null) credit.Release();
                else await Wire.SendAsync(stream, update, done.Token);
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            await answers;          // it ended first, and carries the reason
        }
        finally
        {
            owner.Dispose();
            done.Cancel();
            try { await answers; } catch { /* reported above, or a result of stopping */ }
        }
    }

    static async Task ReadAnswersAsync(Stream stream, SemaphoreSlim credit, CancellationTokenSource done)
    {
        try
        {
            while (true)
            {
                await Wire.ReceiveAsync(stream, 0, done.Token);         // an answer is an empty message
                try { credit.Release(); }
                catch (SemaphoreFullException) { throw new ProtocolException("the viewer answered an update it wasn't sent."); }
            }
        }
        finally { done.Cancel(); }
    }
}

/// <summary>The viewer's end of the connection.</summary>
public static class ViewerClient
{
    /// <summary>Connects and keeps <paramref name="scene"/> current, calling <paramref name="updated"/> after each update (size in bytes).</summary>
    public static async Task RunAsync(int port, byte[] token, Scene scene, Action<int> updated, CancellationToken stop)
    {
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, port, stop);
        var stream = client.GetStream();
        await Wire.SendAsync(stream, (byte[])[.. Wire.Magic, .. token], stop);
        while (true)
        {
            byte[] update = await Wire.ReceiveAsync(stream, SceneEncoder.MaxUpdateBytes, stop);
            lock (scene) scene.Apply(update);
            updated(update.Length);
            await Wire.SendAsync(stream, ReadOnlyMemory<byte>.Empty, stop);
        }
    }
}
