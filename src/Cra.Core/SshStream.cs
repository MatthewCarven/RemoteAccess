using System.Diagnostics;
using System.Text;

namespace Cra.Core;

/// <summary>A connection carried by an ssh process: its login, its encryption, and no port of ours on the network.</summary>
public sealed class SshStream : Stream
{
    readonly Process _ssh;
    readonly StringBuilder _complaints = new();
    bool _closed;

    /// <param name="destination">user@computer</param>
    /// <param name="program">Run there as "program relay", from the home folder. Its input and output are this stream.</param>
    public SshStream(string destination, string program)
    {
        // A destination starting with a dash would be read as an option, and some ssh options run programs.
        if (destination.Length == 0 || destination[0] == '-' || destination.Any(char.IsWhiteSpace))
            throw new IOException($"\"{destination}\" isn't a computer to connect to.");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("CRA_SSH") is { Length: > 0 } other ? other : "ssh")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (string a in new[] { "-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-o", "LogLevel=ERROR", destination, program, "relay" }) start.ArgumentList.Add(a);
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
        if (disposing && !_closed)
        {
            _closed = true;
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
