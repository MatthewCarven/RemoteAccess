using Cra.Core;

namespace Cra.Tests;

public class CopyingTests
{
    /// <summary>A clipboard that exists only here.</summary>
    sealed class FakeClipboard : IClipboard
    {
        Copied _now = new(Found.Nothing);
        public uint Number { get; private set; } = 7;
        public int Reads, BusyFor;
        public string? Text => _now.Text;
        public void Copy(string text) => Set(new(Found.Text, text));
        public void Set(Copied c) { _now = c; Number++; }
        public Copied Read() { Reads++; return BusyFor-- > 0 ? new(Found.Busy) : _now; }
        public bool Put(string text) { Copy(text); return true; }
    }

    static readonly InputEvent Arrives = new(InputKind.Locks), Leaves = new(InputKind.ReleaseAll);
    static InputEvent Sends(string text) => new(InputKind.Copied) { Text = text };

    static Copied? Soon(HostCopying host)
    {
        for (int i = 0; i < 100; i++) { if (host.Poll() is { } c) return c; Thread.Sleep(2); }
        return null;
    }

    [Fact]
    public void Only_what_is_copied_while_the_viewer_is_in_use_goes_to_it()
    {
        var clipboard = new FakeClipboard();
        long now = 0;
        clipboard.Copy("from before");
        var host = new HostCopying(clipboard, () => now);
        clipboard.Copy("nobody is looking");
        Assert.Null(Soon(host));
        host.Act(Arrives);
        Assert.Null(Soon(host));
        Assert.Equal(0, clipboard.Reads);

        clipboard.Copy("mine");
        Assert.Equal(new(Found.Text, "mine"), Soon(host));
        Assert.Null(Soon(host));                                            // once

        host.Act(Leaves);
        now += 500;
        clipboard.Copy("copied, and straight on to another window");
        Assert.Equal("copied, and straight on to another window", Soon(host)?.Text);
        now += 5000;
        clipboard.Copy("someone at that computer");
        Assert.Null(Soon(host));
        host.Act(Arrives);
        Assert.Null(Soon(host));
    }

    [Fact]
    public void What_came_from_the_viewer_does_not_go_back()
    {
        var clipboard = new FakeClipboard();
        var host = new HostCopying(clipboard, () => 0);
        host.Act(Arrives);
        host.Act(Sends("hello"));
        Assert.Equal("hello", clipboard.Text);
        Assert.Null(Soon(host));
        clipboard.Copy("hello");                                            // the same words, copied there
        Assert.Equal("hello", Soon(host)?.Text);
    }

    [Fact]
    public void A_busy_clipboard_is_tried_again()
    {
        var clipboard = new FakeClipboard();
        var host = new HostCopying(clipboard, () => 0);
        host.Act(Arrives);
        clipboard.Copy("patience");
        clipboard.BusyFor = 5;
        Assert.Equal("patience", Soon(host)?.Text);
        clipboard.Set(new(Found.Private));
        Assert.Equal(new(Found.Private), Soon(host));
        clipboard.Set(new(Found.Nothing));                                  // a picture, say
        Assert.Null(Soon(host));
    }

    static async Task<List<InputEvent>> Sent(InputQueue queue)
    {
        queue.Add(new(InputKind.Wheel, 1));                                 // so there is always something
        List<InputEvent> all = [];
        using var stop = new CancellationTokenSource(5000);
        while (all is not [.., { Kind: InputKind.Wheel }]) all.AddRange(InputEvent.Unpack(await queue.TakeAsync(stop.Token)));
        return all[..^1];
    }

    [Fact]
    public async Task The_viewer_sends_a_copy_once_and_before_the_key_that_pastes_it()
    {
        var clipboard = new FakeClipboard();
        var queue = new InputQueue();
        var viewer = new ViewerCopying(clipboard, queue);
        clipboard.Copy("one");
        Assert.Empty(await Sent(queue));                                    // not in use yet
        viewer.Arrive();
        viewer.Offer();
        Assert.Equal([Sends("one")], await Sent(queue));

        clipboard.Copy("two \r\nna\u00efve \U0001F600");
        clipboard.BusyFor = 1;
        viewer.Offer();                                                     // Ctrl goes down
        queue.Add(new(InputKind.Key, 0xA2, 0x1D, true));
        viewer.Offer();                                                     // V goes down
        queue.Add(new(InputKind.Key, 0x56, 0x2F, true));
        Assert.Equal([new(InputKind.Key, 0xA2, 0x1D, true), Sends("two \r\nna\u00efve \U0001F600"), new(InputKind.Key, 0x56, 0x2F, true)], await Sent(queue));

        clipboard.Set(new(Found.Private));
        viewer.Offer();
        Assert.Contains("private", viewer.Note);
        clipboard.Set(new(Found.TooBig));
        viewer.Offer();
        Assert.Contains("1 MB", viewer.Note);
        Assert.Empty(await Sent(queue));
        clipboard.Copy("three");
        viewer.Offer();
        Assert.Equal("", viewer.Note);
        Assert.Equal([Sends("three")], await Sent(queue));
    }

    [Fact]
    public async Task What_the_host_copied_arrives_unless_something_newer_was_copied_here()
    {
        var clipboard = new FakeClipboard();
        var queue = new InputQueue();
        var viewer = new ViewerCopying(clipboard, queue);
        viewer.Arrive();
        await Sent(queue);
        viewer.Take(new(Found.Text, "from there"));
        Assert.Equal("from there", clipboard.Text);
        viewer.Offer();
        Assert.Empty(await Sent(queue));                                    // it doesn't go back

        viewer.Leave();
        viewer.Take(new(Found.Text, "a little late"));
        Assert.Equal("a little late", clipboard.Text);
        clipboard.Copy("newer, from here");
        viewer.Take(new(Found.Text, "much too late"));
        Assert.Equal("newer, from here", clipboard.Text);
    }

    [Fact]
    public void Copies_survive_the_trip_in_both_directions()
    {
        string text = string.Concat(Enumerable.Range(0, 60_000).Select(i => (char)('a' + i % 26))) + "\r\n\u4f60\u597d \U0001F600";
        List<InputEvent> waiting = [new(InputKind.Move, 1, 2), Sends(text), new(InputKind.Key, 0x56, 0x2F, true)], arrived = [];
        while (waiting.Count > 0) arrived.AddRange(InputEvent.Unpack(InputEvent.Pack(waiting)));
        Assert.Equal([new(InputKind.Move, 1, 2), Sends(text), new(InputKind.Key, 0x56, 0x2F, true)], arrived);
        Assert.Throws<ProtocolException>(() => InputEvent.Unpack(new byte[InputEvent.MaxMessage + 1]));

        var none = new Dictionary<uint, Picture>();
        var encoder = new SceneEncoder();
        var scene = new Scene();
        scene.Apply(encoder.Encode([], none, copied: new(Found.Text, text))!);
        Assert.Equal((1, new Copied(Found.Text, text)), (scene.Copies, scene.Copied));
        Assert.Null(encoder.Encode([], none));
        scene.Apply(encoder.Encode([], none, copied: new(Found.TooBig))!);
        Assert.Equal((2, new Copied(Found.TooBig)), (scene.Copies, scene.Copied));
    }
}
