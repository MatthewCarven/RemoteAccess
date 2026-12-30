using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Cra.Core;

namespace Cra.Viewer;

/// <summary>
/// Shows every far window as a window of this computer, mixed in with its own. <see cref="WindowPlan"/> decides what there
/// should be. This makes it so, draws the pictures, and passes on what the person does.
/// All for the windows' thread, except the drawing.
/// </summary>
sealed class SeparateWindows : IDisposable
{
    /// <summary>What the drawing thread should know about each window.</summary>
    readonly record struct Wanted(uint Id, double Scale, bool SeeThrough);

    readonly FarDesktop _far;
    readonly Form _panel;
    readonly WindowPlan _plan = new(here => Of(System.Windows.Forms.Screen.GetWorkingArea(new Rectangle(here.X, here.Y, here.Width, here.Height))));
    readonly Dictionary<uint, LocalForm> _forms = [];
    readonly SemaphoreSlim _changed = new(0);
    readonly HashSet<MouseButtons> _held = [];
    volatile Wanted[] _wanted = [];
    LocalForm? _front, _heldBy;
    PointerShape _pointer;
    uint _aim;
    int _due;
    bool _inFront, _applying, _disposed;

    /// <param name="panel">The window that stands for the connection itself. New windows open on its screen.</param>
    public SeparateWindows(FarDesktop far, Form panel)
    {
        (_far, _panel) = (far, panel);
        far.Updated += () =>
        {
            if (Interlocked.Exchange(ref _due, 1) != 0) return;         // several updates at once are looked at once
            try { panel.BeginInvoke(Look); } catch (InvalidOperationException) { /* closing */ }
        };
    }

    public int Count => _forms.Values.Count(f => f.Kind != WindowKind.Popup);
    public bool Control => _far.Control;
    internal WindowPlan Plan => _plan;
    internal IReadOnlyDictionary<uint, LocalForm> Forms => _forms;

    static Rect Of(Rectangle r) => new(r.X, r.Y, r.Width, r.Height);

    // ---- From there to here

    void Look()
    {
        Interlocked.Exchange(ref _due, 0);
        if (_disposed) return;
        WindowInfo[] windows;
        Rect desktop;
        int done;
        PointerShape pointer;
        lock (_far.Scene) (windows, desktop, done, pointer) = ([.. _far.Scene.Windows], _far.Scene.Desktop, _far.Scene.Done, _far.Scene.Pointer);
        if (Control && _plan.Send is null)
        {
            _plan.Send = _far.Input.Add;
            if (_inFront) _far.Arrive();
        }
        _plan.Home = Of(_panel.WindowState == FormWindowState.Minimized ? _panel.RestoreBounds : _panel.Bounds);
        _plan.Update(windows, desktop, done);
        Apply();
        lock (_far.Scene) foreach (var form in _forms.Values) form.TakeIcon(_far.Scene.IconOf(form.Id));
        if (pointer != _pointer)
        {
            _pointer = pointer;
            foreach (var form in _forms.Values) form.Cursor = CursorNow;
        }
    }

    Cursor CursorNow => Control ? FarDesktop.CursorFor(_pointer) : Cursors.Default;

