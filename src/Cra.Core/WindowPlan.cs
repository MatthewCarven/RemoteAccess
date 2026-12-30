namespace Cra.Core;

/// <summary>
/// Where the far desktop lies on this computer's screen, as one window sees it: a point here is the far point times Scale, plus
/// X and Y. Every separate window has a sight of its own, and it stays the same while the window moves. So the mouse's place
/// over there never depends on where the window is at the moment, and dragging a window by its far title bar can't chase itself.
/// </summary>
public readonly record struct Sight(double Scale, double X, double Y)
{
    /// <summary>The sight in which this far point is at that point here.</summary>
    public static Sight At(double scale, int farX, int farY, int x, int y) => new(scale, x - farX * scale, y - farY * scale);

    /// <summary>Actual size, or as large as fits if that is too big for the screen.</summary>
    public static double ScaleFor(Rect window, Rect screen) => Math.Min(1, Math.Min((double)screen.Width / window.Width, (double)screen.Height / window.Height));

    /// <summary>
    /// A window as far along this screen as it is along the far desktop: at an edge there, at that edge here. All that shows here
    /// is then on the far desktop too. Whatever isn't, the mouse couldn't reach.
    /// </summary>
    public static Sight For(Rect window, Rect desktop, Rect screen)
    {
        double scale = ScaleFor(window, screen);
        return At(scale, window.X, window.Y, Along(window.X, window.Width, desktop.X, desktop.Width, screen.X, screen.Width),
            Along(window.Y, window.Height, desktop.Y, desktop.Height, screen.Y, screen.Height));

        int Along(int at, int size, int farStart, int farLength, int start, int length)
        {
            double room = length - size * scale, farRoom = farLength - size;
            // Hanging over an edge there, it hangs over here as well. Wholly outside, it couldn't be seen here either, so it isn't.
            double over = farRoom < 0 || at + size <= farStart || at >= farStart + farLength ? 0 : Math.Min(0, at - farStart) + Math.Max(0, at + size - farStart - farLength);
            double share = over < 0 ? 0 : over > 0 ? 1 : farRoom <= 0 ? 0.5 : Math.Clamp((at - farStart) / farRoom, 0, 1);
            return start + (int)Math.Round(share * room + over * scale);
        }
    }

    public Rect ToHere(Rect far) => new((int)Math.Round(X + far.X * Scale), (int)Math.Round(Y + far.Y * Scale),
        Math.Max(1, (int)Math.Round(far.Width * Scale)), Math.Max(1, (int)Math.Round(far.Height * Scale)));

    public (int X, int Y) ToFar(int x, int y) => ((int)Math.Floor((x + 0.5 - X) / Scale), (int)Math.Floor((y + 0.5 - Y) / Scale));

    public bool Matches(Sight other) => Scale == other.Scale && Math.Abs(X - other.X) < 0.01 && Math.Abs(Y - other.Y) < 0.01;
}

/// <summary>What a separate window on this computer should be like.</summary>
/// <param name="Owner">The window it stays above, or 0.</param>
/// <param name="Bounds">Where it goes. For a minimised one, where it goes when it is back.</param>
/// <param name="Scale">How large its picture is drawn: 1 is actual size.</param>
public sealed record LocalWindow(uint Id, string Title, WindowKind Kind, uint Owner, Rect Bounds, double Scale, bool Minimised);

/// <summary>
/// Keeps separate windows on this computer in step with the far ones. It decides, and has no windows itself.
/// What a person does here goes over as an order. The host counts those it has carried out, and until an order for a window is
/// counted, what the host says about that window is old news. What happens over there is followed here, and following never
/// gives an order. So the two sides can't chase each other.
/// </summary>
/// <param name="screenNear">The usable part of the screen that this place here is on, or is nearest to.</param>
public sealed class WindowPlan(Func<Rect, Rect> screenNear)
{
    sealed class Seat
    {
        public required WindowInfo Far;             // as it will be once its last order is carried out
        public Sight Sight, OwnersSight;
        public Sight? Unmaximised;
        public Rect Here, Checked;                  // and where the far one was when it was last known to be in reach here
        public bool Minimised, New = true;
        public WindowState Open;                    // how it is when it isn't minimised
        public int Order;
    }

