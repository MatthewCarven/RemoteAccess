using Cra.Core;

namespace Cra.Viewer;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        bool viewOnly = args.Contains("--view-only");
        args = [.. args.Where(a => a != "--view-only")];
        if (args is ["--on", var computer]) { Application.Run(new DesktopForm(new(computer, 0, null, viewOnly))); return 0; }
        byte[] token;
        int port = Wire.DefaultPort;
        try
        {
            token = Convert.FromHexString(args[0]);
            if (token.Length != Wire.TokenBytes || args.Length > 1 && !int.TryParse(args[1], out port)) throw new FormatException();
        }
        catch (Exception e) when (e is FormatException or IndexOutOfRangeException)
        {
            MessageBox.Show("cra-view --on user@computer\n    shows another computer through SSH, to use with your mouse and keyboard.\n    Add --view-only to just look.\n\ncra-view <token> [port]\n    shows this one. Start cra-host first: it prints the command to run.", "cra-view");
            return 2;
        }
        Application.Run(new DesktopForm(new(null, port, token, viewOnly)));
        return 0;
    }
}
