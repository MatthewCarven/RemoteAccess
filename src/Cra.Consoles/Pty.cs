using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cra.Consoles;

/// <summary>
/// A program running in a Windows pseudo console: no window, its screen arrives as a stream of text, and what
/// is written to it arrives as typing. Needs Windows 10 1809 or later.
/// </summary>
public sealed unsafe class Pty : IDisposable
{
    readonly Lock _lock = new();
    readonly SafeProcessHandle _process;
    readonly FileStream _input, _output;
    nint _console;

    public int ProcessId { get; }
    /// <summary>Completes with the exit code when the program ends.</summary>
    public Task<int> Exited { get; }

    /// <param name="output">Called on a thread of its own with each piece of output, and once with nothing at the end.</param>
    public Pty(string commandLine, string? folder, int width, int height, Action<ReadOnlySpan<byte>> output)
    {
        Check(CreatePipe(out var childInput, out var ourInput, 0, 0));
        Check(CreatePipe(out var ourOutput, out var childOutput, 0, 0));
        nint attributes = 0, environment = 0;
        try
        {
            Marshal.ThrowExceptionForHR(CreatePseudoConsole(Size(width, height), childInput, childOutput, 0, out _console));

            nint bytes = 0;
            InitializeProcThreadAttributeList(0, 1, 0, ref bytes);
            attributes = Marshal.AllocHGlobal(bytes);
            Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref bytes));
            Check(UpdateProcThreadAttribute(attributes, 0, 0x20016 /* PSEUDOCONSOLE */, _console, sizeof(nint), 0, 0));

            // Without this flag a child can pick up our own redirected handles instead of the pseudo console.
            var start = new StartupInfo { Size = sizeof(StartupInfo), Flags = 0x100 /* USESTDHANDLES */, Attributes = attributes };
            environment = FreshEnvironment();
            const uint ExtendedStartup = 0x80000, UnicodeEnvironment = 0x400;
            ProcessInfo info;
            fixed (char* line = commandLine + '\0')
                Check(CreateProcessW(null, line, 0, 0, false, ExtendedStartup | (environment != 0 ? UnicodeEnvironment : 0), environment, folder, in start, out info));
            CloseHandle(info.Thread);
            _process = new SafeProcessHandle(info.Process, ownsHandle: true);
            ProcessId = info.ProcessId;
        }
        catch
        {
            if (_console != 0) ClosePseudoConsole(_console);
            ourInput.Dispose();
            ourOutput.Dispose();
            throw;
        }
        finally
        {
            childInput.Dispose();
            childOutput.Dispose();
            if (environment != 0) DestroyEnvironmentBlock(environment);
            if (attributes != 0) { DeleteProcThreadAttributeList(attributes); Marshal.FreeHGlobal(attributes); }
        }

        _input = new FileStream(ourInput, FileAccess.Write, 0);
        _output = new FileStream(ourOutput, FileAccess.Read, 0);
        new Thread(() => Read(output)) { IsBackground = true, Name = $"Console {ProcessId} output" }.Start();

        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Exited = exited.Task;
        new Thread(() =>
        {
            WaitForSingleObject(_process, uint.MaxValue);
            GetExitCodeProcess(_process, out int code);
            CloseConsole();                         // flushes the last of the output, then ends the stream
            exited.SetResult(code);
        }) { IsBackground = true, Name = $"Console {ProcessId} exit" }.Start();
    }

    void Read(Action<ReadOnlySpan<byte>> output)
    {
        var buffer = new byte[16384];
        try
        {
            int n;
            while ((n = _output.Read(buffer)) > 0) output(buffer.AsSpan(0, n));
        }
        catch (IOException) { /* the console has gone */ }
        output(default);
    }

    public void Write(ReadOnlySpan<byte> typed)
    {
        try { lock (_input) { _input.Write(typed); _input.Flush(); } }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { /* it ended while we were typing */ }
    }

    public void Resize(int width, int height)
    {
        lock (_lock) if (_console != 0) Marshal.ThrowExceptionForHR(ResizePseudoConsole(_console, Size(width, height)));
    }

    /// <summary>Ends the program as closing its window would: it gets a few seconds to tidy up first.</summary>
    public void Dispose()
    {
        CloseConsole();
        if (WaitForSingleObject(_process, 6000) != 0) TerminateProcess(_process, 1);
        Exited.Wait(2000);
        _input.Dispose();
    }

    void CloseConsole()
    {
        nint console;
        lock (_lock) (console, _console) = (_console, 0);
        if (console != 0) ClosePseudoConsole(console);          // waits for its output to be read, so not under the lock
    }

    /// <summary>The names of programs the console's own program has started and not finished, such as a command at a prompt.</summary>
    public List<string> RunningPrograms()
    {
        var all = new List<(int Id, int Parent, string Name)>();
        nint snapshot = CreateToolhelp32Snapshot(2 /* PROCESS */, 0);
        if (snapshot == -1) return [];
        try
        {
            var entry = new ProcessEntry { Size = sizeof(ProcessEntry) };
            for (bool more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                all.Add((entry.Id, entry.Parent, new string(entry.Name)));
        }
        finally { CloseHandle(snapshot); }
        return [.. all.Where(p => p.Parent == ProcessId && !p.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)).Select(p => p.Name)];
    }

    // What a program started from the Start menu would get, and not whatever happens to be set where the server was started.
    static nint FreshEnvironment()
    {
        if (!OpenProcessToken(-1, 0x0002 | 0x0008 /* DUPLICATE | QUERY */, out nint token)) return 0;
        try { return CreateEnvironmentBlock(out nint block, token, false) ? block : 0; }
        finally { CloseHandle(token); }
    }

    static int Size(int width, int height) => width | height << 16;
    static void Check(bool ok) { if (!ok) throw new Win32Exception(); }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo
    {
        public int Size; public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags; public short Show, Reserved2; public nint Reserved3, Input, Output, Error;
        public nint Attributes;
    }
    struct ProcessInfo { public nint Process, Thread; public int ProcessId, ThreadId; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]      // or the name is converted from 8-bit text and comes out as one letter
    struct ProcessEntry { public int Size, Usage, Id; public nint Heap; public int Module, Threads, Parent, Priority, Flags; public fixed char Name[260]; }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint security, int size);
    [DllImport("kernel32.dll")] static extern int CreatePseudoConsole(int size, SafeFileHandle input, SafeFileHandle output, uint flags, out nint console);
    [DllImport("kernel32.dll")] static extern int ResizePseudoConsole(nint console, int size);
    [DllImport("kernel32.dll")] static extern void ClosePseudoConsole(nint console);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nint size, nint previous, nint returned);
    [DllImport("kernel32.dll")] static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessW(string? application, char* commandLine, nint process, nint thread, bool inherit, uint flags, nint environment, string? folder, in StartupInfo start, out ProcessInfo info);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeProcessHandle handle, uint ms);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(SafeProcessHandle handle, out int code);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(SafeProcessHandle handle, int code);
    [DllImport("kernel32.dll")] static extern nint CreateToolhelp32Snapshot(uint flags, int process);
    [DllImport("kernel32.dll")] static extern bool Process32FirstW(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] static extern bool Process32NextW(nint snapshot, ref ProcessEntry entry);
    [DllImport("advapi32.dll")] static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("userenv.dll")] static extern bool CreateEnvironmentBlock(out nint block, nint token, bool inherit);
    [DllImport("userenv.dll")] static extern bool DestroyEnvironmentBlock(nint block);
}