    readonly Dictionary<uint, Seat> _seats = [];
    IReadOnlyList<WindowInfo> _far = [];
    Rect _desktop;
    int _orders, _done, _activeOrder;
    uint _farActive;
    bool _held;

    /// <summary>Takes orders for the host. Without it, this side can only look.</summary>
    public Action<InputEvent>? Send { get; set; }
    /// <summary>Where new windows go: the screen this is on.</summary>
    public Rect Home { get; set; }

    /// <summary>The windows there should be here, in the far order, from the top down.</summary>
    public IReadOnlyList<LocalWindow> Windows { get; private set; } = [];
    /// <summary>The one that should be active if any of them is, or 0 if that doesn't matter.</summary>
    public uint Active { get; private set; }

    /// <summary>What the host says now.</summary>
    /// <param name="done">How many orders it had carried out by then.</param>
    public void Update(IEnumerable<WindowInfo> windows, Rect desktop, int done)
    {
        (_far, _desktop, _done) = ([.. windows], desktop, done);
        Settle(null);
        FollowActive();
    }

    // ---- What a person does here

    /// <summary>A window here was made active by a person, or by Windows after they closed or minimised another.</summary>
    public void Activated(uint id)
    {
        if (!_seats.TryGetValue(id, out var seat)) return;
        Active = id;
        bool back = seat.Minimised;
        seat.Minimised = false;
        if (Order(new(InputKind.Activate, (int)id)) is not { } order) return;
        _activeOrder = order;
        if (back) (seat.Order, seat.Far) = (order, seat.Far with { State = seat.Open });
        List();
    }

    /// <summary>A minimised window is back, but perhaps not as the active one: Show Desktop brings back all of them.</summary>
    public void Restored(uint id)
    {
        if (!_seats.TryGetValue(id, out var seat) || !seat.Minimised) return;
        uint active = Active;
        Activated(id);
        if (active != id && _seats.TryGetValue(active, out var other) && !other.Minimised) Activated(active);
    }

    public void Minimised(uint id)
    {
        if (!_seats.TryGetValue(id, out var seat) || seat.Minimised) return;
        seat.Minimised = true;
        if (Order(new(InputKind.Minimise, (int)id)) is { } order) seat.Order = order;
        List();
    }

    /// <summary>Asks the far program to close it. It may have a question first, or refuse, so the window here stays until it is gone there.</summary>
    public void Close(uint id) { if (_seats.ContainsKey(id)) Order(new(InputKind.Close, (int)id)); }

    /// <summary>A window here was moved, other than by its far title bar.</summary>
    public void Moved(uint id, int x, int y)
    {
        if (!_seats.TryGetValue(id, out var seat) || (x, y) == (seat.Here.X, seat.Here.Y)) return;
        Rect was = seat.Far.Bounds, to = was;
        if (seat.Far.State == WindowState.Normal && Send is not null)
        {
            double scale = seat.Sight.Scale;
            to = Within(was with { X = (int)Math.Round((x - seat.Sight.X) / scale), Y = (int)Math.Round((y - seat.Sight.Y) / scale) }, _desktop);
            if (to != was) Place(seat, to);
        }
        // Where the far one can't go, this one goes alone.
        seat.Sight = Sight.At(seat.Sight.Scale, to.X, to.Y, x, y);
        if (seat.Far.State == WindowState.Normal) seat.Unmaximised = seat.Sight;
        seat.Here = seat.Here with { X = x, Y = y };
        Settle(null);
    }

