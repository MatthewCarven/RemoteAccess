// The whole path with real windows: capture, encode, send over loopback, decode, compare.
// Shares only this process's own two test windows, which open behind whatever already covers that spot.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Cra.Core;
using Cra.Host;

const int W = 360, H = 240;
Native.SetErrorMode(0x8003);
if (Native.FindCoveredSpot(2 * W + 60, H + 40) is not { } spot)
{
    Console.WriteLine("Nothing on screen covers a big enough patch to hide the test windows behind. Nothing was opened.");
    return 3;
}

int failures = 0;
using var target = new TestWindow("cra live target", animate: true);
using var still = new TestWindow("cra live still", animate: false);
using var menu = new TestWindow("cra live menu", animate: true, menuLike: true);
using var glass = new TestWindow("cra live glass", animate: false, menuLike: true, glass: true);
using var faded = new TestWindow("cra live faded", animate: false, menuLike: true, glass: true);
const uint HalfBlue = 0x80000080;
glass.FillGlass(100, 80, HalfBlue);
target.ShowAtBottom(spot.X, spot.Y, W, H);
still.ShowAtBottom(spot.X + W + 20, spot.Y, W, H);
menu.ShowAtBottom(spot.X + 40, spot.Y + 40, 200, 150);

await using (var link = new Link())
{
    Check("both windows arrive with pictures", await link.Until(s => Find(s, target) is { } && Find(s, still) is { }
        && Picture(s, target) is { } && Picture(s, still) is { }));
    Check("picture is live", await link.Until(s => Counter(Picture(s, target)) is var c and >= 0 && target.Painted - c is >= 0 and < 30));
    link.Read(s =>
    {
        var info = Find(s, target)!;
        var p = Picture(s, target)!;
        Check($"picture fits the window's bounds ({p.Width}x{p.Height})", (p.Width, p.Height) == (info.Bounds.Width, info.Bounds.Height));
        Check("corner squares are the right size and in the right places", CornersAreRight(p));
    });

    Check("a menu-like window, which Windows won't capture directly, is live too", await link.Until(s =>
        Counter(Picture(s, menu)) is var c and >= 0 && menu.Painted - c is >= 0 and < 30));
    link.Read(s => Check("and the right size", Picture(s, menu) is { Width: 200, Height: 150 }));
    menu.Dispose();
    Check("it closes", await link.Until(s => Find(s, menu) is null));

    // Only now: while another window is being mirrored too, this went right even when it was broken.
    glass.ShowAtBottom(spot.X + 60, spot.Y + 60, 100, 80);
    await link.Until(s => Picture(s, glass) is { });
    await Task.Delay(500);                                  // the first picture can be right and a later one wrong
    link.Read(s => Check($"a see-through one arrives just as see-through, with nothing of ours behind it ({Middle(Picture(s, glass)):X8})",
        Middle(Picture(s, glass)) == HalfBlue));
    glass.Dispose();

    faded.Fade(128);
    faded.ShowAtBottom(spot.X + 60, spot.Y + 60, 100, 80);
    Check("a window faded as a whole arrives faded", await link.Until(s => Middle(Picture(s, faded)) == 0x80000053));      // half of the marker blue, A5
    faded.Fade(64);
    Check("fading it further reaches the viewer", await link.Until(s => Middle(Picture(s, faded)) == 0x40000029));
    faded.Fade(0);
    Check("at opacity 0 it isn't there at all", await link.Until(s => Find(s, faded) is null));
    faded.Dispose();

    // This window repaints once per resize and then goes quiet, so a frame lost on the way would never be made up.
    foreach (var (name, w, h) in new[] { ("shrunk", W - 60, H - 50), ("grown", W + 30, H + 30), ("grown again", W + 40, H + 40) })
    {
        still.Resize(w, h);
        bool followed = await link.Until(s => Find(s, still) is { } i && Picture(s, still) is { } p
            && Math.Abs(i.Bounds.Width - w) < 20 && (p.Width, p.Height) == (i.Bounds.Width, i.Bounds.Height)
            && Extent(p, 0xFF00FF00) is var g && g.Right > p.Width - 10 && g.Bottom > p.Height - 10);
        Check($"a {name} window's picture follows", followed);
        if (!followed) link.Read(s => Console.WriteLine($"        window {Find(s, still)?.Bounds}, picture {Picture(s, still)?.Width}x{Picture(s, still)?.Height}, green {(Picture(s, still) is { } p ? Extent(p, 0xFF00FF00) : default)}"));
    }

    // With the animated window minimised nothing repaints, so every byte after that is the cost of the action itself.
    target.Minimise();
    Check("minimise reaches the viewer", await link.Until(s => Find(s, target)?.State == WindowState.Minimised));
    await Task.Delay(300);
    int held = -1;
    link.Read(s => held = Counter(Picture(s, target)));
    Check("its last picture is kept", held >= 0);

    long before = link.Bytes;
    still.Move(spot.X + W + 50, spot.Y + 30);
    Check("move reaches the viewer", await link.Until(s => Find(s, still) is { } i && i.Bounds.Y >= spot.Y + 30));
    await Task.Delay(300);
    Check($"moving a window cost {link.Bytes - before} bytes", link.Bytes - before < 200);

    target.RestoreAtBottom();
    Check("restored, and live again", await link.Until(s => Find(s, target)?.State == WindowState.Normal
        && Counter(Picture(s, target)) is var c && c > held && target.Painted - c < 30));
}

