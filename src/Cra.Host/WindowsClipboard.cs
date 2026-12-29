using System.Runtime.InteropServices;
using System.Text;
using Cra.Core;

namespace Cra.Host;

// Also compiled into the viewer.

/// <summary>This computer's clipboard, plain text only.</summary>
/// <param name="withWindow">Runs something with one of our windows, on that window's thread. The clipboard needs an owner.</param>
public sealed unsafe class WindowsClipboard(Func<Func<nint, bool>, bool> withWindow) : IClipboard
{
    const uint UnicodeText = 13, Moveable = 2;
    /// <summary>Set by password managers and the like. The last one counts only when its value is 0.</summary>
    static readonly uint Excluded = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing"),
        Ignored = RegisterClipboardFormatW("Clipboard Viewer Ignore"), History = RegisterClipboardFormatW("CanIncludeInClipboardHistory");

    Task<Copied>? _reading;

    public uint Number => GetClipboardSequenceNumber();

    public Copied Read()
    {
        // The text may have to come from another program, and one that hangs would hang us. So a thread of its own does it.
        var reading = _reading ??= Task.Factory.StartNew(ReadNow, TaskCreationOptions.LongRunning);
        if (!reading.Wait(500)) return new(Found.Busy);
        _reading = null;
        return reading.Result;
    }

    static Copied ReadNow()
    {
        if (!Open(0)) return new(Found.Busy);
        try
        {
            if (IsClipboardFormatAvailable(Excluded) || IsClipboardFormatAvailable(Ignored) || IsZero(History)) return new(Found.Private);
            if (!IsClipboardFormatAvailable(UnicodeText)) return new(Found.Nothing);
            nint data = GetClipboardData(UnicodeText);
            char* text = data == 0 ? null : (char*)GlobalLock(data);
            if (text is null) return new(Found.Nothing);
            try
            {
                var all = new ReadOnlySpan<char>(text, (int)Math.Min((long)GlobalSize(data) / 2, int.MaxValue));
                int end = all.IndexOf('\0');
                if (end >= 0) all = all[..end];
                if (all.IsEmpty) return new(Found.Nothing);
                return all.Length > Copied.MaxBytes || Encoding.UTF8.GetByteCount(all) > Copied.MaxBytes ? new(Found.TooBig) : new(Found.Text, new string(all));
            }
            finally { GlobalUnlock(data); }
        }
        finally { CloseClipboard(); }
    }

    static bool IsZero(uint format)
    {
        if (!IsClipboardFormatAvailable(format)) return false;
        nint data = GetClipboardData(format);
        int* value = data == 0 || GlobalSize(data) < 4 ? null : (int*)GlobalLock(data);
        if (value is null) return false;
        bool zero = *value == 0;
        GlobalUnlock(data);
        return zero;
    }

    public bool Put(string text) => withWindow(window =>
    {
        int end = text.IndexOf('\0');
        if (end >= 0) text = text[..end];
        nint data = GlobalAlloc(Moveable, (nuint)(text.Length + 1) * 2);
        if (data == 0) return false;
        var to = new Span<char>((void*)GlobalLock(data), text.Length + 1);
        text.CopyTo(to);
        to[^1] = '\0';
        GlobalUnlock(data);
        if (Open(window))
        {
            EmptyClipboard();
            bool put = SetClipboardData(UnicodeText, data) != 0;    // from here on it is Windows'
            CloseClipboard();
            if (put) return true;
        }
        GlobalFree(data);
        return false;
    });

    // Only one program can have it open at a time, usually for a moment.
    static bool Open(nint window)
    {
        for (int tries = 0; tries < 20; tries++)
        {
            if (OpenClipboard(window)) return true;
            Thread.Sleep(10);
        }
        return false;
    }

    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32.dll")] static extern bool OpenClipboard(nint window);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern bool EmptyClipboard();
    [DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] static extern nint SetClipboardData(uint format, nint data);
    [DllImport("kernel32.dll")] static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] static extern nint GlobalLock(nint data);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(nint data);
    [DllImport("kernel32.dll")] static extern nuint GlobalSize(nint data);
    [DllImport("kernel32.dll")] static extern nint GlobalFree(nint data);
}