    /// <summary>Has the far window made small enough to be shown here at actual size. A maximised one becomes as large as this screen.</summary>
    public void Fit(uint id)
    {
        if (!_seats.TryGetValue(id, out var seat) || Send is null || seat.Sight.Scale == 1 || seat.Minimised) return;
        Rect screen = screenNear(seat.Here), was = seat.Far.Bounds;
        var to = Within(was with { Width = Math.Min(was.Width, screen.Width), Height = Math.Min(was.Height, screen.Height) }, _desktop);
        Place(seat, to);
        seat.Far = seat.Far with { State = WindowState.Normal };
        seat.Sight = Sight.For(to, _desktop, screen);
        seat.Unmaximised = seat.Sight;
        seat.Here = seat.Sight.ToHere(to);
        Settle(null);
    }

    /// <summary>A mouse button went down in one of the windows. Until it is let go, nothing changes size or jumps.</summary>
    public void Hold() => _held = true;

    /// <summary>It was let go, at this point here. What was put off happens now, around that point.</summary>
    public void LetGo(int x, int y)
    {
        _held = false;
        Settle((x, y));
    }

    /// <summary>The far point under a point here, for the mouse in this window.</summary>
    public (int X, int Y) ToFar(uint id, int x, int y)
    {
        if (!_seats.TryGetValue(id, out var seat)) return (_desktop.X, _desktop.Y);
        var (farX, farY) = seat.Sight.ToFar(x, y);
        if (_held) return (farX, farY);                         // a drag may go anywhere
        var b = seat.Far.Bounds;
        return (Math.Clamp(farX, b.X, b.Right - 1), Math.Clamp(farY, b.Y, b.Bottom - 1));
    }

    // ----

    int? Order(InputEvent e)
    {
        if (Send is null) return null;
        Send(e);
        return ++_orders;
    }

    void Place(Seat seat, Rect to)
    {
        if (Order(new(InputKind.Place, (int)seat.Far.Id) { Bounds = to }) is { } order) seat.Order = order;
        seat.Far = seat.Far with { Bounds = to };
        seat.Checked = to;
    }

    void Settle((int X, int Y)? letGo)
    {
        var far = _far.ToDictionary(w => w.Id);
        foreach (uint gone in _seats.Keys.Where(id => !far.ContainsKey(id)).ToArray()) _seats.Remove(gone);
        HashSet<uint> settled = [];
        foreach (var w in _far) Settle(w);
        if (!_seats.ContainsKey(Active)) Active = 0;
        List();

        Seat? Settle(WindowInfo w)
        {
            if (!settled.Add(w.Id)) return _seats.GetValueOrDefault(w.Id);
            var owner = far.TryGetValue(w.Owner, out var o) ? Settle(o) : null;
            if (!_seats.TryGetValue(w.Id, out var seat)) _seats[w.Id] = seat = new() { Far = w };
            if (seat.Order > _done) w = w with { Bounds = seat.Far.Bounds, State = seat.Far.State };
            else seat.Minimised = w.State == WindowState.Minimised;
            // While it is minimised, Windows gives the place it would go back to, invisible borders included. The last one seen is better.
            if (w.State == WindowState.Minimised && !seat.New) w = w with { Bounds = seat.Far.Bounds };
            seat.Far = w;
            if (w.State != WindowState.Minimised) seat.Open = w.State;
            else if (!seat.New) return seat;
            if (w.Bounds.IsEmpty) return seat;
            seat.Sight = owner is null ? Alone(seat, letGo) : Beside(seat, owner);
            if (w.State == WindowState.Normal) seat.Unmaximised = seat.Sight;
            seat.Here = seat.Sight.ToHere(w.Bounds);
            seat.New = false;
            return seat;
        }
    }

