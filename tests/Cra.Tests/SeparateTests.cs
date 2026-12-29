using Cra.Core;
using static Cra.Core.WindowKind;
using static Cra.Core.WindowState;

namespace Cra.Tests;

/// <summary>A far desktop that does as it is told, more or less like Windows.</summary>
sealed class FarSide
{
    public readonly List<WindowInfo> Windows = [];          // from the top down
    public Rect Desktop = new(0, 0, 3840, 2160);
    public int Done;
    /// <summary>Windows that won't be made active, or won't be this small.</summary>
    public readonly HashSet<uint> Refusing = [];
    public (int Width, int Height) Smallest = (1, 1);
    readonly Dictionary<uint, WindowState> _before = [];

    public WindowInfo this[uint id] { get => Windows.Find(w => w.Id == id)!; set => Windows[Windows.FindIndex(w => w.Id == id)] = value; }

    public void Open(uint id, Rect bounds, WindowKind kind = Window, uint owner = 0, WindowState state = Normal, bool active = true)
    {
        Windows.Insert(0, new(id, $"Window {id}", bounds, state, owner, false, kind));
        if (active && kind != Popup) MakeActive(id);
    }

    public void MakeActive(uint id)
    {
        if (this[id].State == Minimised) this[id] = this[id] with { State = _before.GetValueOrDefault(id) };
        for (int i = 0; i < Windows.Count; i++) Windows[i] = Windows[i] with { Active = Windows[i].Id == id };
        var w = this[id];
        Windows.Remove(w);
        Windows.Insert(0, w);
    }

    public void MakeSmall(uint id)
    {
        if (this[id].State == Minimised) return;
        _before[id] = this[id].State;
        this[id] = this[id] with { State = Minimised, Active = false };
        PickActive();
    }

    public void Remove(uint id)
    {
        foreach (var owned in Windows.Where(w => w.Owner == id).ToArray()) Remove(owned.Id);
        Windows.RemoveAll(w => w.Id == id);
        PickActive();
    }

    void PickActive()
    {
        if (!Windows.Any(w => w.Active) && Windows.Find(w => w.State != Minimised && w.Kind != Popup) is { } next) MakeActive(next.Id);
    }

    public void Do(InputEvent e)
    {
        uint id = (uint)e.A;
        if (Windows.Any(w => w.Id == id))
            switch (e.Kind)
            {
                case InputKind.Activate when !Refusing.Contains(id): MakeActive(id); break;
                case InputKind.Place: this[id] = this[id] with { State = Normal, Bounds = e.Bounds with { Width = Math.Max(Smallest.Width, e.Bounds.Width), Height = Math.Max(Smallest.Height, e.Bounds.Height) } }; break;
                case InputKind.Minimise: MakeSmall(id); break;
                case InputKind.Close: Remove(id); break;
            }
        if (e.IsOrder) Done++;
    }
}

public class SeparateTests
{
    static readonly Rect Screen = new(0, 0, 1920, 1040), Far = new(0, 0, 3840, 2160);
    readonly FarSide _far = new();
    readonly List<InputEvent> _sent = [];
    readonly WindowPlan _plan = new(_ => Screen) { Home = new(100, 100, 300, 200) };

    public SeparateTests() => _plan.Send = _sent.Add;

    void Look() => _plan.Update(_far.Windows, _far.Desktop, _far.Done);
    void Carry() { foreach (var e in _sent.ToArray()) _far.Do(e); _sent.Clear(); Look(); }
    LocalWindow Here(uint id) => _plan.Windows.Single(w => w.Id == id);

    [Fact]
    public void Windows_at_an_edge_there_are_at_that_edge_here_and_at_actual_size()
    {
        Assert.Equal(new(0, 0, 1000, 700), Sight.For(new(0, 0, 1000, 700), Far, Screen).ToHere(new(0, 0, 1000, 700)));
        Rect right = new(2840, 1460, 1000, 700), middle = new(1420, 730, 1000, 700);
        Assert.Equal(new(920, 340, 1000, 700), Sight.For(right, Far, Screen).ToHere(right));
        Assert.Equal(new(460, 170, 1000, 700), Sight.For(middle, Far, Screen).ToHere(middle));

        // Too big for this screen: shrunk, and in proportion.
        Rect whole = new(0, 0, 3840, 2120);
        var here = Sight.For(whole, Far, Screen).ToHere(whole);
        Assert.Equal(1040, here.Height);
        Assert.InRange(here.Width, 1883, 1885);
        Assert.Equal(here, here.Intersect(Screen));
    }

