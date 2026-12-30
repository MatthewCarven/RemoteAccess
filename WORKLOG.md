# Worklog

The first entry was written when this was called ClaudeVNC and the code said `Cvnc`. Names in it have been updated.

## 2026-12-20: first slice

Matthew asked for VNC with updates by window, as close to RDP as possible without legal trouble, and for windows that
aren't visible to be rendered the way the taskbar preview does it. The folder was empty, so this is a new program.

**Decided**
- Our own protocol. No RDP formats or codecs, no decompiling. Reasons and sources are in `docs/design.md`.
- C# on .NET 10, no third-party packages except the test runner.
- View-only and loopback-only until there is encryption.

**Found**
- Windows' capture API gives nothing for minimised windows, and refuses tool and no-activate windows outright. That
  includes menus. The taskbar's thumbnail route covers both, through a cloaked helper window.
- The first helper window failed because it had the tool and no-activate styles itself. An earlier probe had passed
  because it cloaked a window whose capture was already running.
- That failure also took the host down. One odd window is now set aside and retried after about two seconds.
- A typed letter was costing a whole tile, about 1.5 kB. Sending only the changed part brought it to about 200 bytes.
- The host skips viewer windows, or a viewer on the same computer would show itself for ever.

**Checked**
- 20 unit tests. `LiveCheck` with real windows: covered, menu-like, resized, moved, minimised, restored, closed, and
  minimised before connecting. `cra-host` with the viewer's form drawn off-screen: right picture, right place.
- `try.ps1` with a stand-in for the viewer.

**Not checked**
- The viewer window on a real screen, or a real desktop's worth of windows. Matthew's to try first.
- Anything in the TODO marked untested.

## 2026-12-20, later: moved, and shared consoles

Matthew made this folder for the project and asked for a console tunnel: one that Claude can use, and that also reaches Windows
machines in general. Moved everything here from `ClaudeVNC`, renamed `Cvnc` to `Cra`, and built `cra`.

**Decided**
- A normal Windows Terminal tab is the viewer. No terminal of our own, and no changes to the Terminal Dev fork.
- A named pipe here and SSH between computers, so this half has no network port. Our own encryption can wait.
- Reading and typing are separate commands. A person can hold a console, and only a person can let go.
- What commands type is listed. What a person types never is, because it may be a password.

**Found**
- `cra start` checks for a server by connecting and hanging up. Done at the wrong moment, that killed the server: three of four
  died. Fixed, with a test that failed first.
- A program's name came back as one letter, because the process list was read as 8-bit text.
- The server's minimised window took focus from whatever was being typed in. `conhost.exe program` drops the request to open
  minimised, which Terminal's source shows. Starting the server directly fixed it.

**Checked**
- 78 unit tests, 13 of them with real consoles: output, 400 scrolled lines in order, Ctrl+C, resizing, holding, the watch tab run
  inside another pseudo console, and `--on` with a stand-in for ssh. All the window checks again after the move.
- By hand: PowerShell and Python in one console, over separate calls.

**Not checked**
- The watch tab in a real Windows Terminal window.
- `--on` over real SSH. Nothing has been copied to the desktop.

## 2026-12-20, evening: the shared console in a real Terminal tab

Matthew tried `cra start work --tab` in Windows Terminal Preview. Typing, Ctrl+\ and Ctrl+] worked, and a line typed by Claude
showed up in the tab with its colours.

**Found and fixed**
- Commands run from Git Bash were turned away from a server started in PowerShell. .NET's "current user only" pipe compares the
  token's *owner*, and Git Bash changes that to the user for everything it starts. The server and client now work out for
  themselves who the pipe belongs to. The old way would also have left a server started from Git Bash as administrator open to
  the user's ordinary programs, on a computer with UAC on.
- After Ctrl+], `cra start work --tab` again said the name was taken. It now goes back to the console. A name whose program has
  ended can be used again.
