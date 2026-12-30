# RemoteAccess

Remote access to Windows machines, in two halves:

- **Consoles** (`cra`): consoles that stay open and are shared. Claude reads and types through commands while a person
  watches and types in an ordinary Windows Terminal tab. Works on this computer, and on others through SSH.
- **Windows** (`cra-host`, `cra-view`): a remote desktop that sends each window's own picture, hidden parts included, so
  moving a window or bringing it to the front costs a few bytes. Look at this computer, or use another one through SSH
  with your mouse and keyboard, in one window or with each of its windows as a window of yours.

Build and test everything from PowerShell 7 with `.\check.ps1`. Add `-NoWindows` to skip the checks that open windows.

## Consoles

`cra` is at `src\Cra.Cli\bin\Release\net10.0-windows\cra.exe` after a build.

    cra start work                             open a shared PowerShell called "work"
    cra start work --tab                       the same, with a Terminal tab watching it. Again: back to it
    cra watch work                             see it in this tab, and type in it
    cra type work "dotnet build" --enter --done    type, wait for it to finish, show the screen
    cra key work ctrl+c                        press keys
    cra read work --lines 200                  the screen, after 200 lines that scrolled off
    cra close work

`cra help` lists the rest. In a watch tab:

| Key | What it does |
|---|---|
| Ctrl+] | Leaves. The tab may close, but the console keeps running |
| Ctrl+\ | Holds the console: you can still type, but commands can't until you press it again. They can still read |

The tab's title shows the last thing a command typed ("Claude typed ..."), or "Claude can't type" while you hold it. `cra typed work` lists what commands have typed, and never what a
person typed.

Several tabs can watch one console. It takes the size of the tab used last, and tabs of other sizes show the part around the
cursor. Type in one to make the console fit it. Clicks only reach the program from a tab that fits.

`--tab` adds a tab to the Terminal window used last. For a window of its own: `wt -w new PATH\TO\cra.exe watch work`.

If Terminal is set to reopen its last windows, it also reopens watch tabs, so you may get two at once.

Tabs open in Windows Terminal (`wt.exe`). Set `CRA_TERMINAL` to use another edition, such as `wtd.exe`.

The first `cra start` runs a server in a minimised window called "cra: shared consoles". Closing that window ends every
shared console.

**Permissions.** `list`, `read`, `wait` and `typed` only look. `start`, `type`, `key` and `close` act. They are separate
commands so that looking can be allowed without allowing typing.

`cra start` answers once the program has drawn something and gone quiet (up to 15 s), so typing straight after it goes to
a shell that's ready.

**On another computer**, put `--on user@computer` first:

    cra --on user@computer start desk --tab     a console on that computer, watched in a tab here

That computer needs an SSH server you can log in to with a key, `cra.exe` in a folder called `cra` in your home folder,
and `cra serve` already running. It has no need of .NET: publish one self-contained file with

    dotnet publish src/Cra.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o OUT

SSH ends whatever was started in its session, so the server is started by a scheduled task that runs in the logged-on
user's session, showing the same minimised window as here. Matthew's desktop calls it "cra shared consoles" and runs it at
each logon. Logging off ends the server and its consoles. If the window was closed, this starts it again, typed **on that
computer** (here it says "The system cannot find the file specified"):

    Start-ScheduledTask "cra shared consoles"

Its SSH must run commands through cmd (the default), not PowerShell, which can mangle the stream.

## Windows

    .\try.ps1        shares this desktop with a viewer beside it; close the viewer to stop

**Another computer's desktop**, to see and use. `cra-view` is at `src\Cra.Viewer\bin\Release\net10.0-windows\cra-view.exe`:

    cra-view --on user@computer                 add --view-only to just look

While the viewer is the active window, everything you type goes there, Alt+F4 included. The Windows key, Alt+Tab,
Ctrl+Alt+Del, Print Screen and the volume and media keys stay here. Click another window, or Alt+Tab, to leave: whatever
you were holding down is let go over there. UAC prompts and the lock screen can't be seen or used.

**Actual size.** The whole desktop is shrunk to fit your window. Ctrl+Alt+Enter switches to actual size and back, and so does
"Actual size" in the menu you get by right-clicking the title bar. What you point at stays under the mouse. To see more, move
the mouse near an edge: the view goes that way, faster the closer you are.

**Full screen.** Ctrl+Alt+Shift+Enter, or the same menu, fills the screen, and the same keys leave it again. While it's on, the
Windows key, Alt+Tab, Alt+Esc and Ctrl+Esc go to the other computer too. Ctrl+Alt+Del and Windows+L always stay here. Hold Ctrl+Alt if you
forget the way out.

**Separate windows.** With `--separate`, or "Separate windows" in the same menu, each window over there becomes a window here, among
your own and with its own taskbar button. This is a first version, tried so far only by automatic checks.

- Use them like the windows they show. Their title bars and buttons are the other computer's, and do what they do there.
- Closing one here, from the taskbar for example, asks its program to close, as its X would. If it has a question first, that
  comes up and the window stays.
- They open at actual size. One that is too big for this screen is shrunk to fit. Ctrl+Alt+Enter makes the window itself small enough for
  actual size, over there as well.
- A small window in the corner stands for the connection. Its buttons open the other computer's Start menu, and go back to
  one window. Close it to leave: everything over there stays open.
- The wallpaper, the desktop icons and the other taskbar aren't shown. There is no good way yet to resize a window from here by its edges.
- The other computer needs a `cra-host.exe` that knows this too. With an older one the viewer says that the versions are different,
  and one window still works.

The wallpaper and desktop icons come after the windows, from the top down. With a detailed 4K wallpaper that takes about 2 s.

**Copy and paste** works both ways, for plain text up to 1 MB. Text you copied here goes over when you use the viewer.
Text copied there comes here only if it was copied while you were using the viewer. What a program marks as private, as
many password managers do, isn't passed on. The viewer's title says so when something was held back.

Someone has to be logged on there. The host starts when you connect, shows a minimised window called "cra: a viewer can
see and use this desktop" for as long as you're there, and ends 15 seconds after you leave. Closing that window stops it.
To never allow the mouse, keyboard or clipboard, add `--view-only` after `--behind-ssh` in the task below.
It sends at most 6 MB a second, so that it doesn't crowd out the rest of the network (`--limit` changes that).

That computer needs the same SSH server, and `cra-host.exe` in the `cra` folder in your home folder. Publish it with the
command above, with `src/Cra.HostApp` in place of `src/Cra.Cli`. Then make the task that starts it, in PowerShell there:

    $do = New-ScheduledTaskAction -Execute cmd.exe -Argument "/c start `"cra`" /min `"$HOME\cra\cra-host.exe`" --behind-ssh"
    $as = New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive
    Register-ScheduledTask "cra shared windows" -Action $do -Principal $as

## What's here

| Folder | What it does |
|---|---|
| `src/Cra.Core` | Protocols, picture coding, and the model of a terminal screen. No Windows code |
| `src/Cra.Consoles` | Hosts consoles and serves them |
| `src/Cra.Cli` | The `cra` command and the watch tab |
| `src/Cra.Host`, `src/Cra.HostApp`, `src/Cra.Viewer` | Capturing, sharing and showing windows |
| `tests/Cra.Tests` | Unit tests, and tests with real consoles that have no window |
| `tools` | Live checks and measurements for the windows half |

The designs, the legal ground and the measurements are in [docs/design.md](docs/design.md). Next steps are in
[TODO.md](TODO.md).

Released under the [MIT licence](LICENSE).