    [Fact]
    public void All_that_can_be_seen_of_a_window_here_can_be_clicked_there()
    {
        var random = new Random(1);
        foreach (var far in new Rect[] { Far, new(-1920, 100, 3840, 2160), new(0, 0, 1366, 768) })
            foreach (var screen in new Rect[] { Screen, new(1920, -200, 2560, 1400) })
                for (int i = 0; i < 2000; i++)
                {
                    Rect w = new(far.X + random.Next(-300, far.Width), far.Y + random.Next(-300, far.Height), random.Next(1, 4200), random.Next(1, 2400));
                    var sight = Sight.For(w, far, screen);
                    var seen = sight.ToHere(w).Intersect(screen);
                    if (seen.IsEmpty || w.Width > far.Width || w.Height > far.Height || w.Intersect(far).IsEmpty) continue;
                    foreach (var (x, y) in new[] { (seen.X, seen.Y), (seen.Right - 1, seen.Bottom - 1), (seen.X + seen.Width / 2, seen.Y + seen.Height / 2) })
                    {
                        var (fx, fy) = sight.ToFar(x, y);
                        // A pixel of the shrunk picture covers a few of the far ones, so the last may be off by that much.
                        double slack = sight.Scale == 1 ? 0 : 1 / sight.Scale;
                        Assert.InRange(fx, far.X - slack, far.Right - 1 + slack);
                        Assert.InRange(fy, far.Y - slack, far.Bottom - 1 + slack);
                        Assert.InRange(fx, w.X - slack, w.Right - 1 + slack);
                    }
                }
    }

    [Fact]
    public void Dragging_by_the_far_title_bar_follows_the_mouse_and_never_feeds_back()
    {
        _far.Open(1, new(500, 300, 1000, 700));
        Look();
        Rect start = Here(1).Bounds;
        int mx = start.X + 400, my = start.Y + 10;
        _plan.Hold();
        var (grabX, grabY) = _plan.ToFar(1, mx, my);
        Assert.Equal((900, 310), (grabX, grabY));
        var late = new Queue<(int X, int Y)>();
        for (int step = 1; step <= 60; step++)
        {
            // The far window is always some steps behind the mouse, and this one shows it where it was then.
            late.Enqueue(_plan.ToFar(1, mx + step * 7, my + step * 3));
            if (late.Count > 5)
            {
                var (x, y) = late.Dequeue();
                _far[1] = _far[1] with { Bounds = _far[1].Bounds with { X = 500 + x - grabX, Y = 300 + y - grabY } };
                Look();
                Assert.Equal((start.X + (step - 5) * 7, start.Y + (step - 5) * 3), (Here(1).Bounds.X, Here(1).Bounds.Y));
            }
        }
        Assert.Empty(_sent);
    }

    [Fact]
    public void Moving_a_window_here_moves_the_far_one_and_old_news_does_not_move_it_back()
    {
        _far.Open(1, new(500, 300, 1000, 700));
        Look();
        var (x, y) = (Here(1).Bounds.X, Here(1).Bounds.Y);
        _plan.Moved(1, x + 200, y + 50);
        Assert.Equal(new InputEvent(InputKind.Place, 1) { Bounds = new(700, 350, 1000, 700) }, Assert.Single(_sent));
        Look();                                                                     // the host hasn't got to it yet
        Assert.Equal((x + 200, y + 50), (Here(1).Bounds.X, Here(1).Bounds.Y));
        Assert.Equal((700 + 30, 350 + 40), _plan.ToFar(1, x + 230, y + 90));         // but a click now comes after it, and is meant for the new place
        Carry();
        Assert.Equal((x + 200, y + 50), (Here(1).Bounds.X, Here(1).Bounds.Y));
        Assert.Empty(_sent);

        _plan.Moved(1, 1900, 1000);                                                 // nearly off this screen, which has no such place over there
        Carry();
        Assert.Equal((1900, 1000), (Here(1).Bounds.X, Here(1).Bounds.Y));
        Assert.Equal(_far[1].Bounds, _far[1].Bounds.Intersect(Far));
        Assert.Equal((_far[1].Bounds.X + 5, _far[1].Bounds.Y + 5), _plan.ToFar(1, 1905, 1005));
        Assert.Equal((1900, 1000), (Here(1).Bounds.X, Here(1).Bounds.Y));
        Assert.Empty(_sent);
    }

