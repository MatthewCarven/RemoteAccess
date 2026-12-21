using System.Globalization;
using System.Text;

namespace Cra.Core;

[Flags]
public enum CellStyle : byte { None = 0, Bold = 1, Dim = 2, Italic = 4, Underline = 8, Blink = 16, Inverse = 32, Hidden = 64, Struck = 128 }

/// <summary>
/// Colours are 0 for the terminal's default, 0x01000000 + n for entry n of 256, 0x02000000 + RGB, or 0x03000000 + n for one of
/// the original 16. Those are entries 0 to 15 too, but Windows Terminal brightens only the originals when the text is bold.
/// </summary>
public readonly record struct Ink(uint Fore, uint Back, CellStyle Style);

/// <summary>One character cell. Text is null when blank, typed spaces included, and empty in the right half of a double-width character.</summary>
public readonly record struct Cell(string? Text, Ink Ink);

/// <summary>What <see cref="Screen.PaintPart"/> last put on a terminal of some other size, so that it only sends what changed.</summary>
public sealed class PartShown(int width, int height)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    internal string[] Rows { get; } = [.. Enumerable.Repeat("", height)];
    internal string Rest = "";
}

/// <summary>
/// What a console looks like, worked out from its output stream. It understands what Windows' pseudo console
/// sends, which is far less than a full terminal has to. Not thread-safe.
/// </summary>
public sealed class Screen
{
    const int MaxSequence = 1 << 20, MaxHistory = 5000, MaxCellText = 32;
    public const int MaxSide = 1000;

    enum State { Ground, Escape, SkipOne, Csi, Osc, OscEscape, Text, TextEscape }

    sealed class Buffer(int width, int height)
    {
        public Cell[] Cells = new Cell[width * height];
        public (int X, int Y, Ink Ink) Saved;
    }

    // Modes a program can switch that matter to whoever is watching. The value is the default.
    static readonly Dictionary<int, bool> KnownModes = new()
    {
        [1] = false, [7] = true, [12] = false, [25] = true, [1000] = false, [1002] = false, [1003] = false, [1004] = false,
        [1005] = false, [1006] = false, [1007] = false, [2004] = false, [9001] = false,
    };

    Buffer _main, _other;
    bool _onOther, _wrapPending;
    int _top, _bottom, _cursorShape;
    Ink _ink;
    readonly Dictionary<int, bool> _modes = new(KnownModes);
    readonly Queue<string> _history = [];

    State _state;
    readonly List<byte> _sequence = [], _utf8 = [];
    int _utf8Need;
    bool _suppress;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int CursorX { get; private set; }
    public int CursorY { get; private set; }
    public string Title { get; private set; } = "";
    /// <summary>A full-screen program, such as an editor, is showing its own screen.</summary>
    public bool OnOtherScreen => _onOther;
    public bool WrapPending => _wrapPending;
    public Ink Ink => _ink;
    /// <summary>Lines that scrolled off the top, oldest first.</summary>
    public IReadOnlyCollection<string> History => _history;
    /// <summary>How many lines have scrolled off, counting those no longer remembered.</summary>
    public long Scrolled { get; private set; }
    /// <summary>Answers owed to questions in the output, to be sent back as input. The caller clears it.</summary>
    public List<byte> Replies { get; } = [];

    public Screen(int width, int height)
    {
        Check(width, height);
        (Width, Height, _bottom) = (width, height, height - 1);
        (_main, _other) = (new(width, height), new(width, height));
    }

    static void Check(int width, int height)
    {
        if (width is < 1 or > MaxSide || height is < 1 or > MaxSide) throw new ArgumentException($"{width}x{height} is not a usable console size.");
    }

    Buffer Current => _onOther ? _other : _main;
    Cell[] Cells => Current.Cells;
    Cell Blank => new(null, new Ink(0, _ink.Back, CellStyle.None));
    public Cell this[int x, int y] => Cells[y * Width + x];
    public bool Mode(int number) => _modes.GetValueOrDefault(number);

    // ---- Reading the stream