target.Minimise();
await Task.Delay(400);
int atMinimise = target.Painted;
await using (var late = new Link())
{
    Check("a viewer that connects later still gets the minimised window's picture", await late.Until(s =>
        Find(s, target)?.State == WindowState.Minimised && Counter(Picture(s, target)) is var c and >= 0 && atMinimise - c < 60));
    late.Read(s => Check("and it is whole", Picture(s, target) is { } p && CornersAreRight(p)));
    still.Dispose();
    Check("a closed window leaves the viewer", await late.Until(s => s.Windows.All(w => w.Title != "cra live still")));
}

// For separate windows: what kind each is, whose it is, and doing what one is told to. Nothing here takes the focus or the mouse.
await using (var separate = new Link(separate: true))
{
    using var main = new TestWindow("cra live main", animate: false);
    using var dialog = new TestWindow("cra live dialog", animate: false, owner: main);
    using var list = new TestWindow("cra live list", animate: false, menuLike: true, owner: dialog);
    using var loose = new TestWindow("cra live loose", animate: false, menuLike: true);
    foreach (var (window, at) in new[] { (main, 0), (dialog, 40), (list, 60), (loose, 80) }) window.ShowAtBottom(spot.X + at, spot.Y + at, W - 2 * at, H - at);
    Check("a window, its dialog, the dialog's list and a menu nobody owns are told apart", await separate.Until(s =>
        Find(s, main) is { Kind: WindowKind.Window, Owner: 0 } m && Find(s, dialog) is { Kind: WindowKind.Dialog } d && d.Owner == m.Id
        && Find(s, list) is { Kind: WindowKind.Popup } p && p.Owner == d.Id && Find(s, loose) is { Kind: WindowKind.Popup }));

    // A red and see-through icon of our own making, set the way programs do.
    main.GiveIcon(0xFFFF0000, 0x00000000);
    Check("its icon arrives, see-through where it is", await separate.Until(s => Find(s, main) is { } m && s.IconOf(m.Id) is { Width: 32, Height: 32 } i
        && BitConverter.ToUInt32(i.Pixels, 4 * (5 * 32 + 5)) == 0xFFFF0000 && BitConverter.ToUInt32(i.Pixels, 4 * (25 * 32 + 25)) == 0));

    List<InputEvent> passed = [];
    TestWindow[] windows = [main, dialog];
    using var orders = new WindowOrders(id => id <= windows.Length ? windows[id - 1].Handle : 0, passed.Add);
    Rect to = new(spot.X + 35, spot.Y + 25, W - 40, H - 30);
    orders.Act(new(InputKind.Place, 1) { Bounds = to });
    Check("placed, exactly where it was told", WindowList.Read(Environment.ProcessId).Find(w => w.Handle == main.Handle).Bounds == to);
    Check("and the viewer sees it there", await separate.Until(s => Find(s, main)?.Bounds == to));
    orders.Act(new(InputKind.Minimise, 1));
    Check("minimised", await separate.Until(s => Find(s, main)?.State == WindowState.Minimised));
    main.RestoreAtBottom();
    orders.Act(new(InputKind.Close, 2));
    Check("closed", await separate.Until(s => !dialog.Exists && Find(s, dialog) is null));
    int asked = orders.Done;
    var clock = Stopwatch.StartNew();
    foreach (var kind in new[] { InputKind.Place, InputKind.Minimise, InputKind.Close, InputKind.Activate }) orders.Act(new(kind, 99) { Bounds = to });
    Check($"orders for a window that is gone are counted, and take no time ({clock.ElapsedMilliseconds} ms)", (asked, orders.Done) == (3, 7) && clock.ElapsedMilliseconds < 100);

    orders.Act(new(InputKind.Key, 0x41, 0x1E, true));
    Check("typing meant for a window that can't be made active goes nowhere", passed.Count == 0);
    orders.Act(new(InputKind.Aim, 99));
    orders.Act(new(InputKind.Button, 0, Flag: true));
    orders.Act(new(InputKind.Button, 0));
    orders.Act(new(InputKind.Wheel, 120));
    Check("nor does a click", passed.Count == 1 - 1);
}

