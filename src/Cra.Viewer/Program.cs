using Cra.Core;

namespace Cra.Viewer;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        bool viewOnly = args.Contains("--view-only"), separate = args.Contains("--separate");
        args = [.. args.Where(a => a is not ("--view-only" or "--separate"))];
        if (args is ["--on", var computer]) return Show(new(computer, 0, null, viewOnly));
        byte[] token;
        int port = Wire.DefaultPort;
        try
        {
            token = Convert.FromHexString(args[0]);
            if (token.Length != Wire.TokenBytes || args.Length > 1 && !int.TryParse(args[1], out port)) throw new FormatException();
        }
        catch (Exception e) when (e is FormatException or IndexOutOfRangeException)
        {
            MessageBox.Show("cra-view --on user@computer\n    shows another computer through SSH, to use with your mouse and keyboard.\n    Add --separate to make each of its windows a window here,\n    and --view-only to just look.\n\ncra-view <token> [port]\n    shows this one. Start cra-host first: it prints the command to run.", "cra-view");
            return 2;
        }
        return Show(new(null, port, token, viewOnly));

        int Show(Address address)
        {
            Application.Run(separate ? new PanelForm(address) : new DesktopForm(address));
            return 0;
        }
    }
}
