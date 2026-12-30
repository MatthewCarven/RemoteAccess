using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Cra.Core;

public enum WindowState : byte { Normal, Minimised, Maximised }

/// <summary>The mouse pointer's shape on the host. Programs' own shapes show as an arrow.</summary>
public enum PointerShape : byte { Arrow, Text, Wait, Cross, Up, DiagonalDown, DiagonalUp, Sideways, UpDown, Move, No, Hand, Busy, Help }

/// <summary>
/// Window: one with a taskbar button of its own. Dialog: another that can be the active window. Popup: a menu, tooltip or
/// drop-down list, which never takes the keyboard from the window it belongs to.
/// </summary>
public enum WindowKind : byte { Window, Dialog, Popup }

/// <summary>Everything about a remote window except its picture. Moving one costs a few bytes, never pixels.</summary>
/// <param name="Kind">Only viewers with separate windows are told.</param>
public sealed record WindowInfo(uint Id, string Title, Rect Bounds, WindowState State, uint Owner, bool Active, WindowKind Kind = WindowKind.Window);

/// <summary>A window's newest captured picture, as the host hands it to the encoder.</summary>
/// <param name="InPieces">Send a big change over several updates, so that nothing else has to wait for all of it.</param>
public readonly record struct Picture(byte[] Pixels, int Width, int Height, bool InPieces = false);

/// <summary>The host's side of the whole desktop: windows, their stacking order and their pictures.</summary>
public sealed class SceneEncoder
{
    internal const int MaxWindows = 4096, MaxTitleBytes = 2048, MaxIconSide = 64;
    /// <summary>The most one update may unpack to: a full surface of incompressible pixels, with room for the rest.</summary>
    internal const int MaxUpdateBytes = 300 << 20;
    /// <summary>Pixels in one piece of a picture sent in pieces. Half a million of a photo are about 1 MB.</summary>
    public const int Piece = 1 << 19;

    readonly Dictionary<uint, WindowInfo> _sent = [];
    readonly Dictionary<uint, SurfaceEncoder> _surfaces = [];
    readonly ByteWriter _body = new(), _picture = new();
    uint[] _order = [];
    Rect _desktop;
    PointerShape _pointer;
    bool _told;
    int _done;

    /// <summary>Whether the viewer may use the mouse and keyboard. It is told in the first update.</summary>
    public bool Controllable { get; init; }
    /// <summary>For a viewer with separate windows, which is told more.</summary>
    public bool Separate { get; init; }

    /// <summary>Whether part of this window's last picture is still to be sent. If so, hand it in again.</summary>
    public bool IsUnfinished(uint id) => _surfaces.TryGetValue(id, out var s) && s.Unfinished;

    /// <summary>
    /// The update that takes the viewer from the last scene to this one, or null if nothing changed.
    /// <paramref name="windows"/> runs from the top of the stack down.
    /// </summary>
    /// <param name="done">How many of the viewer's orders had been carried out before the windows were looked at.</param>
    /// <param name="icons">Square ones, for windows whose icon is new.</param>
    public byte[]? Encode(IReadOnlyList<WindowInfo> windows, IReadOnlyDictionary<uint, Picture> pictures, Rect desktop = default, PointerShape pointer = default, Copied? copied = null, int done = 0, IReadOnlyDictionary<uint, Picture>? icons = null)
    {
        _body.Clear();
        bool any = false;

        var order = windows.Select(w => w.Id).ToArray();
        var present = order.ToHashSet();
        var gone = _sent.Keys.Where(id => !present.Contains(id)).ToArray();
        _body.VarUInt((uint)gone.Length);
        foreach (uint id in gone)
        {
            _body.VarUInt(id);
            _sent.Remove(id);
            _surfaces.Remove(id);
            any = true;
        }

        var changed = windows.Where(w => !_sent.TryGetValue(w.Id, out var was) || was != w).ToArray();
        _body.VarUInt((uint)changed.Length);
        foreach (var w in changed)
        {
            _body.VarUInt(w.Id);
            _body.Byte((byte)((int)w.State | (w.Active ? 0x80 : 0)));
            _body.VarInt(w.Bounds.X);
            _body.VarInt(w.Bounds.Y);
            _body.VarUInt((uint)Math.Max(0, w.Bounds.Width));
            _body.VarUInt((uint)Math.Max(0, w.Bounds.Height));
            _body.VarUInt(w.Owner);
            _body.Text(Shorten(w.Title));
            if (Separate) _body.Byte((byte)w.Kind);
            _sent[w.Id] = w;
            any = true;
        }

        bool reordered = !order.AsSpan().SequenceEqual(_order);
        bool resized = desktop != _desktop, reshaped = pointer != _pointer, tell = Controllable && !_told, did = Separate && done != _done;
        var images = Separate && icons is not null ? icons.Where(i => present.Contains(i.Key)).ToArray() : [];
        _body.Byte((byte)((reordered ? 1 : 0) | (resized ? 2 : 0) | (reshaped ? 4 : 0) | (tell ? 8 : 0) | (copied is null ? 0 : 16) | (did ? 32 : 0) | (images.Length > 0 ? 64 : 0)));
        if (tell) any = _told = true;
        if (reshaped)
        {
            _body.Byte((byte)pointer);
            _pointer = pointer;
            any = true;
        }
        if (copied is { } c)
        {
            _body.Byte((byte)c.Found);
            if (c.Found == Found.Text) _body.Text(c.Text!);
            any = true;
        }
        if (did)
        {
            _body.VarUInt((uint)done);
            _done = done;
            any = true;
        }
        if (resized)
        {
            _body.VarInt(desktop.X);
            _body.VarInt(desktop.Y);
            _body.VarUInt((uint)desktop.Width);
            _body.VarUInt((uint)desktop.Height);
            _desktop = desktop;
            any = true;
        }
        if (reordered)
        {
            _body.VarUInt((uint)order.Length);
            foreach (uint id in order) _body.VarUInt(id);
            _order = order;
            any = true;
        }
        if (images.Length > 0)
        {
            _body.VarUInt((uint)images.Length);
            foreach (var (id, icon) in images)
            {
                if (icon.Width != icon.Height || icon.Width > MaxIconSide) throw new ArgumentException("Icons are small and square.");
                _body.VarUInt(id);
                _body.VarUInt((uint)icon.Width);
                _body.Bytes(icon.Pixels);
            }
            any = true;
        }

        foreach (var (id, picture) in pictures)
        {
            if (!present.Contains(id)) continue;
            if (!_surfaces.TryGetValue(id, out var encoder)) _surfaces[id] = encoder = new SurfaceEncoder();
            _picture.Clear();
            if (!encoder.Encode(picture.Pixels, picture.Width, picture.Height, _picture, picture.InPieces ? Piece : int.MaxValue)) continue;
            _body.VarUInt(id);
            _body.Bytes(_picture.Written);
            any = true;
        }
        return any ? Packed.Pack(_body.Written) : null;
    }