// The same with the real viewer, in a window station of its own, where nobody has to see it.
{
    using var main = new TestWindow("cra live main", animate: false);
    using var dialog = new TestWindow("cra live dialog", animate: false, owner: main);
    using var list = new TestWindow("cra live list", animate: false, menuLike: true, owner: dialog);
    using var overlay = new TestWindow("cra live overlay", animate: false, menuLike: true, clickThrough: true);
    foreach (var (window, at) in new[] { (main, 0), (dialog, 40), (list, 60), (overlay, 80) }) window.ShowAtBottom(spot.X + at, spot.Y + at, W - 2 * at, H - at);
    var size = WindowList.Read(Environment.ProcessId).Find(w => w.Handle == main.Handle).Bounds;
    var token = new byte[Wire.TokenBytes];
    Random.Shared.NextBytes(token);
    using var stop = new CancellationTokenSource();
    var server = new HostServer(0, token, wantsSeparate => { var engine = new HostEngine(Environment.ProcessId, separate: wantsSeparate); return (engine.Tick, null, engine); });
    server.Listen();
    Task sharing = Task.Run(() => server.RunAsync(stop.Token));
    string tools = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..")), built = Path.Combine("bin", "Release");
    var start = new ProcessStartInfo(Path.Combine(tools, "ClipboardCheck", built, "net10.0-windows10.0.19041.0", "ClipboardCheck.exe")) { RedirectStandardOutput = true, CreateNoWindow = true };
    foreach (string a in new[] { "--run", $"\"{Path.Combine(tools, "ViewerCheck", built, "net10.0-windows", "ViewerCheck.exe")}\"", "joined", $"{server.Port}", Convert.ToHexString(token), $"{size.Width}", $"{size.Height}" }) start.ArgumentList.Add(a);
    using var viewer = Process.Start(start)!;
    while (await viewer.StandardOutput.ReadLineAsync() is { } line)
    {
        if (line == "ready")
        {
            Native.GetWindowRect(main.Handle, out var all);
            main.Resize(all.Right - all.Left - 60, all.Bottom - all.Top - 40);
            dialog.Dispose();
        }
        else if (line.StartsWith("ok ") || line.StartsWith("FAILED ")) Console.WriteLine($"{line[..8]}the real viewer: {line[8..]}");
    }
    await viewer.WaitForExitAsync();
    if (viewer.ExitCode != 0) failures++;
    stop.Cancel();
    await sharing;
}
var shell = WindowList.Read().Where(w => w.Shell).ToArray();
Check($"the taskbar and the wallpaper aren't counted as windows ({shell.Length} such things)", shell.Any(w => w.Wallpaper) && shell.Any(w => !w.Wallpaper && w.Bounds.Width > 1000 && w.Bounds.Height < 200));