    Sight Alone(Seat seat, (int X, int Y)? letGo)
    {
        if (_held && !seat.New) return seat.Sight;
        var bounds = seat.Far.Bounds;
        var screen = screenNear(seat.New ? Home : seat.Here);
        double scale = Sight.ScaleFor(bounds, screen);
        var sight = seat.Sight;
        if (seat.New || scale != sight.Scale)
        {
            if (!seat.New && letGo is { } at && seat.Sight.ToHere(bounds) is var here && at.X >= here.X && at.X < here.Right && at.Y >= here.Y && at.Y < here.Bottom)
            {
                // Dragging a maximised window by its title makes it small under the mouse, and there it should stay.
                var (x, y) = seat.Sight.ToFar(at.X, at.Y);
                sight = Sight.At(scale, x, y, at.X, at.Y);
            }
            else if (seat.Far.State == WindowState.Normal && seat.Unmaximised is { } before && before.Scale == scale) sight = before;
            else return Sight.For(bounds, _desktop, screen);
        }
        return IsInReach(seat, sight) ? sight : Sight.For(bounds, _desktop, screen);
    }

    // Menus and dialogs go where they are over there, seen from their owner. But the edge of the screen may be nearer here.
    Sight Beside(Seat seat, Seat owner)
    {
        var bounds = seat.Far.Bounds;
        var here = owner.Sight.ToHere(bounds);
        var screen = screenNear(owner.Here.IsEmpty ? here : owner.Here);
        double scale = Math.Min(owner.Sight.Scale, Sight.ScaleFor(bounds, screen));
        if (seat.Far.Kind != WindowKind.Popup && !seat.New && owner.Sight.Matches(seat.OwnersSight)
            && (_held || scale == seat.Sight.Scale && IsInReach(seat, seat.Sight))) return seat.Sight;
        seat.OwnersSight = owner.Sight;
        here = Within(here with { Width = (int)Math.Round(bounds.Width * scale), Height = (int)Math.Round(bounds.Height * scale) }, screen);
        return owner.Sight.Scale == scale && here == owner.Sight.ToHere(bounds) ? owner.Sight : Sight.At(scale, bounds.X, bounds.Y, here.X, here.Y);
    }

    // Enough of its top is on a screen to take hold of it. If only a person here moved it, that is up to them.
    bool IsInReach(Seat seat, Sight sight)
    {
        if (seat.Checked == seat.Far.Bounds) return true;
        seat.Checked = seat.Far.Bounds;
        var here = sight.ToHere(seat.Far.Bounds);
        var top = here with { Height = Math.Min(here.Height, 32) };
        var seen = top.Intersect(screenNear(here));
        return seen.Width >= Math.Min(40, top.Width) && seen.Height >= Math.Min(8, top.Height);
    }

    static Rect Within(Rect r, Rect area) => r with
    {
        X = Math.Max(area.X, Math.Min(r.X, area.Right - r.Width)),
        Y = Math.Max(area.Y, Math.Min(r.Y, area.Bottom - r.Height)),
    };

    void FollowActive()
    {
        if (_done < _activeOrder) return;
        uint active = _far.FirstOrDefault(w => w.Active)?.Id ?? 0;
        // A menu can be active over there, but here its window is.
        for (int steps = 0; steps < 16 && active != 0 && _seats[active].Far is { Kind: WindowKind.Popup } popup; steps++) active = _seats.ContainsKey(popup.Owner) ? popup.Owner : 0;
        if (active != 0 && (active != _farActive || _activeOrder != 0) && !_seats[active].Minimised) Active = active;
        (_farActive, _activeOrder) = (active, 0);
    }

    void List() => Windows = [.. _far.Where(w => _seats[w.Id] is var s && !s.New && (w.Kind != WindowKind.Popup || !w.Bounds.Intersect(_desktop).IsEmpty))
        .Select(w => _seats[w.Id]).Select(s => new LocalWindow(s.Far.Id, s.Far.Title, s.Far.Kind, _seats.TryGetValue(s.Far.Owner, out var o) && !o.New ? s.Far.Owner : 0, s.Here, s.Sight.Scale, s.Minimised))];
}
