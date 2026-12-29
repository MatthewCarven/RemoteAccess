using System.Runtime.InteropServices;

namespace Cra.Core;

/// <summary>
/// The host's side of one window's picture. It remembers exactly what the viewer holds, and writes the least
/// it can to bring that up to date: first strips that merely scrolled, then the tiles that still differ.
/// </summary>
public sealed class SurfaceEncoder
{
    const int MinScrollRows = 16, MinVotes = 8;

    Surface? _sent;
    readonly Dictionary<ulong, int> _rowByHash = [];
    readonly Dictionary<int, int> _votes = [];
    readonly List<(int Index, Rect Changed)> _tiles = [];
    readonly ByteWriter _scrolls = new();
    ulong[] _oldHash = [], _newHash = [];

    /// <summary>What the viewer holds once it has applied everything written so far.</summary>
    public Surface? Sent => _sent;

    /// <summary>The last picture was only written in part. Encode it again, or a newer one, for the rest.</summary>
    public bool Unfinished { get; private set; }

    /// <summary>Writes the change from the last picture to this one. Writes nothing and returns false if they match.</summary>
    /// <param name="most">Stop after about this many changed pixels, from the top down.</param>
    public bool Encode(ReadOnlySpan<byte> pixels, int width, int height, ByteWriter output, int most = int.MaxValue)
    {
        bool arriving = _sent is null || Unfinished;            // too little there yet for anything to have scrolled
        Unfinished = false;
        if (pixels.Length < width * height * 4) throw new ArgumentException("Too few pixels for that size.");
        bool resized = _sent is null || _sent.Width != width || _sent.Height != height;
        if (!resized && pixels[..(width * height * 4)].SequenceEqual(_sent!.Pixels)) return false;

        if (_sent is null) _sent = new Surface(width, height);
        else if (resized) _sent = _sent.Resized(width, height);

        output.VarUInt((uint)width);
        output.VarUInt((uint)height);

        _scrolls.Clear();
        int scrolled = 0;
        for (int strip = 0; strip < TileCodec.Across(width) && !arriving; strip++)
            if (FindScroll(pixels, strip)) scrolled++;
        output.VarUInt((uint)scrolled);
        output.Bytes(_scrolls.Written);

        _tiles.Clear();
        int tileCount = TileCodec.Across(width) * TileCodec.Across(height);
        long picked = 0;
        for (int i = 0; i < tileCount; i++)
        {
            if (Changed(pixels, TileCodec.TileAt(i, width, height)) is not { IsEmpty: false } changed) continue;
            if (picked >= most) { Unfinished = true; break; }
            _tiles.Add((i, changed));
            picked += changed.Width * changed.Height;
        }

        output.VarUInt((uint)_tiles.Count);
        int previous = -1;
        foreach (var (i, changed) in _tiles)
        {
            output.VarUInt((uint)(i - previous - 1));
            previous = i;
            TileCodec.Write(output, pixels, width * 4, TileCodec.TileAt(i, width, height), changed);
            for (int y = changed.Y; y < changed.Bottom; y++)
                pixels.Slice(y * width * 4 + changed.X * 4, changed.Width * 4).CopyTo(_sent.Row(changed.X, y, changed.Width));
        }
        return true;
    }

    // The box around every pixel of a tile that differs from what the viewer holds. Empty when none do.
    Rect Changed(ReadOnlySpan<byte> pixels, Rect tile)
    {
        int left = tile.Width, right = 0, top = -1, bottom = 0;
        for (int y = tile.Y; y < tile.Bottom; y++)
        {
            var now = MemoryMarshal.Cast<byte, uint>(pixels.Slice(y * _sent!.Stride + tile.X * 4, tile.Width * 4));
            var was = MemoryMarshal.Cast<byte, uint>(_sent.Row(tile.X, y, tile.Width));
            int first = now.CommonPrefixLength(was);
            if (first == now.Length) continue;
            int last = now.Length - 1;
            while (now[last] == was[last]) last--;
            left = Math.Min(left, first);
            right = Math.Max(right, last + 1);
            if (top < 0) top = y;
            bottom = y + 1;
        }
        return top < 0 ? default : new(tile.X + left, top, right - left, bottom - top);
    }