// The wallpaper and icons are whoever's computer this is, so this only measures the picture.
var walls = WindowList.Read().Where(w => w.Wallpaper).ToArray();
Check("the wallpaper and icons are found, across the whole desktop", walls.Any(w => w.Bounds == WindowList.Desktop()));
if (walls.Length == 1)
{
    using var d3d = new D3D();
    using var helpers = new HelperWindows();
    using var mirror = new WindowMirror(d3d, helpers, walls[0].Handle);
    var frame = new WindowFrame();
    for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 4000 && !mirror.TryGetFrame(frame);) await Task.Delay(10);
    var pixels = MemoryMarshal.Cast<byte, uint>(frame.Pixels.AsSpan());
    Check($"their picture is the right size and solid ({frame.Width}x{frame.Height})", (frame.Width, frame.Height) == (walls[0].Bounds.Width, walls[0].Bounds.Height)
        && pixels.IndexOfAnyInRange(0u, 0xFEFFFFFFu) < 0);
    // Leaving frames for later must not lose the newest one.
    for (int i = 0; i < 10; i++) { mirror.TryGetFrame(frame, fetch: false); await Task.Delay(15); }
    Check("a frame left for later is still there", mirror.TryGetFrame(frame));
}

Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} FAILED.");
return failures == 0 ? 0 : 1;

void Check(string what, bool ok)
{
    if (!ok) failures++;
    Console.WriteLine($"{(ok ? "ok    " : "FAILED")}  {what}");
}

static WindowInfo? Find(Scene s, TestWindow w) => s.Windows.FirstOrDefault(i => i.Title == w.Title);
static Surface? Picture(Scene s, TestWindow w) => Find(s, w) is { } i ? s.PictureOf(i.Id) : null;

static uint Middle(Surface? p) => p is null ? 0 : BitConverter.ToUInt32(p.Pixels, p.Height / 2 * p.Stride + p.Width / 2 * 4);

static int Counter(Surface? p)
{
    if (p is null) return -1;
    int i = p.Height / 2 * p.Stride + p.Width / 2 * 4;
    return p.Pixels[i] == TestWindow.Marker ? p.Pixels[i + 2] << 8 | p.Pixels[i + 1] : -1;
}

static bool CornersAreRight(Surface p)
{
    Rect red = Extent(p, 0xFFFF0000), green = Extent(p, 0xFF00FF00);
    int n = TestWindow.Square;
    bool ok = (red.Width, red.Height) == (n, n) && green.Right - red.X > p.Width - 10 && green.Bottom > p.Height - 10
        && green.Width >= n - 8 && green.Height >= n - 8 && red.Y is > 15 and < 60 && red.X < 10;
    if (!ok) Console.WriteLine($"        red {red}, green {green}, picture {p.Width}x{p.Height}");
    return ok;
}

// The box around every pixel of one exact colour. Windows 11 rounds the corners, so the green square may lose a few.
static Rect Extent(Surface p, uint colour)
{
    var words = MemoryMarshal.Cast<byte, uint>(p.Pixels.AsSpan());
    int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
    for (int i = 0; i < words.Length; i++)
        if (words[i] == colour)
        {
            int x = i % p.Width, y = i / p.Width;
            (x0, y0, x1, y1) = (Math.Min(x0, x), Math.Min(y0, y), Math.Max(x1, x), Math.Max(y1, y));
        }
    return x1 < 0 ? default : new(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
}

/// <summary>A host and a viewer joined over a real loopback socket.</summary>
sealed class Link : IAsyncDisposable
{
    readonly CancellationTokenSource _stop = new();
    readonly Scene _scene;
    readonly Task _host, _viewer;
    long _bytes;
    public long Bytes => Interlocked.Read(ref _bytes);

    public Link(bool separate = false)
    {
        _scene = new() { Separate = separate };
        var token = new byte[Wire.TokenBytes];
        Random.Shared.NextBytes(token);
        var server = new HostServer(0, token, wantsSeparate =>
        {
            var engine = new HostEngine(Environment.ProcessId, separate: wantsSeparate);
            return (engine.Tick, null, engine);
        });
        server.Listen();
        _host = Task.Run(() => server.RunAsync(_stop.Token));
        _viewer = Task.Run(() => ViewerClient.RunAsync(server.Port, token, _scene, n => Interlocked.Add(ref _bytes, n), _stop.Token));
    }

    public void Read(Action<Scene> look) { lock (_scene) look(_scene); }

    public async Task<bool> Until(Func<Scene, bool> condition, int ms = 4000)
    {
        for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < ms; await Task.Delay(10))
        {
            if (_viewer.IsFaulted || _host.IsFaulted) { Console.WriteLine($"        {(_viewer.Exception ?? _host.Exception)!.InnerException}"); return false; }
            lock (_scene) if (condition(_scene)) return true;
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _viewer; } catch (Exception e) when (e is OperationCanceledException or IOException) { }
        await _host;
    }
}
