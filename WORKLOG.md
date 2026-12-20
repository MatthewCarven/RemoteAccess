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
