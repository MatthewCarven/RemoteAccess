using System.Runtime.InteropServices;
using Cra.Core;

namespace Cra.Tests;

/// <summary>A pretend window whose picture can be changed the ways real ones change.</summary>
sealed class FakeWindow(uint id, int width, int height, Random random)
{
    public Surface Picture = new(width, height);
    public Rect Bounds = new(0, 0, width, height);
    public WindowState State;
    public WindowInfo Info => new(id, $"Window {id}", Bounds, State, 0, false);
    public uint Id => id;

    Span<uint> Words => MemoryMarshal.Cast<byte, uint>(Picture.Pixels.AsSpan());

    public void Fill(Rect r, Func<uint> colour)
    {
        r = r.Intersect(new(0, 0, Picture.Width, Picture.Height));
        for (int y = r.Y; y < r.Bottom; y++)
            for (int x = r.X; x < r.Right; x++) Words[y * Picture.Width + x] = colour();
    }

    /// <summary>Rows of black and white marks that are all different, as lines of text are.</summary>
    public void Text()
    {
        uint ink = 0xFF000000, paper = 0xFFFFFFFF;
        Fill(new(0, 0, Picture.Width, Picture.Height), () => random.Next(4) == 0 ? ink : paper);
    }

    public void Scroll(Rect area, int rows)
    {
        var before = (byte[])Picture.Pixels.Clone();
        for (int y = area.Y; y < area.Bottom; y++)
        {
            int from = y + rows;
            if (from < area.Y || from >= area.Bottom) Fill(new(area.X, y, area.Width, 1), () => random.Next(4) == 0 ? 0xFF000000 : 0xFFFFFFFF);
            else before.AsSpan(from * Picture.Stride + area.X * 4, area.Width * 4).CopyTo(Picture.Row(area.X, y, area.Width));
        }
    }

    public Rect AnyRect() => new(random.Next(Picture.Width), random.Next(Picture.Height), random.Next(1, Picture.Width), random.Next(1, Picture.Height));
}

sealed class Link
{
    readonly SceneEncoder _encoder = new();
    public readonly Scene Viewer = new();

    /// <summary>Sends the windows, top first, and returns the bytes it took. Checks both ends then agree exactly.</summary>
    public int Send(params FakeWindow[] windows)
    {
        var pictures = windows.ToDictionary(w => w.Id, w => new Picture(w.Picture.Pixels, w.Picture.Width, w.Picture.Height));
        byte[]? update = _encoder.Encode([.. windows.Select(w => w.Info)], pictures);
        if (update is not null) Viewer.Apply(update);
        Assert.Equal(windows.Select(w => w.Info), Viewer.Windows);
        foreach (var w in windows)
        {
            var got = Viewer.PictureOf(w.Id)!;
            Assert.Equal((w.Picture.Width, w.Picture.Height), (got.Width, got.Height));
            Assert.True(got.Pixels.AsSpan().SequenceEqual(w.Picture.Pixels), $"Window {w.Id} differs on the viewer.");
        }
        return update?.Length ?? 0;
    }
}