    [Fact]
    public void A_window_that_is_maximised_and_restored_comes_back_where_it_was()
    {
        _far.Open(1, new(500, 300, 1000, 700));
        Look();
        _plan.Moved(1, 33, 44);
        Carry();
        Rect normal = _far[1].Bounds;
        _far[1] = _far[1] with { State = Maximised, Bounds = new(0, 0, 3840, 2120) };
        Look();
        Assert.Equal(Here(1).Bounds, Here(1).Bounds.Intersect(Screen));
        Assert.Equal(1040, Here(1).Bounds.Height);
        var (x, y) = _plan.ToFar(1, Here(1).Bounds.Right - 5, Here(1).Bounds.Y + 5);                // its X, in the corner
        Assert.InRange(x, 3840 - 12, 3839);
        Assert.InRange(y, 9, 12);
        _far[1] = _far[1] with { State = Normal, Bounds = normal };
        Look();
        Assert.Equal(new(33, 44, 1000, 700), Here(1).Bounds);

        // Dragged out of being maximised, it stays under the mouse, and changes size when let go.
        _far[1] = _far[1] with { State = Maximised, Bounds = new(0, 0, 3840, 2120) };
        Look();
        _plan.Hold();
        var (fx, fy) = _plan.ToFar(1, 900, 300);
        _far[1] = _far[1] with { State = Normal, Bounds = new(fx - 400, fy - 10, 1000, 700) };
        Look();
        Assert.InRange(Here(1).Bounds.Width, 480, 500);
        _plan.LetGo(900, 300);
        Assert.Equal(new(500, 290, 1000, 700), Here(1).Bounds);
        Assert.Empty(_sent);
    }

    [Fact]
    public void One_too_big_for_this_screen_can_be_fitted_to_it()
    {
        _far.Open(1, new(0, 0, 3840, 2120), state: Maximised);
        Look();
        _plan.Fit(1);
        Assert.Equal(Screen, Here(1).Bounds);
        Carry();
        Assert.Equal((Normal, new(0, 0, 1920, 1040)), (_far[1].State, _far[1].Bounds));
        Assert.Equal(Screen, Here(1).Bounds);
        _plan.Fit(1);                                       // it does already
        Assert.Empty(_sent);

        _far.Open(2, new(100, 100, 3000, 1500));
        _far.Smallest = (2500, 1);                          // it doesn't want to be that narrow
        Look();
        _plan.Fit(2);
        Carry();
        Assert.Equal(2500, _far[2].Bounds.Width);
        Assert.Equal(1920, Here(2).Bounds.Width);
        Assert.Empty(_sent);
    }

    [Fact]
    public void Menus_and_dialogs_are_where_they_are_over_there_seen_from_their_window()
    {
        _far.Open(1, new(500, 300, 1000, 700));
        _far.Open(2, new(520, 340, 200, 300), Popup, 1);
        _far.Open(3, new(800, 500, 400, 200), Dialog, 1);
        Look();
        Rect w = Here(1).Bounds;
        Assert.Equal(new(w.X + 20, w.Y + 40, 200, 300), Here(2).Bounds);
        Assert.Equal(new(w.X + 300, w.Y + 200, 400, 200), Here(3).Bounds);
        Assert.Equal((1u, 1u, 0u), (Here(2).Owner, Here(3).Owner, Here(1).Owner));

        // Near the edge of this screen, but not of the far one: on the screen all the same, and clicks still go to the right place.
        _plan.Moved(1, 1700, 900);
        Carry();
        Rect menu = _far[2].Bounds with { X = _far[1].Bounds.X + 20, Y = _far[1].Bounds.Y + 40 };
        _far[2] = _far[2] with { Bounds = menu };
        Look();
        Assert.Equal(new(1720, 740, 200, 300), Here(2).Bounds);
        Assert.Equal((menu.X + 7, menu.Y + 9), _plan.ToFar(2, 1727, 749));

        // In a shrunk window they shrink with it.
        _far.Open(4, new(0, 0, 3840, 2120), state: Maximised);
        _far.Open(5, new(400, 200, 300, 400), Popup, 4);
        Look();
        Rect big = Here(4).Bounds, small = Here(5).Bounds;
        double scale = 1040.0 / 2120;
        Assert.InRange(small.X, big.X + 400 * scale - 1, big.X + 400 * scale + 1);
        Assert.InRange(small.Width, 300 * scale - 1, 300 * scale + 1);
    }

