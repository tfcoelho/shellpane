using System.Text;

namespace Shellpane.Core.Ssh;

/// <summary>
/// Where to connect. Either a Host alias from ~/.ssh/config (ssh resolves everything else),
/// or a host with optional overrides. Overrides win over ssh_config, as on the command line.
/// </summary>
public sealed record SshTarget(string Host, int? Port = null, string? User = null, string? IdentityFile = null)
{
    /// <summary>
    /// Parses what people type: "host", "user@host", "user@host:2222", "host:2222", "[::1]:2222",
    /// "sftp://user@host:2222/path". Returns null for anything unsafe to hand to ssh.
    /// </summary>
    public static SshTarget? Parse(string input)
    {
        var s = input.Trim();
        var lower = s.ToLowerInvariant();
        if (lower.StartsWith("sftp://") || lower.StartsWith("ssh://"))
        {
            s = s[(s.IndexOf("://", StringComparison.Ordinal) + 3)..];
            var slash = s.IndexOf('/');
            if (slash >= 0) s = s[..slash];
        }
        string? user = null;
        var at = s.LastIndexOf('@');
        if (at >= 0)
        {
            user = Uri.UnescapeDataString(s[..at]);
            s = s[(at + 1)..];
        }
        int? port = null;
        if (s.StartsWith('[') && s.IndexOf(']') is var close and > 0)
        {
            var rest = s[(close + 1)..];
            if (rest.StartsWith(':')) port = int.TryParse(rest[1..], out var p) ? p : null;
            s = s[1..close];
        }
        else if (s.Count(c => c == ':') == 1)
        {
            var colon = s.IndexOf(':');
            port = int.TryParse(s[(colon + 1)..], out var p) ? p : null;
            s = s[..colon];
        }
        if (!IsSafeHost(s) || (user != null && !IsSafeUser(user))) return null;
        if (port is int pp && (pp < 1 || pp > 65535)) return null;
        return new SshTarget(s, port, string.IsNullOrEmpty(user) ? null : user);
    }

    /// <summary>No option injection ("-oProxyCommand=…"), no whitespace or control characters.</summary>
    public static bool IsSafeHost(string host) =>
        host.Length > 0 && !host.StartsWith('-') && host.Length <= 255 && host.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c));

    public static bool IsSafeUser(string user) =>
        !user.StartsWith('-') && user.Length <= 255 && user.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c));

    public string DisplayName => User is null ? Host : $"{User}@{Host}";
}

public static class SshCommand
{
    /// <summary>
    /// The ssh that ships with Windows (C:\Windows\System32\OpenSSH\ssh.exe), as Terminal would run it.
    /// SHELLPANE_SSH overrides it; otherwise the first ssh on PATH (Git for Windows, MSYS2) is the fallback.
    /// </summary>
    public static string Executable { get; set; } = FindSsh();

    static string FindSsh()
    {
        var overridePath = Environment.GetEnvironmentVariable("SHELLPANE_SSH");
        if (!string.IsNullOrEmpty(overridePath)) return overridePath;
        if (OperatingSystem.IsWindows())
        {
            var windir = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
            // A 32-bit process sees System32 redirected; Sysnative reaches the real one.
            foreach (var sub in new[] { "System32", "Sysnative" })
            {
                var p = Path.Combine(windir, sub, "OpenSSH", "ssh.exe");
                if (File.Exists(p)) return p;
            }
            return FindOnPath("ssh.exe") ?? "ssh.exe";
        }
        return File.Exists("/usr/bin/ssh") ? "/usr/bin/ssh" : FindOnPath("ssh") ?? "ssh";
    }

    public static string? FindOnPath(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim('"'), name);
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    static List<string> Common(SshTarget target, string? configFile)
    {
        var args = new List<string>();
        if (configFile != null) args.AddRange(["-F", configFile]);
        if (target.Port is int port) args.AddRange(["-p", port.ToString()]);
        if (target.User is string user) args.AddRange(["-l", user]);
        if (target.IdentityFile is string key) args.AddRange(["-i", key, "-oIdentitiesOnly=yes"]);
        return args;
    }

    /// <summary>Arguments for <c>ssh … -s -- host sftp</c>.</summary>
    public static List<string> SftpArguments(SshTarget target, string? configFile = null, IEnumerable<string>? extraOptions = null)
    {
        var args = new List<string>
        {
            "-T",                              // no TTY: prompts go through askpass
            "-x", "-a",                        // no X11, no agent forwarding to the server
            "-oClearAllForwardings=yes",       // a file browser never needs the user's port forwards
            "-oPermitLocalCommand=no",
            "-oServerAliveInterval=15",
            "-oServerAliveCountMax=3",
            "-oConnectTimeout=20",
        };
        args.AddRange(Common(target, configFile));
        if (extraOptions != null) args.AddRange(extraOptions);
        args.AddRange(["-s", "--", target.Host, "sftp"]);
        return args;
    }

    /// <summary>"Try it in a terminal": the same login as Shellpane's, verbose, running `exit` instead of the file session.</summary>
    public static List<string> DiagnosticArguments(SshTarget target, string? configFile = null, IEnumerable<string>? extraOptions = null)
    {
        var args = new List<string> { "-v", "-oConnectTimeout=20" };
        args.AddRange(Common(target, configFile));
        if (extraOptions != null) args.AddRange(extraOptions);
        args.AddRange(["--", target.Host, "exit"]);
        return args;
    }

    /// <summary>
    /// Arguments for an interactive shell on the server, starting in <paramref name="path"/>. The remote command has no
    /// double quotes, so it survives Windows Terminal's and the C runtime's command-line parsing unchanged.
    /// </summary>
    public static List<string> ShellArguments(SshTarget target, string path, string? configFile = null, bool interactive = true,
                                              string then = "exec $SHELL -l")
    {
        var args = new List<string> { interactive ? "-t" : "-T" };
        args.AddRange(Common(target, configFile));
        args.AddRange(["--", target.Host, "cd " + ShellQuote(path) + " && " + then]);
        return args;
    }

    /// <summary>Single-quotes a string for a POSIX shell: it's then taken literally, whatever it contains.</summary>
    public static string ShellQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    /// <summary>
    /// Quotes one argument the way the Microsoft C runtime (and so ssh.exe, cmd's children, PowerShell's natives) splits a
    /// command line: wrap in double quotes when needed, double the backslashes before a quote, escape the quote.
    /// </summary>
    public static string WindowsQuote(string arg)
    {
        if (arg.Length > 0 && arg.All(c => !char.IsWhiteSpace(c) && c != '"')) return arg;
        var sb = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') { sb.Append('\\', backslashes * 2 + 1).Append('"'); backslashes = 0; continue; }
            sb.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        sb.Append('\\', backslashes * 2).Append('"');
        return sb.ToString();
    }

    /// <summary>A whole command line someone can paste into PowerShell or cmd.</summary>
    public static string CommandLine(string executable, IEnumerable<string> args)
    {
        var exe = executable.Contains(' ') ? "& " + WindowsQuote(executable) : executable;
        return string.Join(' ', new[] { OperatingSystem.IsWindows() ? exe : ShellQuote(executable) }
            .Concat(args.Select(a => OperatingSystem.IsWindows() ? WindowsQuote(a) : ShellQuote(a))));
    }
}
