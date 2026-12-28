<h1>
  <img src="Resources/AppIcon-1024.png" alt="Shellpane logo" height="56" align="absmiddle">
  Shellpane
</h1>

<p>
  <a href="https://github.com/tfcoelho/shellpane/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/tfcoelho/shellpane?include_prereleases&style=flat&color=4fd1b4"></a>
  <a href="LICENSE"><img alt="License MIT" src="https://img.shields.io/badge/License-MIT-c9a227?style=flat"></a>
  <img alt="macOS 14+" src="https://img.shields.io/badge/macOS-14%2B-informational?style=flat&logo=apple&logoColor=white">
  <img alt="Windows 10 and 11 (beta)" src="https://img.shields.io/badge/Windows-10%20%2B%2011%20beta-informational?style=flat&logo=data%3Aimage%2Fsvg%2Bxml%3Bbase64%2CPHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZpZXdCb3g9IjAgMCAyNCAyNCI%2BPHBhdGggZmlsbD0iI2ZmZiIgZD0iTTAgMGgxMS40djExLjRIMHpNMTIuNiAwSDI0djExLjRIMTIuNnpNMCAxMi42aDExLjRWMjRIMHpNMTIuNiAxMi42SDI0VjI0SDEyLjZ6Ii8%2BPC9zdmc%2B">
  <img alt="Swift 6" src="https://img.shields.io/badge/Swift-6.0-F05138?style=flat&logo=swift&logoColor=white">
  <img alt="Apple silicon and Intel" src="https://img.shields.io/badge/Apple%20silicon%20%2B%20Intel-supported-2ea44f?style=flat">
  <img alt="No analytics" src="https://img.shields.io/badge/Analytics-none-8a8a92?style=flat">
</p>

**The file manager for people who live in SSH, for Mac and Windows.** Up to six panes, your computer on one side and
your servers on the other. If `ssh yourserver` works in your terminal, it works in Shellpane: it runs your computer's
own ssh (`/usr/bin/ssh` on a Mac, the built-in OpenSSH on Windows), so your `~/.ssh/config`, keys, agent (1Password,
Secretive…), jump hosts and `known_hosts` just work.

https://github.com/user-attachments/assets/ffaac46b-b1fd-42e7-ad3a-ff965989ada8

