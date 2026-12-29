# TODO

## Matthew's

- [x] `git init` here (done 2026-12-20).
- [ ] Delete the empty `ClaudeVNC` folder next door. Something still had it open on 2026-12-20, probably this Claude session.
- [x] Try the shared console by hand (done 2026-12-20, in Windows Terminal Preview): typing, Ctrl+\, Ctrl+], and Claude typing.
- [ ] Drag a watch tab wider while something is in it. Not mentioned in the hand test.
- [x] First try of the windows half on a real desktop (2026-12-30). It works. The taskbar was pale and maximised windows sat
  8 pixels too high; both fixed. Still to look for:
  - coloured borders around windows on the real screen (Windows said it turned them off; unseen so far)
  - menus and tooltips appearing in the viewer
  - Chrome, video and anything drawn by the graphics card
  - how hard the CPU works with a normal pile of windows open
- [ ] A name without "Claude" in it, if this is ever published. The code says `Cra` throughout.

## Where this is going

- [ ] **Console tunnels to any Windows machine**, not just the desktop (Matthew, 2026-12-20). Until our own encryption exists, a
  machine needs its SSH server turned on.

## Next, in order

1. [x] **Consoles on the desktop** (2026-12-22). `cra` is at `cra\cra.exe` there, and a scheduled task
   "cra shared consoles" starts its server in Matthew's session. Commands and two real watch tabs work over real SSH.
   - [x] Start it at logon (Matthew, 2026-12-23). The trigger is set, but no real logon has fired it yet: check that the server
     is newer than the next logon there.
   - [ ] Matthew to try a watch tab on the desktop's console in real Terminal.
   - [ ] Updating it means closing its consoles, as here. Rename the running file aside, and pick up the new one at the next start?
   - [ ] A `cra` command to copy itself to another computer and check the copy, instead of my scp and hash by hand.
2. [ ] **Windows from the desktop**, through an SSH tunnel to its loopback port. A tunnel was tested: 0.5 s to open, about 58 ms a
   round trip. `cra-host` has to run in the desktop's own login, because SSH sessions can't see its screen.
3. [ ] **Mouse and keyboard** for the windows half. Also raise, close, move and resize from the viewer.
4. [ ] **Seamless mode**: each remote window as a real window on the viewer's desktop, with its own taskbar preview.
5. [ ] **Hidden windows cost less**: capture covered windows less often, and let the viewer say what it is showing.
6. [ ] **Video**: a lossy codec for tiles that change many times a second. Check its patent position first.
7. [ ] **Our own encryption and pairing**, for machines without SSH. TLS with each end's key pinned at pairing.

## Smaller: consoles

- [ ] Join consoles that are already open in other tabs. Possible on paper, untested.
- [ ] Run `cra` from an installed copy. An open console locks the build output, so every rebuild means closing it.
- [ ] A command to stop the server. For now, close its window.

## Smaller: windows

- [ ] The wallpaper and desktop icons. The viewer shows plain dark grey there.
- [ ] A window faded as a whole (one opacity for all of it) arrives solid. Windows leaves that fading out of its picture.
- [ ] Cursor position and shape. The mouse pointer isn't sent at all yet.
- [ ] Windows on other virtual desktops. Capture works on a window cloaked by its own program; one cloaked by Windows is untested.
- [ ] A cache of tiles seen before (switching browser tabs, blinking carets). Sideways scrolling.
- [ ] Two monitors, and monitors at different scales. Untested.
- [ ] A window that asks not to be captured should come through black. Untested.
- [ ] Use the "which part changed" list on Windows build 26100 and later.
- [ ] The lock screen and UAC prompts need a service. Not planned yet.
