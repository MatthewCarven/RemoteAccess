// Bytes on the wire for everyday actions: per-window pictures against one picture of the whole screen.
// The windows are drawn into bitmaps in memory, so nothing appears on screen and every run is the same.
// All three columns use the same tile coding, scroll detection and compression. Only the model differs:
//   windows      what this project sends
//   screen       a classic framebuffer viewer
//   screen+copy  the same, plus a perfect CopyRect for every dragged window, which is the best VNC can do

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Cra.Core;

const int ScreenW = 1920, ScreenH = 1080;
var words = "window update tile scroll return public static void buffer stride pixel remote desktop viewer host frame the of and to in is for with that from".Split(' ');

var editor = new Pane(1, "editor", 1200, 820, 60, 60, Color.FromArgb(30, 30, 30), Color.Gainsboro, "Consolas", words, photo: false);
var browser = new Pane(2, "browser", 1400, 900, 300, 120, Color.White, Color.Black, "Segoe UI", words, photo: true);
var files = new Pane(3, "files", 900, 640, 700, 300, Color.White, Color.FromArgb(40, 40, 40), "Segoe UI", words, photo: false);
List<Pane> stack = [files, editor, browser];            // top first
foreach (var p in stack) p.Draw();

var windowEncoder = new SceneEncoder();
var viewer = new Scene();
SurfaceEncoder plain = new(), withCopy = new();
var composed = new Surface(ScreenW, ScreenH);
var message = new ByteWriter();
long windowsTotal = 0, screenTotal = 0, copyTotal = 0;
bool wrong = false;

Console.WriteLine($"{"action",-42}{"windows",12}{"screen",12}{"screen+copy",14}");
Step("connect (first full picture)", 1, _ => null);
Step("drag the front window, 40 steps", 40, i => { var from = files.Bounds; files.X -= 12; files.Y += 3; return (from, files.Bounds); });
Step("bring the covered browser to the front", 1, _ => { stack.Remove(browser); stack.Insert(0, browser); return null; });
Step("switch between two windows, 10 times", 10, i => { var back = stack[1]; stack.RemoveAt(1); stack.Insert(0, back); return null; });
Step("minimise the front window, then restore it", 2, i => { stack[0].Minimised = i == 0; return null; });
Step("scroll the browser 30 x 3 lines", 30, i => { Front(browser); browser.Top += 3; browser.Draw(); return null; });
Step("type 60 letters in the editor", 60, i => { Front(editor); editor.Typed = new string('x', i + 1); editor.Draw(); return null; });
Console.WriteLine($"{"total",-42}{Size(windowsTotal),12}{Size(screenTotal),12}{Size(copyTotal),14}");
Console.WriteLine(wrong ? "\nWRONG: the viewer's desktop did not match the host's." : "\nAfter every step, the viewer's desktop matched the host's pixel for pixel.");
return wrong ? 1 : 0;

void Front(Pane p) { if (stack[0] != p) { stack.Remove(p); stack.Insert(0, p); } }

void Step(string name, int times, Func<int, (Rect From, Rect To)?> act)
{
    long windows = 0, screen = 0, copy = 0;
    for (int i = 0; i < times; i++)
    {
        var dragged = act(i);
        byte[]? update = windowEncoder.Encode([.. stack.Select(p => p.Info)],
            stack.ToDictionary(p => p.Id, p => new Picture(p.Pixels, p.Width, p.Height)), new(0, 0, ScreenW, ScreenH));
        if (update is not null) { viewer.Apply(update); windows += update.Length; }

        // What the host's own screen shows, built without the protocol.
        var truth = Truth();
        viewer.Compose(composed, 0, 0);
        wrong |= !composed.Pixels.AsSpan().SequenceEqual(truth.Pixels);

        message.Clear();
        if (plain.Encode(truth.Pixels, ScreenW, ScreenH, message)) screen += Packed.Pack(message.Written).Length;

        if (dragged is { } d && withCopy.Sent is { } held) { CopyRect(held, d.From, d.To); copy += 12; }
        message.Clear();
        if (withCopy.Encode(truth.Pixels, ScreenW, ScreenH, message)) copy += Packed.Pack(message.Written).Length;
    }
    Console.WriteLine($"{name,-42}{Size(windows),12}{Size(screen),12}{Size(copy),14}");
    windowsTotal += windows; screenTotal += screen; copyTotal += copy;
}

