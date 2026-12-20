using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Cra.Core;

namespace Cra.Consoles;

/// <summary>Reaches the console server, on this computer or through SSH on another.</summary>
public static class ConsoleClient
{
    /// <summary>Where cra lives on the far computer, from the home folder SSH starts in. CRA_REMOTE overrides it.</summary>
    public static string RemoteProgram => Environment.GetEnvironmentVariable("CRA_REMOTE") is { Length: > 0 } path ? path : @"cra\cra.exe";

    /// <param name="on">An SSH destination such as user@computer, or null for this computer.</param>
    /// <exception cref="IOException">There is no server to talk to.</exception>
    public static async Task<Stream> ConnectAsync(string? on, int waitMs = 500)
    {
        if (on is not null) return new SshStream(on);
        var pipe = new NamedPipeClientStream(".", ConsoleWire.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(waitMs);
            // Anyone can make a pipe with this name, so see whose it is before saying anything to it.
            if (!ConsoleWire.Keeper().Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)))) throw new UnauthorizedAccessException();
            return pipe;
        }
        catch (TimeoutException) { await pipe.DisposeAsync(); throw new IOException("No console server is running. \"cra serve\" starts one."); }
        catch (UnauthorizedAccessException)
        {
            await pipe.DisposeAsync();
            throw new IOException("The console server belongs to another user, or one of us is running as administrator and the other isn't.");
        }
    }

    public static async Task<(byte Status, string Text)> AskAsync(Stream server, params string[] request)
    {
        await Wire.SendAsync(server, ConsoleWire.Pack([ConsoleWire.Version, .. request]), default);
        return Answer(await Wire.ReceiveAsync(server, ConsoleWire.MaxAnswer, default));
    }

    static (byte, string) Answer(byte[] message)
    {
        var r = new ByteReader(message);
        return (r.Byte(), r.Text(ConsoleWire.MaxAnswer));
    }

    /// <summary>Joins this process's input and output to the local server. SSH runs this on the far computer.</summary>
    public static async Task RelayAsync()
    {
        await using var server = await ConnectAsync(null);
        using Stream input = Console.OpenStandardInput(), output = Console.OpenStandardOutput();
        await Task.WhenAny(Task.Run(() => input.CopyToAsync(server)), Task.Run(() => server.CopyToAsync(output)));
        await output.FlushAsync();
    }
}

/// <summary>A connection carried by an ssh process: its login, its encryption, and no port of ours on the network.</summary>
sealed class SshStream : Stream
{
    readonly Process _ssh;
    readonly StringBuilder _complaints = new();

    public SshStream(string destination)
    {
        // A destination starting with a dash would be read as an option, and some ssh options run programs.
        if (destination.Length == 0 || destination[0] == '-' || destination.Any(char.IsWhiteSpace))
            throw new IOException($"\"{destination}\" isn't a computer to connect to.");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("CRA_SSH") is { Length: > 0 } other ? other : "ssh")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (string a in new[] { "-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", destination, ConsoleClient.RemoteProgram, "relay" }) start.ArgumentList.Add(a);
        _ssh = Process.Start(start) ?? throw new IOException("ssh didn't start.");
        _ssh.ErrorDataReceived += (_, e) => { lock (_complaints) if (e.Data is { Length: > 0 } line && _complaints.Length < 2000) _complaints.AppendLine(line); };
        _ssh.BeginErrorReadLine();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken stop = default)
    {
        int n = await _ssh.StandardOutput.BaseStream.ReadAsync(buffer, stop);
        if (n > 0 || buffer.Length == 0) return n;
        await _ssh.WaitForExitAsync(stop);                      // and with it, the rest of what it had to say
        lock (_complaints) throw new IOException(_complaints.Length > 0 ? _complaints.ToString().Trim() : "The connection closed.");
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken stop = default)
    {
        try
        {
            await _ssh.StandardInput.BaseStream.WriteAsync(buffer, stop);
            await _ssh.StandardInput.BaseStream.FlushAsync(stop);
        }
        catch (IOException) when (_ssh.WaitForExit(2000)) { /* the next read says why */ }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _ssh.StandardInput.Close(); } catch (IOException) { }
            if (!_ssh.WaitForExit(1000)) _ssh.Kill();
            _ssh.Dispose();
        }
        base.Dispose(disposing);
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Flush() { }
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
