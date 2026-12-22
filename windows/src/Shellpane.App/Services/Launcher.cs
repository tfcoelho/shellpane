using System.Diagnostics;
using Shellpane.Core.Ssh;

namespace Shellpane.App.Services;

/// <summary>Opens files in other apps, and terminals at a folder.</summary>
public static class Launcher
{
    /// <summary>Opens a file with <paramref name="editor"/> if set (a path to an .exe), else with Windows' default app.</summary>
    public static void Open(string path, string? editor = null)
    {
        if (!string.IsNullOrWhiteSpace(editor))
        {
            var info = new ProcessStartInfo(editor) { UseShellExecute = false };
            info.ArgumentList.Add(path);
            Process.Start(info);
            return;
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    /// <summary>Shows a file or folder in Explorer.</summary>
    public static void Reveal(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            info.ArgumentList.Add(Directory.Exists(path) ? path : "/select," + path);
            Process.Start(info);
        }
        else
        {
            Process.Start(new ProcessStartInfo(Directory.Exists(path) ? path : Path.GetDirectoryName(path)!) { UseShellExecute = true });
        }
    }

    public enum Terminal { WindowsTerminal, PowerShell, CommandPrompt }

    public static string Title(Terminal t) => t switch
    {
        Terminal.WindowsTerminal => "Windows Terminal",
        Terminal.PowerShell => "PowerShell",
        _ => "Command Prompt",
    };

    /// <summary>The ones this PC has: PowerShell and Command Prompt come with Windows.</summary>
    public static IEnumerable<Terminal> Installed => Enum.GetValues<Terminal>().Where(t => t != Terminal.WindowsTerminal || WindowsTerminalPath() != null);

    public static Terminal Parse(string? s) => Enum.TryParse<Terminal>(s, out var t) ? t : Terminal.WindowsTerminal;

    /// <summary>Windows Terminal is an app execution alias in %LOCALAPPDATA%\Microsoft\WindowsApps.</summary>
    public static string? WindowsTerminalPath()
    {
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
        return File.Exists(alias) ? alias : SshCommand.FindOnPath("wt.exe");
    }

    /// <summary>A terminal in a folder on this PC.</summary>
    public static void OpenLocalTerminal(string folder, Terminal terminal)
    {
        if (folder.Length == 0) folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (terminal == Terminal.WindowsTerminal && WindowsTerminalPath() is string wt)
        {
            var info = new ProcessStartInfo(wt) { UseShellExecute = false };
            info.ArgumentList.Add("-d");
            info.ArgumentList.Add(folder);
            Process.Start(info);
            return;
        }
        var exe = terminal == Terminal.CommandPrompt ? "cmd.exe" : "powershell.exe";
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = folder });
    }

    /// <summary>An interactive ssh session on the server, starting in <paramref name="path"/>.</summary>
    public static void OpenRemoteTerminal(SshTarget target, string path, string? configFile, Terminal terminal, string title)
    {
        var args = SshCommand.ShellArguments(target, path, configFile);
        var ssh = SshCommand.Executable;
        if (terminal == Terminal.WindowsTerminal && WindowsTerminalPath() is string wt)
        {
            var info = new ProcessStartInfo(wt) { UseShellExecute = false };
            foreach (var a in new[] { "new-tab", "--title", title, "--" }) info.ArgumentList.Add(a);
            // wt reads ";" as "next command", even inside an argument: escape it.
            info.ArgumentList.Add(ssh);
            foreach (var a in args) info.ArgumentList.Add(a.Replace(";", "\\;"));
            Process.Start(info);
            return;
        }
        // ssh.exe in its own console window: Windows opens one for a console program started with the shell.
        var start = new ProcessStartInfo(ssh) { UseShellExecute = true, Arguments = string.Join(' ', args.Select(SshCommand.WindowsQuote)) };
        Process.Start(start);
    }
}