    // Cuts a title without splitting a character, so both ends agree on it.
    static string Shorten(string title)
    {
        if (title.Length <= MaxTitleBytes / 4) return title;
        int cut = MaxTitleBytes / 4;
        return title[..(char.IsHighSurrogate(title[cut - 1]) ? cut - 1 : cut)];
    }
}

/// <summary>The viewer's copy of the remote desktop.</summary>
public sealed class Scene
{
    readonly Dictionary<uint, WindowInfo> _windows = [];
    readonly Dictionary<uint, Surface> _surfaces = [], _icons = [];
    readonly Dictionary<uint, int> _pictures = [];
    uint[] _order = [];

    /// <summary>For a viewer with separate windows. It has to say so when it connects.</summary>
    public bool Separate { get; init; }
    /// <summary>How many of this viewer's orders the host has carried out. What this says about the windows is no older than that.</summary>
    public int Done { get; private set; }

    /// <summary>Windows from the top of the stack down.</summary>
    public IEnumerable<WindowInfo> Windows => _order.Select(id => _windows[id]);
    /// <summary>The area all the host's monitors cover. Its corner isn't always 0,0.</summary>
    public Rect Desktop { get; private set; }
    public PointerShape Pointer { get; private set; }
    /// <summary>The host accepts this viewer's mouse and keyboard.</summary>
    public bool Controllable { get; private set; }
    /// <summary>The last thing copied on the host while this viewer was in use, and how many there have been.</summary>
    public Copied Copied { get; private set; }
    public int Copies { get; private set; }
    public Surface? PictureOf(uint id) => _surfaces.GetValueOrDefault(id);
    /// <summary>What it has on the taskbar over there. A new one is a new object.</summary>
    public Surface? IconOf(uint id) => _icons.GetValueOrDefault(id);
    /// <summary>Changes whenever the picture does. Zero until there is one.</summary>
    public int PictureNumber(uint id) => _pictures.GetValueOrDefault(id);

