# Design

This covers both halves: shared consoles first, then windows.

## Shared consoles

```
 cra read / type / wait  ----+
                             |   named pipe (or ssh)    +--------------+   Windows pseudo console
 cra watch, in a Terminal ---+------------------------> |  cra serve   | -------------------------> PowerShell, cmd ...
                                                        | screen model |
                                                        +--------------+
```

- **Windows hosts the program** in a pseudo console (ConPTY). The program thinks it has a normal console window. We get its
  screen as a stream of text.
- **The watch tab does its own drawing.** The stream goes to it nearly untouched, so there was no terminal to write. Doing that
  properly takes Windows Terminal about 27,000 lines.
- **The server keeps a model of the screen** (`Screen.cs`), so commands can read it as plain text and a tab that joins late
  can be painted exactly. Random output is painted into a second copy and compared cell by cell in the tests.

Three things are held back from the stream: questions to the terminal (the server answers them, or every tab would), requests to
resize or move the window, and titles. The tab's title belongs to the session and shows what a command typed last.

**Tabs of different sizes.** A console has one size, and its output only makes sense in a terminal of that size. After a resize
Windows sends every row again, ending each with a new line, which scrolls everything out of a shorter window. So only a tab that
matches gets the stream. The others are painted from the screen model, on their terminal's second screen, up to about 30 times a
second and only the rows that changed. A tab that goes back to following first gets the lines it missed.

**Knowing when a command has finished.** `--done` waits until the console has been quiet for half a second and the shell has no
program running. A PowerShell command that works silently looks finished, so use `cra wait --text` for those. Text waits also
match the typed command itself, which is on the screen too.

**Who can reach it.** The server listens on a named pipe that Windows opens only to the same user at the same elevation, and
never on the network. We name who that is ourselves, because Windows' default can be changed by whatever started the program:
Git Bash does that, and it locked its own programs out. From another computer, SSH brings the login and the encryption. A person in a watch tab can hold a
console, and no command can undo that.

## Windows: the idea

A classic VNC viewer holds one picture: the screen. Drag a window and everything it uncovers has to be sent again.
RDP is quicker partly because it knows about windows. We do that part our own way:

- The host captures **each window separately**, whatever is covering it.
- The viewer keeps **every window's picture**, plus a list of where they are and what is on top.
- Moving, raising, minimising and restoring change only the list.

RDP's older trick of sending drawing commands ("write this text here") isn't worth chasing. Programs now draw their
own pixels, mostly on the graphics card, so there is little left to intercept.

## Legal ground

Not legal advice: this is what the sources say, read on 2026-12-20.

- Microsoft **publishes** the RDP specifications, says you may copy them to develop implementations, and claims no
  trade secrets in them ([MS-RDPERP notice](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdperp/)).