- "HELD" in the title read as if nobody could type, and "last typed by a command" was cut off in the tab. Now "Claude can't type"
  and "Claude typed ...".
- `CRA_TERMINAL` picks another edition of Terminal. The tests use it so that they never open a real tab.

**Checked**
- 82 unit tests. The four that cover these fixes failed on the old code.
- By hand: a server from PowerShell with commands from Git Bash, and the other way round.
- 70 refused connections in a row and six at a time did not stop a server.

**Not checked**
- The new titles and going back with `--tab` in a real tab: the tests used a stand-in for Terminal.
- The pipe on a computer with UAC on. This laptop has it off, so the test reads the pipe's permissions instead.
- `--on` over real SSH.

## 2026-12-22: Release rebuilt

- The fixes from the 20th are now in the Release build. `check.ps1 -NoWindows` passed: 82 tests and the byte counts.
- The first server on the 20th went away before Matthew's second try. Windows logged no crash of `cra` then or since, so it was
  most likely closed. The second one ended when the laptop was shut down that evening. Consoles don't survive a shutdown.

## 2026-12-22, later: two windows on one console

Matthew ran `cra start work --tab` once and got two windows, and the smaller one had lost its prompt.

**Found**
- Terminal Preview is set to reopen its last windows, so it reopened Sunday's watch tab next to the new one.
- After a resize Windows sends every row again. The big window's 52 rows scrolled everything out of the small one.

**Decided**
- The console takes the size of the tab used last: joined, resized or typed in. When that tab goes, it goes back to the one before.
- Only a tab of that size gets the program's output as it is. The others get a painted view of the part around the cursor.

**Also**
- A title such as "Administrator: C:\Program Files\...\pwsh.exe" is now "pwsh".
- Repainting no longer leaves a copy of the old screen in the tab's history.

**Checked**
- 92 unit tests. The one for two sizes fails on the old code in the way Matthew saw, and passed nine times in a row on the new.
- PowerShell with a 120x30 and a 209x52 watcher, joining at six different moments: right in both.
- Matthew saw "Claude can't type" in a real tab.

- Release rebuilt, all checks passed on it. The real `cra serve` with two real `cra watch`, at 120x30 and 209x52 in pseudo consoles:
  both right, the size follows the one typed in, and it grows back when the small one leaves.
- Matthew, in real Terminal: going back with `start --tab`, two tabs in one window following its size, and two windows of
  different sizes, typing in the small one. The big one showed the same text in its corner, broken at the same places.

**Found in that screenshot, and fixed**
- Red error text was darker in the painted copy. Terminal brightens bold text only in the original 16 colours ("31"), and we
  repainted those as "38;5;1". The screen model now remembers which way a colour was written. 95 unit tests, 3 new cases.

**Not checked**
- Typing in the big one while watching the small one, in real windows.

Release rebuilt with the colour fix. All checks passed, and two real `cra watch` of different sizes gave an error the same red.

Matthew tried that build in real Terminal, in two separate windows: the same command, the same error and the same red in both, and both
have their prompt. The two windows were the same size in the screenshot, so both got the program's own output. The painted copy
(two different sizes) with the colour fix has still only been seen in the pseudo console test, and so has typing in the big one.

Then with two sizes, typing in the big window: the small one kept its prompt and showed the same letters. The red measures the same in
both windows of the screenshot (199,85,96 and 199,85,98). Long lines are cut at the small window's right edge, as designed. That was
the last thing about two sizes that had only been seen in a test.

## 2026-12-22: consoles on the desktop, over real SSH

**Done**
- Published `cra` as one self-contained file (37.7 MB, compressed), copied it to `cra` in the home folder on the desktop at a capped
  7.5 MB/s, and checked its SHA-256 there.
- The server can't be started over SSH, which ends everything it started. A scheduled task, "cra shared consoles", runs it in
  Matthew's logged-on session (session 1) in a minimised window, as on the laptop. No trigger yet; started on request.
