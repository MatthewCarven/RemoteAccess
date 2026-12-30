using Cra.Core;
using static Cra.Core.InputKind;

namespace Cra.Tests;

public class InputTests
{
    static readonly InputEvent[] Everything =
    [
        new(Move, -1920, 1079), new(Button, 0, Flag: true), new(Button, 0), new(Button, 4, Flag: true), new(Wheel, -120), new(Wheel, 240, Flag: true),
        new(Key, 0x41, 0x1E, true), new(Key, 0x25, 0x4B, true, true), new(Key, 0x25, 0x4B, false, true), new(InputKind.Text, 0xD83D), new(Locks, 5), new(ReleaseAll),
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
        Assert.Equal([new(Key, 0xA4, 0x38, true), new(Key, 0xE8, 0, true), new(Key, 0xE8), new(Key, 0xA4, 0x38), new(ReleaseAll)], done);
    }

    [Fact]
    public void Only_keys_this_computer_would_act_on_are_taken_from_it()
    {
        const int Tab = 9, Escape = 0x1B, Win = 0x5B, E = 0x45;
        List<InputEvent> sent = [];
        var keys = new SystemKeys(sent.Add);
        bool Down(int key, bool alt = false, bool ctrl = false) => keys.Take(key, 1, true, key == Win, alt, ctrl);
        bool Up(int key, bool alt = false, bool ctrl = false) => keys.Take(key, 1, false, key == Win, alt, ctrl);

        Assert.False(Down(E) || Up(E) || Down(Tab) || Up(Tab) || Down(Escape) || Up(Escape) || Down(Tab, ctrl: true) || Up(Tab, ctrl: true));
        Assert.Empty(sent);

        Assert.True(Down(Win));
        Assert.False(Down(E) || Up(E));                         // the far side has the Windows key down, so this is Win+E there
        Assert.True(Up(Win));
        Assert.Equal([new(Key, Win, 1, true, true), new(Key, Win, 1, false, true)], sent);

        sent.Clear();
        Assert.True(Down(Tab, alt: true) && Down(Tab, alt: true));              // it repeats while held
        Assert.True(Up(Tab));                                                   // Alt came up first
        Assert.Equal([new(Key, Tab, 1, true), new(Key, Tab, 1, true), new(Key, Tab, 1)], sent);
        Assert.False(Down(Tab));
        Assert.True(Down(Escape, alt: true) && Up(Escape, alt: true) && Down(Escape, ctrl: true) && Up(Escape, ctrl: true));

        sent.Clear();
        Assert.True(Down(Win));
        keys.Forget();
        Assert.False(Up(Win));                                  // let go of after leaving: this computer's own business
        Assert.Single(sent);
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

    [Fact]
    public void At_actual_size_every_pixel_is_its_own_and_what_you_point_at_stays_put()
    {
        foreach (var desktop in new Rect[] { new(0, 0, 3840, 2160), new(-1920, 100, 3840, 2160) })
        {
            var whole = new Fit(desktop, 1600, 900);
            foreach (var (x, y) in new[] { (800, 450), (700, 300), (1500, 720), (0, 0), (1599, 0), (0, 899), (1599, 899) })
            {
                var actual = whole.Switched(x, y);
                Assert.True(actual.Actual);
                Assert.Equal(new(0, 0, 1600, 900), actual.Shown);
                Assert.Equal(whole.ToDesktop(x, y), actual.ToDesktop(x, y));
                var (left, top) = actual.ToDesktop(0, 0);
                Assert.Equal((left + 7, top + 9), actual.ToDesktop(7, 9));
                Assert.Equal(actual.Part, actual.Part.Intersect(desktop));
                Assert.Equal(desktop, actual.Switched(5, 5).Part);
            }
        }
        // Beside the picture there is nothing to keep in place, but the view still stays on the desktop.
        Assert.Equal(0, new Fit(new(0, 0, 3840, 2160), 1900, 1000).Switched(0, 500).Part.X);
    }

    [Fact]
    public void The_view_moves_as_far_as_the_desktop_goes()
    {
        var view = new Fit(new(-1920, 100, 3840, 2160), 1900, 1000, Actual: true);
        Assert.Equal(new(-1920, 100, 1900, 1000), view.Part);
        Assert.Equal(new(-1910, 120, 1900, 1000), view.Moved(10, 20).Part);
        var end = view.Moved(99999, 99999);
        Assert.Equal((1920, 2260), (end.Part.Right, end.Part.Bottom));
        Assert.Equal(end.Part with { X = end.Part.X - 1 }, end.Moved(-1, 5).Part);              // no slack to take up first
        Assert.Equal(view.Part, view.Moved(-5, -5).Part);

        var grown = end with { Width = 2500, Height = 1500 };                                   // the window was made larger
        Assert.Equal((1920, 2260, 2500, 1500), (grown.Part.Right, grown.Part.Bottom, grown.Part.Width, grown.Part.Height));

        var roomy = new Fit(new(0, 0, 800, 600), 1000, 1000, Actual: true).Moved(50, 50);
        Assert.Equal((new(0, 0, 800, 600), new(100, 200, 800, 600)), (roomy.Part, roomy.Shown));
        Assert.False(roomy.Cramped);
        Assert.True(view.Cramped);
        Assert.Equal(default, (view with { Width = 0, Height = 0 }).Shown);                     // minimised
    }

    [Fact]
    public void Only_a_pointer_near_an_edge_pulls_the_view_and_the_nearer_the_faster()
    {
        var view = new Fit(new(0, 0, 3840, 2160), 1900, 1000, Actual: true);
        for (int x = 64; x < 1836; x += 4) Assert.Equal(default, view.Pull(x, 500));
        for (int y = 64; y < 936; y += 4) Assert.Equal(default, view.Pull(950, y));
        for (int x = 1836; x < 1899; x++) Assert.True(view.Pull(x + 1, 500).Right > view.Pull(x, 500).Right);
        for (int y = 63; y > 0; y--) Assert.True(view.Pull(950, y - 1).Down < view.Pull(950, y).Down);
        Assert.Equal((3000, -3000), view.Pull(1899, 0));
        Assert.Equal((3000, -3000), view.Pull(5000, -5000));                                    // dragged out of the window
        Assert.InRange(view.Pull(1845, 500).Right, 1, 100);                                     // just inside: slow enough to click
        Assert.Equal(default, (view with { Actual = false }).Pull(0, 0));
        Assert.Equal(default, (view with { Width = 60 }).Pull(30, 500));                        // even a tiny window has a middle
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

        // The same goes for how see-through it is, if that matters.
        var solid = (uint[])to.Clone();
        Shrink.Average(from, to, w, h, seeThrough: true);
        Assert.Equal(solid.Select(p => p & 0xFFFFFF), to.Take(w * h).Select(p => p & 0xFFFFFF));
        if (w == width) Assert.Equal(from.Pixels.Where((_, i) => i % 4 == 3), to.Select(p => (byte)(p >> 24)));
        else Assert.InRange(to.Average(p => (double)(p >> 24)), 100, 156);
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
        var server = new HostServer(0, token, _ => (() => { ticks++; return ticks % 3 == 0 ? Packed.Pack([0, 0, 0]) : null; }, allowed ? e => { lock (done) done.Add(e); } : null, new Nothing()));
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
