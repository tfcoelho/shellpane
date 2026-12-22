# Shellpane for Windows

The Windows version of Shellpane: a file manager for people who live in SSH. Up to six panes, this PC on one side and
your servers on the other. It runs Windows' own OpenSSH (`C:\Windows\System32\OpenSSH\ssh.exe`), so your
`%USERPROFILE%\.ssh\config`, keys, the OpenSSH agent service (and agents that use its pipe, such as 1Password's),
jump hosts and `known_hosts` work exactly as they do in a terminal.

It lives in the same repository as the Mac app and shares its database schema (`../db/`) and its backup format, so a
servers file exported on a Mac imports on Windows and the other way round.

## Download

Every push to the `windows` branch builds a ready-to-run zip on a Windows machine:
**Actions › Windows app › the latest run › Artifacts › Shellpane-windows-x64**. Unzip the whole folder anywhere
and run the `Shellpane.exe` in it (it needs the files beside it). Nothing to install: the .NET runtime is one of them.
It isn't one big exe on purpose: antivirus reads an unsigned file whole before Windows may start it, which took 15 to
20 seconds.

Windows isn't familiar with the app yet, so SmartScreen may say "Windows protected your PC" the first time:
click **More info › Run anyway**.

Needs Windows 10 (1809 or later) or Windows 11 with the **OpenSSH Client**, which is on by default on recent
versions (Settings › System › Optional features › OpenSSH Client). Shellpane uses another `ssh.exe` if you set
`SHELLPANE_SSH` to its path, or finds one on `PATH` (Git for Windows) when the built-in one is missing.

## What it does

- **Your ssh, not a copy of it.** `Include`, `Match`, `ProxyJump`, `IdentityFile`, the agent and passphrase keys
  behave as in a terminal. Passwords, passphrases and "trust this server?" questions come up as Shellpane dialogs
  (through a small helper, `shellpane-askpass.exe`, that ssh runs).
- **Looks and works like File Explorer.** Windows' own icons for every file type, program, special folder and drive;
  Explorer's command bar, breadcrumb address bar and Search box; Name, Date modified, Type and Size columns;
  rename and New folder in place; Cut, Copy and Paste that work with Explorer too; Properties and Open with from
  Windows itself; deletes go to the Recycle Bin. Light and dark mode follow Windows.
- **Explorer's keys**: F2 rename, F5 refresh, Delete, Ctrl+Shift+N new folder, Ctrl+X/C/V, Alt+Enter properties,
  Backspace back, Alt+Up up, F3 or Ctrl+F search, F4 or Alt+D the address bar, F6 the other pane. Prefer a
  two-pane commander? Options › Keyboard switches to F5 copy, F6 move, F7 new folder, F8 delete and Space marks.
  F1 lists them all.
- **A navigation pane like Explorer's**: Home, Quick access (Desktop, Downloads, Documents, Pictures, Music,
  Videos), your Favorites (on this PC or a server), This PC and its drives, Network, then your saved servers in
  groups with their own colour and icon, the hosts in your SSH config, and saved syncs.
- **Up to six panes**, each with tabs. Split with Ctrl+\ (right) or Ctrl+Shift+\ (below), or pick a layout in
  View › Layout; drag the dividers to resize.
- **Search** (the box at the top right, or Ctrl+F) by name or pattern (`*.log`) in a folder and everything below it,
  on this PC or a server; on This PC it searches every drive in the PC. The results stay in the pane, so you can open,
  copy, move, rename or delete them there; Esc goes back.
- **Favorites.** Click ☆ at the end of the address bar (or press Ctrl+D) to add the folder you're in; it shows in the
  sidebar under Favorites and in the Favorites button at the top. Right-click a tab for the same, and to open any
  favorite folder in that tab; plus new, duplicate and close other tabs.
- **Network shares.** Mapped drives and `\\server\share` connections under Network with their status, including
  remembered ones that aren't connected right now (click to reconnect). Map network drive (with a drive letter or
  none, reconnect at sign-in, another username if the server needs one) and Disconnect from the same place.
  SSHFS-Win drives show up here too.
- **Drag and drop** between panes (as in Explorer: on the same drive it moves, elsewhere it copies; Shift moves,
  Ctrl copies), from Explorer into any pane to upload, and from a pane out to Explorer.
- **Transfers** you can pause and stop, with a question when a file is already there (replace, skip, keep both,
  replace if newer, for one or for all), folder dates kept, bandwidth limits in Options.
- **Edit server files in your own editor**: open one (or right-click › Edit) and Shellpane downloads it, opens it,
  and uploads it each time you save, unless someone changed it on the server meanwhile.
- **Folder sync** with a preview: compare, untick what you don't want, run; save it for next time.
- **Errors you can act on**: ssh's own words behind Details, and a button that copies the same login as `ssh -v`.
- **Safe by default.** A changed host key is a hard stop. Passwords live in Windows Credential Manager, local
  deletes go to the Recycle Bin, and server deletes ask first.
- Open in Terminal (Windows Terminal, PowerShell or Command Prompt), Get Info with permissions you can change on a
  server, an activity log, light and dark mode following Windows.

No analytics, no tracking: Shellpane makes no network connections other than the SSH connections you open.

### Not in this version yet

Compared with the Mac app: icon and column views (the list view only), the start page, Quick Look (F3 opens a
read-only copy in its default app instead), Finder tags, and dragging files out to Explorer.

## Build from source

Needs the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (`winget install Microsoft.DotNet.SDK.8`).

```powershell
dotnet run --project src\Shellpane.App     # run it
dotnet test                                 # unit, integration and UI tests
.\build.ps1                                 # dist\Shellpane-windows-x64.zip
```

From Linux or macOS, `./build.sh` cross-builds the same zip, and `dotnet test` also runs the end-to-end tests
against a throwaway local `sshd` (install `openssh-server`).

## Layout

| folder | what's there |
| --- | --- |
| `src/Shellpane.Core` | SFTP v3 client over ssh's pipes, running `ssh.exe`, `ssh_config` hosts, the askpass bridge (a named pipe), copy, move, sync, conflicts, bandwidth limits, SQLite storage, Credential Manager |
| `src/Shellpane.Askpass` | `shellpane-askpass.exe`, the helper ssh runs to ask for passwords |
| `src/Shellpane.App` | the app ([Avalonia](https://avaloniaui.net/)) |
| `tests/` | xUnit tests for the core and headless UI tests |
| `build.ps1`, `build.sh` | make the release zip |

The app stores its data in `%APPDATA%\Shellpane\shellpane.sqlite` (set `SHELLPANE_DATA_DIR` to use another folder),
and reads `SHELLPANE_SSH_CONFIG` as an alternative `ssh_config` for development.