- The desktop's SSH runs commands through cmd, so the binary stream needed nothing. It has UAC off too, so the SSH login and
  the server are both administrators and the pipe's owner matches.

**Found, and fixed**
- `start` then `type --done` straight away came back with an empty screen. pwsh took 3 s to start on the desktop, and a console
  that hasn't drawn anything looked quiet with nothing running. `start` now answers once the program has drawn something and
  been quiet for 300 ms, up to 15 s. New test (fails on the old code). 96 unit tests, byte counts unchanged.

**Checked, laptop to desktop**
- Each command takes 0.7 to 0.8 s, most of it the SSH login. `start` of pwsh there takes 3.3 s.
- Two real `cra --on ... watch` in pseudo consoles here, 120x30 and 209x52, on a desktop console: the same 13 checks as on the
  laptop, all right, twice.
- A key typed in a tab shows up in it 30 to 75 ms later.
- A false alarm worth knowing: pwsh's grey history suggestions change only colours as you type, so a test that compares text
  sees nothing happen. My test lines are now in the desktop's pwsh history.

**Not checked**
- A real Terminal tab on the desktop's console.

## 2026-12-23: the desktop's server starts at logon

- The server started on the 22nd was gone. No crash: Matthew logged off and on at the desktop twice around 17:30 that day (its
  clock), and logging off ends everything in the session, consoles included.
- "cra shared consoles" now has a logon trigger for Matthew's user, and the server is running again.
- Running the task while the server is up is harmless: the second `cra serve` finds the name taken and ends, and the open console
  kept its text.

**Not checked**
- A real logon firing the trigger. That needs Matthew to log off and on there.

## 2026-12-30: the windows half on a real desktop

Matthew ran `try.ps1` on the laptop and sent a screenshot. The app, its terminal pane and the taskbar were all there and sharp.

**Found in it, and fixed**
- The taskbar was pale, with white text on it. Matthew's taskbar add-on (StartIsBack or a relative, going by its window's name)
  makes it see-through, and the mirror's helper window filled that in with its own grey (240,240,240). The helper now has no
  surface of its own.
- A black strip above the taskbar. The maximised Claude app is listed at (-1, -8), but its picture belongs at (0, 0), so all of it
  was drawn 8 pixels too high. A maximised window is now placed by the work area.
- `LiveCheck` refused to run with the Claude app in front, because that window is "layered". It is solid, so it counts as cover now.

**Checked**
- The taskbar as the viewer draws it, beside the real screen: the same, apart from the wallpaper's tint, which isn't sent.
- New live check with a see-through window: fails with the old helper (FF7878F8), passes with the new one (80000080). It only fails
  while nothing else is being mirrored, so it runs after the menu check.
- New unit test for placing maximised windows.
- 19 windows open, most of them minimised: 895 kB to connect. Then, with the Claude app in front, about 50 kB a second and 6% of
  one core, for capturing and for decoding together.

**Not checked**
- Coloured borders, menus, Chrome and video, and how the CPU copes when a lot is moving.

## 2026-12-30, later: the desktop's windows, over SSH

**Done**
- `cra-view --on user@computer`. It runs `cra-host relay` there through SSH, as the consoles do. The relay has a scheduled task
  start the host in the logged-on session, and joins the two. The host ends 15 s after the viewer leaves.
- A cap of 6 MB/s. The desktop's screen is 4K, and more than about 8 MB/s on that link costs the laptop its internet.
- A new viewer takes over from a silent one. Before, a dropped connection would have blocked the host for hours.
- Installed on the desktop: `cra-host.exe` (44 MB, SHA-256 checked) and the task "cra shared windows", which has no trigger.
- The project is public at github.com/MatthewCarven/RemoteAccess.

**Found, and fixed**
- NVIDIA's overlay covers the whole screen at opacity 0, and arrived as solid black: Windows leaves a window's overall opacity
  out of its picture. It was at the bottom of the stack, so it only hid the empty desktop. The host now applies the opacity.
