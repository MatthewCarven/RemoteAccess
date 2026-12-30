using System.Diagnostics;
using Cra.Core;

namespace Cra.Viewer;

/// <summary>
/// The small window that stands for the connection while the far windows are separate ones. It says how things are, opens the
/// far Start menu, as there is no far taskbar to do it with, and ends everything when it is closed.
/// </summary>
sealed class PanelForm : Form
{
    readonly FarDesktop _far;
    readonly SeparateWindows _windows;
    readonly Label _status = new() { AutoSize = true, MaximumSize = new(300, 0), Margin = new(3, 3, 3, 10) };
    readonly Button _start = new() { Text = "Start menu", AutoSize = true, Enabled = false }, _one = new() { Text = "One window", AutoSize = true };
    readonly System.Windows.Forms.Timer _clock = new() { Interval = 500 };
    string? _ending;

    public PanelForm(Address address)
    {
        _far = new(address, separate: true, this);
        _windows = new(_far, this);
        Text = _far.Name;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new(320, 0);
        Padding = new(12);
        StartPosition = FormStartPosition.Manual;

        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = default };
        buttons.Controls.AddRange(_start, _one);
        var rows = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Dock = DockStyle.Fill };
        rows.Controls.AddRange(_status, buttons);
        Controls.Add(rows);

        _start.Click += (_, _) => OpenStart();
        _one.Click += (_, _) => { SwitchTo(address, separate: false); Close(); };
        _clock.Tick += (_, _) => Say();
        Load += (_, _) =>
        {
            // Out of the way, in the corner where Windows puts its own messages.
            var area = System.Windows.Forms.Screen.FromPoint(MousePosition).WorkingArea;
            Location = new(area.Right - Width - 16, area.Bottom - Height - 16);
        };
        Shown += async (_, _) => await Task.Run(_windows.DrawAsync);        // awaited, so that a failure is shown
        Shown += async (_, _) =>
        {
            _clock.Start();
            if (await _far.RunAsync() is not { } ending || IsDisposed) return;
            _ending = ending;
            _windows.Dispose();                                             // they are only pictures now
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Say();
        };
        FormClosed += (_, _) => { _clock.Stop(); _far.Dispose(); _windows.Dispose(); };
        Say();
    }

    internal SeparateWindows Windows => _windows;
    internal string Status => _status.Text;

    void Say()
    {
        string windows = _windows.Count switch { 0 => "No windows are open there", 1 => "1 window", var n => $"{n} windows" };
        string text = _ending ?? (_far.Updates == 0 ? "Connecting" : $"{windows}{(_far.Control ? "" : ", view-only")}. {_far.Megabytes:n1} MB received");
        if (_ending is null && _far.Copying.Note.Length > 0) text += $"\n{_far.Copying.Note}";
        if (_status.Text != text) _status.Text = text;
        _start.Enabled = _far.Control;
    }

    void OpenStart()
    {
        const int LeftWin = 0x5B;
        _far.Input.Add(new(InputKind.Key, LeftWin, LeftWin, true, true));
        _far.Input.Add(new(InputKind.Key, LeftWin, LeftWin, false, true));
    }

    /// <summary>Starts another viewer for the same computer. It takes the connection over from this one.</summary>
    public static void SwitchTo(Address address, bool separate)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        foreach (string a in address.Arguments(separate)) start.ArgumentList.Add(a);
        Process.Start(start)?.Dispose();
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); FarDesktop.Mark(Handle); }
    protected override void OnHandleDestroyed(EventArgs e) { FarDesktop.Unmark(Handle); base.OnHandleDestroyed(e); }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _far.Dispose(); _windows.Dispose(); _clock.Dispose(); }
        base.Dispose(disposing);
    }
}