    [Fact]
    public void The_active_window_is_the_same_on_both_sides()
    {
        _far.Open(1, new(100, 100, 800, 600));
        _far.Open(2, new(200, 200, 800, 600));
        Look();
        Assert.Equal(2u, _plan.Active);

        _plan.Activated(1);
        Look();                                             // the host still says 2, from before the click arrived
        Assert.Equal(1u, _plan.Active);
        Carry();
        Assert.Equal((1u, true), (_plan.Active, _far[1].Active));

        _far.Open(3, new(300, 300, 300, 200), Dialog, 1);     // a program opens a dialog
        Look();
        Assert.Equal(3u, _plan.Active);
        _far.Open(4, new(300, 300, 100, 200), Popup, 3);
        for (int i = 0; i < _far.Windows.Count; i++) _far.Windows[i] = _far.Windows[i] with { Active = _far.Windows[i].Id == 4 };
        Look();
        Assert.Equal(3u, _plan.Active);                     // a menu that took the keyboard over there: here its window keeps it
        Assert.Empty(_sent);

        _far.Refusing.Add(2);                               // such as one that runs as administrator
        _plan.Activated(2);
        Assert.Equal(2u, _plan.Active);
        Carry();
        Assert.Equal(3u, _plan.Active);
        Assert.Empty(_sent);
    }

    [Fact]
    public void Someone_who_can_only_look_can_still_choose_what_is_in_front_here()
    {
        _plan.Send = null;
        _far.Open(1, new(100, 100, 800, 600));
        _far.Open(2, new(200, 200, 800, 600));
        Look();
        _plan.Activated(1);
        _plan.Moved(1, 5, 6);
        Look();
        Assert.Equal((1u, 5, 6), (_plan.Active, Here(1).Bounds.X, Here(1).Bounds.Y));
        _far.Open(3, new(200, 200, 800, 600));
        Look();
        Assert.Equal(3u, _plan.Active);
    }

    [Fact]
    public void Minimising_and_coming_back_works_from_both_sides()
    {
        _far.Open(1, new(0, 0, 3840, 2120), state: Maximised);
        _far.Open(2, new(200, 200, 800, 600));
        Look();
        Rect big = Here(1).Bounds, small = Here(2).Bounds;
        _far.MakeSmall(2);
        Rect with = new(192, 200, 816, 608);                // Windows adds the invisible borders
        _far[2] = _far[2] with { Bounds = with };
        Look();
        Assert.Equal((true, small, 1u), (Here(2).Minimised, Here(2).Bounds, _plan.Active));
        _plan.Activated(2);                                 // its taskbar button here
        Assert.False(Here(2).Minimised);
        Look();
        Assert.Equal((false, small), (Here(2).Minimised, Here(2).Bounds));
        _far[2] = _far[2] with { Bounds = new(200, 200, 800, 600) };
        Carry();
        Assert.Equal((false, small, Normal), (Here(2).Minimised, Here(2).Bounds, _far[2].State));

        _plan.Minimised(1);
        Look();
        Assert.True(Here(1).Minimised);
        Carry();
        Assert.Equal(Minimised, _far[1].State);
        _plan.Activated(1);
        Look();
        Assert.Equal((false, big), (Here(1).Minimised, Here(1).Bounds));
        Carry();
        Assert.Equal((false, big, Maximised), (Here(1).Minimised, Here(1).Bounds, _far[1].State));
        Assert.Empty(_sent);
    }

    [Fact]
    public void Closing_only_asks()
    {
        _far.Open(1, new(100, 100, 800, 600));
        Look();
        _plan.Close(1);
        Assert.Equal([new(InputKind.Close, 1)], _sent);
        _sent.Clear();
        _far.Done++;                                        // it asks about unsaved work instead
        _far.Open(2, new(300, 300, 300, 200), Dialog, 1);
        Look();
        Assert.Equal((2, 2u), (_plan.Windows.Count, _plan.Active));
        _far.Remove(1);
        Look();
        Assert.Empty(_plan.Windows);
        Assert.Equal(0u, _plan.Active);
    }

