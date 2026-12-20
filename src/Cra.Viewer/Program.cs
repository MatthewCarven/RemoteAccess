using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Cra.Core;

namespace Cra.Viewer;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        byte[] token;
        int port = Wire.DefaultPort;
        try
        {
            token = Convert.FromHexString(args[0]);
            if (token.Length != Wire.TokenBytes || args.Length > 1 && !int.TryParse(args[1], out port)) throw new FormatException();
        }
        catch (Exception e) when (e is FormatException or IndexOutOfRangeException)
        {
            MessageBox.Show("Start cra-host first. It prints the command to run:\n\ncra-view <token> [port]", "cra-view");
            return 2;
        }
        Application.Run(new DesktopForm(port, token));
        return 0;
    }
}

/// <summary>Shows the host's desktop, drawn here from the windows' own pictures. View-only for now.</summary>
sealed class DesktopForm : Form
{
    readonly Scene _scene = new();
    readonly CancellationTokenSource _stop = new();
    Bitmap? _screen;
    Surface? _composed;
    long _received;
    int _updates, _pending;

    public DesktopForm(int port, byte[] token)
    {
        Text = "cra-view: connecting";
        ClientSize = new Size(1280, 720);
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Color.Black;
        Shown += async (_, _) =>
        {
            string ending;
            try
            {
                await Task.Run(() => ViewerClient.RunAsync(port, token, _scene, Updated, _stop.Token));
                ending = "disconnected";
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is IOException or ProtocolException or System.Net.Sockets.SocketException) { ending = e.Message; }
            if (!IsDisposed) Text = $"cra-view: {ending}";
        };
        FormClosed += (_, _) => _stop.Cancel();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetPropW(Handle, Wire.ViewerMark, 1);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        RemovePropW(Handle, Wire.ViewerMark);
        base.OnHandleDestroyed(e);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetPropW(nint hwnd, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint RemovePropW(nint hwnd, string name);

    // Runs on the connection's thread. Several updates between two paints are drawn once.
    void Updated(int bytes)
    {
        Interlocked.Add(ref _received, bytes);
        Interlocked.Increment(ref _updates);
        if (Interlocked.Exchange(ref _pending, 1) == 0 && IsHandleCreated)
            try { BeginInvoke(Redraw); } catch (InvalidOperationException) { /* closing */ }
    }

    void Redraw()
    {
        Interlocked.Exchange(ref _pending, 0);
        lock (_scene)
        {
            var area = _scene.Desktop;
            if (area.IsEmpty) return;
            if (_composed is null || _composed.Width != area.Width || _composed.Height != area.Height)
            {
                _composed = new Surface(area.Width, area.Height);
                _screen?.Dispose();
                _screen = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb);
            }
            _scene.Compose(_composed, area.X, area.Y);
        }
        var bits = _screen!.LockBits(new(0, 0, _screen.Width, _screen.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        for (int y = 0; y < _screen.Height; y++)
            Marshal.Copy(_composed.Pixels, y * _composed.Stride, bits.Scan0 + y * bits.Stride, _composed.Stride);
        _screen.UnlockBits(bits);
        Text = $"cra-view: {_updates:n0} updates, {_received / 1048576.0:n1} MB received";
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_screen is null) return;
        float scale = Math.Min((float)ClientSize.Width / _screen.Width, (float)ClientSize.Height / _screen.Height);
        float w = _screen.Width * scale, h = _screen.Height * scale;
        e.Graphics.InterpolationMode = scale < 1 ? InterpolationMode.Bilinear : InterpolationMode.NearestNeighbor;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
        e.Graphics.DrawImage(_screen, (ClientSize.Width - w) / 2, (ClientSize.Height - h) / 2, w, h);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _stop.Cancel(); _screen?.Dispose(); }
        base.Dispose(disposing);
    }
}