    /// <summary>
    /// Takes in output. Whatever is safe to pass on goes to <paramref name="forward"/>, always ending between
    /// sequences, so a viewer that joins there never starts in the middle of one. Questions are answered here
    /// and not passed on, or every viewer's terminal would answer them too.
    /// </summary>
    public void Feed(ReadOnlySpan<byte> data, ByteWriter? forward = null)
    {
        foreach (byte b in data)
        {
            _sequence.Add(b);
            Step(b);
            if (_state != State.Ground && _sequence.Count > MaxSequence) { _state = State.Ground; _suppress = true; }
            if (_state != State.Ground || _utf8Need > 0) continue;
            if (!_suppress) forward?.Bytes(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_sequence));
            _sequence.Clear();
            _suppress = false;
        }
    }

    readonly List<byte> _parameters = [];
    readonly List<byte> _intermediates = [];
    readonly List<byte> _string = [];

    void Step(byte b)
    {
        switch (_state)
        {
            case State.Ground: Ground(b); break;

            case State.Escape:
                _state = State.Ground;
                switch ((char)b)
                {
                    case '[': _state = State.Csi; _parameters.Clear(); _intermediates.Clear(); break;
                    case ']': _state = State.Osc; _string.Clear(); break;
                    case 'P' or 'X' or '^' or '_': _state = State.Text; break;
                    case '(' or ')' or '*' or '+' or '#' or '%' or ' ': _state = State.SkipOne; break;
                    case '7': Save(); break;
                    case '8': Restore(); break;
                    case 'D': LineFeed(); break;
                    case 'E': MoveTo(0, CursorY); LineFeed(); break;
                    case 'M':
                        if (CursorY == _top) ScrollDown(_top, 1); else MoveTo(CursorX, CursorY - 1);
                        break;
                    case 'c': Reset(); break;
                    case '\x1b': _state = State.Escape; break;
                }
                break;

            case State.SkipOne: _state = State.Ground; break;

            case State.Csi:
                if (b == 0x1B) _state = State.Escape;
                else if (b is 0x18 or 0x1A) _state = State.Ground;
                else if (b is >= 0x30 and <= 0x3F) _parameters.Add(b);
                else if (b is >= 0x20 and <= 0x2F) _intermediates.Add(b);
                else if (b is >= 0x40 and <= 0x7E) { _state = State.Ground; Csi((char)b); }
                break;

            case State.Osc:
                if (b == 0x07) { _state = State.Ground; Osc(); }
                else if (b == 0x1B) _state = State.OscEscape;
                else _string.Add(b);
                break;

            case State.OscEscape:
                if (b == '\\') { _state = State.Ground; Osc(); }
                else { _state = State.Escape; Step(b); }
                break;

            case State.Text:
                if (b == 0x1B) _state = State.TextEscape;
                break;

            case State.TextEscape:
                if (b == '\\') _state = State.Ground;
                else { _state = State.Escape; Step(b); }
                break;
        }
    }

    void Ground(byte b)
    {
        if (_utf8Need > 0)
        {
            if ((b & 0xC0) == 0x80)
            {
                _utf8.Add(b);
                if (--_utf8Need > 0) return;
                Rune.DecodeFromUtf8(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_utf8), out var rune, out _);
                Put(rune);
                return;
            }
            _utf8Need = 0;
            Put(Rune.ReplacementChar);
        }
        switch (b)
        {
            case 0x1B: _state = State.Escape; break;
            case 0x08: MoveTo(CursorX - 1, CursorY); break;
            case 0x09: MoveTo((CursorX / 8 + 1) * 8, CursorY); break;
            case 0x0A or 0x0B or 0x0C: LineFeed(); break;
            case 0x0D: MoveTo(0, CursorY); break;
            case < 0x20 or 0x7F: break;
            case < 0x80: Put(new Rune(b)); break;
            case >= 0xC2 and <= 0xF4:
                _utf8.Clear();
                _utf8.Add(b);
                _utf8Need = b < 0xE0 ? 1 : b < 0xF0 ? 2 : 3;
                break;
            default: Put(Rune.ReplacementChar); break;
        }
    }

    void Osc()
    {
        string text = Encoding.UTF8.GetString([.. _string]);
        int split = text.IndexOf(';');
        if (split <= 0 || text[..split] is not ("0" or "1" or "2")) return;
        _suppress = true;                                       // what the watcher's tab says is for the session to decide
        if (text[0] != '1')
            Title = new string([.. text[(split + 1)..].Where(c => !char.IsControl(c)).Take(200)]);
    }

    void Csi(char final)
    {
        string raw = Encoding.ASCII.GetString([.. _parameters]);
        char mark = raw.Length > 0 && raw[0] is '<' or '=' or '>' or '?' ? raw[0] : '\0';
        if (mark != 0) raw = raw[1..];
        if (_intermediates.Count > 0)
        {
            if (final == 'q' && _intermediates is [0x20]) _cursorShape = Math.Min(Values(raw).FirstOrDefault(), 6);
            return;
        }
        if (mark != 0)
        {
            if (mark == '?' && final is 'h' or 'l')
                foreach (int mode in Values(raw)) SetMode(mode, final == 'h');
            if (final == 'c') _suppress = true;
            return;
        }
        if (final == 'm') { Style(raw); return; }

        int[] v = Values(raw);
        int At(int i, int missing) => i < v.Length && v[i] > 0 ? v[i] : missing;
        int n = At(0, 1);
        switch (final)
        {
            case 'A': MoveTo(CursorX, CursorY - n); break;
            case 'B' or 'e': MoveTo(CursorX, CursorY + n); break;
            case 'C' or 'a': MoveTo(CursorX + n, CursorY); break;
            case 'D': MoveTo(CursorX - n, CursorY); break;
            case 'E': MoveTo(0, CursorY + n); break;
            case 'F': MoveTo(0, CursorY - n); break;
            case 'G' or '`': MoveTo(n - 1, CursorY); break;
            case 'd': MoveTo(CursorX, n - 1); break;
            case 'H' or 'f': MoveTo(At(1, 1) - 1, n - 1); break;
            case 'J':
                switch (At(0, 0))
                {
                    case 0: Erase(CursorX, CursorY, Width, CursorY); Erase(0, CursorY + 1, Width, Height - 1); break;
                    case 1: Erase(0, 0, Width, CursorY - 1); Erase(0, CursorY, CursorX + 1, CursorY); break;
                    case 2: Erase(0, 0, Width, Height - 1); break;
                    case 3: _history.Clear(); break;
                }
                break;
            case 'K':
                switch (At(0, 0))
                {
                    case 0: Erase(CursorX, CursorY, Width, CursorY); break;
                    case 1: Erase(0, CursorY, CursorX + 1, CursorY); break;
                    case 2: Erase(0, CursorY, Width, CursorY); break;
                }
                break;
            case 'X': Erase(CursorX, CursorY, (int)Math.Min(Width, (long)CursorX + n), CursorY); break;
            case 'P': Shift(-Math.Min(n, Width - CursorX)); break;
            case '@': Shift(Math.Min(n, Width - CursorX)); break;
            case 'L' when CursorY >= _top && CursorY <= _bottom: ScrollDown(CursorY, n); MoveTo(0, CursorY); break;
            case 'M' when CursorY >= _top && CursorY <= _bottom: ScrollUp(CursorY, n); MoveTo(0, CursorY); break;
            case 'S': ScrollUp(_top, n); break;
            case 'T': ScrollDown(_top, n); break;
            case 'b':
                if (CursorX > 0 || _wrapPending)
                {
                    int at = CursorY * Width + (_wrapPending ? CursorX : CursorX - 1);
                    if (Cells[at].Text is "") at--;
                    if (Rune.TryGetRuneAt(Cells[at].Text ?? " ", 0, out var rune))
                        for (int i = Math.Min(n, Width * Height); i > 0; i--) Put(rune);
                }
                break;
            case 'r':
                int top = n - 1, bottom = Math.Min(At(1, Height), Height) - 1;
                if (top < bottom) { (_top, _bottom) = (top, bottom); MoveTo(0, 0); }
                break;
            case 's': Save(); break;
            case 'u': Restore(); break;
            case 't': _suppress = true; break;                  // a program mustn't resize or move the watcher's own window
            case 'c': _suppress = true; Reply("\x1b[?1;2c"); break;
            case 'n':
                _suppress = true;
                if (At(0, 0) == 5) Reply("\x1b[0n");
                else if (At(0, 0) == 6) Reply($"\x1b[{CursorY + 1};{CursorX + 1}R");
                break;
        }
    }

    void Reply(string text) { if (Replies.Count < 4096) Replies.AddRange(Encoding.ASCII.GetBytes(text)); }

    static int[] Values(string raw) =>
        raw.Length == 0 ? [] : [.. raw.Split(';').Take(32).Select(p => int.TryParse(p.Split(':')[0], NumberStyles.None, null, out int v) ? v : 0)];

    void SetMode(int mode, bool on)
    {
        switch (mode)
        {
            case 47 or 1047 or 1049:
                if (on == _onOther) break;
                if (on)
                {
                    Save();
                    _onOther = true;
                    Array.Clear(_other.Cells);
                }
                else
                {
                    _onOther = false;
                    Restore();
                }
                _wrapPending = false;
                break;
            default:
                if (KnownModes.ContainsKey(mode)) _modes[mode] = on;
                break;
        }
    }

    void Style(string raw)
    {
        // "38;2;r;g;b" and "38:2::r:g:b" both occur, so colons have to be kept apart from semicolons.
        string[] parts = raw.Split(';');
        static int Number(string s) => int.TryParse(s, NumberStyles.None, null, out int v) ? v : 0;
        static uint Rgb(int r, int g, int b) => 0x02000000u | (uint)(r & 255) << 16 | (uint)(g & 255) << 8 | (uint)(b & 255);

        for (int i = 0; i < parts.Length; i++)
        {
            string[] sub = parts[i].Split(':');
            int code = Number(sub[0]);
            uint? colour = null;
            if (code is 38 or 48 or 58)
            {
                if (sub.Length > 1)
                {
                    if (sub[1] == "5" && sub.Length > 2) colour = 0x01000000u | (uint)(Number(sub[2]) & 255);
                    else if (sub[1] == "2" && sub.Length > 4) colour = Rgb(Number(sub[^3]), Number(sub[^2]), Number(sub[^1]));
                }
                else if (i + 2 < parts.Length && parts[i + 1] == "5") { colour = 0x01000000u | (uint)(Number(parts[i + 2]) & 255); i += 2; }
                else if (i + 4 < parts.Length && parts[i + 1] == "2") { colour = Rgb(Number(parts[i + 2]), Number(parts[i + 3]), Number(parts[i + 4])); i += 4; }
            }
            CellStyle set = code switch
            {
                1 => CellStyle.Bold, 2 => CellStyle.Dim, 3 => CellStyle.Italic, 5 or 6 => CellStyle.Blink, 7 => CellStyle.Inverse,
                8 => CellStyle.Hidden, 9 => CellStyle.Struck, 21 => CellStyle.Underline,
                4 => sub.Length > 1 && sub[1] == "0" ? CellStyle.None : CellStyle.Underline, _ => CellStyle.None,
            };
            CellStyle clear = code switch
            {
                22 => CellStyle.Bold | CellStyle.Dim, 23 => CellStyle.Italic, 24 => CellStyle.Underline, 25 => CellStyle.Blink,
                27 => CellStyle.Inverse, 28 => CellStyle.Hidden, 29 => CellStyle.Struck,
                4 when set == CellStyle.None => CellStyle.Underline, _ => CellStyle.None,
            };
            _ink = code switch
            {
                0 => default,
                38 when colour is { } c => _ink with { Fore = c },
                48 when colour is { } c => _ink with { Back = c },
                39 => _ink with { Fore = 0 },
                49 => _ink with { Back = 0 },
                >= 30 and <= 37 => _ink with { Fore = 0x03000000u | (uint)(code - 30) },
                >= 40 and <= 47 => _ink with { Back = 0x03000000u | (uint)(code - 40) },
                >= 90 and <= 97 => _ink with { Fore = 0x03000000u | (uint)(code - 82) },
                >= 100 and <= 107 => _ink with { Back = 0x03000000u | (uint)(code - 92) },
                _ => _ink with { Style = (_ink.Style | set) & ~clear },
            };
        }
    }

    // ---- Changing the picture

    // Only moving the cursor cancels a pending wrap. Colour changes and erasing don't.
    void MoveTo(int x, int y)
    {
        CursorX = Math.Clamp(x, 0, Width - 1);
        CursorY = Math.Clamp(y, 0, Height - 1);
        _wrapPending = false;
    }

    void Save() => Current.Saved = (CursorX, CursorY, _ink);
    void Restore() { var s = Current.Saved; MoveTo(s.X, s.Y); _ink = s.Ink; }

    void Reset()
    {
        (_main, _other) = (new(Width, Height), new(Width, Height));
        (_onOther, _top, _bottom, _ink, _cursorShape) = (false, 0, Height - 1, default, 0);
        foreach (var (mode, normal) in KnownModes) _modes[mode] = normal;
        MoveTo(0, 0);
    }

    void Put(Rune rune)
    {
        int width = WidthOf(rune);
        if (width == 0)
        {
            int at = CursorY * Width + (_wrapPending ? CursorX : CursorX - 1);
            if (CursorX == 0 && !_wrapPending) return;
            if (Cells[at].Text is "" && at % Width > 0) at--;
            if (Cells[at].Text is { Length: > 0 and < MaxCellText } text) Cells[at] = Cells[at] with { Text = text + rune };
            return;
        }
        width = Math.Min(width, Width);
        if (_wrapPending && _modes[7]) { MoveTo(0, CursorY); LineFeed(); }
        if (CursorX + width > Width)
        {
            if (_modes[7]) { MoveTo(0, CursorY); LineFeed(); }
            else CursorX = Width - width;
        }
        int row = CursorY * Width;
        Unpair(row, CursorX);
        Unpair(row, CursorX + width);
        Cells[row + CursorX] = new(rune.Value == ' ' ? null : rune.IsAscii ? Ascii[rune.Value] : rune.ToString(), _ink);
        if (width == 2) Cells[row + CursorX + 1] = new("", _ink);

        if (CursorX + width < Width) { CursorX += width; _wrapPending = false; }
        else { CursorX = Width - 1; _wrapPending = true; }
    }

    static readonly string[] Ascii = [.. Enumerable.Range(0, 128).Select(i => ((char)i).ToString())];

    // Cutting a double-width character in two leaves neither half.
    void Unpair(int row, int x)
    {
        if (x <= 0 || x >= Width || Cells[row + x].Text is not "") return;
        Cells[row + x] = Cells[row + x] with { Text = null };
        Cells[row + x - 1] = Cells[row + x - 1] with { Text = null };
    }

    void Erase(int x0, int y0, int x1, int y1)
    {
        for (int y = Math.Max(0, y0); y <= Math.Min(y1, Height - 1); y++)
        {
            Unpair(y * Width, x0);
            Unpair(y * Width, x1);
            Cells.AsSpan(y * Width + x0, x1 - x0).Fill(Blank);
        }
    }

    // Moves the rest of the cursor's line right, or left when negative.
    void Shift(int by)
    {
        Unpair(CursorY * Width, CursorX);
        if (by < 0) Unpair(CursorY * Width, CursorX - by);
        var rest = Cells.AsSpan(CursorY * Width + CursorX, Width - CursorX);
        if (by > 0) Unpair(CursorY * Width, Width - by);
        if (by > 0) { rest[..^by].CopyTo(rest[by..]); rest[..by].Fill(Blank); }
        else { rest[-by..].CopyTo(rest); rest[^-by..].Fill(Blank); }
    }

    void LineFeed()
    {
        if (CursorY == _bottom) { ScrollUp(_top, 1); _wrapPending = false; }
        else MoveTo(CursorX, CursorY + 1);
    }

    void ScrollUp(int from, int count)
    {
        count = Math.Min(count, _bottom - from + 1);
        if (from == 0 && _bottom == Height - 1 && !_onOther)
            for (int y = 0; y < count; y++) Remember(RowText(y));
        var area = Cells.AsSpan(from * Width, (_bottom - from + 1) * Width);
        area[(count * Width)..].CopyTo(area);
        area[^(count * Width)..].Fill(Blank);
    }

    void ScrollDown(int from, int count)
    {
        count = Math.Min(count, _bottom - from + 1);
        var area = Cells.AsSpan(from * Width, (_bottom - from + 1) * Width);
        area[..^(count * Width)].CopyTo(area[(count * Width)..]);
        area[..(count * Width)].Fill(Blank);
    }

    void Remember(string line)
    {
        _history.Enqueue(line);
        Scrolled++;
        while (_history.Count > MaxHistory) _history.Dequeue();
    }

    /// <summary>Changes the size, keeping the cursor's line on screen. The console repaints itself afterwards.</summary>
    public void Resize(int width, int height)
    {
        Check(width, height);
        if (width == Width && height == Height) return;
        int skip = Math.Max(0, CursorY - height + 1);
        if (!_onOther) for (int y = 0; y < skip; y++) Remember(RowText(y));

        foreach (var buffer in new[] { _main, _other })
        {
            var cells = new Cell[width * height];
            int columns = Math.Min(width, Width);
            for (int y = 0; y < Math.Min(height, Height - skip); y++)
            {
                var row = cells.AsSpan(y * width, columns);
                buffer.Cells.AsSpan((y + skip) * Width, columns).CopyTo(row);
                // A double-width character whose right half no longer fits goes with it.
                if (columns < Width && buffer.Cells[(y + skip) * Width + columns].Text is "") row[^1] = row[^1] with { Text = null };
            }
            buffer.Cells = cells;
            buffer.Saved = (Math.Min(buffer.Saved.X, width - 1), Math.Clamp(buffer.Saved.Y - skip, 0, height - 1), buffer.Saved.Ink);
        }
        int cursorY = CursorY - skip;
        (Width, Height, _top, _bottom) = (width, height, 0, height - 1);
        MoveTo(CursorX, cursorY);
    }

    static int WidthOf(Rune rune)
    {
        int v = rune.Value;
        if (v < 0x300) return 1;
        if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format) return 0;
        return v is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0x303E or >= 0x3041 and <= 0x4DBF or >= 0x4E00 and <= 0xA4CF
            or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF or >= 0xFE30 and <= 0xFE6F or >= 0xFF00 and <= 0xFF60
            or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1F64F or >= 0x1F680 and <= 0x1F6FF or >= 0x1F900 and <= 0x1F9FF
            or >= 0x20000 and <= 0x3FFFD ? 2 : 1;
    }

    // ---- Reading the picture

    public string RowText(int y)
    {
        var text = new StringBuilder();
        for (int x = 0; x < Width; x++) text.Append(Cells[y * Width + x].Text ?? " ");
        return text.ToString().TrimEnd();
    }

    /// <summary>The visible text, without the blank lines at the bottom.</summary>
    public List<string> Text()
    {
        var lines = Enumerable.Range(0, Height).Select(RowText).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    /// <summary>Writes the output that turns a fresh terminal of the same size into this screen. The title isn't part of it.</summary>
    public void Paint(ByteWriter output)
    {
        void Say(string s) => output.Bytes(Encoding.UTF8.GetBytes(s));
        Say("\x1b[0m\x1b[r\x1b[?25l");
        PaintCells(_main.Cells, Say);
        if (_onOther)
        {
            // Entering the other screen saves this position, and leaving it comes back here.
            Say($"\x1b[{_main.Saved.Y + 1};{_main.Saved.X + 1}H{Sgr(_main.Saved.Ink)}\x1b[?1049h");
            PaintCells(_other.Cells, Say);
        }
        if (_top != 0 || _bottom != Height - 1) Say($"\x1b[{_top + 1};{_bottom + 1}r");
        if (_cursorShape != 0) Say($"\x1b[{_cursorShape} q");

        if (_wrapPending)
        {
            // Only writing the last character again leaves the cursor waiting to wrap.
            int x = Cells[CursorY * Width + CursorX].Text is "" ? CursorX - 1 : CursorX;
            var cell = Cells[CursorY * Width + x];
            Say($"\x1b[{CursorY + 1};{x + 1}H{Sgr(cell.Ink)}{cell.Text ?? " "}");
        }
        else Say($"\x1b[{CursorY + 1};{CursorX + 1}H");
        Say(Sgr(_ink));
        foreach (var (mode, normal) in KnownModes)
            if (mode != 25 && _modes[mode] != normal) Say($"\x1b[?{mode}{(normal ? 'l' : 'h')}");
        if (_modes[25]) Say("\x1b[?25h");
    }

    /// <summary>
    /// Writes what a terminal of another size needs to show the part of this screen around the cursor. It starts out
    /// blank. Clicks aren't asked for, because they would land in the wrong place.
    /// </summary>
    public void PaintPart(ByteWriter output, PartShown shown)
    {
        // Sideways it moves half a terminal at a time, or every letter typed past the edge would redraw everything.
        int step = Math.Max(1, shown.Width / 2), past = CursorX - shown.Width;
        int left = past < 0 ? 0 : (past / step + 1) * step, top = Math.Max(0, CursorY - shown.Height + 1);
        var changes = new StringBuilder();
        for (int y = 0; y < shown.Height; y++)
        {
            string row = top + y < Height ? Row(Cells, top + y, Math.Min(left, Width), Math.Min(left + shown.Width, Width)) : "";
            if (shown.Rows[y] == row) continue;
            shown.Rows[y] = row;
            changes.Append($"\x1b[{y + 1};1H\x1b[0m\x1b[2K").Append(row);
        }
        var rest = new StringBuilder($"\x1b[0m\x1b[{_cursorShape} q");
        foreach (int mode in new[] { 1, 2004, 9001 }) rest.Append($"\x1b[?{mode}{(_modes[mode] ? 'h' : 'l')}");
        rest.Append($"\x1b[{CursorY - top + 1};{CursorX - left + 1}H\x1b[?25{(_modes[25] ? 'h' : 'l')}");
        if (changes.Length == 0 && shown.Rest == rest.ToString()) return;
        shown.Rest = rest.ToString();
        output.Bytes(Encoding.UTF8.GetBytes($"\x1b[?25l{changes}{rest}"));
    }

    // Erasing from the top corner down, because Windows Terminal answers "erase everything" by scrolling it all into its history.
    void PaintCells(Cell[] cells, Action<string> say)
    {
        say("\x1b[0m\x1b[H\x1b[J");
        for (int y = 0; y < Height; y++)
            if (Row(cells, y, 0, Width) is { Length: > 0 } row) say($"\x1b[{y + 1};1H{row}");
        say("\x1b[0m");
    }

    // Columns from..to of a row, without the blanks at the end. Half a double-width character comes out as a space.
    string Row(Cell[] cells, int y, int from, int to)
    {
        int end = to;
        while (end > from && cells[y * Width + end - 1] == default) end--;
        var line = new StringBuilder();
        Ink ink = new(uint.MaxValue, 0, 0);
        for (int x = from; x < end; x++)
        {
            var cell = cells[y * Width + x];
            string? text = cell.Text;
            if (text is "")
            {
                if (x > from) continue;
                text = null;
            }
            else if (x + 1 == to && to < Width && cells[y * Width + to].Text is "") text = null;
            if (cell.Ink != ink) line.Append(Sgr(ink = cell.Ink));
            line.Append(text ?? " ");
        }
        return line.ToString();
    }

    static string Sgr(Ink ink)
    {
        var s = new StringBuilder("\x1b[0");
        for (int bit = 0; bit < 8; bit++)
            if (((int)ink.Style >> bit & 1) != 0) s.Append(';').Append("12345789"[bit]);
        Colour(ink.Fore, 38);
        Colour(ink.Back, 48);
        return s.Append('m').ToString();

        void Colour(uint c, int code)
        {
            uint n = c & 255;
            if (c >> 24 == 1) s.Append($";{code};5;{n}");
            else if (c >> 24 == 3) s.Append($";{code - 8 + (n < 8 ? n : n + 52)}");       // 30 to 37 and 90 to 97; 10 more behind the text
            else if (c >> 24 == 2) s.Append($";{code};2;{c >> 16 & 255};{c >> 8 & 255};{c & 255}");
        }
    }
}
