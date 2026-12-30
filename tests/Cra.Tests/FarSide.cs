using Cra.Core;
using static Cra.Core.WindowKind;
using static Cra.Core.WindowState;

namespace Cra.Tests;

// Also compiled into tools/ViewerCheck.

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
