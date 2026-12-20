using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Cra.Consoles;
using Cra.Core;

namespace Cra.Cli;

/// <summary>
/// Shows a shared console in the terminal tab this runs in. The tab does all the drawing: output goes to it
/// untouched, and whatever it sends for each key goes back the same way.
/// </summary>
static partial class Watch
{
    const char Leave = '\x1d', Hold = '\x1c';                   // Ctrl+] and Ctrl+\

    // Keys as the terminal reports them once the console has asked for every detail:
    // ESC [ key ; scan code ; character ; down ; modifiers ; repeat _
    [GeneratedRegex(@"\x1b\[\d*;\d*;(\d*);(\d*);\d*;\d*_")]
    private static partial Regex DetailedKey();

    public static async Task<int> RunAsync(string? on, string name)
    {
        nint input = GetStdHandle(-10), output = GetStdHandle(-11);
        if (!GetConsoleMode(input, out uint inputMode) || !GetConsoleMode(output, out uint outputMode))
            throw new IOException("cra watch needs a terminal tab of its own to show the console in.");

        await using var server = await ConsoleClient.ConnectAsync(on);
        var (width, height) = (Console.WindowWidth, Console.WindowHeight);
        var (status, text) = await ConsoleClient.AskAsync(server, "watch", name, width.ToString(), height.ToString());
        if (status != ConsoleWire.Ok) { Console.Error.WriteLine(text); return 1; }

        uint codePage = GetConsoleOutputCP();
        string ending = $"Left \"{name}\". It is still running.";
        using var sending = new SemaphoreSlim(1);
        using var leave = new CancellationTokenSource();
        try
        {
            SetConsoleOutputCP(65001);
            SetConsoleMode(input, 0x200 /* VIRTUAL_TERMINAL_INPUT, and nothing handled for us */);
            SetConsoleMode(output, 0x1 | 0x4 | 0x8 /* PROCESSED_OUTPUT, VIRTUAL_TERMINAL_PROCESSING, DISABLE_NEWLINE_AUTO_RETURN */);

            new Thread(() => ReadKeys(input)) { IsBackground = true }.Start();
            _ = WatchSizeAsync();

            using var screen = Console.OpenStandardOutput();
            while (true)
            {
                byte[] message = await Wire.ReceiveAsync(server, ConsoleWire.MaxPiece, leave.Token);
                if (message.Length == 0) continue;
                if (message[0] == ConsoleWire.Ended) { ending = Encoding.UTF8.GetString(message, 1, message.Length - 1); break; }
                screen.Write(message, 1, message.Length - 1);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException e) { ending = e.Message; }
        finally
        {
            // Undo every mode a program in there may have switched on, or this tab keeps misbehaving afterwards.
            Console.Write("\x1b[?1049l\x1b[?9001l\x1b[?1000l\x1b[?1002l\x1b[?1003l\x1b[?1004l\x1b[?1005l\x1b[?1006l\x1b[?2004l\x1b[?1l\x1b[?7h\x1b[r\x1b[0m\x1b[0 q\x1b[?25h\x1b[999;1H\r\n");
            Console.Out.Flush();
            SetConsoleMode(input, inputMode);
            SetConsoleMode(output, outputMode);
            SetConsoleOutputCP(codePage);
        }
        Console.WriteLine(ending);
        return 0;

        async Task SendAsync(byte kind, byte[] content)
        {
            await sending.WaitAsync();
            try { await Wire.SendAsync(server, (byte[])[kind, .. content], leave.Token); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { /* the reading side reports it */ }
            finally { sending.Release(); }
        }

        void ReadKeys(nint from)
        {
            var buffer = new char[4096];
            var encoder = Encoding.UTF8.GetEncoder();           // keeps half a surrogate pair until the rest arrives
            while (ReadConsoleW(from, buffer, buffer.Length, out int n, 0) && n > 0)
            {
                bool leaving = false, holding = false;
                string typed = DetailedKey().Replace(new string(buffer, 0, n), key =>
                {
                    if (!int.TryParse(key.Groups[1].Value, out int c) || c is not (Leave or Hold)) return key.Value;
                    if (key.Groups[2].Value == "1") { leaving |= c == Leave; holding |= c == Hold; }
                    return "";
                });
                leaving |= typed.Contains(Leave);
                holding |= typed.Contains(Hold);
                if (leaving) { leave.Cancel(); return; }
                if (holding) SendAsync(ConsoleWire.Hold, []).Wait();
                typed = typed.Replace(Hold.ToString(), "");
                var bytes = new byte[encoder.GetByteCount(typed, false)];
                encoder.GetBytes(typed, bytes, false);
                if (bytes.Length > 0) SendAsync(ConsoleWire.Typed, bytes).Wait();
            }
        }

        async Task WatchSizeAsync()
        {
            while (!leave.IsCancellationRequested)
            {
                await Task.Delay(150);
                var now = (Console.WindowWidth, Console.WindowHeight);
                if (now == (width, height)) continue;
                (width, height) = now;
                await SendAsync(ConsoleWire.Resized, [.. BitConverter.GetBytes((ushort)width), .. BitConverter.GetBytes((ushort)height)]);
            }
        }
    }

    [DllImport("kernel32.dll")] static extern nint GetStdHandle(int which);
    [DllImport("kernel32.dll")] static extern bool GetConsoleMode(nint handle, out uint mode);
    [DllImport("kernel32.dll")] static extern bool SetConsoleMode(nint handle, uint mode);
    [DllImport("kernel32.dll")] static extern uint GetConsoleOutputCP();
    [DllImport("kernel32.dll")] static extern bool SetConsoleOutputCP(uint codePage);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool ReadConsoleW(nint handle, [Out] char[] buffer, int length, out int read, nint control);
}
