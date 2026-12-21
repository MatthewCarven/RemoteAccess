using System.Text;
using Cra.Core;

namespace Cra.Tests;

public class ScreenTests
{
    static Screen Show(int w, int h, string output)
    {
        var s = new Screen(w, h);
        s.Feed(Encoding.UTF8.GetBytes(output));
        return s;
    }

    static void Same(Screen a, Screen b, string when)
    {
        Assert.True((a.CursorX, a.CursorY, a.WrapPending) == (b.CursorX, b.CursorY, b.WrapPending),
            $"{when}: cursor {a.CursorX},{a.CursorY},{a.WrapPending} against {b.CursorX},{b.CursorY},{b.WrapPending}");
        Assert.True(a.Ink == b.Ink && a.OnOtherScreen == b.OnOtherScreen, $"{when}: ink or screen");
        foreach (int mode in new[] { 1, 7, 25, 1000, 1004, 1006, 2004, 9001 }) Assert.True(a.Mode(mode) == b.Mode(mode), $"{when}: mode {mode}");
        for (int y = 0; y < a.Height; y++)
            for (int x = 0; x < a.Width; x++)
                Assert.True(a[x, y] == b[x, y], $"{when}: cell {x},{y} is {a[x, y]} against {b[x, y]}");
    }

    [Theory]
    [InlineData("hello\r\nworld", "hello|world")]
    [InlineData("abcdefghijKLM", "abcdefghij|KLM")]                     // wraps at ten
    [InlineData("abcdefghij\r\nK", "abcdefghij|K")]                     // a full line then a new one is one line down, not two
    [InlineData("abcdefghij\x1b[31mK", "abcdefghij|K")]                 // a colour change leaves the wrap pending
    [InlineData("abcdefghij\x1b[1;10HK", "abcdefghiK")]                 // moving the cursor cancels it
    [InlineData("one\r\ntwo\x1b[A\x1b[2DX", "oXe|two")]
    [InlineData("abcdef\x1b[3D\x1b[K", "abc")]
    [InlineData("abcdef\x1b[4D\x1b[2P", "abef")]
    [InlineData("abcdef\x1b[4D\x1b[2@", "ab  cdef")]
    [InlineData("abcdef\x1b[4D\x1b[2X", "ab  ef")]
    [InlineData("a\r\nb\r\nc\x1b[2;1H\x1b[L", "a||b|c")]
    [InlineData("a\r\nb\r\nc\x1b[1;1H\x1b[M", "b|c")]
    [InlineData("a\x1b[4b", "aaaaa")]
    [InlineData("a\tb", "a       b")]
    [InlineData("é漢字x", "é漢字x")]
    [InlineData("漢\x1b[1;2Hx", " x")]                                  // half a wide character is no character
    [InlineData("abcdefghi漢", "abcdefghi|漢")]
    [InlineData("e\u0301x", "e\u0301x")]
    [InlineData("\x1b]0;title\x07ok\x1b(Bok\x1bPjunk\x1b\\!", "okok!")]
    public void Draws(string output, string expected) => Assert.Equal(expected, string.Join('|', Show(10, 4, output).Text()));

    [Fact]
    public void Lines_that_scroll_off_are_remembered_in_order()
    {
        var s = Show(10, 3, string.Join("\r\n", Enumerable.Range(1, 10)));
        Assert.Equal(["8", "9", "10"], s.Text());
        Assert.Equal(["1", "2", "3", "4", "5", "6", "7"], s.History);
    }

    [Fact]
    public void Leaving_a_full_screen_program_brings_the_old_screen_back()
    {
        var s = Show(10, 3, "before\x1b[?1049h\x1b[2J\x1b[Heditor");
        Assert.Equal(["editor"], s.Text());
        s.Feed("\x1b[?1049l!"u8);
        Assert.Equal(["before!"], s.Text());
    }

    [Fact]
    public void Colours_are_read_in_both_spellings()
    {
        var s = Show(10, 1, "\x1b[1;38;2;1;2;3;48;5;9mA\x1b[0;38:2::1:2:3;4:3mB\x1b[mC\x1b[91;103mD");
        Assert.Equal(new Ink(0x02010203, 0x01000009, CellStyle.Bold), s[0, 0].Ink);
        Assert.Equal(new Ink(0x02010203, 0, CellStyle.Underline), s[1, 0].Ink);
        Assert.Equal(default, s[2, 0].Ink);
        Assert.Equal(new Ink(0x03000009, 0x0300000B, CellStyle.None), s[3, 0].Ink);
    }

