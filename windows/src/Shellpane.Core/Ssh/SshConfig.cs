using System.Diagnostics;

namespace Shellpane.Core.Ssh;

/// <summary>
/// Reads Host aliases out of ~/.ssh/config (following Include), and asks ssh itself what an alias resolves to.
/// We never interpret the rest of the config: ssh does that when it connects.
/// </summary>
public static class SshConfig
{
    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>%USERPROFILE%\.ssh\config, the file Windows' OpenSSH reads.</summary>
    public static string DefaultPath => Path.Combine(Home, ".ssh", "config");

    /// <summary>Concrete Host aliases, in file order, without wildcard or negated patterns.</summary>
    public static List<string> Hosts(string? path = null)
    {
        path ??= DefaultPath;
        var seen = new HashSet<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        Collect(path, Path.GetDirectoryName(path) ?? ".", seen, visited, result, 0);
        return result;
    }

    static void Collect(string path, string sshDir, HashSet<string> seen, HashSet<string> visited, List<string> result, int depth)
    {
        string key;
        try { key = Path.GetFullPath(path); } catch { return; }
        if (depth >= 16 || visited.Contains(key)) return;
        string text;
        try { text = File.ReadAllText(path); } catch { return; }
        visited.Add(key);
        foreach (var line in text.Split('\n'))
        {
            if (ParseLine(line.TrimEnd('\r')) is not var (keyword, args)) continue;
            switch (keyword)
            {
                case "host":
                    foreach (var pattern in args)
                    {
                        if (pattern.IndexOfAny(['*', '?', '!']) >= 0 || !seen.Add(pattern)) continue;
                        result.Add(pattern);
                    }
                    break;
                case "include":
                    foreach (var arg in args)
                        foreach (var file in ExpandInclude(arg, sshDir))
                            Collect(file, sshDir, seen, visited, result, depth + 1);
                    break;
            }
        }
    }

    /// <summary>"Keyword arg1 arg2", "Keyword=arg", quoted args. Returns a lowercased keyword.</summary>
    internal static (string, List<string>)? ParseLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('#')) return null;
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        var hasToken = false;
        foreach (var ch in trimmed)
        {
            if (ch == '"') { quoted = !quoted; hasToken = true; continue; }
            if (!quoted && (ch == ' ' || ch == '\t' || (ch == '=' && tokens.Count == 0)))
            {
                if (hasToken) { tokens.Add(current.ToString()); current.Clear(); hasToken = false; }
                continue;
            }
            current.Append(ch);
            hasToken = true;
        }
        if (hasToken) tokens.Add(current.ToString());
        if (tokens.Count == 0) return null;
        return (tokens[0].ToLowerInvariant(), tokens.Skip(1).ToList());
    }

    internal static List<string> ExpandInclude(string pattern, string sshDir)
    {
        var path = pattern;
        if (path.StartsWith("~/") || path.StartsWith("~\\")) path = Path.Combine(Home, path[2..]);
        else if (!Path.IsPathRooted(path)) path = Path.Combine(sshDir, path);
        path = path.Replace('/', Path.DirectorySeparatorChar);
        var dir = Path.GetDirectoryName(path);
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) return [];
        try
        {
            if (name.IndexOfAny(['*', '?']) < 0) return File.Exists(path) ? [path] : [];
            if (dir.IndexOfAny(['*', '?']) >= 0) return [];  // wildcards in folder names: rare, not followed
            return Directory.GetFiles(dir, name).OrderBy(p => p, StringComparer.Ordinal).ToList();
        }
        catch { return []; }
    }

    /// <summary>What ssh will actually use for an alias: <c>ssh -G alias</c>.</summary>
    public sealed record Resolved(string Hostname, string User, int Port, IReadOnlyList<string> IdentityFiles, string? ProxyJump)
    {
        /// <summary>Where ssh really goes: deploy@10.0.0.4:22 via bastion.</summary>
        public string Summary => $"{User}@{Hostname}:{Port}" + (ProxyJump is null ? "" : $" via {ProxyJump}");
    }

    public static async Task<Resolved?> ResolveAsync(string alias, string? configFile = null)
    {
        if (!SshTarget.IsSafeHost(alias)) return null;
        var info = new ProcessStartInfo(SshCommand.Executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        if (configFile != null) { info.ArgumentList.Add("-F"); info.ArgumentList.Add(configFile); }
        foreach (var a in new[] { "-G", "--", alias }) info.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(info)!;
            var output = await p.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await p.WaitForExitAsync().ConfigureAwait(false);
            return p.ExitCode == 0 ? ParseResolved(output) : null;
        }
        catch { return null; }
    }

    internal static Resolved ParseResolved(string text)
    {
        string hostname = "", user = "";
        var port = 22;
        var keys = new List<string>();
        string? jump = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var space = line.IndexOf(' ');
            if (space < 0) continue;
            var (k, v) = (line[..space], line[(space + 1)..]);
            switch (k)
            {
                case "hostname": hostname = v; break;
                case "user": user = v; break;
                case "port": port = int.TryParse(v, out var p) ? p : 22; break;
                case "identityfile": keys.Add(v); break;
                case "proxyjump": jump = v == "none" ? null : v; break;
            }
        }
        return new Resolved(hostname, user, port, keys, jump);
    }
}
