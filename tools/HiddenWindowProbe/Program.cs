// Which ways of reading a window still work when nobody can see it?
//
// The test window paints itself one flat colour that encodes a frame counter, so a captured pixel says
// exactly which frame was captured: a live picture, a stale one, or nothing.
// It opens behind whatever already covers that patch of screen, never takes focus, and the probe only
// ever captures its own windows.

using System.Diagnostics;
using Cra.Host;
using Windows.Graphics.Capture;

const int W = 360, H = 240;
Native.SetErrorMode(0x8003);

if (!GraphicsCaptureSession.IsSupported()) { Console.WriteLine("Windows.Graphics.Capture is not supported here."); return 2; }
if (Native.FindCoveredSpot(2 * W + 20, H) is not { } spot)
{
    Console.WriteLine("Nothing on screen covers a big enough patch to hide the test windows behind. Nothing was opened.");
    return 3;
}
Console.WriteLine($"Windows build {Environment.OSVersion.Version.Build}. Test windows hidden behind another window at {spot.X},{spot.Y}.");

using var target = new TestWindow("cra probe target", animate: true);
using var mirror = new TestWindow("cra probe mirror", animate: false);
target.ShowAtBottom(spot.X, spot.Y, W, H);
mirror.ShowAtBottom(spot.X + W + 20, spot.Y, W, H);

using var d3d = new D3D();
using var direct = new WindowCapture(d3d, target.Handle);
using var viaMirror = new WindowCapture(d3d, mirror.Handle);
Console.WriteLine($"Capture border off accepted: {direct.BorderTurnedOff}");

int hr = Native.DwmRegisterThumbnail(mirror.Handle, target.Handle, out nint thumb);
var props = new Native.ThumbProps { Flags = 0x1 | 0x8, Right = W, Bottom = H, Visible = 1 };
if (hr >= 0) hr = Native.DwmUpdateThumbnailProperties(thumb, in props);
Console.WriteLine($"DWM thumbnail: 0x{hr:X8}");
Console.WriteLine();
Console.WriteLine($"{"state",-22}{"app paints",-12}{"direct capture",-26}{"PrintWindow",-26}{"DWM thumbnail mirror",-26}");

Report("covered");
target.Move(-20000, -20000);
Report("off-screen");
target.Move(spot.X, spot.Y);
target.Cloak(true);
Report("cloaked");
target.Cloak(false);
Report("covered again");
target.Minimise();
Report("minimised");

// The case that matters on connecting: the window was minimised before anything was watching it.
using (var late = new WindowCapture(d3d, target.Handle))
{
    var frame = new WindowFrame();
    bool got = Poll(late, frame, 1000);
    Console.WriteLine($"\nFresh capture of an already minimised window: {(got ? $"{frame.Width}x{frame.Height}, {Describe(Read(frame), target.Painted)}" : "no frame")}");
}

// The same case the way the host does it: a thumbnail in a cloaked helper window that nobody can see.
Native.DwmUnregisterThumbnail(thumb);
{
    var frame = new WindowFrame();
    var clock = Stopwatch.StartNew();
    using var helpers = new HelperWindows();
    long afterHelpers = clock.ElapsedMilliseconds;
    using var mirrored = new WindowMirror(d3d, helpers, target.Handle);
    long afterMirror = clock.ElapsedMilliseconds;
    bool got = false;
    while (!got && clock.ElapsedMilliseconds < 1000) { got = mirrored.TryGetFrame(frame); if (!got) Thread.Sleep(2); }
    Console.WriteLine($"Cloaked thumbnail of it: {(got ? $"{frame.Width}x{frame.Height}, {Describe(Read(frame), target.Painted)}" : "no picture")}, {clock.ElapsedMilliseconds} ms (helper thread {afterHelpers}, mirror made {afterMirror})");
}

var pf = new WindowFrame();
var sw = Stopwatch.StartNew();
for (int i = 0; i < 50; i++) Native.Print(mirror.Handle, pf);
Console.WriteLine($"PrintWindow cost, {W}x{H}: {sw.Elapsed.TotalMilliseconds / 50:f2} ms each");

return 0;

void Report(string state)
{
    Thread.Sleep(400);                                   // let DWM settle into the new state
    var a = new WindowFrame();
    var b = new WindowFrame();
    direct.TryGetFrame(a); viaMirror.TryGetFrame(b);     // throw away anything from before
    int before = target.Painted, framesA = 0, framesB = 0, lastA = -1, lastB = -1;
    var clock = Stopwatch.StartNew();
    while (clock.ElapsedMilliseconds < 1000)
    {
        if (direct.TryGetFrame(a)) { framesA++; lastA = Read(a); }
        if (viaMirror.TryGetFrame(b)) { framesB++; lastB = Read(b); }
        Thread.Sleep(5);
    }
    int now = target.Painted;
    var p = new WindowFrame();
    bool printed = Native.Print(target.Handle, p);
    Console.WriteLine($"{state,-22}{now - before + "/s",-12}" +
        $"{(framesA == 0 ? "no new frames" : $"{framesA}/s, {Describe(lastA, now)}"),-26}" +
        $"{(printed ? $"{p.Width}x{p.Height} {Describe(Read(p), now)}" : "failed"),-26}" +
        $"{(framesB == 0 ? "no new frames" : $"{framesB}/s, {Describe(lastB, now)}"),-26}");
}

static bool Poll(WindowCapture c, WindowFrame f, int ms)
{
    var clock = Stopwatch.StartNew();
    while (clock.ElapsedMilliseconds < ms) { if (c.TryGetFrame(f)) return true; Thread.Sleep(5); }
    return false;
}

// The counter painted into the middle of the window, or -1 if that isn't one of the test window's colours.
static int Read(WindowFrame f)
{
    if (f.Width < 8 || f.Height < 8) return -1;
    int i = (f.Height / 2 * f.Width + f.Width / 2) * 4;
    return f.Pixels[i] == TestWindow.Marker ? f.Pixels[i + 2] << 8 | f.Pixels[i + 1] : -1;
}

static string Describe(int seen, int painted) =>
    seen < 0 ? "wrong picture" : painted - seen <= 3 ? "live" : $"stale by {painted - seen}";