    /// <summary>Makes the windows here what they should be. What Windows does meanwhile, such as picking a new active one, isn't the person's doing.</summary>
    void Apply()
    {
        if (_applying || _disposed) return;
        _applying = true;
        try
        {
            var windows = _plan.Windows.ToDictionary(w => w.Id);
            // Another kind or owner means another sort of window, so it is made again.
            var gone = _forms.Values.Where(f => !windows.TryGetValue(f.Id, out var w) || w.Kind != f.Kind || w.Owner != f.OwnerId).ToList();
            foreach (var form in gone) _forms.Remove(form.Id);
            foreach (var w in _plan.Windows.Reverse()) Make(w);         // from the bottom, so that they end up stacked like over there

            if (_forms.TryGetValue(_plan.Active, out var active) && active != _front && (_inFront || Form.ActiveForm == _panel) && !windows[active.Id].Minimised)
                SetActiveWindow(active.Handle);                         // never takes the keyboard from another program
            foreach (var form in gone) Retire(form);

            LocalForm Make(LocalWindow w)
            {
                if (!_forms.TryGetValue(w.Id, out var form))
                {
                    var owner = windows.TryGetValue(w.Owner, out var o) ? Make(o) : null;
                    _forms[w.Id] = form = new LocalForm(this, w, owner) { Cursor = CursorNow };
                }
                form.Take(w, _far.Name);
                return form;
            }
        }
        finally { _applying = false; }
        _wanted = [.. _plan.Windows.OrderByDescending(w => w.Id == _plan.Active).Select(w => new Wanted(w.Id, w.Scale, w.Kind == WindowKind.Popup))];
        if (_changed.CurrentCount == 0) _changed.Release();
    }

    void Retire(LocalForm form)
    {
        // Something held down in it still has to come up. Whoever has the mouse gets to hear of that.
        if (_heldBy == form)
        {
            _heldBy = _forms.GetValueOrDefault(form.OwnerId) ?? _front ?? _forms.Values.FirstOrDefault();
            if (_heldBy == form || _heldBy is null) ReleaseMouse();
            else _heldBy.Capture = true;
        }
        if (_front == form) _front = null;
        foreach (var owned in form.OwnedForms) owned.Owner = null;      // or they would go with it
        form.Dispose();
    }