- One mirror in about 90 was refused, which made a menu two seconds late. It now tries again at once: 0 of 748.

**Checked**
- 102 unit tests, five of them new for this. New live checks for faded windows. `check.ps1`: all passed.
- From the laptop to the desktop: first picture after 3.9 to 4.4 s, all windows after 5.1 to 6.1 s, 0.4 MB. The host used 6% of
  one core and 300 MB, listened on 127.0.0.1 only, and was gone afterwards with its key file. The console server kept running.
- The desktop's taskbar, drawn here: right. The real viewer over SSH, minimised: 52 updates in 12 s, and it closed cleanly.

**Not checked**
- How it looks and feels in the real viewer, with a person at the keyboard. A busy 4K window, such as a video, on that link.
- What it says when nobody is logged on there.

## 2026-12-30, later still: mouse and keyboard

**Done**
- `cra-view --on` now uses the desktop, not just shows it: mouse, side buttons, both wheels, keys, characters without a key, the
  lock keys and the pointer's shape. `--view-only` at either end turns that off. The protocol is now version 2.
- The viewer draws on another thread, so a 4K picture no longer holds up the mouse, and averages when it shrinks, which keeps
  small text clearer.
- MIT licence.

**Found, and fixed**
- Closing an SSH connection twice threw an error.

**Checked**
- 115 unit tests, 13 of them new, and `check.ps1`: all passed.
- The real viewer, off the screen, against a pretend 4K host that writes down its input: every click on the right pixel, Alt+F4
  passed on, the Windows key kept here. 28 updates a second while a video-sized patch kept changing.
- On the desktop, with a small test window there and nobody at it: clicks on the exact pixel, a drag, a double click, a right-click
  menu shown as its own window, "Hello!7" and an emoji typed, Caps Lock on and off again, and a window dragged by its title.
  Leaving with Ctrl and Shift held let go of both. A key press shows here 63 to 109 ms later.

**Not checked**
- A person using it. Games. Keyboard layouts other than US. More than one monitor.

Matthew then tried it by hand: "That seems to work well". No details yet on games, video or how readable the shrunk 4K picture is.

## 2026-12-30, evening: copy and paste

**Done**
- Plain text, both ways, up to 1 MB, over the same connection. The protocol is now version 3.
- Text goes over only when the viewer is used, and comes back only if it was copied while the viewer was in use or within 2 s
  after. Text marked as private stays where it is, and the viewer's title says so.
- `tools/ClipboardCheck`, part of `check.ps1`: Windows' real clipboard, in a hidden window station of its own.

**Found, and fixed**
- The viewer asked Windows once whether it was the active window, and could get that wrong. It now keeps track itself.

**Checked**
- 121 unit tests, 6 of them new, and `check.ps1`: all passed. Matthew's clipboard on the laptop was never touched.
- The real viewer in the hidden station with a pretend host: sent before the key that pastes it, a copy from there arrives,
  private and too long are explained, and something newer copied here wins.
- The published host on the desktop, over real SSH, with the clipboard of an SSH login: text with accents, emoji and two lines,
  back again in 0.2 s, and 1 MB in 0.3 s.

**Not checked**
- Ctrl+C and Ctrl+V in a real program in Matthew's session there. That clipboard held something that couldn't be put back after
  a test, so the test called itself off.

## 2026-12-30, evening: the wallpaper and desktop icons

**Done**
- The viewer shows the wallpaper and the desktop icons. The protocol is unchanged, so older viewers show them too.
- They are sent last and in pieces, so that windows, typing and the mouse don't wait for a 4K wallpaper.
- The host reads a still desktop four times a second, and up to 15 times while the mouse or keyboard is used on it.

**Found, and fixed**
- While a picture was still arriving, the host searched all of it for scrolling with every piece. Without that, the wallpaper on the
  desktop takes 2 s instead of 3.

