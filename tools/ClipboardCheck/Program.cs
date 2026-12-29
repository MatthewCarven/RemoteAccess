// The clipboard code against Windows' own clipboard, but never the one of whoever is at this computer. Each window
// station has a clipboard of its own, so this makes a hidden station and runs the checks in there.
//   ClipboardCheck                   the checks
//   ClipboardCheck --run COMMAND     runs something else in such a station

using System.Diagnostics;
using System.Runtime.InteropServices;
using Cra.Core;
using Cra.Host;

if (args is not ["--inside"])
{
    string inside = args is ["--run", .. var command] ? string.Join(' ', command) : $"\"{Environment.ProcessPath}\" --inside";
    return Station.Run(inside);
}

int failures = 0;
using var helpers = new HelperWindows();
var clipboard = new WindowsClipboard(helpers.With);
uint start = clipboard.Number;
Check("a new clipboard is empty", clipboard.Read() == new Copied(Found.Nothing));

string text = "two lines\r\nna\u00efve \u4f60\u597d \U0001F600";
Check("text goes in", clipboard.Put(text));
Check("and comes out the same", clipboard.Read() == new Copied(Found.Text, text));
uint number = clipboard.Number;
Check("putting changes the number", number != start);
clipboard.Read();
Check("reading doesn't", clipboard.Number == number);
Check("text ends at a zero", clipboard.Put("before\0after") && clipboard.Read().Text == "before");
string most = new('x', Copied.MaxBytes);
Check("1 MB fits", clipboard.Put(most) && clipboard.Read().Text == most);
Check("a character more doesn't", clipboard.Put(most + "x") && clipboard.Read() == new Copied(Found.TooBig));

foreach (var (what, format, value, found) in new[]
{
    ("marked by a password manager", "ExcludeClipboardContentFromMonitorProcessing", 1, Found.Private), ("marked the older way", "Clipboard Viewer Ignore", 1, Found.Private),
    ("kept out of the clipboard history", "CanIncludeInClipboardHistory", 0, Found.Private), ("allowed in the clipboard history", "CanIncludeInClipboardHistory", 1, Found.Text),
})
{
    helpers.With(window =>
    {
        Native.OpenClipboard(window);
        Native.EmptyClipboard();
        Native.SetClipboardData(13, Native.Block([(byte)'h', 0, (byte)'i', 0, 0, 0]));
        Native.SetClipboardData(Native.RegisterClipboardFormatW(format), Native.Block([(byte)value, 0, 0, 0]));
        return Native.CloseClipboard();
    });
    Check($"text {what} is {found}", clipboard.Read().Found == found);
}

// Another program keeps it open for a while, then for too long.
using (var opened = new ManualResetEventSlim())
{
    foreach (var (ms, found) in new[] { (100, Found.Text), (900, Found.Busy) })
    {
        opened.Reset();
        var other = new Thread(() =>
        {
            Native.OpenClipboard(Native.CreateWindowExW(0, "Static", "", 0, 0, 0, 1, 1, 0, 0, 0, 0));       // without a window it isn't exclusive
            opened.Set();
            Thread.Sleep(ms);
            Native.CloseClipboard();
        });
        other.Start();
        opened.Wait();
        Check($"held open for {ms} ms by another program: {found}", clipboard.Read().Found == found);
        other.Join();
    }
}

// A program that promised text and then hangs. This is last, as nothing gets past it.
using (var promised = new ManualResetEventSlim())
{
    new Thread(() =>
    {
        nint window = Native.CreateWindowExW(0, "Static", "", 0, 0, 0, 1, 1, 0, 0, 0, 0);
        Native.OpenClipboard(window);
        Native.EmptyClipboard();
        Native.SetClipboardData(13, 0);
        Native.CloseClipboard();
        promised.Set();
        Thread.Sleep(Timeout.Infinite);
    }) { IsBackground = true }.Start();
    promised.Wait();
    var clock = Stopwatch.StartNew();
    var copied = clipboard.Read();
    Check($"a program that hangs doesn't hang us ({clock.ElapsedMilliseconds} ms)", copied.Found == Found.Busy && clock.ElapsedMilliseconds < 1000);
}

Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} FAILED.");
Environment.Exit(failures == 0 ? 0 : 1);        // not a return, which would wait for the one that hangs
return 0;