    [Theory]
    [InlineData("\x1b[0;1;31;44m"), InlineData("\x1b[0;1;91;104m"), InlineData("\x1b[0;1;38;5;1;48;5;4m")]
    public void Painting_writes_a_colour_the_way_the_program_did(string colour)
    {
        // Terminal shows bold red as bright red when it is written "31", and not when it is written "38;5;1".
        var s = Show(10, 2, colour + "x");
        ByteWriter whole = new(), part = new();
        s.Paint(whole);
        s.PaintPart(part, new PartShown(5, 2));
        Assert.Contains(colour + "x", Encoding.UTF8.GetString(whole.Written));
        Assert.Contains(colour + "x", Encoding.UTF8.GetString(part.Written));
    }

    [Fact]
    public void Questions_are_answered_once_and_not_passed_on()
    {
        var s = new Screen(10, 3);
        var forward = new ByteWriter();
        s.Feed("ab\x1b[6n\x1b[cc\x1b[8;50;50td\x1b]0;mine\x07"u8, forward);
        Assert.Equal("abcd", Encoding.ASCII.GetString(forward.Written));         // nor are window sizes and titles
        Assert.Equal("mine", s.Title);
        Assert.Equal("\x1b[1;3R\x1b[?1;2c", Encoding.ASCII.GetString([.. s.Replies]));
    }

