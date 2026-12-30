using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Cra.Core;

/// <summary>
/// The connection: length-prefixed messages over TCP. There is NO ENCRYPTION yet, so both ends refuse any
/// address but this computer's own loopback. Don't lift that before TLS with pinned keys is in place. Between computers
/// the same messages go through SSH (<see cref="HostRelay"/>), which brings its own login and encryption.
/// </summary>
public static class Wire
{
    public const int DefaultPort = 47800, TokenBytes = 16;
    /// <summary>Updates the host may send ahead of the viewer's replies. Past that it waits, then sends the newest state.</summary>
    public const int MaxUnanswered = 2;
    /// <summary>A window property the viewer sets on itself. The host skips such windows, or a viewer on the same computer would show itself for ever.</summary>
    public const string ViewerMark = "cra-viewer";

    /// <summary>
    /// What a viewer says first: who it is, which version, and the token. Version 4 is version 3 for a viewer with separate
    /// windows. It is told more about each window, and may give orders. Viewers of one window still say 3, so that they and older
    /// hosts understand each other.
    /// </summary>
    internal static byte[] Hello(ReadOnlySpan<byte> token, bool separate) => [.. "CRA"u8, (byte)(separate ? 4 : 3), .. token];

    /// <summary>Whether a viewer that said this wants separate windows. Null if it speaks another version, or isn't one at all.</summary>
    internal static bool? IsSeparate(ReadOnlySpan<byte> hello) =>
        hello.Length != 4 + TokenBytes || !hello[..3].SequenceEqual("CRA"u8) ? null : hello[3] switch { 3 => false, 4 => true, _ => null };

    public static async Task SendAsync(Stream stream, ReadOnlyMemory<byte> message, CancellationToken stop, Pace? pace = null)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, message.Length);
        await stream.WriteAsync(header, stop);
        if (pace is null) await stream.WriteAsync(message, stop);
        else await pace.WriteAsync(stream, message, stop);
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

/// <summary>Spreads sending out to a set number of bytes a second, also within one big message.</summary>
public sealed class Pace(int bytesPerSecond)
{
    const int Piece = 32 * 1024;
    long _due;

    public async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> data, CancellationToken stop)
    {
        while (data.Length > 0)
        {
            long now = Stopwatch.GetTimestamp();
            // Timers are coarse, so short waits are left to add up.
            if (_due - now > Stopwatch.Frequency / 50) await Task.Delay(Stopwatch.GetElapsedTime(now, _due), stop);
            var piece = data[..Math.Min(Piece, data.Length)];
            await stream.WriteAsync(piece, stop);
            _due = Math.Max(_due, now) + piece.Length * Stopwatch.Frequency / bytesPerSecond;
            data = data[piece.Length..];
        }
    }
}

/// <summary>
/// Serves one viewer at a time. A new one takes over from the last, which may be a connection that died without
/// saying so. <paramref name="start"/> makes a fresh source of updates for each viewer, and what acts on its mouse, keyboard
/// and clipboard. Without the latter they are ignored. It is told whether the viewer wants separate windows.
/// </summary>
public sealed class HostServer(int port, byte[] token, Func<bool, (Func<byte[]?> Tick, Action<InputEvent>? Act, IDisposable Owner)> start)
{
    sealed record Visit(CancellationTokenSource Stop, TaskCompletionSource Ended);

    readonly TcpListener _listener = new(IPAddress.Loopback, port);
    readonly Lock _gate = new();
    Visit? _current;

    /// <summary>The most to send, in bytes a second. Zero means no limit.</summary>
    public int Limit { get; init; }
    /// <summary>If set, <see cref="RunAsync"/> ends after this long without a viewer.</summary>
    public TimeSpan? LeaveAfter { get; init; }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public event Action<string>? Log;

    public void Listen() => _listener.Start(4);