    // Looking at one 64-pixel strip at a time keeps a scroll bar or a fixed side panel from hiding a scroll beside it.
    bool FindScroll(ReadOnlySpan<byte> pixels, int strip)
    {
        Surface sent = _sent!;
        int height = sent.Height, x = strip * TileCodec.Size, w = Math.Min(TileCodec.Size, sent.Width - x);
        if (_oldHash.Length < height) (_oldHash, _newHash) = (new ulong[height], new ulong[height]);

        int changed = 0;
        for (int y = 0; y < height; y++)
        {
            var now = pixels.Slice(y * sent.Stride + x * 4, w * 4);
            var was = sent.Row(x, y, w);
            _oldHash[y] = Hash(was);
            if (now.SequenceEqual(was)) _newHash[y] = _oldHash[y];
            else { _newHash[y] = Hash(now); changed++; }
        }
        if (changed < MinScrollRows) return false;

        // Rows that appear once in the old picture vote for how far they moved. Blank rows appear often and say nothing.
        _rowByHash.Clear();
        _votes.Clear();
        for (int y = 0; y < height; y++)
            if (!_rowByHash.TryAdd(_oldHash[y], y)) _rowByHash[_oldHash[y]] = -1;
        int best = 0, bestVotes = 0;
        for (int y = 0; y < height; y++)
        {
            if (_newHash[y] == _oldHash[y] || !_rowByHash.TryGetValue(_newHash[y], out int from) || from < 0) continue;
            int votes = _votes[from - y] = _votes.GetValueOrDefault(from - y) + 1;
            if (votes > bestVotes) (best, bestVotes) = (from - y, votes);
        }
        if (bestVotes < MinVotes) return false;

        List<(int Y, int Count)> runs = [];
        int lo = Math.Max(0, -best), hi = Math.Min(height, height - best);
        for (int y = lo; y < hi; y++)
        {
            int start = y;
            bool useful = false;
            while (y < hi && _newHash[y] == _oldHash[y + best]
                && pixels.Slice(y * sent.Stride + x * 4, w * 4).SequenceEqual(sent.Row(x, y + best, w)))
            {
                useful |= _newHash[y] != _oldHash[y];
                y++;
            }
            if (useful && y - start >= MinScrollRows) runs.Add((start, y - start));
        }
        if (runs.Count == 0) return false;

        _scrolls.VarUInt((uint)strip);
        _scrolls.VarInt(best);
        _scrolls.VarUInt((uint)runs.Count);
        int end = 0;
        foreach (var (y, count) in runs)
        {
            _scrolls.VarUInt((uint)(y - end));
            _scrolls.VarUInt((uint)count);
            end = y + count;
        }
        Scroll(sent, x, w, best, runs);
        return true;
    }

    static ulong Hash(ReadOnlySpan<byte> row)
    {
        ulong h = 0x9E3779B97F4A7C15;
        var words = MemoryMarshal.Cast<byte, ulong>(row);
        foreach (ulong v in words) h = ulong.RotateLeft((h ^ v) * 0xD6E8FEB86659FD93, 29);
        if ((row.Length & 7) != 0) h = (h ^ MemoryMarshal.Read<uint>(row[^4..])) * 0xD6E8FEB86659FD93;
        return h ^ h >> 32;
    }

    /// <summary>Moves runs of rows within one strip. Going in the direction of travel, no row is overwritten before it is read.</summary>
    internal static void Scroll(Surface s, int x, int w, int from, List<(int Y, int Count)> runs)
    {
        if (from > 0)
            foreach (var (y, count) in runs)
                for (int i = 0; i < count; i++) s.Row(x, y + i + from, w).CopyTo(s.Row(x, y + i, w));
        else
            for (int r = runs.Count - 1; r >= 0; r--)
                for (int i = runs[r].Count - 1; i >= 0; i--) s.Row(x, runs[r].Y + i + from, w).CopyTo(s.Row(x, runs[r].Y + i, w));
    }
}

/// <summary>The viewer's side: applies what <see cref="SurfaceEncoder"/> wrote, trusting none of it.</summary>
public static class SurfaceDecoder
{
    public static Surface Apply(Surface? current, ref ByteReader input)
    {
        int width = input.Count(Surface.MaxSide), height = input.Count(Surface.MaxSide);
        if (!Surface.IsValidSize(width, height)) throw new ProtocolException($"{width}x{height} is not a usable surface size.");
        Surface s = current is null ? new Surface(width, height)
            : current.Width == width && current.Height == height ? current
            : current.Resized(width, height);

        int strips = TileCodec.Across(width);
        List<(int, int)> runs = [];
        for (int n = input.Count(strips); n > 0; n--)
        {
            int strip = input.Count(strips - 1), from = input.VarInt(), end = 0;
            if (from == 0 || from <= -height || from >= height) throw new ProtocolException("A scroll goes outside the window.");
            runs.Clear();
            for (int r = input.Count(height); r > 0; r--)
            {
                int y = end + input.Count(height - end), count = input.Count(height - y);
                if (y + from < 0 || y + from + count > height) throw new ProtocolException("A scroll goes outside the window.");
                runs.Add((y, count));
                end = y + count;
            }
            int x = strip * TileCodec.Size;
            SurfaceEncoder.Scroll(s, x, Math.Min(TileCodec.Size, width - x), from, runs);
        }

        int tiles = strips * TileCodec.Across(height), index = -1;
        for (int n = input.Count(tiles); n > 0; n--)
        {
            int skip = input.Count(tiles);
            index += skip + 1;
            if (index >= tiles) throw new ProtocolException("A tile is outside the window.");
            TileCodec.Read(ref input, s.Pixels, s.Stride, TileCodec.TileAt(index, width, height));
        }
        return s;
    }
}
