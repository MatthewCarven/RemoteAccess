using Cra.Core;
using static Cra.Core.InputKind;

namespace Cra.Tests;

public class InputTests
{
    static readonly InputEvent[] Everything =
    [
        new(Move, -1920, 1079), new(Button, 0, Flag: true), new(Button, 0), new(Button, 4, Flag: true), new(Wheel, -120), new(Wheel, 240, Flag: true),
        new(Key, 0x41, 0x1E, true), new(Key, 0x25, 0x4B, true, true), new(Key, 0x25, 0x4B, false, true), new(Text, 0xD83D), new(Locks, 5), new(ReleaseAll),
    ];

    [Fact]
    public void Input_arrives_as_it_was_sent()
    {
        Assert.Equal(Everything, InputEvent.Unpack(InputEvent.Pack([.. Everything])));

        // More than one message holds goes in several, with nothing lost.
        List<InputEvent> many = [.. Enumerable.Range(0, 2000).Select(i => new InputEvent(Key, i % 254 + 1, i % 256, i % 2 == 0))], left = [.. many], arrived = [];
        while (left.Count > 0)
        {
            byte[] message = InputEvent.Pack(left);
            Assert.InRange(message.Length, 1, InputEvent.MaxMessage);
            arrived.AddRange(InputEvent.Unpack(message));
        }
        Assert.Equal(many, arrived);
    }

    [Fact]
    public void Damaged_input_is_refused_and_never_crashes()
    {
        var random = new Random(1);
        byte[] good = InputEvent.Pack([.. Everything]);
        int refused = 0;
        for (int i = 0; i < 4000; i++)
        {
            byte[] bad = (byte[])good.Clone();
            for (int n = random.Next(1, 4); n > 0; n--) bad[random.Next(bad.Length)] = (byte)random.Next(256);
            try { foreach (var e in InputEvent.Unpack(bad)) Assert.True(e.Kind != Key || e.A is > 0 and < 255); }
            catch (ProtocolException) { refused++; }
        }
        Assert.InRange(refused, 1000, 4000);
    }

    [Fact]
    public async Task Only_the_newest_of_several_moves_is_sent_and_clicks_keep_their_place()
    {
        var queue = new InputQueue();
        for (int i = 0; i < 50; i++) queue.Add(new(Move, i, i));
        queue.Add(new(Button, 0, Flag: true));
        for (int i = 0; i < 50; i++) queue.Add(new(Move, 100 + i, i));
        queue.Add(new(Button, 0));
        using var stop = new CancellationTokenSource(5000);
        Assert.Equal([new(Move, 49, 49), new(Button, 0, Flag: true), new(Move, 149, 49), new(Button, 0)], InputEvent.Unpack(await queue.TakeAsync(stop.Token)));
    }

    [Fact]
    public void Whatever_is_held_is_let_go_when_the_viewer_leaves()
    {
        List<InputEvent> done = [];
        var gate = new InputGate(done.Add);
        gate.Apply(new(Key, 0xA2, 0x1D, true));                 // Ctrl down, and held long enough to repeat
        gate.Apply(new(Key, 0xA2, 0x1D, true));
        gate.Apply(new(Button, 0, Flag: true));
        gate.Apply(new(Key, 0x41, 0x1E, true));
        gate.Apply(new(Key, 0x41, 0x1E));
        gate.Apply(new(Key, 0x42, 0x30));                       // went down before this window was active
        Assert.Equal(5, done.Count);
        done.Clear();
        gate.Dispose();
        Assert.Equal([new(Key, 0xA2, 0x1D), new(Button, 0)], done);
        done.Clear();
        gate.Dispose();
        Assert.Empty(done);
    }

    [Fact]
    public void Leaving_with_alt_held_does_not_open_a_menu()
    {
        List<InputEvent> done = [];
        var gate = new InputGate(done.Add);
        gate.Apply(new(Key, 0xA4, 0x38, true));                 // Alt+Tab: Windows keeps the Tab, and this window goes inactive
        gate.Apply(new(ReleaseAll));
        Assert.Equal([new(Key, 0xA4, 0x38, true), new(Key, 0xE8, 0, true), new(Key, 0xE8), new(Key, 0xA4, 0x38)], done);
    }