    public async Task RunAsync(CancellationToken stop)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(stop);
        if (LeaveAfter is { } patience) ending.CancelAfter(patience);
        List<Task> visits = [];
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(ending.Token);
                visits.RemoveAll(v => v.IsCompleted);
                visits.Add(VisitAsync(client, ending));
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _listener.Stop();
            await Task.WhenAll(visits);
        }
    }

    async Task VisitAsync(TcpClient client, CancellationTokenSource ending)
    {
        using var closing = client;
        client.NoDelay = true;
        var stream = client.GetStream();
        bool separate;
        try { separate = await GreetAsync(stream, ending.Token); }
        catch (Exception e) when (e is IOException or ProtocolException or OperationCanceledException)
        {
            Log?.Invoke($"Turned away: {e.Message}");
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ending.Token);
        var me = new Visit(stop, new(TaskCreationOptions.RunContinuationsAsynchronously));
        Visit? before;
        lock (_gate)
        {
            (before, _current) = (_current, me);
            before?.Stop.Cancel();              // not disposed yet: it leaves _current first, under this lock
            ending.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        try
        {
            if (before is not null) await before.Ended.Task;
            Log?.Invoke("Viewer connected.");
            await ShareAsync(stream, separate, stop.Token);
        }
        catch (Exception e)
        {
            // Whatever went wrong with this one, the next viewer gets a fresh start.
            Log?.Invoke($"Viewer gone: {(e is OperationCanceledException && !ending.IsCancellationRequested ? "another one took over." : e.Message)}");
        }
        finally
        {
            lock (_gate)
                if (_current == me)
                {
                    _current = null;
                    if (LeaveAfter is { } patience) ending.CancelAfter(patience);
                }
            me.Ended.SetResult();
        }
    }

    async Task<bool> GreetAsync(Stream stream, CancellationToken stop)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(stop);
        patience.CancelAfter(5000);
        byte[] hello = await Wire.ReceiveAsync(stream, 64, patience.Token);
        if (Wire.IsSeparate(hello) is not { } separate || !CryptographicOperations.FixedTimeEquals(hello.AsSpan(hello.Length - Wire.TokenBytes), token))
            throw new ProtocolException("wrong version or token.");
        return separate;
    }

    async Task ShareAsync(Stream stream, bool separate, CancellationToken stop)
    {
        var pace = Limit > 0 ? new Pace(Limit) : null;
        using var done = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var credit = new SemaphoreSlim(Wire.MaxUnanswered, Wire.MaxUnanswered);
        var (tick, act, owner) = start(separate);
        var gate = act is null ? null : new InputGate(act);
        Task answers = ReadAnswersAsync(stream, credit, gate, done);
        try
        {
            using var clock = new PeriodicTimer(TimeSpan.FromMilliseconds(33));
            while (await clock.WaitForNextTickAsync(done.Token))
            {
                await credit.WaitAsync(done.Token);
                byte[]? update = tick();
                if (update is null) credit.Release();
                else await Wire.SendAsync(stream, update, done.Token, pace);
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            await answers;          // it ended first, and carries the reason
        }
        finally
        {
            done.Cancel();
            try { await answers; } catch { /* reported above, or a result of stopping */ }
            gate?.Dispose();        // lets go of whatever is still held
            owner.Dispose();
        }
    }

    static async Task ReadAnswersAsync(Stream stream, SemaphoreSlim credit, InputGate? gate, CancellationTokenSource done)
    {
        try
        {
            while (true)
            {
                byte[] message = await Wire.ReceiveAsync(stream, 1 + Copied.MaxBytes, done.Token);
                if (message.Length > 0)
                {
                    if (gate is not null) foreach (var e in InputEvent.Unpack(message)) gate.Apply(e);
                    continue;
                }
                try { credit.Release(); }                               // an empty message answers an update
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
    public static async Task RunAsync(int port, byte[] token, Scene scene, Action<int> updated, CancellationToken stop, InputQueue? input = null)
    {
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, port, stop);
        await RunAsync(client.GetStream(), token, scene, updated, stop, input);
    }

    /// <summary>The same over a connection that is already there, such as SSH to a <see cref="HostRelay"/>, which needs no token.</summary>
    /// <param name="input">What the person at the viewer does, if they may.</param>
    public static async Task RunAsync(Stream stream, byte[]? token, Scene scene, Action<int> updated, CancellationToken stop, InputQueue? input = null)
    {
        token ??= new byte[Wire.TokenBytes];
        await Wire.SendAsync(stream, Wire.Hello(token, scene.Separate), stop);
        using var done = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var turn = new SemaphoreSlim(1, 1);               // answers and input share the way back
        async Task Send(ReadOnlyMemory<byte> message)
        {
            await turn.WaitAsync(done.Token);
            try { await Wire.SendAsync(stream, message, done.Token); }
            finally { turn.Release(); }
        }
        async Task SendInput() { while (true) await Send(await input.TakeAsync(done.Token)); }

        Task sending = input is null ? Task.CompletedTask : SendInput();
        try
        {
            while (true)
            {
                byte[] update = await Wire.ReceiveAsync(stream, SceneEncoder.MaxUpdateBytes, stop);
                lock (scene) scene.Apply(update);
                updated(update.Length);
                await Send(ReadOnlyMemory<byte>.Empty);
            }
        }
        finally
        {
            done.Cancel();
            try { await sending; } catch { /* the reading side says what went wrong */ }
        }
    }
}