    // Output of the kind programs make, with wide characters, colours, scrolling and both screens.
    static string Anything(Random r)
    {
        string[] words = ["a", "word ", "漢字", "é", "e\u0301", "🙂", "\r\n", "\r\n", "\t", "\b", "\r", "           ", "longer text that wraps around "];
        int N(int max) => r.Next(1, max);
        return r.Next(14) switch
        {
            0 => $"\x1b[{N(15)};{N(40)}H",
            1 => $"\x1b[{N(8)}{"ABCDEFGd"[r.Next(8)]}",
            2 => $"\x1b[{r.Next(4)}{"JK"[r.Next(2)]}",
            3 => $"\x1b[{N(6)}{"XP@LMSTb"[r.Next(8)]}",
            4 => $"\x1b[{r.Next(10)};3{r.Next(8)};4{r.Next(8)}m",
            5 => r.Next(2) == 0 ? $"\x1b[38;2;{N(255)};{N(255)};{N(255)}m" : $"\x1b[{"34"[r.Next(2)]}8;5;{r.Next(20)};{"39"[r.Next(2)]}{r.Next(8)}m",
            6 => "\x1b[m",
            7 => r.Next(4) == 0 ? $"\x1b[?1049{"hl"[r.Next(2)]}" : $"\x1b[?{new[] { 1, 7, 25, 1000, 1006, 2004, 9001 }[r.Next(7)]}{"hl"[r.Next(2)]}",
            8 => r.Next(3) == 0 ? $"\x1b[{N(5)};{r.Next(6, 13)}r" : "\x1b[r",
            9 => "\x1b" + "78MDE"[r.Next(5)],
            10 => $"\x1b]2;title {r.Next(9)}\x07",
            _ => words[r.Next(words.Length)],
        };
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4)]
    public void A_repaint_rebuilds_the_screen_exactly(int seed)
    {
        var r = new Random(seed);
        for (int run = 0; run < 150; run++)
        {
            var original = new Screen(r.Next(2, 40), r.Next(2, 15));
            for (int i = r.Next(120); i > 0; i--) original.Feed(Encoding.UTF8.GetBytes(Anything(r)));
            if (run % 3 == 0) original.Resize(r.Next(2, 40), r.Next(2, 15));

            var paint = new ByteWriter();
            original.Paint(paint);
            var copy = new Screen(original.Width, original.Height);
            copy.Feed(paint.Written);
            Same(original, copy, $"seed {seed}, run {run}");

            // A viewer that joined from the repaint must stay in step with what comes after it.
            for (int i = 0; i < 30; i++)
            {
                byte[] more = Encoding.UTF8.GetBytes(r.Next(5) == 0 && original.OnOtherScreen ? "\x1b[?1049l" : Anything(r));
                if (more is [0x1B, (byte)'8', ..]) continue;        // a position saved before joining isn't known to the viewer
                original.Feed(more);
                copy.Feed(more);
            }
            Same(original, copy, $"seed {seed}, run {run}, afterwards");
        }
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4)]
    public void A_terminal_of_another_size_shows_the_part_around_the_cursor(int seed)
    {
        var r = new Random(seed);
        for (int run = 0; run < 150; run++)
        {
            var original = new Screen(r.Next(2, 40), r.Next(2, 15));
            Screen part = new(r.Next(2, 40), r.Next(2, 15));
            var shown = new PartShown(part.Width, part.Height);
            for (int round = 0; round < 12; round++)
            {
                for (int i = r.Next(12); i > 0; i--) original.Feed(Encoding.UTF8.GetBytes(Anything(r)));
                if (r.Next(8) == 0) original.Resize(r.Next(2, 40), r.Next(2, 15));
                var paint = new ByteWriter();
                original.PaintPart(paint, shown);
                part.Feed(paint.Written);

                int left = original.CursorX - part.CursorX, top = original.CursorY - part.CursorY;
                string when = $"seed {seed}, run {run}, round {round}, from {left},{top}";
                Assert.True(left >= 0 && top >= 0 && (left == 0 || original.Width > part.Width) && (top == 0 || original.Height > part.Height), when);
                Assert.Empty(part.History);
                foreach (int mode in new[] { 1, 25, 2004, 9001 }) Assert.True(original.Mode(mode) == part.Mode(mode), $"{when}: mode {mode}");
                for (int y = 0; y < part.Height; y++)
                    for (int x = 0; x < part.Width; x++)
                    {
                        var (ox, oy) = (x + left, y + top);
                        var expected = ox < original.Width && oy < original.Height ? original[ox, oy] : default;
                        // A double-width character cut by either edge leaves a space.
                        bool cut = expected.Text is "" ? x == 0 : x == part.Width - 1 && ox + 1 < original.Width && oy < original.Height && original[ox + 1, oy].Text is "";
                        if (cut) expected = expected with { Text = null };
                        Assert.True(expected == part[x, y], $"{when}: cell {x},{y} is {part[x, y]}, not {expected}");
                    }

                paint = new ByteWriter();
                original.PaintPart(paint, shown);
                Assert.Equal(0, paint.Length);                  // nothing changed, so nothing to say
            }
        }
    }

    [Fact]
    public void Chunks_make_no_difference_and_viewers_never_get_half_a_sequence()
    {
        var r = new Random(5);
        byte[] all = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 2000).Select(_ => Anything(r))));
        Screen whole = new(30, 10), pieces = new(30, 10), viewer = new(30, 10);
        whole.Feed(all);
        int half = 0;
        for (int at = 0; at < all.Length;)
        {
            int n = Math.Min(r.Next(1, 9), all.Length - at);
            var forward = new ByteWriter();
            pieces.Feed(all.AsSpan(at, n), forward);
            viewer.Feed(forward.Written);
            at += n;
            if (forward.Length < n) half++;
            // Text straight after any chunk must land as text, in the viewer as in a fresh copy.
            if (forward.Length > 0) Assert.NotEqual(0x1B, forward.Written[^1]);
        }
        Assert.True(half > 100);
        Same(whole, pieces, "in pieces");
        Same(whole, viewer, "forwarded");
    }

    [Fact]
    public void Garbage_never_breaks_it()
    {
        var r = new Random(9);
        for (int run = 0; run < 300; run++)
        {
            var s = new Screen(r.Next(1, 20), r.Next(1, 8));
            for (int i = 0; i < 300; i++)
            {
                byte[] junk = r.Next(3) switch
                {
                    0 => [.. Enumerable.Range(0, r.Next(1, 20)).Select(_ => (byte)r.Next(256))],
                    1 => Encoding.ASCII.GetBytes($"\x1b[{(r.Next(4) == 0 ? "?" : "")}{r.NextInt64(r.Next(2) == 0 ? 30 : 99999999999)};{r.Next(99)}{(char)r.Next(0x40, 0x7F)}"),
                    _ => Encoding.UTF8.GetBytes(Anything(r)),
                };
                s.Feed(junk);
                if (r.Next(40) == 0) s.Resize(r.Next(1, 20), r.Next(1, 8));
                Assert.InRange(s.CursorX, 0, s.Width - 1);
                Assert.InRange(s.CursorY, 0, s.Height - 1);
            }
            s.Paint(new ByteWriter());
            _ = s.Text();
        }
    }

    [Theory]
    [InlineData("enter", "\r"), InlineData("Ctrl+C", "\x03"), InlineData("shift+tab", "\x1b[Z"), InlineData("up", "\x1b[A")]
    [InlineData("ctrl+left", "\x1b[1;5D"), InlineData("f1", "\x1bOP"), InlineData("f5", "\x1b[15~"), InlineData("alt+x", "\x1bx")]
    [InlineData("a", "a"), InlineData("+", "+"), InlineData("ctrl+]", "\x1d"), InlineData("shift+a", "A")]
    [InlineData("nonsense", null), InlineData("hyper+a", null), InlineData("", null), InlineData("ctrl+1", null)]
    public void Keys_have_names(string name, string? expected) => Assert.Equal(expected, Keys.Parse(name));
}
