namespace Shellpane.Core.Ssh;

public enum SshFailureKind
{
    AuthFailed, UnknownHost, Refused, Timeout, Unreachable,
    HostKeyChanged, HostKeyNotTrusted, SftpUnavailable, ProxyFailed, SshMissing, Other,
}

/// <summary>Turns ssh's exit status and stderr into something a person can act on. The raw text stays available behind "Details".</summary>
public sealed record SshFailure(SshFailureKind Kind, string Message, string Raw)
{
    public static SshFailure From(int status, string stderr, string host)
    {
        var raw = stderr.Trim();
        var lower = raw.ToLowerInvariant();
        SshFailure Make(SshFailureKind kind, string message) => new(kind, message, raw);

        // Order matters: a changed host key also prints "Host key verification failed".
        if (lower.Contains("remote host identification has changed"))
            return Make(SshFailureKind.HostKeyChanged, $"{host}'s identity has changed since you last connected. Someone may be intercepting the connection, or the server was reinstalled. Shellpane won't connect until you check.");
        if (lower.Contains("host key verification failed"))
            return Make(SshFailureKind.HostKeyNotTrusted, $"The connection was stopped because {host}'s identity wasn't confirmed.");
        if (lower.Contains("could not resolve hostname") || lower.Contains("nodename nor servname") || lower.Contains("no such host is known"))
            return Make(SshFailureKind.UnknownHost, $"Couldn't find a server called “{host}”. Check the address.");
        if (lower.Contains("connection refused"))
            return Make(SshFailureKind.Refused, $"{host} refused the connection. Check the port, and that SSH is running on the server.");
        if (lower.Contains("timed out"))
            return Make(SshFailureKind.Timeout, $"{host} didn't answer. It may be offline or behind a firewall.");
        if (lower.Contains("no route to host") || lower.Contains("network is unreachable"))
            return Make(SshFailureKind.Unreachable, $"There's no network route to {host}. Check your connection or VPN.");
        if (lower.Contains("permission denied") || lower.Contains("too many authentication failures"))
            return Make(SshFailureKind.AuthFailed, $"{host} didn't accept the login. Check the username, password or key.");
        if (lower.Contains("subsystem request failed"))
            return Make(SshFailureKind.SftpUnavailable, $"{host} accepts SSH logins but file transfer (SFTP) is turned off on the server.");
        if (lower.Contains("proxyjump") || lower.Contains("proxycommand") || lower.Contains("jump host"))
            return Make(SshFailureKind.ProxyFailed, $"Couldn't reach {host} through the jump host in your SSH config.");
        if (raw.Length == 0)
            return Make(SshFailureKind.Other, $"The connection to {host} closed unexpectedly (ssh exit code {status}).");
        // ssh's notes about known_hosts aren't the reason anything failed.
        var lines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                       .Where(l => !l.StartsWith("Warning: Permanently added", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (lines.Length == 0) return Make(SshFailureKind.Other, $"The connection to {host} closed (ssh exit code {status}).");
        return Make(SshFailureKind.Other, lines[^1]);
    }

    public static SshFailure Missing(string path) => new(SshFailureKind.SshMissing,
        "Shellpane couldn't find ssh.exe. Turn on Windows' OpenSSH Client (Settings › System › Optional features › OpenSSH Client), then try again.",
        $"Looked for {path}");
}

/// <summary>
/// A connection that never got going: what to tell the person, what ssh actually said, and a command
/// that tries the same login in a terminal with ssh's verbose output.
/// </summary>
public sealed class SshConnectException : Exception
{
    public SshConnectException(SshFailure failure, string testCommand) : base(failure.Message)
    {
        Failure = failure;
        TestCommand = testCommand;
    }

    public SshFailure Failure { get; }
    public string TestCommand { get; }
}
