# Shellpane for Windows

The Windows version of Shellpane: a file manager for people who live in SSH. Up to six panes, this PC on one side and
your servers on the other. It runs Windows' own OpenSSH (`C:\Windows\System32\OpenSSH\ssh.exe`), so your
`%USERPROFILE%\.ssh\config`, keys, the OpenSSH agent service (and agents that use its pipe, such as 1Password's),
jump hosts and `known_hosts` work exactly as they do in a terminal.

It lives in the same repository as the Mac app and shares its database schema (`../db/`) and its backup format, so a
servers file exported on a Mac imports on Windows and the other way round.

## Download

Every push to the `windows` branch builds a ready-to-run zip on a Windows machine:
**Actions › Windows app › the latest run › Artifacts › Shellpane-windows-x64**. Unzip it anywhere and run
`Shellpane.exe`. Nothing to install: the .NET runtime is inside the exe.

Windows isn't familiar with the app yet, so SmartScreen may say "Windows protected your PC" the first time:
click **More info › Run anyway**.

Needs Windows 10 (1809 or later) or Windows 11 with the **OpenSSH Client**, which is on by default on recent
versions (Settings › System › Optional features › OpenSSH Client). Shellpane uses another `ssh.exe` if you set
`SHELLPANE_SSH` to its path, or finds one on `PATH` (Git for Windows) when the built-in one is missing.

## What it does

- **Your ssh, not a copy of it.** `Include`, `Match`, `ProxyJump`, `IdentityFile`, the agent and passphrase keys
  behave as in a terminal. Passwords, passphrases and "trust this server?" questions come up as Shellpane dialogs
  (through a small helper, `shellpane-askpass.exe`, that ssh runs).
- **An organised sidebar.** This PC (home, desktop, documents, drives), favourite folders on this PC or a server,
  saved servers with their own colour and icon in groups, the hosts in your SSH config, and saved syncs.
- **Up to six panes**, each with tabs. Split with Ctrl+\ (right) or Ctrl+Shift+\ (below), or pick a layout in
  View › Layout; drag the dividers to resize.
- **Keyboard first.** Space or Insert marks files, F5 copies to the other pane, F6 moves, F4 edits on the server,
  F2 renames, F7 makes a folder, F8 or Delete deletes, `/` filters, Ctrl+L types a path. F1 lists them all.
- **Find (Ctrl+F)** by name or pattern (`*.log`) in a folder and everything below it, on this PC or a server. The
  results stay in the pane, so you can open, copy, move, rename or delete them there; Esc goes back.
- **Tabs with favourites.** Right-click a tab (or click ★ on the tab bar) to add its folder to Favorite Folders, or
  to open any favourite folder in that tab; plus new, duplicate and close other tabs.
- **Network shares.** Mapped drives and `\\server\share` connections in the sidebar with their status, including
  remembered ones that aren't connected right now (click to reconnect). Map Network Drive (with a drive letter or
  none, reconnect at sign-in, another username if the server needs one) and Disconnect from the same place.
  SSHFS-Win drives show up here too.
- **Drag and drop** between panes (Shift to move), or from Explorer into any pane to upload.
- **Transfers** you can pause and stop, with a question when a file is already there (replace, skip, keep both,
  replace if newer, for one or for all), folder dates kept, bandwidth limits in Settings.
- **Edit server files in your own editor**: F4 downloads the file, opens it, and uploads it each time you save,
  unless someone changed it on the server meanwhile.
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