    /// <summary>Draws whatever changed, until the connection is closed. On another thread, as big windows would hold up the mouse.</summary>
    public async Task DrawAsync()
    {
        Dictionary<uint, (int Number, double Scale)> drawn = [];
        Surface? copy = null;
        try
        {
            while (true)
            {
                await _changed.WaitAsync(_far.Stopped);
                var wanted = _wanted;
                foreach (uint id in drawn.Keys.Except(wanted.Select(w => w.Id)).ToArray()) drawn.Remove(id);
                foreach (var w in wanted)
                {
                    lock (_far.Scene)
                    {
                        int number = _far.Scene.PictureNumber(w.Id);
                        if (_far.Scene.PictureOf(w.Id) is not { } picture || drawn.GetValueOrDefault(w.Id) == (number, w.Scale)) continue;
                        drawn[w.Id] = (number, w.Scale);
                        if (copy is null || copy.Width != picture.Width || copy.Height != picture.Height) copy = new Surface(picture.Width, picture.Height);
                        picture.Pixels.CopyTo(copy.Pixels, 0);
                    }
                    bool rounded = copy.Pixels[3] < 128;
                    var bitmap = Draw(copy, w);
                    await _panel.InvokeAsync(() =>
                    {
                        if (!_disposed && _forms.TryGetValue(w.Id, out var form)) form.Show(bitmap, rounded);
                        else bitmap.Dispose();
                    }, _far.Stopped);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) when (_far.Stopped.IsCancellationRequested) { }       // the window went first
    }

    static Bitmap Draw(Surface picture, Wanted w)
    {
        int width = Math.Max(1, (int)Math.Round(picture.Width * w.Scale)), height = Math.Max(1, (int)Math.Round(picture.Height * w.Scale));
        ReadOnlySpan<byte> pixels = picture.Pixels;
        if (w.Scale < 1)
        {
            var small = new uint[width * height];
            Shrink.Average(picture, small, width, height, w.SeeThrough);
            pixels = MemoryMarshal.AsBytes(small.AsSpan());
        }
        return FarDesktop.ToBitmap(pixels, width, height, w.SeeThrough ? PixelFormat.Format32bppPArgb : PixelFormat.Format32bppRgb);
    }

    // ---- From here to there

    public bool Take(in Message m) => _inFront && _far.Take(m);

    /// <summary>A window here became the active one, or no longer is.</summary>
    /// <param name="other">The one it took over from or hands over to, if that is one of ours.</param>
    public void Activation(LocalForm form, bool active, nint other)
    {
        if (_disposed) return;
        if (active)
        {
            _front = form;
            if (!_inFront)
            {
                _inFront = true;
                if (Control) _far.Arrive();
            }
            if (_applying || !_forms.ContainsKey(form.Id)) return;
            _plan.Activated(form.Id);
        }
        else
        {
            if (_front == form) _front = null;
            if (other != 0 && _forms.Values.Any(f => f.IsHandleCreated && f.Handle == other)) return;
            _inFront = false;
            ReleaseMouse();
            if (Control) _far.Leave();
        }
    }

    public void MouseMoved(LocalForm form, Point at)
    {
        // Passing over a window on the way to something else shouldn't move anything there.
        if (Control && _inFront && (_held.Count > 0 || form == _front || form.Kind == WindowKind.Popup)) _far.Move(ToFar(form, at));
    }

    public void Pressed(LocalForm form, MouseButtons button, Point at)
    {
        if (!Control) return;
        if (_held.Count == 0) Aim(form);
        if (!_far.Press(button, true, ToFar(form, at))) return;
        _held.Add(button);
        _heldBy = form;
        _plan.Hold();
    }

    public void LetGo(LocalForm form, MouseButtons button, Point at)
    {
        if (!_held.Remove(button)) return;
        _far.Press(button, false, ToFar(form, at));
        if (_held.Count > 0) return;
        _heldBy = null;
        _plan.LetGo(at.X, at.Y);
        Apply();
    }

    void ReleaseMouse()
    {
        if (_held.Count == 0) return;
        foreach (var button in _held) _far.Input.Add(new(InputKind.Button, button switch { MouseButtons.Left => 0, MouseButtons.Right => 1, MouseButtons.Middle => 2, MouseButtons.XButton1 => 3, _ => 4 }));
        _held.Clear();
        _heldBy = null;
        var at = System.Windows.Forms.Control.MousePosition;
        _plan.LetGo(at.X, at.Y);
    }

    public void Turned(LocalForm form, int by, bool sideways, Point at)
    {
        if (!Control) return;
        if (_held.Count == 0) Aim(form);
        _far.Move(ToFar(form, at));
        _far.Input.Add(new(InputKind.Wheel, by, Flag: sideways));
    }

    // Tells the host which window the mouse is meant for. Something else may be in front of it over there.
    void Aim(LocalForm form)
    {
        if (_aim == form.Id) return;
        _aim = form.Id;
        _far.Input.Add(new(InputKind.Aim, (int)_aim));
    }

    (int X, int Y) ToFar(LocalForm form, Point at)
    {
        // A menu opened by a press gets the mouse from the window that was pressed, and may have a place of its own.
        if (_held.Count > 0 && form.Kind != WindowKind.Popup && _forms.Values.FirstOrDefault(f => f.Kind == WindowKind.Popup && f.Visible && f.Bounds.Contains(at)) is { } menu) form = menu;
        return _plan.ToFar(form.Id, at.X, at.Y);
    }

    public void Moved(LocalForm form)
    {
        if (_applying || _disposed) return;
        _plan.Restored(form.Id);                // Windows tells of the place first, when one is no longer minimised
        _plan.Moved(form.Id, form.Left, form.Top);
        Apply();
    }

    public void Iconised(LocalForm form, bool minimised)
    {
        if (_applying || _disposed) return;
        if (minimised) _plan.Minimised(form.Id);
        else _plan.Restored(form.Id);
    }

    public void Close(LocalForm form) => _plan.Close(form.Id);

    public void Fit(LocalForm form)
    {
        _plan.Fit(form.Id);
        Apply();
    }

    /// <summary>Takes all the windows away. The far ones stay as they are.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var all = _forms.Values.ToArray();
        _forms.Clear();
        foreach (var form in all) form.Owner = null;
        foreach (var form in all) form.Dispose();
    }

    [DllImport("user32.dll")] static extern nint SetActiveWindow(nint hwnd);
}