    /// <summary>Both sides act at random while everything is under way in both directions. Then it goes quiet.</summary>
    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6), InlineData(7), InlineData(8), InlineData(9), InlineData(10), InlineData(11), InlineData(12)]
    public void Whatever_both_sides_do_at_once_they_end_up_in_step_and_then_stop(int seed)
    {
        var random = new Random(seed);
        Queue<InputEvent> going = [];
        Queue<(WindowInfo[] Windows, int Done)> coming = [];
        int sent = 0, acts = 0;
        uint next = 1;
        _plan.Send = e => { going.Enqueue(e); sent++; };
        Rect AnyPlace() => new(random.Next(-100, 3000), random.Next(-50, 1500), random.Next(100, 2200), random.Next(80, 1200));
        uint Any() => _far.Windows.Count == 0 ? 0 : _far.Windows[random.Next(_far.Windows.Count)].Id;

        for (int step = 0; step < 4000; step++)
        {
            bool quiet = step > 3800;
            if (!quiet && random.Next(4) == 0)              // something happens over there
                switch (random.Next(7))
                {
                    case 0 or 1 when _far.Windows.Count < 8: _far.Open(next++, AnyPlace(), (WindowKind)random.Next(3), Any()); break;
                    case 2 when Any() is var id and not 0: _far.Remove(id); break;
                    case 3 when Any() is var id and not 0 && _far[id].Kind != Popup: _far.MakeActive(id); break;
                    case 4 when Any() is var id and not 0 && _far[id].Kind == Window: _far.MakeSmall(id); break;
                    case 5 when Any() is var id and not 0 && _far[id].State == Normal: _far[id] = _far[id] with { Bounds = AnyPlace() }; break;
                    case 6 when Any() is var id and not 0 && _far[id] is { State: not Minimised, Kind: Window } w:
                        _far[id] = w.State == Normal ? w with { State = Maximised, Bounds = new(0, 0, 3840, 2120) } : w with { State = Normal, Bounds = AnyPlace() };
                        break;
                }
            if (!quiet && random.Next(6) == 0 && _plan.Windows.Count > 0)               // and here
            {
                var w = _plan.Windows[random.Next(_plan.Windows.Count)];
                switch (random.Next(5))
                {
                    case 0 when w.Kind != Popup: _plan.Activated(w.Id); acts++; break;
                    case 1 when w.Kind == Window && !w.Minimised: _plan.Minimised(w.Id); acts++; break;
                    case 2 when !w.Minimised: _plan.Moved(w.Id, random.Next(-50, 1800), random.Next(0, 1000)); acts++; break;
                    case 3: _plan.Close(w.Id); acts++; break;
                    case 4 when !w.Minimised: _plan.Fit(w.Id); acts++; break;
                }
            }
            if (going.Count > 0 && random.Next(3) == 0) _far.Do(going.Dequeue());
            if (random.Next(2) == 0) coming.Enqueue(([.. _far.Windows], _far.Done));
            if (coming.Count > 0 && random.Next(2) == 0) { var (windows, done) = coming.Dequeue(); _plan.Update(windows, _far.Desktop, done); }
            Assert.True(sent <= acts, "following the far side gave an order");
        }
        while (going.Count > 0) _far.Do(going.Dequeue());
        Look();
        Assert.Empty(going);

        Assert.Equal(_far.Windows.Where(w => w.Kind != Popup).Select(w => w.Id), _plan.Windows.Where(w => w.Kind != Popup).Select(w => w.Id));
        foreach (var here in _plan.Windows)
        {
            var there = _far[here.Id];
            Assert.Equal(there.State == Minimised, here.Minimised);
            if (here.Minimised) continue;
            double scale = Math.Min(1, Math.Min(1920.0 / there.Bounds.Width, 1040.0 / there.Bounds.Height));
            if (here.Owner == 0) Assert.InRange(here.Bounds.Width, there.Bounds.Width * scale - 1, there.Bounds.Width * scale + 1);
            var middle = (X: here.Bounds.X + here.Bounds.Width / 2, Y: here.Bounds.Y + here.Bounds.Height / 2);
            var (x, y) = _plan.ToFar(here.Id, middle.X, middle.Y);
            Assert.InRange(x, there.Bounds.X + there.Bounds.Width / 2 - 8, there.Bounds.X + there.Bounds.Width / 2 + 8);
            Assert.InRange(y, there.Bounds.Y + there.Bounds.Height / 2 - 8, there.Bounds.Y + there.Bounds.Height / 2 + 8);
        }
        uint active = _far.Windows.Find(w => w.Active)?.Id ?? 0;
        if (active != 0) Assert.Equal(active, _plan.Active);
    }

    // ---- What goes over the wire for it

    [Fact]
    public void Orders_arrive_as_they_were_given()
    {
        InputEvent[] orders = [new(InputKind.Aim, 7), new(InputKind.Activate, int.MaxValue), new(InputKind.Place, 3) { Bounds = new(-1900, 50, 3840, 2120) }, new(InputKind.Minimise, 1), new(InputKind.Close, 2), new(InputKind.Move, 1, 2)];
        Assert.Equal(orders, InputEvent.Unpack(InputEvent.Pack([.. orders])));
        Assert.Equal([false, true, true, true, true, false], orders.Select(o => o.IsOrder));
        foreach (var bad in new InputEvent[] { new(InputKind.Aim), new(InputKind.Close, -1), new(InputKind.Place, 1), new(InputKind.Place, 1) { Bounds = new(1 << 20, 0, 5, 5) } })
            Assert.Throws<ProtocolException>(() => InputEvent.Unpack(InputEvent.Pack([bad])));
    }

    [Fact]
    public void A_viewer_with_separate_windows_learns_their_kind_and_what_was_done()
    {
        WindowInfo menu = new(2, "", new(5, 5, 50, 60), Normal, 1, false, Popup), window = new(1, "One", new(0, 0, 100, 100), Normal, 0, true);
        var encoder = new SceneEncoder { Separate = true };
        var scene = new Scene { Separate = true };
        var none = new Dictionary<uint, Picture>();
        scene.Apply(encoder.Encode([menu, window], none, done: 0)!);
        Assert.Equal([menu, window], scene.Windows);
        Assert.Null(encoder.Encode([menu, window], none, done: 0));
        scene.Apply(encoder.Encode([menu, window], none, done: 3)!);
        Assert.Equal(3, scene.Done);
        scene.Apply(encoder.Encode([menu with { Kind = Dialog }, window], none, done: 3)!);
        Assert.Equal(Dialog, scene.Windows.First().Kind);

        Assert.Equal(0, scene.PictureNumber(1));
        var pixels = new byte[100 * 100 * 4];
        pixels[5] = 9;
        scene.Apply(encoder.Encode([menu with { Kind = Dialog }, window], new Dictionary<uint, Picture> { [1] = new(pixels, 100, 100) }, done: 3)!);
        Assert.Equal((1, 0), (scene.PictureNumber(1), scene.PictureNumber(2)));

        // The viewers people already have are told none of it, and would refuse it.
        byte[] old = new SceneEncoder().Encode([menu, window], none, done: 3)!;
        var one = new Scene();
        one.Apply(old);
        Assert.Equal([menu with { Kind = Window }, window], one.Windows);
        Assert.Equal(0, one.Done);
        Assert.Equal(old, new SceneEncoder().Encode([menu with { Kind = Window }, window], none));
    }

    [Fact]
    public void Each_viewer_says_what_it_is_and_older_ones_are_still_welcome()
    {
        byte[] token = [.. Enumerable.Range(0, Wire.TokenBytes).Select(i => (byte)i)];
        // What the version before this one sent, byte for byte.
        Assert.Equal([0x43, 0x52, 0x41, 0x03, .. token], Wire.Hello(token, separate: false));
        Assert.Equal(false, Wire.IsSeparate(Wire.Hello(token, false)));
        Assert.Equal(true, Wire.IsSeparate(Wire.Hello(token, true)));
        foreach (byte[] other in new byte[][] { [], [0x43, 0x52, 0x41, 0x04], [0x43, 0x52, 0x41, 0x05, .. token], [0x43, 0x52, 0x42, 0x03, .. token], [.. Wire.Hello(token, true), 0] })
            Assert.Null(Wire.IsSeparate(other));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_host_hears_which_kind_of_viewer_it_has(bool separate)
    {
        bool? heard = null;
        var server = new HostServer(0, new byte[Wire.TokenBytes], wants => { heard = wants; return (() => new SceneEncoder { Separate = wants }.Encode([], new Dictionary<uint, Picture>(), new(0, 0, 9, 9)), null, new Nothing()); });
        server.Listen();
        using var stop = new CancellationTokenSource(10_000);
        Task running = server.RunAsync(stop.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ViewerClient.RunAsync(server.Port, new byte[Wire.TokenBytes], new Scene { Separate = separate }, _ => stop.Cancel(), stop.Token));
        await running;
        Assert.Equal(separate, heard);
    }

    sealed class Nothing : IDisposable { public void Dispose() { } }
}