**[Download for Mac](https://github.com/tfcoelho/shellpane/releases/latest/download/Shellpane.dmg)** (macOS 14 or
later, Apple silicon and Intel) · **[Download for Windows](https://github.com/tfcoelho/shellpane/releases/latest/download/Shellpane-windows-x64.zip)** (beta, Windows 10 and 11, 64-bit) ·
[Website](https://tfcoelho.github.io/shellpane/) · free and open source (MIT)

> **First launch on a Mac:** Shellpane isn't notarised by Apple yet, so macOS asks the first time. Click **Done**,
> then **System Settings › Privacy & Security › Open Anyway**. Once. Or build it yourself (below).
>
> **On Windows:** unzip the whole folder anywhere and run `Shellpane.exe`; nothing to install. The app isn't
> signed yet, so SmartScreen may say "Windows protected your PC": click **More info › Run anyway**. Once.

## What it does

- **Your ssh, not a copy of it.** `Include`, `Match`, `ProxyJump`, `IdentityFile`, agents and passphrase keys
  behave exactly as in Terminal. Opened from the Dock, it still reads `SSH_AUTH_SOCK` from your login shell.
- **An organised sidebar.** Servers with their own icon and colour, in groups; favourite folders, on your Mac
  or on a server; your Finder Favorites and tags.
- **Arrange it your way.** One window, up to six panes. Split with ⌘\ or ⇧⌘\, or drag a pane by its path bar to any
  edge, like VS Code. Transfer dims the app and leaves lit the panes that can take the files: click one or press its number.
- **Keyboard first.** Space marks files, F5 copies to the other pane, F6 moves, F4 edits on the server, `/`
  filters, ⌘F finds names in the folder and every folder below it (on a server too, with `*` and `?`), → and ←
  open folders in place, ⌘L types a path, ⌘+ and ⌘- make files bigger or smaller. Typing a name jumps to it,
  and Help › Keyboard Shortcuts (⌘/) lists every key.
- **Errors you can act on.** ssh's own words, plus a button that copies the same login as `ssh -v`.
- **Safe by default.** A changed host key is a hard stop. Passwords live in your Keychain.
- **Files the way you'd expect.** Cut, copy and paste (⌥⌘V moves), Duplicate even on a server, New File, a
  Permissions column, drag and drop in every view and onto the path bar's folders and tabs, an Up button in every
  pane, and a path bar whose "…" lists the folders it hides.
- **And the rest:** tabs, list, icon and column views, a transfer queue you can pause, folder sync with a
  preview, edit server files in your own editor, Open in Terminal (Terminal, iTerm, Ghostty, Warp).

No analytics, no tracking: Shellpane makes no network connections other than the SSH connections you open.

## Windows

**[Download for Windows](https://github.com/tfcoelho/shellpane/releases/latest/download/Shellpane-windows-x64.zip)** (beta). The same idea (Windows' own OpenSSH, your `~/.ssh/config`, keys
and agent) in an app that looks and works like File Explorer, with the commander keys as a switch. Built with .NET
and Avalonia in [`windows/`](windows/README.md), sharing this app's database schema and backup format, so a server
list exported on a Mac imports on Windows and the other way round. Needs 64-bit Windows 10 (1809 or later) or
Windows 11 with the OpenSSH Client, which recent versions have on by default.

## Build from source

Needs macOS 14+ and the Xcode Command Line Tools (`xcode-select --install`). No Xcode required.

```sh
swift run ShellpaneApp             # run it
scripts/bundle.sh                  # build/Shellpane.app (universal, ad-hoc signed)
scripts/make-dmg.sh                # build/Shellpane.dmg
scripts/test.sh                    # unit and integration tests
e2e/run.sh                         # end-to-end self-test against a throwaway local sshd
```

## Layout

| folder | what's there |
| --- | --- |
| `Sources/SFTPKit` | SFTP v3 client over a pipe |
| `Sources/SSHProcess` | runs `/usr/bin/ssh`, reads `ssh_config`, the askpass bridge |
| `Sources/TransferKit` | copy, move, sync, conflict handling, bandwidth limits |
| `Sources/ShellpaneCore` | SQLite storage (servers, groups, folders, log), Keychain |
| `Sources/ShellpaneUI`, `Sources/ShellpaneApp` | the app (AppKit panes, SwiftUI sheets) |
| `db/` | the database schema and migrations (embedded by `scripts/embed_migrations.py`) |
| `design/` | app icon and design tokens |
| `site/` | the website, published to GitHub Pages by `.github/workflows/pages.yml` |
| `video/` | the launch video, rendered with [Remotion](https://www.remotion.dev) from the real app |
| `windows/` | the Windows version (.NET and Avalonia); see its own README |

## Making a release

One release carries both apps. Pick the version (`0.4.0` below) and use it in both places.

1. **Version.** Set `<Version>` in `windows/Directory.Build.props` and push it.
2. **Mac:** `VERSION=0.4.0 scripts/bundle.sh && scripts/make-dmg.sh` → `build/Shellpane.dmg`.
   (Without `VERSION`, the app says 0.1.0.)
3. **Windows:** build it on a real Windows machine, where the workflow also checks that `Shellpane.exe` starts:
   ```sh
   gh workflow run windows.yml --ref main
   gh run watch
   gh run download <run-id> -n Shellpane-windows-x64 -D build/windows
   (cd build/windows && zip -qr ../Shellpane-windows-x64.zip .)
   ```
   Or, with the .NET 8 SDK: `cd windows && ./build.sh` → `windows/dist/Shellpane-windows-x64.zip` (not checked on Windows).
4. **Release:** `gh release create v0.4.0 build/Shellpane.dmg build/Shellpane-windows-x64.zip --title "Shellpane 0.4.0 beta" --draft`,
   write the notes, then publish it on GitHub.

Keep the two file names, `Shellpane.dmg` and `Shellpane-windows-x64.zip`: the website's and this README's Download
links always fetch them from the latest release.

## Contributing

Bugs and ideas: [Issues](https://github.com/tfcoelho/shellpane/issues). Pull requests are welcome;
please run `scripts/test.sh` and `e2e/run.sh` first.

## How it was made

Shellpane was built with [Claude](https://www.anthropic.com/claude), Anthropic's AI assistant, through
Claude Code: it wrote much of the code, the tests, the website and the launch video, from my direction,
review and testing.

## Licence

[MIT](LICENSE).