void Check(string what, bool ok)
{
    if (!ok) failures++;
    Console.WriteLine($"{(ok ? "ok    " : "FAILED")}  {what}");
}

static unsafe class Station
{
    public static int Run(string commandLine)
    {
        string name = $"cra-check.{Environment.ProcessId}";
        nint station = Native.CreateWindowStationW(name, 0, 0x37F, 0), ours = Native.GetProcessWindowStation();
        if (station == 0) { Console.WriteLine($"No window station of our own: error {Marshal.GetLastPInvokeError()}"); return 3; }
        Native.SetProcessWindowStation(station);
        nint desktop = Native.CreateDesktopW("Default", 0, 0, 0, 0x1FF, 0);
        Native.SetProcessWindowStation(ours);
        if (desktop == 0) { Console.WriteLine("No desktop of our own."); return 3; }

        // The job ends everything in there with us, so that nothing is left when the station goes.
        nint job = Native.CreateJobObjectW(0, 0);
        var limits = stackalloc byte[144];
        new Span<byte>(limits, 144).Clear();
        *(uint*)(limits + 16) = 0x2000;             // KILL_ON_JOB_CLOSE
        Native.SetInformationJobObject(job, 9, limits, 144);

        fixed (char* where = name + "\\Default\0", line = commandLine + '\0')
        {
            var start = new StartupInfo { Size = sizeof(StartupInfo), Desktop = (nint)where, Flags = 0x100, Output = Native.GetStdHandle(-11), Error = Native.GetStdHandle(-12) };
            foreach (nint handle in new[] { start.Output, start.Error }) Native.SetHandleInformation(handle, 1, 1);
            if (!Native.CreateProcessW(null, line, 0, 0, true, 0x4 /* SUSPENDED */, 0, null, in start, out var info)) { Console.WriteLine($"Can't start {commandLine}"); return 1; }
            Native.AssignProcessToJobObject(job, info.Process);
            Native.ResumeThread(info.Thread);
            Native.WaitForSingleObject(info.Process, 60_000);
            Native.GetExitCodeProcess(info.Process, out int code);
            Native.CloseHandle(job);
            return code;
        }
    }
}

struct StartupInfo
{
    public int Size; public nint Reserved, Desktop, Title;
    public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags; public short Show, Reserved2; public nint Reserved3, Input, Output, Error;
}
struct ProcessInfo { public nint Process, Thread; public int ProcessId, ThreadId; }

static unsafe class Native
{
    public static nint Block(byte[] bytes)
    {
        nint block = GlobalAlloc(2, (nuint)bytes.Length);
        Marshal.Copy(bytes, 0, GlobalLock(block), bytes.Length);
        GlobalUnlock(block);
        return block;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern nint CreateWindowStationW(string name, uint flags, uint access, nint security);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll")] public static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")] public static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern nint CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] public static extern bool OpenClipboard(nint window);
    [DllImport("user32.dll")] public static extern bool CloseClipboard();
    [DllImport("user32.dll")] public static extern bool EmptyClipboard();
    [DllImport("user32.dll")] public static extern nint SetClipboardData(uint format, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll")] public static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] public static extern nint GlobalLock(nint data);
    [DllImport("kernel32.dll")] public static extern bool GlobalUnlock(nint data);
    [DllImport("kernel32.dll")] public static extern nint CreateJobObjectW(nint security, nint name);
    [DllImport("kernel32.dll")] public static extern bool SetInformationJobObject(nint job, int what, void* info, int size);
    [DllImport("kernel32.dll")] public static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern bool CreateProcessW(string? application, char* commandLine, nint process, nint thread, bool inherit, uint flags, nint environment, string? folder, in StartupInfo start, out ProcessInfo info);
    [DllImport("kernel32.dll")] public static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(nint handle, uint ms);
    [DllImport("kernel32.dll")] public static extern bool GetExitCodeProcess(nint process, out int code);
    [DllImport("kernel32.dll")] public static extern nint GetStdHandle(int which);
    [DllImport("kernel32.dll")] public static extern bool SetHandleInformation(nint handle, uint mask, uint flags);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(nint handle);
}