- It **keeps its patents**. The notice grants no patent licence, and no RDP document is on the
  [Open Specification Promise](https://learn.microsoft.com/en-us/openspecs/dev_center/ms-devcentlp/1c24c7c8-28b0-4ce1-a47d-95fe1ff504bc)
  list. Not checked: whether Microsoft's separate patent map names any.
- Forwarding windows one by one isn't Microsoft's alone. [Xpra](https://github.com/Xpra-org/xpra/) does it in the open.
- **"VNC" is a trademark** [claimed by RealVNC](https://www.realvnc.com/en/developer/docs/latest/legal/), and "Claude"
  is Anthropic's. The published project is called RemoteAccess, with neither.

So the rules for this project:

1. Never decompile or trace Microsoft's RDP programs.
2. Never copy RDP's message formats or its codecs. Our protocol is written from scratch.
3. The host and viewer use only documented Windows calls.
4. Don't paste in code from Xpra or TightVNC. Both are GPL, which would decide our licence for us. Windows Terminal's code is
   MIT, so that may be reused with its notice. So far none has been.
5. Respect windows that ask not to be captured. No working around it.
6. The person at the host can always tell that it is sharing, and can stop it.

## Windows: reading ones nobody can see

Measured with `HiddenWindowProbe` on Windows 11 build 22631. The test window paints a frame counter, so the probe
knows exactly which frame it got.

| Window is | Direct capture | Thumbnail mirror |
|---|---|---|
| covered by others | live, full rate | live |
| cloaked by its own program | live | live |
| minimised | **nothing** | its last picture |
| minimised before we connected | **nothing** | its last picture, 30-50 ms when the laptop is quiet |
| a tool or no-activate window (menus, tooltips, the taskbar, the desktop itself) | **refused** | live |
| moved off the screen | frozen | frozen |

- **Direct capture** is `Windows.Graphics.Capture`, and is the normal route. It refuses a window that isn't shown yet,
  and any window with the tool or no-activate style. Microsoft's pages don't mention this.
- **The mirror** (`WindowMirror.cs`) is the taskbar's own method. Windows draws the window as a thumbnail inside a
  helper window of ours, and we capture the helper. The helper is cloaked, so it never appears. It has no surface of its
  own, or its background would fill in whatever is see-through in the taskbar or a menu.
- **Maximised windows** can be listed as hanging over the screen's edges: the Claude app says it starts at (-1, -8). Their
  picture holds only the part inside the work area, so that is where it is placed.
- A minimised window can't be shown live by either route. Windows itself has only the last picture.
- "Tell me which part changed" arrives in Windows build 26100. Here we compare pictures ourselves.

- **Opacity.** A picture includes the transparency of single pixels and of a see-through colour, but not one opacity set for
  the whole window. The host applies that, and skips windows at 0. NVIDIA's overlay is one: it covers the screen all the
  time, and would arrive as solid black.
- **The wallpaper and desktop icons** are one solid window, `Progman`, which is always at the bottom. After Show Desktop or Task View they
  can move to windows of class `WorkerW` in the same program, so those count too. That case is untested.
- A mirror of the desktop reports a new frame at nearly every refresh, though almost none differ. So the host reads it four times
  a second, and up to 15 times while someone uses the desktop itself. In between it only keeps the newest frame at hand.
- About one new mirror in 90 is refused because Windows hasn't noticed the helper yet. Trying again at the next refresh works.

## Windows: sending pictures

For each window that drew something:

1. **Scrolls.** Each 64-pixel-wide strip is checked for rows that only moved up or down. Strips keep a scroll bar or a
   fixed side panel from hiding the scroll beside it.
2. **Tiles.** The rest is compared in 64x64 tiles. If little of a tile changed, only that part is sent. A part is stored
   as one colour, as a colour list with up to 256 entries, or as left-to-right differences.
3. The whole update is compressed (Brotli, quality 1). Nothing is lossy yet.

The host sends at most two updates ahead of the viewer's replies. A slow link therefore skips to the newest state and
never builds a queue. On connecting, the top windows go first.

The wallpaper goes last, in pieces of half a million pixels, one per update. A 4K photo can be over 10 MB, and anything typed
meanwhile would wait behind it.

## Windows: what it saves

From `ByteBench`: three made-up 1920x1080 windows of text, one with a photo. All columns use the same coding, so only
the model differs. "+copy" adds a perfect CopyRect for dragged windows, the best case for classic VNC.

| Action | Windows | Whole screen | Whole screen + copy |
|---|--:|--:|--:|
| Connect | 392 kB | 80 kB | 80 kB |
| Drag a window, 40 steps | 1.1 kB | 1,214 kB | 7.8 kB |
| Bring a covered window to the front | 15 B | 326 kB | 326 kB |
| Switch between two windows, 10 times | 150 B | 1,130 kB | 1,130 kB |
| Minimise and restore | 60 B | 357 kB | 357 kB |
| Scroll 30 x 3 lines | 100 kB | 163 kB | 163 kB |
| Type 60 letters | 12 kB | 40 kB | 40 kB |
| **Total** | **505 kB** | **3,310 kB** | **2,104 kB** |

- Connecting costs about five times more, because hidden windows are sent too.
- A busy window that is completely covered still costs data, which a whole-screen viewer wouldn't send. The host should
  slow those down (in the TODO).

## Security of the windows half

There is **no encryption** of our own. The host listens on 127.0.0.1 only, the viewer connects only there, and each run
needs a fresh 128-bit token. Don't lift the address limit before encryption and pinned keys are in. Everything the viewer
receives is bounds-checked, and the tests feed it 4,000 damaged updates.

Between computers, SSH does the login and the encryption:

```
 cra-view --on  ---- ssh ---->  cra-host relay  ---- 127.0.0.1 ---->  cra-host --behind-ssh
 (this computer)                (SSH's session, no desktop)           (the logged-on session)
```

- The relay reads the port and token from `cra-host.key`, beside the program. They never leave that computer. The file is as
  private as the home folder it is in, and goes when the host ends.
- SSH's own session can't see the desktop, so the relay has a scheduled task start the host in the logged-on session.
- The host runs only while someone looks. A new viewer takes over from the last one, which may be a connection that died
  without saying so.
- Sending is paced, also within one big picture, so that a busy 4K desktop can't fill the network.

## Windows: mouse and keyboard

- The viewer sends what a person does, not what it should lead to: moves in the host's own pixels, buttons, wheel, keys.
  Moves that pile up on a slow link become one. The host replays them with `SendInput`.
- A key goes as its virtual key and its scan code together, so ordinary programs and games both understand it. Characters
  without a key, such as emoji, go as text. Caps, Num and Scroll Lock are matched when the viewer becomes active.
- The host remembers what a viewer holds down, and lets go of it when the viewer goes inactive or away. If Alt is among it,
  an unassigned key is tapped first, or letting go would open a menu.
- The host sends the pointer's shape, not a picture of it. The viewer uses its own pointer, so it never lags.
- **Actual size** happens in the viewer alone. The host doesn't know, and sends the same. The viewer has every pixel already, so
  switching costs no data. It draws only the part on show.
- The view moves only while the mouse is within 64 pixels of an edge, at up to 3,000 pixels a second, growing with the square of how
  close it is. Moving with every step of the mouse would show it all sooner, but each step would then skip pixels over there.
- When the view moves under a mouse that stands still, the viewer sends the mouse's new place. A drag can go on outside the window.
- **Full screen** passes on the keys that Windows would act on itself. That takes a low-level keyboard hook, which sees every key of this
  computer, so it is only in place while the viewer fills the screen, is the active window and may control the far side. It
  takes the Windows key, Alt+Tab, Alt+Esc and Ctrl+Esc, and lets everything else through to the window as usual.
- Keys that the hook takes would overtake those still waiting for the window: a quick Win+E would arrive as Win, then E. So the viewer
  handles the waiting ones first.
- **Copy and paste** is plain text, up to 1 MB. The viewer offers what is on its clipboard when it becomes active and before
  each click and key, so the text always gets there ahead of the Ctrl+V. The host sends what was copied while the viewer
  was in use, or within 2 s after, and nothing older. What came from the other side is never sent back.
- Text marked as private (`ExcludeClipboardContentFromMonitorProcessing`, `Clipboard Viewer Ignore`, or
  `CanIncludeInClipboardHistory` at 0) stays where it is. The viewer's title says so.
- Reading the clipboard can hang on the program that owns it, so another thread does it and gets half a second.
- Only a host started with `--behind-ssh` accepts any of this. Whoever gets that far has an SSH login, which can already
  run anything there. A viewer on the same computer can only look, or it would be moving its own mouse.