Surface Truth()
{
    var s = new Surface(ScreenW, ScreenH);
    MemoryMarshal.Cast<byte, uint>(s.Pixels.AsSpan()).Fill(0xFF202020);
    foreach (var p in Enumerable.Reverse(stack).Where(p => !p.Minimised))
    {
        var clip = p.Bounds.Intersect(new(0, 0, ScreenW, ScreenH));
        for (int y = clip.Y; y < clip.Bottom; y++)
            p.Pixels.AsSpan(((y - p.Y) * p.Width + clip.X - p.X) * 4, clip.Width * 4).CopyTo(s.Row(clip.X, y, clip.Width));
    }
    return s;
}

static void CopyRect(Surface s, Rect from, Rect to)
{
    var screen = new Rect(0, 0, s.Width, s.Height);
    var before = (byte[])s.Pixels.Clone();
    var target = to.Intersect(screen);
    for (int y = target.Y; y < target.Bottom; y++)
    {
        var line = new Rect(target.X - to.X + from.X, y - to.Y + from.Y, target.Width, 1).Intersect(screen);
        if (line.IsEmpty) continue;
        before.AsSpan((line.Y * s.Width + line.X) * 4, line.Width * 4).CopyTo(s.Row(line.X - from.X + to.X, y, line.Width));
    }
}

static string Size(long bytes) => bytes < 10_000 ? $"{bytes:n0} B" : bytes < 10_000_000 ? $"{bytes / 1000.0:n0} kB" : $"{bytes / 1e6:n1} MB";

sealed class Pane(uint id, string title, int width, int height, int x, int y, Color back, Color ink, string font, string[] words, bool photo)
{
    const int LineHeight = 20, PhotoTop = 8, PhotoLines = 14;
    public int X = x, Y = y, Top;
    public bool Minimised;
    public string Typed = "";
    public uint Id => id;
    public int Width => width;
    public int Height => height;
    public byte[] Pixels = [];
    public Rect Bounds => new(X, Y, width, height);
    public WindowInfo Info => new(id, title, Bounds, Minimised ? WindowState.Minimised : WindowState.Normal, 0, false);

    public void Draw()
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(bitmap))
        using (var face = new Font(font, 14, GraphicsUnit.Pixel))
        using (var brush = new SolidBrush(ink))
        {
            g.Clear(back);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            for (int row = 0; row * LineHeight < height - 32; row++)
            {
                int line = Top + row, at = 32 + row * LineHeight;
                if (photo && line is >= PhotoTop and < PhotoTop + PhotoLines) continue;
                g.DrawString(Line(line), face, brush, 12, at);
            }
            if (photo) DrawPhoto(g, 32 + (PhotoTop - Top) * LineHeight);
            g.FillRectangle(Brushes.SteelBlue, 0, 0, width, 32);
            g.DrawString(title, face, Brushes.White, 10, 7);
            if (Typed.Length > 0) g.DrawString(Typed, face, brush, 12, 32 + 30 * LineHeight);
        }
        var bits = bitmap.LockBits(new(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        var pixels = new byte[width * height * 4];
        Marshal.Copy(bits.Scan0, pixels, 0, pixels.Length);
        bitmap.UnlockBits(bits);
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        Pixels = pixels;
    }

    string Line(int line)
    {
        var random = new Random(line * 7919 + (int)id);
        return line % 6 == 5 ? "" : string.Join(' ', Enumerable.Range(0, random.Next(4, 16)).Select(_ => words[random.Next(words.Length)]));
    }

    // Smooth colour with a little grain, which compresses about as badly as a real photograph.
    void DrawPhoto(Graphics g, int top)
    {
        const int W = 640, H = PhotoLines * LineHeight;
        var random = new Random(5);
        using var picture = new Bitmap(W, H, PixelFormat.Format32bppRgb);
        for (int py = 0; py < H; py++)
            for (int px = 0; px < W; px++)
            {
                int n = random.Next(-5, 6);
                picture.SetPixel(px, py, Color.FromArgb(
                    Math.Clamp((int)(128 + 100 * Math.Sin(px / 90.0)) + n, 0, 255),
                    Math.Clamp((int)(128 + 100 * Math.Sin(py / 60.0 + px / 200.0)) + n, 0, 255),
                    Math.Clamp((int)(128 + 100 * Math.Cos(py / 110.0)) + n, 0, 255)));
            }
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.DrawImageUnscaled(picture, 40, top);
    }
}
