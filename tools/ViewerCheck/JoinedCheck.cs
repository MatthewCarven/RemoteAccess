// The real viewer with separate windows, joined to a real host: tools/LiveCheck, which starts this and shares its own test
// windows. This one runs in a hidden window station and says how far it is. It can only look, as on any computer that shares
// with itself.

using Cra.Viewer;
using static Program;

static class JoinedCheck
{
    static PanelForm _panel = null!;
    static LocalForm? Find(string title) => _panel.Windows.Forms.Values.FirstOrDefault(f => f.Text == title);
    static uint At(LocalForm? form, int x, int y) => form?.Picture is { } p && x < p.Width && y < p.Height ? (uint)p.GetPixel(x < 0 ? p.Width + x : x, y < 0 ? p.Height + y : y).ToArgb() : 0;

    // The test windows have a green square in the lower right corner, right against the edge.
    static bool Whole(LocalForm? form, int width, int height) =>
        form is { Picture: { } p } && p.Size == new Size(width, height) && form.Size == p.Size && At(form, -14, -14) == 0xFF00FF00 && At(form, width / 2, height / 2) >> 24 == 0xFF;

    public static int Run(int port, string token, int width, int height)
    {
        _panel = new PanelForm(new(null, port, Convert.FromHexString(token), ViewOnly: false));
        _panel.Show();
        Check("each window gets one here, with its picture, to the last corner", Until(() => Whole(Find("cra live main"), width, height) && Find("cra live dialog")?.Picture is not null && Find("cra live list")?.Picture is not null));
        Check("but something that is only drawn over others, as the taskbar and overlays are, gets none", Find("cra live overlay") is null);
        Check("which belong together as they do there", Find("cra live dialog")?.Owner == Find("cra live main") && Find("cra live list")?.Owner == Find("cra live dialog"));
        Check("and nothing can be done with them", Until(() => _panel.Status.Contains("view-only")));
        Console.WriteLine("ready");
        Check("made smaller there, smaller here, and still whole", Until(() => Whole(Find("cra live main"), width - 60, height - 40)));
        // The list's window belongs to another thread there, so it stays when the dialog goes.
        Check("closed there, gone here, but not what is still open there", Until(() => Find("cra live dialog") is null && Find("cra live list") is { Owner: null, IsDisposed: false }));
        _panel.Close();
        return Result();
    }
}