public class CoreTests
{
    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6)]
    public void Viewer_matches_host_exactly_through_random_changes(int seed)
    {
        var random = new Random(seed);
        var link = new Link();
        var windows = new List<FakeWindow>();
        uint next = 1;
        for (int step = 0; step < 120; step++)
        {
            if (windows.Count == 0 || windows.Count < 5 && random.Next(8) == 0)
                windows.Insert(0, new(next++, random.Next(1, 400), random.Next(1, 300), random));
            var w = windows[random.Next(windows.Count)];
            switch (random.Next(10))
            {
                case 0: uint flat = (uint)random.NextInt64(1L << 32); w.Fill(w.AnyRect(), () => flat); break;
                case 1: w.Fill(w.AnyRect(), () => (uint)random.Next() | 0xFF000000); break;              // a photo, opaque
                case 2: w.Fill(w.AnyRect(), () => (uint)random.NextInt64(1L << 32)); break;              // any alpha at all
                case 3: int few = random.Next(2, 300); w.Fill(w.AnyRect(), () => 0xFF000000 + (uint)random.Next(few)); break;
                case 4: w.Text(); break;
                case 5: w.Scroll(w.AnyRect().Intersect(new(0, 0, w.Picture.Width, w.Picture.Height)), random.Next(-90, 90)); break;
                case 6: w.Picture = w.Picture.Resized(random.Next(1, 400), random.Next(1, 300)); break;
                case 7: w.Bounds = new(random.Next(-500, 2000), random.Next(-500, 2000), w.Picture.Width, w.Picture.Height); break;
                case 8: w.State = (WindowState)random.Next(3); break;
                case 9 when windows.Count > 1:
                    windows.Remove(w);
                    if (random.Next(2) == 0) windows.Insert(0, w);
                    break;
            }
            link.Send([.. windows]);
        }
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4)]
    public void Pieces_add_up_to_the_same_picture_even_if_it_changes_on_the_way(int seed)
    {
        var random = new Random(seed);
        var w = new FakeWindow(1, 500, 400, random);
        var encoder = new SurfaceEncoder();
        var output = new ByteWriter();
        Surface? viewer = null;
        for (int step = 0; step < 60; step++)
        {
            switch (random.Next(4))
            {
                case 0: w.Fill(w.AnyRect(), () => (uint)random.Next() | 0xFF000000); break;
                case 1: w.Text(); break;
                case 2: w.Scroll(new(0, 0, w.Picture.Width, w.Picture.Height), random.Next(-90, 90)); break;
                case 3: w.Picture = w.Picture.Resized(random.Next(200, 600), random.Next(200, 500)); break;
            }
            int pieces = random.Next(1, 4);                     // often not enough to finish before the next change
            do
            {
                output.Clear();
                if (!encoder.Encode(w.Picture.Pixels, w.Picture.Width, w.Picture.Height, output, 20_000)) break;
                var input = new ByteReader(output.Written);
                viewer = SurfaceDecoder.Apply(viewer, ref input);
                Assert.True(input.AtEnd);
                Assert.Equal(encoder.Sent!.Pixels, viewer.Pixels);
            }
            while (encoder.Unfinished && (step == 59 || --pieces > 0));
        }
        Assert.False(encoder.Unfinished);
        Assert.Equal(w.Picture.Pixels, viewer!.Pixels);
    }

    [Fact]
    public void A_photo_on_a_big_desktop_arrives_in_pieces_and_nothing_else_waits_for_it()
    {
        var random = new Random(1);
        FakeWindow wall = new(1, 2000, 1500, random), top = new(2, 100, 80, random);
        wall.Fill(wall.Bounds, () => (uint)random.Next() | 0xFF000000);
        var encoder = new SceneEncoder();
        var viewer = new Scene();
        int updates = 0;
        do
        {
            top.Text();
            byte[] update = encoder.Encode([top.Info, wall.Info], new Dictionary<uint, Picture>
            {
                [2] = new(top.Picture.Pixels, 100, 80), [1] = new(wall.Picture.Pixels, 2000, 1500, InPieces: true),
            })!;
            Assert.InRange(update.Length, 1, 1_700_000);        // of 9 MB of noise
            viewer.Apply(update);
            Assert.Equal(top.Picture.Pixels, viewer.PictureOf(2)!.Pixels);
            updates++;
        }
        while (encoder.IsUnfinished(1));
        Assert.Equal(6, updates);
        Assert.Equal(wall.Picture.Pixels, viewer.PictureOf(1)!.Pixels);
        Assert.False(encoder.IsUnfinished(2));
    }

    [Fact]
    public void Nothing_changed_sends_nothing()
    {
        var w = new FakeWindow(1, 300, 200, new(1));
        w.Text();
        var link = new Link();
        Assert.True(link.Send(w) > 0);
        Assert.Equal(0, link.Send(w));
    }

    [Fact]
    public void Moving_raising_and_minimising_cost_bytes_not_pixels()
    {
        var random = new Random(1);
        FakeWindow a = new(1, 800, 600, random), b = new(2, 800, 600, random);
        a.Text(); b.Text();
        var link = new Link();
        Assert.True(link.Send(a, b) > 50_000);          // the pictures themselves

        a.Bounds = a.Bounds with { X = 350, Y = 120 };
        Assert.InRange(link.Send(a, b), 1, 64);
        Assert.InRange(link.Send(b, a), 1, 64);         // b comes to the front, and was never hidden from the viewer
        a.State = WindowState.Minimised;
        Assert.InRange(link.Send(b, a), 1, 64);
        a.State = WindowState.Normal;
        Assert.InRange(link.Send(b, a), 1, 64);
    }

    [Theory]
    [InlineData(48), InlineData(-48), InlineData(7), InlineData(-133)]
    public void Scrolling_sends_little_more_than_the_new_rows(int rows)
    {
        var w = new FakeWindow(1, 800, 600, new(1));
        w.Text();
        var link = new Link();
        int whole = link.Send(w);
        w.Scroll(new(0, 0, 800, 600), rows);
        // Tiles are 64 rows tall, so the new rows can touch one more band of tiles than they fill.
        double newBands = Math.Ceiling(Math.Abs(rows) / 64.0) + 1;
        Assert.InRange(link.Send(w), 1, (int)(whole * newBands * 64 / 600 * 1.1));
    }

    [Fact]
    public void A_small_change_costs_little()
    {
        var random = new Random(1);
        var w = new FakeWindow(1, 800, 600, random);
        w.Text();
        var link = new Link();
        link.Send(w);
        w.Fill(new(300, 300, 8, 14), () => random.Next(2) == 0 ? 0xFF000000 : 0xFFFFFFFF);     // one letter
        Assert.InRange(link.Send(w), 1, 80);
    }

    [Fact]
    public void A_fixed_side_panel_does_not_hide_a_scroll_beside_it()
    {
        var w = new FakeWindow(1, 800, 600, new(1));
        w.Text();
        var link = new Link();
        int whole = link.Send(w);
        w.Scroll(new(200, 40, 580, 540), 30);
        Assert.InRange(link.Send(w), 1, whole / 2);
    }

    [Fact]
    public void Composing_respects_order_position_and_transparency()
    {
        var random = new Random(1);
        FakeWindow top = new(1, 2, 1, random), bottom = new(2, 4, 1, random), hidden = new(3, 4, 1, random) { State = WindowState.Minimised };
        bottom.Fill(new(0, 0, 4, 1), () => 0xFF0000FF);
        top.Fill(new(0, 0, 1, 1), () => 0xFF00FF00);
        top.Fill(new(1, 0, 1, 1), () => 0x80800000);       // half-transparent red, premultiplied
        hidden.Fill(new(0, 0, 4, 1), () => 0xFFFFFFFF);
        top.Bounds = new(1, 0, 2, 1);
        var link = new Link();
        link.Send(hidden, top, bottom);

        var screen = new Surface(5, 1);
        link.Viewer.Compose(screen, 0, 0, 0xFF111111);
        Assert.Equal([0xFF0000FF, 0xFF00FF00, 0xFF80007F, 0xFF0000FF, 0xFF111111], MemoryMarshal.Cast<byte, uint>(screen.Pixels).ToArray());

        link.Viewer.Compose(screen, 2, 0, 0xFF111111);      // a window half off the left edge
        Assert.Equal([0xFF80007F, 0xFF0000FF, 0xFF111111, 0xFF111111, 0xFF111111], MemoryMarshal.Cast<byte, uint>(screen.Pixels).ToArray());
    }

    [Fact]
    public void A_part_of_the_desktop_looks_like_that_part_of_the_whole_wherever_the_windows_are()
    {
        var random = new Random(8);
        FakeWindow a = new(1, 3, 4, random) { Bounds = new(2, 1, 3, 4) }, b = new(2, 5, 2, random) { Bounds = new(6, 5, 5, 2) };
        var link = new Link();
        link.Send(a, b);
        const int Left = -10, Top = -10;
        Surface whole = new(40, 40), part = new(4, 3);
        link.Viewer.Compose(whole, Left, Top);
        for (int y = Top; y <= 27; y++)
            for (int x = Left; x <= 26; x++)                // windows end up on every side of it, at every distance
            {
                link.Viewer.Compose(part, x, y);
                for (int row = 0; row < 3; row++)
                    Assert.True(part.Row(0, row, 4).SequenceEqual(whole.Row(x - Left, y - Top + row, 4)), $"row {row} at {x},{y}");
            }
    }

    [Fact]
    public void Fading_a_picture_fades_its_colour_and_its_cover_alike()
    {
        byte[] from = [0, 0, 255, 255, 0, 0, 128, 128, 0, 0, 0, 0], to = new byte[12];        // solid red, half red, nothing
        Surface.Fade(from, to, 128);
        Assert.Equal([0, 0, 128, 128, 0, 0, 64, 64, 0, 0, 0, 0], to);
        Surface.Fade(from, to, 255);
        Assert.Equal(from, to);
        Surface.Fade(from, to, 0);
        Assert.Equal(new byte[12], to);
    }

    [Fact]
    public void A_maximised_window_sits_where_its_picture_belongs()
    {
        Rect monitor = new(0, 0, 1920, 1080), work = new(0, 0, 1920, 1040);
        Assert.Equal(work, new Rect(-1, -8, 1922, 1049).WhenMaximised(monitor, work));      // as the Claude app is listed
        Assert.Equal(work, work.WhenMaximised(monitor, work));
        Assert.Equal(monitor, monitor.WhenMaximised(monitor, work));                        // full screen, over the taskbar
        Assert.Equal(new(0, 40, 1920, 1040), new Rect(-1, 32, 1922, 1049).WhenMaximised(monitor, new(0, 40, 1920, 1040)));   // taskbar on top
        Rect left = new(-1280, 100, 1280, 1024);                                            // a second monitor, left of the first
        Assert.Equal(left, new Rect(-1288, 92, 1296, 1040).WhenMaximised(left, left));
        Assert.Equal(work, work.WhenMaximised(left, left));                                 // on neither: leave it alone
    }

    [Fact]
    public void Damaged_updates_are_refused_and_never_crash()
    {
        var random = new Random(1);
        var w = new FakeWindow(1, 200, 200, random);
        w.Text();
        var encoder = new SceneEncoder();
        byte[] first = encoder.Encode([w.Info], new Dictionary<uint, Picture> { [1] = new(w.Picture.Pixels, 200, 200) })!;
        w.Scroll(new(0, 0, 200, 200), 40);
        w.Fill(new(50, 50, 80, 80), () => (uint)random.Next());
        byte[] second = encoder.Encode([w.Info], new Dictionary<uint, Picture> { [1] = new(w.Picture.Pixels, 200, 200) })!;

        int refused = 0;
        for (int i = 0; i < 4000; i++)
        {
            byte[] body = Packed.Unpack(i % 2 == 0 ? first : second, 1 << 24);
            int limit = i % 4 < 2 ? Math.Min(64, body.Length) : body.Length;     // half the damage goes in the headers
            for (int n = random.Next(1, 4); n > 0; n--) body[random.Next(limit)] = (byte)random.Next(256);
            if (i % 8 == 7) body = body[..random.Next(body.Length)];
            var viewer = new Scene();
            if (i % 2 == 1) viewer.Apply(first);
            try { viewer.Apply(Packed.Pack(body)); }
            catch (ProtocolException) { refused++; }
        }
        Assert.InRange(refused, 1000, 4000);
    }

    [Fact]
    public void A_message_cannot_unpack_past_its_limit()
    {
        byte[] bomb = Packed.Pack(new byte[10_000_000]);
        Assert.InRange(bomb.Length, 1, 100_000);
        Assert.Throws<ProtocolException>(() => Packed.Unpack(bomb, 1_000_000));
        BitConverter.TryWriteBytes(bomb, 1000);             // now it lies about its size
        Assert.Throws<ProtocolException>(() => Packed.Unpack(bomb, 1_000_000));
    }
}