    [Fact]
    public void A_point_in_the_window_is_the_right_pixel_of_the_desktop()
    {
        var half = new Fit(new(0, 0, 3840, 2160), 1920, 1080);
        Assert.Equal(new(0, 0, 1920, 1080), half.Shown);
        Assert.Equal((1, 1), half.ToDesktop(0, 0));
        Assert.Equal((3839, 2159), half.ToDesktop(1919, 1079));
        Assert.Equal((2001, 1001), half.ToDesktop(1000, 500));

        var tall = new Fit(new(-1920, 100, 1920, 1080), 1920, 1280);                // a monitor on the left, and bars above and below
        Assert.Equal(new(0, 100, 1920, 1080), tall.Shown);
        Assert.Equal((-1920, 100), tall.ToDesktop(0, 100));
        Assert.Equal((-1910, 105), tall.ToDesktop(10, 105));
        Assert.Equal((-1, 1179), tall.ToDesktop(5000, 5000));                       // dragged out of the window
        Assert.Equal((-1920, 100), tall.ToDesktop(-50, 0));
        Assert.Equal(default, new Fit(new(0, 0, 100, 100), 0, 0).Shown);            // minimised
    }

    [Theory]
    [InlineData(8, 6, 4, 3)]
    [InlineData(100, 70, 33, 23)]
    [InlineData(64, 48, 64, 48)]
    public void A_smaller_picture_is_the_average_of_the_larger(int width, int height, int w, int h)
    {
        var from = new Surface(width, height);
        new Random(1).NextBytes(from.Pixels);
        var to = new uint[w * h];
        Shrink.Average(from, to, w, h);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double sum = 0, weight = 0;
                for (int sy = 0; sy < height; sy++)
                    for (int sx = 0; sx < width; sx++)
                    {
                        double across = Math.Min(sx + 1, (x + 1.0) * width / w) - Math.Max(sx, (double)x * width / w), down = Math.Min(sy + 1, (y + 1.0) * height / h) - Math.Max(sy, (double)y * height / h);
                        if (across <= 0 || down <= 0) continue;
                        sum += across * down * from.Pixels[(sy * width + sx) * 4 + 1];
                        weight += across * down;
                    }
                Assert.InRange((to[y * w + x] >> 8 & 255) - sum / weight, -2, 2);
                Assert.Equal(0xFFu, to[y * w + x] >> 24);
            }
    }

    [Fact]
    public void The_viewer_learns_the_pointer_and_whether_it_may_act()
    {
        var none = new Dictionary<uint, Picture>();
        var encoder = new SceneEncoder { Controllable = true };
        var scene = new Scene();
        scene.Apply(encoder.Encode([], none, new(0, 0, 100, 100))!);
        Assert.Equal((true, PointerShape.Arrow), (scene.Controllable, scene.Pointer));
        byte[] update = encoder.Encode([], none, new(0, 0, 100, 100), PointerShape.Hand)!;
        Assert.InRange(update.Length, 1, 20);
        scene.Apply(update);
        Assert.Equal((true, PointerShape.Hand), (scene.Controllable, scene.Pointer));
        Assert.Null(encoder.Encode([], none, new(0, 0, 100, 100), PointerShape.Hand));

        var lookOnly = new Scene();
        lookOnly.Apply(new SceneEncoder().Encode([], none, new(0, 0, 100, 100))!);
        Assert.False(lookOnly.Controllable);
    }

    sealed class Nothing : IDisposable { public void Dispose() { } }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Input_reaches_a_host_that_allows_it_and_only_that(bool allowed)
    {
        List<InputEvent> done = [];
        byte[] token = new byte[Wire.TokenBytes];
        int ticks = 0;
        var server = new HostServer(0, token, () => (() => { ticks++; return ticks % 3 == 0 ? Packed.Pack([0, 0, 0]) : null; }, new Nothing()))
            { Control = allowed ? () => e => { lock (done) done.Add(e); } : null };
        server.Listen();
        using var stop = new CancellationTokenSource(20_000);
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        Task running = server.RunAsync(stop.Token);
        var queue = new InputQueue();
        int updates = 0;
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
        Task viewing = ViewerClient.RunAsync(client.GetStream(), token, new Scene(), _ => updates++, leave.Token, queue);

        async Task Until(Func<bool> true_) { while (!true_()) await Task.Delay(10, stop.Token); }
        await Until(() => updates > 0);
        queue.Add(new(Move, 10, 20));
        queue.Add(new(Button, 0, Flag: true));
        queue.Add(new(Key, 0x41, 0x1E, true));
        if (allowed) await Until(() => { lock (done) return done.Count == 3; });
        int before = updates;
        await Until(() => updates > before + 3);                // updates and answers go on alongside

        leave.Cancel();                                         // the viewer goes, with a button and a key held down
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => viewing);
        client.Dispose();
        if (allowed) await Until(() => { lock (done) return done.Count == 5; });
        stop.Cancel();
        await running;
        InputEvent[] expected = [new(Move, 10, 20), new(Button, 0, Flag: true), new(Key, 0x41, 0x1E, true), new(Button, 0), new(Key, 0x41, 0x1E)];
        Assert.Equal(allowed ? expected : [], done);
    }
}