**Checked**
- 126 unit tests, 5 of them new, and `check.ps1`: all passed. The byte totals are the same as before.
- The viewer's picture beside the real screen. Laptop: 0.40% of pixels differ, 3.07% before, all in the taskbar's blur. Desktop at 4K,
  85% of it open wallpaper: 0.24% differ, which is the shadow around one window and the taskbar.
- Over real SSH: windows after 4.4 s, the whole wallpaper after 6.5 s, 6.9 MB in all. Watching a still desktop took 6% of one core there.
- The pointer moved over an icon there, without a click, while nobody used the computer: it lit up in the viewer in 100 to 190 ms,
  and 300 ms the first time.

**Not checked**
- Show Desktop, slide shows, animated wallpapers, and Windows 24H2.

## 2026-12-30, later: actual size

**Done**
- Ctrl+Alt+Enter, or the title bar's menu, switches the viewer between the whole desktop and actual size. The view follows the mouse
  when that is near an edge, also while dragging outside the window. Only the viewer changed, so the desktop needed nothing.
- `tools/ViewerCheck`, part of `check.ps1`: the viewer's own window against a pretend 4K host, in the hidden window station. It is the
  first automatic check of the viewer: every painted pixel, the mouse's place, the keys.

**Found, and fixed**
- In the first version, a drag held still outside the window could stop pulling the view. Seen in the hidden station.

**Checked**
- 129 unit tests, 3 of them new, and `check.ps1`: all passed, in 39 s.
- The real viewer on the desktop over SSH, looking only: actual size in 62 ms, back in 103 ms.
- GDI+ paints one shade, 0D0B0C, as if it were see-through, so it comes out black. Nobody can see that. Left alone.

**Not checked**
- How it feels by hand on the real desktop.

## 2026-12-30, later still: full screen

Matthew tried the wallpaper version, with a console on the desktop: "this is excellent!"

**Done**
- Ctrl+Alt+Shift+Enter, or the title bar's menu, fills the screen and leaves it again. It says how to get out for 4 s, and again
  when Ctrl+Alt are held. Losing the connection leaves it too, so that the title can say why.
- While it fills the screen, the Windows key, Alt+Tab, Alt+Esc and Ctrl+Esc go to the far side. Only the viewer changed.

**Checked**
- 130 unit tests, one of them new, 12 new checks in `ViewerCheck`, and `check.ps1`: all passed.
- The real keyboard hook on the laptop, with an unassigned key: taken in under 2 ms, and Windows never saw it.
- On the desktop, while nobody used it: the Windows key made another window active in 87 ms, and pressed again it was as before.
  Alt+Tab showed the switcher. The active window was the same afterwards.

**Not checked**
- Full screen by hand, two monitors, and Windows+L.

## 2026-12-30, later still: the picture that stood still

Matthew switched to actual size, then to full screen, and Ctrl+Alt+Enter did nothing any more. Full screen showed the old
1280x720 picture in a corner. Both were one fault: the thread that draws had died, and nothing said so.

**Found**
- `Scene.Compose` cut rows out of windows that are wholly beside the part on show. Most of the time that is an empty cut. On the
  last row of the view, or of the window, it starts past the end of the picture and throws. Any window off to the side can do it.
- Every check had one window as big as the desktop, so none was ever beside the view.
- The drawing ran as a task nobody waited for, so its failure went nowhere. The viewer looked alive and stood still.

**Changed**
- Windows that aren't in the part on show are skipped. Only the viewer needed it; the desktop's `cra-host.exe` stays as it is.
- A failure while drawing now shows Windows Forms' own error box, with the place in the code.

**Checked**
- A unit test with windows on every side of the view at every distance, and two windows beside the view in the viewer check. Both
  failed before the fix, the second in the same way Matthew saw. 131 unit tests and all the other checks pass.

## 2026-12-30, later still: separate windows

Matthew asked for separate windows, item 4 of the list, as a job of its own. It is on the branch `claude/separate-windows-06dcb4`.