public class WireTests
{
    sealed class Nothing : IDisposable { public void Dispose() { } }

    static (HostServer Server, byte[] Token) Serve(Func<byte[]?> tick)
    {
        byte[] token = new byte[Wire.TokenBytes];
        new Random(1).NextBytes(token);
        var server = new HostServer(0, token, () => (tick, null, new Nothing()));
        server.Listen();
        return (server, token);
    }

    [Fact]
    public async Task A_viewer_with_the_token_gets_the_desktop()
    {
        var w = new FakeWindow(1, 300, 200, new(1));
        w.Text();
        var encoder = new SceneEncoder();
        int steps = 0;
        var (server, token) = Serve(() =>
        {
            if (steps == 5) return null;
            w.Bounds = w.Bounds with { X = ++steps };
            return encoder.Encode([w.Info], new Dictionary<uint, Picture> { [1] = new(w.Picture.Pixels, 300, 200) });
        });
        using var stop = new CancellationTokenSource(20_000);
        Task running = server.RunAsync(stop.Token);

        var scene = new Scene();
        int updates = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ViewerClient.RunAsync(server.Port, token, scene, _ => { if (++updates == 5) stop.Cancel(); }, stop.Token));
        await running;
        Assert.Equal(5, updates);
        Assert.Equal(5, scene.Windows.Single().Bounds.X);
        Assert.True(scene.PictureOf(1)!.Pixels.AsSpan().SequenceEqual(w.Picture.Pixels));
    }

    [Fact]
    public async Task A_viewer_with_the_wrong_token_gets_nothing()
    {
        int ticks = 0;
        var (server, token) = Serve(() => { ticks++; return null; });
        using var stop = new CancellationTokenSource(20_000);
        Task running = server.RunAsync(stop.Token);
        token = (byte[])token.Clone();
        token[^1] ^= 1;
        await Assert.ThrowsAnyAsync<IOException>(() => ViewerClient.RunAsync(server.Port, token, new Scene(), _ => { }, stop.Token));
        stop.Cancel();
        await running;
        Assert.Equal(0, ticks);
    }

    [Fact]
    public async Task Sending_keeps_to_its_limit_even_within_one_message()
    {
        var pace = new Pace(1_000_000);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var sent = new MemoryStream();
        byte[] message = new byte[400_000];
        new Random(1).NextBytes(message);
        await pace.WriteAsync(sent, message, default);
        Assert.InRange(sent.Length / clock.Elapsed.TotalSeconds, 300_000, 1_150_000);       // slower is only a busy computer
        Assert.Equal(message, sent.ToArray());
    }

    [Fact]
    public async Task A_new_viewer_takes_over_from_one_that_went_silent()
    {
        int started = 0, ended = 0;
        byte[] token = new byte[Wire.TokenBytes];
        var server = new HostServer(0, token, () => { started++; return (() => Packed.Pack([0, 0, 0]), null, new Ending(() => ended++)); });
        server.Listen();
        using var stop = new CancellationTokenSource(20_000);
        Task running = server.RunAsync(stop.Token);
        async Task<System.Net.Sockets.TcpClient> Join()
        {
            var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
            await Wire.SendAsync(client.GetStream(), (byte[])[.. "CRA\x03"u8, .. token], stop.Token);
            await Wire.ReceiveAsync(client.GetStream(), 100, stop.Token);
            return client;
        }
        using var silent = await Join();
        using var next = await Join();
        Assert.Equal((2, 1), (started, ended));
        stop.Cancel();
        await running;
        Assert.Equal((2, 2), (started, ended));
    }

    sealed class Ending(Action then) : IDisposable { public void Dispose() => then(); }

    [Fact]
    public async Task A_host_behind_ssh_is_started_when_needed_and_leaves_when_alone()
    {
        string folder = Directory.CreateTempSubdirectory("cra-test-").FullName, key = Path.Combine(folder, "key");
        try
        {
            File.WriteAllText(key, "1 " + new string('0', 32));                             // left behind by a host that was killed
            var w = new FakeWindow(1, 300, 200, new(1));
            w.Text();
            byte[] token = new byte[Wire.TokenBytes];
            new Random(1).NextBytes(token);
            using var stop = new CancellationTokenSource(20_000);
            Task? host = null;
            int starts = 0;
            void Start()
            {
                starts++;
                var encoder = new SceneEncoder();
                var server = new HostServer(0, token, () => (() => encoder.Encode([w.Info], new Dictionary<uint, Picture> { [1] = new(w.Picture.Pixels, 300, 200) }), null, new Nothing()))
                    { LeaveAfter = TimeSpan.FromMilliseconds(700) };
                server.Listen();
                host = server.RunAsync(stop.Token);
                HostRelay.WriteKey(key, server.Port, token);
            }
            // Two pipes stand in for ssh.
            using var up = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
            using var down = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In);
            using var farIn = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, up.ClientSafePipeHandle);
            using var farOut = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.Out, down.ClientSafePipeHandle);
            Task relay = Task.Run(() => HostRelay.RunAsync(key, Start, farIn, farOut, stop.Token));

            await Wire.SendAsync(up, (byte[])[.. "CRA\x03"u8, .. new byte[Wire.TokenBytes]], stop.Token);
            var scene = new Scene();
            scene.Apply(await Wire.ReceiveAsync(down, 1 << 24, stop.Token));
            Assert.True(scene.PictureOf(1)!.Pixels.AsSpan().SequenceEqual(w.Picture.Pixels));
            Assert.Equal(1, starts);
            Assert.False(host!.IsCompleted);

            up.Dispose();                                                                   // the viewer closes
            await relay.WaitAsync(TimeSpan.FromSeconds(5));
            await host.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(stop.IsCancellationRequested);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void Closing_an_ssh_connection_twice_is_harmless()
    {
        string? before = Environment.GetEnvironmentVariable("CRA_SSH");
        Environment.SetEnvironmentVariable("CRA_SSH", "where.exe");                         // anything that starts and ends
        try
        {
            var far = new SshStream("me@far", "program");
            far.Dispose();
            far.Dispose();
        }
        finally { Environment.SetEnvironmentVariable("CRA_SSH", before); }
    }

    [Fact]
    public async Task A_relay_says_why_when_it_cannot_help()
    {
        string nowhere = Path.Combine(Path.GetTempPath(), "cra-test-" + Guid.NewGuid());
        Stream Hello(string magic) { var s = new MemoryStream([20, 0, 0, 0, .. System.Text.Encoding.Latin1.GetBytes(magic), .. new byte[16]]); return s; }
        var never = await Assert.ThrowsAsync<IOException>(() => HostRelay.RunAsync(nowhere, () => { }, Hello("CRA\x03"), new MemoryStream(), default, 300));
        Assert.Contains("logged on", never.Message);
        await Assert.ThrowsAsync<ProtocolException>(() => HostRelay.RunAsync(nowhere, () => { }, Hello("CRA\x09"), new MemoryStream(), default, 300));
    }

    [Fact]
    public async Task A_viewer_that_stops_answering_is_not_flooded()
    {
        int sent = 0;
        var (server, token) = Serve(() => { sent++; return Packed.Pack([0, 0, 0]); });
        using var stop = new CancellationTokenSource(20_000);
        Task running = server.RunAsync(stop.Token);
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
        await Wire.SendAsync(client.GetStream(), (byte[])[.. "CRA\x03"u8, .. token], stop.Token);
        for (int i = 0; i < Wire.MaxUnanswered; i++) await Wire.ReceiveAsync(client.GetStream(), 100, stop.Token);
        await Task.Delay(300);                              // about nine more ticks' worth
        Assert.Equal(Wire.MaxUnanswered, sent);
        await Wire.SendAsync(client.GetStream(), ReadOnlyMemory<byte>.Empty, stop.Token);
        await Wire.ReceiveAsync(client.GetStream(), 100, stop.Token);
        Assert.Equal(Wire.MaxUnanswered + 1, sent);
        stop.Cancel();
        await running;
    }
}
