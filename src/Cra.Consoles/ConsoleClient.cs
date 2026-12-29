using System.IO.Pipes;
using System.Security.Principal;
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
        if (on is not null) return new SshStream(on, RemoteProgram);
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