**Done**
- `cra-view --separate`, or "Separate windows" in the title bar's menu: each window over there is a window here, with its picture, title,
  icon and taskbar button. It comes, goes, moves and changes size with the far one. Dialogs and menus stay with their window.
- Clicks, the wheel and keys go to the window they are meant for, also when another covers it over there. Moving, activating, minimising
  and closing work from here. Closing asks the program, as its X does.
- A small window stands for the connection, with the far Start menu and the way back to one window.
- The host needs replacing for this mode. One window works between old and new in both directions.
- How it works, and why, is in `docs/design.md`.

**Found, and fixed**
- When a window comes back from being minimised, Windows tells of its place before it says that it is back. Taken in that order,
  the window was minimised again at once.
- A window moved nearly off this screen by hand would have jumped back. Now only a change over there can make it do that.

**Checked**
- 160 unit tests, 29 more than before, and `check.ps1`: all passed, in 41 s.
- `ViewerCheck separate`: 40 checks with real windows here and a pretend host.
- `LiveCheck`: the real viewer with a real host and really captured windows, looking only, over the loopback address.
- `OrdersCheck --raise`: 12 checks that a covered window comes to the top, and that a press is dropped if it can't.
- Six faults put into copies of the code on purpose. Five were noticed. Nothing noticed the far taskbar becoming a window, so
  `LiveCheck` now looks for that too.

**Not checked**
- Clicks, keys, drags and the active window with a real mouse and focus. `OrdersCheck` is made for that, and has only run in the
  hidden station, where there are none.
- This mode over SSH, with another computer, or by a person. Real taskbar buttons and previews.

## 2026-12-30, late evening: separate windows, with a real mouse

Matthew allowed `OrdersCheck` on the desktop, and then said not to wait until nobody used it. It ran from a folder and a task of its
own, both removed since. The installed `cra-host.exe` wasn't touched.

**Found, and fixed in the host**
- A window that waits for an answer to its dialog was made active itself, and not the dialog, if that had never been active before.
- Raising a window is two requests that its program carries out in its own time. The host looked at what was under the mouse
  between the two, so a click could still go to the window above. A slow window in the hidden station shows it every time.

**Found, and fixed in the check**
- Its window that is always on top never was, on a real desktop: Windows ignored that in the call that first shows the window. So
  that part had checked nothing there. It now makes sure first.

**Checked**
- The final version 8 times on the desktop: all 25 checks each time. Clicks on covered windows, the wheel, keys, a drag, a real menu, a
  dialog, minimising, closing. A background program's order makes a window active in about 0.1 s the first time, then in 10 ms.
- `check.ps1`: 160 unit tests and 142 window checks, all passed. Four of the checks are new, and two of those failed before the fixes.

**Not checked**
- This mode over SSH, or by a person. Real taskbar buttons and previews.
- Why the wheel's first turn is lost now and then. See the TODO.

## 2026-12-31: separate windows over SSH

Matthew said to put the new `cra-host.exe` on the desktop. It was built from `16c0c99`, copied beside the old one, compared, and swapped
in while no host was running. The old one is still there as `cra-host.old.exe`. The console server wasn't touched.

**Checked**, over real SSH, looking only: no mouse, keys or clipboard were sent, and only counts, kinds and sizes of windows were read.
- Separate windows, one window, and one window with the library of the viewer from before: each got every window with its picture.
  The first news came after 1.2 to 4.6 s, the slowest when the host had not run for a while.
- The real viewer with `--separate`, in a hidden station here: it made a window for everything the host listed, minimised ones
  included. It left out one that its program keeps parked off the screen, as it should.
- The host ended by itself afterwards.

**Not checked**
- Mouse and keys in this mode over SSH. A person using it. Real taskbar buttons and previews.

**Afterwards** Matthew used it by hand over SSH and said it works well. Which parts they tried wasn't said.