    public void Apply(ReadOnlySpan<byte> update)
    {
        var body = new ByteReader(Packed.Unpack(update, SceneEncoder.MaxUpdateBytes));
        for (int n = body.Count(SceneEncoder.MaxWindows); n > 0; n--)
        {
            uint id = body.VarUInt();
            _windows.Remove(id);
            _surfaces.Remove(id);
            _pictures.Remove(id);
            _icons.Remove(id);
        }
        for (int n = body.Count(SceneEncoder.MaxWindows); n > 0; n--)
        {
            uint id = body.VarUInt();
            byte flags = body.Byte();
            if ((flags & 0x7F) > (int)WindowState.Maximised) throw new ProtocolException("Unknown window state.");
            var bounds = new Rect(Coordinate(body.VarInt()), Coordinate(body.VarInt()), body.Count(1 << 20), body.Count(1 << 20));
            uint owner = body.VarUInt();
            string title = body.Text(SceneEncoder.MaxTitleBytes);
            var kind = Separate ? (WindowKind)body.Count((int)WindowKind.Popup) : WindowKind.Window;
            _windows[id] = new(id, title, bounds, (WindowState)(flags & 0x7F), owner, (flags & 0x80) != 0, kind);
        }
        byte parts = body.Byte();
        if (parts > (Separate ? 127 : 31)) throw new ProtocolException("Unknown parts in an update.");
        if ((parts & 8) != 0) Controllable = true;
        if ((parts & 4) != 0) Pointer = (PointerShape)body.Count((int)PointerShape.Help);
        if ((parts & 16) != 0)
        {
            var found = (Found)body.Count((int)Found.Private);
            Copied = new(found, found == Found.Text ? body.Text(Copied.MaxBytes) : null);
            Copies++;
        }
        if ((parts & 32) != 0) Done = body.Count(int.MaxValue);
        if ((parts & 2) != 0)
            Desktop = new(Coordinate(body.VarInt()), Coordinate(body.VarInt()), body.Count(Surface.MaxSide), body.Count(Surface.MaxSide));
        if ((parts & 1) != 0)
        {
            var order = new uint[body.Count(SceneEncoder.MaxWindows)];
            for (int i = 0; i < order.Length; i++) order[i] = body.VarUInt();
            _order = order;
        }
        if (_order.Length != _windows.Count || _order.Distinct().Count() != _order.Length || !_order.All(_windows.ContainsKey))
            throw new ProtocolException("The stacking order doesn't match the windows.");
        if ((parts & 64) != 0)
            for (int n = body.Count(SceneEncoder.MaxWindows); n > 0; n--)
            {
                uint id = body.VarUInt();
                int side = body.Count(SceneEncoder.MaxIconSide);
                if (!_windows.ContainsKey(id) || side == 0) throw new ProtocolException("An icon makes no sense.");
                var icon = new Surface(side, side);
                body.Take(icon.Pixels.Length).CopyTo(icon.Pixels);
                _icons[id] = icon;
            }
        while (!body.AtEnd)
        {
            uint id = body.VarUInt();
            if (!_windows.ContainsKey(id)) throw new ProtocolException("A picture is for a window that doesn't exist.");
            _surfaces[id] = SurfaceDecoder.Apply(_surfaces.GetValueOrDefault(id), ref body);
            _pictures[id] = PictureNumber(id) + 1;
        }
    }

    static int Coordinate(int v) => v is > -(1 << 20) and < 1 << 20 ? v : throw new ProtocolException("A window is impossibly far away.");

    /// <summary>Draws the desktop as it looks on the host, from pictures already held here.</summary>
    public void Compose(Surface target, int originX, int originY, uint background = 0xFF202020)
    {
        MemoryMarshal.Cast<byte, uint>(target.Pixels.AsSpan()).Fill(background);
        for (int i = _order.Length - 1; i >= 0; i--)
        {
            var w = _windows[_order[i]];
            if (w.State == WindowState.Minimised || PictureOf(w.Id) is not { } s) continue;
            var at = new Rect(w.Bounds.X - originX, w.Bounds.Y - originY, s.Width, s.Height);
            var clip = at.Intersect(new Rect(0, 0, target.Width, target.Height));
            if (clip.IsEmpty) continue;                     // it may be beside the target, and then so is where its rows start
            for (int y = clip.Y; y < clip.Bottom; y++)
                Blend(s.Row(clip.X - at.X, y - at.Y, clip.Width), target.Row(clip.X, y, clip.Width));
        }
    }

    static void Blend(ReadOnlySpan<byte> source, Span<byte> target)
    {
        var from = MemoryMarshal.Cast<byte, uint>(source);
        var to = MemoryMarshal.Cast<byte, uint>(target);
        for (int i = 0; i < from.Length; i++)
        {
            uint s = from[i], alpha = s >> 24;
            if (alpha == 255) { to[i] = s; continue; }
            if (s == 0) continue;
            uint t = to[i], keep = 255 - alpha, result = 0;
            for (int shift = 0; shift < 32; shift += 8)
                result |= Math.Min(255, (s >> shift & 255) + ((t >> shift & 255) * keep + 127) / 255) << shift;
            to[i] = result;
        }
    }
}

/// <summary>General-purpose compression around a whole message, with a limit on how far it may unpack.</summary>
public static class Packed
{
    public static byte[] Pack(ReadOnlySpan<byte> data)
    {
        var buffer = new byte[4 + BrotliEncoder.GetMaxCompressedLength(data.Length)];
        BitConverter.TryWriteBytes(buffer, data.Length);
        if (!BrotliEncoder.TryCompress(data, buffer.AsSpan(4), out int written, quality: 1, window: 22))
            throw new InvalidOperationException("Compression failed.");
        return buffer[..(4 + written)];
    }

    public static byte[] Unpack(ReadOnlySpan<byte> packed, int limit)
    {
        if (packed.Length < 4) throw new ProtocolException("The message ends too early.");
        int length = BitConverter.ToInt32(packed);
        if (length < 0 || length > limit) throw new ProtocolException("A message unpacks to more than is allowed.");
        var data = new byte[length];
        if (!BrotliDecoder.TryDecompress(packed[4..], data, out int written) || written != length)
            throw new ProtocolException("A message doesn't unpack to its stated size.");
        return data;
    }
}
