# TODO

## Matthew's

- [x] `git init` here (done 2026-12-20).
- [x] Use the desktop with the real viewer (`cra-view --on user@computer`). "Seems to work well" (Matthew, 2026-12-30).
- [x] A licence: MIT (Matthew, 2026-12-30).
- [ ] Delete the empty `ClaudeVNC` folder next door. Something still had it open on 2026-12-20, probably this Claude session.
- [x] Try the shared console by hand (done 2026-12-20, in Windows Terminal Preview): typing, Ctrl+\, Ctrl+], and Claude typing.
- [ ] Drag a watch tab wider while something is in it. Not mentioned in the hand test.
- [x] First try of the windows half on a real desktop (2026-12-30). It works. The taskbar was pale and maximised windows sat
  8 pixels too high; both fixed. Still to look for:
  - coloured borders around windows on the real screen (Windows said it turned them off; unseen so far)
  - menus and tooltips appearing in the viewer
  - Chrome, video and anything drawn by the graphics card
  - how hard the CPU works with a normal pile of windows open
- [x] A name without "Claude" in it: published as RemoteAccess (2026-12-30). The code says `Cra` throughout.

## Where this is going

- [ ] **Console tunnels to any Windows machine**, not just the desktop (Matthew, 2026-12-20). Until our own encryption exists, a
  machine needs its SSH server turned on.

## Next, in order

1. [x] **Consoles on the desktop** (2026-12-22). `cra` is at `cra\cra.exe` in the home folder there, and a scheduled task
   "cra shared consoles" starts its server in Matthew's session. Commands and two real watch tabs work over real SSH.
   - [x] Start it at logon (Matthew, 2026-12-23). The trigger is set, but no real logon has fired it yet: check that the server
     is newer than the next logon there.
   - [ ] Matthew to try a watch tab on the desktop's console in real Terminal.
   - [ ] Updating it means closing its consoles, as here. Rename the running file aside, and pick up the new one at the next start?
   - [ ] A `cra` command to copy itself to another computer and check the copy, instead of my scp and hash by hand.
2. [x] **Windows from the desktop** (2026-12-30), through a relay over SSH. Its task is "cra shared windows".
   - [x] A 4K desktop shrunk to fit a laptop is hard to read. Actual size, with the view following the mouse (2026-12-30).
   - [ ] Matthew to try it by hand: is the edge wide enough, and the speed right? `Fit.Pull` in `View.cs` has both numbers.
   - [ ] Follow the typing too, when the caret leaves the part on show. Remember the choice for next time.
   - [ ] Reconnect by itself after the network drops.
   - [ ] It takes 4 s to connect. Most of that is starting the host.
3. [x] **Mouse and keyboard** for the windows half (2026-12-30). Windows are raised, moved, resized and closed as usual, with them.
   - [x] Full screen, in which the Windows key and Alt+Tab go to the other computer (2026-12-30).
   - [x] First try by hand found the picture standing still at actual size, with a window beside the part on show. Fixed.
   - [ ] Matthew to try it again. Untested: two monitors, and what Windows+L does while the viewer fills the screen.
   - [x] Copy and paste between the two computers: plain text (2026-12-30).
   - [ ] Matthew to try copy and paste by hand. Ctrl+V there with a real program was not tested, only the parts of it.
   - [ ] Copy pictures and files. Perhaps a way to send private text on purpose, such as a password.
   - [ ] Say so in the viewer when Windows refuses the input (lock screen, UAC, administrator windows).
4. [ ] **Separate windows**: each remote window as a real window on the viewer's desktop, with its own taskbar preview.
   - [x] First version (2026-12-30): `cra-view --separate`, or the title bar's menu. Passes its automatic checks.
   - [x] `OrdersCheck` on Matthew's desktop, with the real mouse and focus (2026-12-30). It found one fault and led to another; both fixed.
   - [ ] Now and then (3 of about 30 starts) the first turn of the wheel right after that test starts reaches no window. Never seen with a
     later one, nor in 250 turns made to provoke it. Reason unknown.
   - [x] The new `cra-host.exe` is on the desktop (2026-12-31), the one from before beside it as `cra-host.old.exe`. It answers over
     SSH in this mode, in one window, and to the viewer from before.
   - [ ] Delete `cra-host.old.exe` there once Matthew is happy with the new one.
   - [x] First try by hand, over SSH (2026-12-31): "works well".
   - [ ] Not known to have been tried one by one: taskbar previews, menus, dialogs, dragging, Start, a browser, a game or video.
   - [ ] Resize from here. The far window's own edges are mostly outside its picture, so there is almost nothing to take hold of.
   - [ ] Win+arrows and dragging to an edge here should fit the window to half of *this* screen.
   - [ ] Smoother moves: a dragged window follows the far one, so it lags by a round trip. The host could say when the mouse is on
     a title bar, and the viewer move the window itself.
   - [ ] A far desktop smaller than this screen limits where a dragged window can go.
   - [ ] Windows that are always on top there aren't here. Far menus stay open when you go to a program of this computer.
   - [ ] Dragging something from one far window to another. The order of the windows there may not be the one here.
   - [ ] Store apps may show a plain icon. Two monitors here, or at different scales: untested.
5. [ ] **Hidden windows cost less**: capture covered windows less often, and let the viewer say what it is showing.
6. [ ] **Video**: a lossy codec for tiles that change many times a second. Check its patent position first.
7. [ ] **Our own encryption and pairing**, for machines without SSH. TLS with each end's key pinned at pairing.

## Smaller: consoles

- [ ] Join consoles that are already open in other tabs. Possible on paper, untested.
- [ ] Run `cra` from an installed copy. An open console locks the build output, so every rebuild means closing it.
- [ ] A command to stop the server. For now, close its window.

## Smaller: windows

- [x] The wallpaper and desktop icons (2026-12-30).
  - [ ] Untested: Show Desktop (Win+D), wallpaper slide shows, animated wallpapers, and Windows 24H2, which rebuilt that window.
- [ ] Shadows around windows, and the blur behind a see-through taskbar. Windows draws both on the screen, not in the window.
- [ ] Pointers that programs draw themselves show as an arrow. The other person's mouse moves aren't shown.
- [ ] Windows on other virtual desktops. Capture works on a window cloaked by its own program; one cloaked by Windows is untested.
- [ ] A cache of tiles seen before (switching browser tabs, blinking carets). Sideways scrolling.
- [ ] Two monitors, and monitors at different scales. Untested.
- [ ] A window that asks not to be captured should come through black. Untested.
- [ ] Use the "which part changed" list on Windows build 26100 and later.
- [ ] The lock screen and UAC prompts need a service. Not planned yet.
