using Shellpane.Core.Sftp;

namespace Shellpane.Core.Ssh;

/// <summary>Opens an SFTP session through the system's OpenSSH.</summary>
public static class SshConnection
{
    /// <summary>The askpass helper ships next to the app's executable.</summary>
    public static string? BundledAskpassHelper(string? directory = null)
    {
        directory ??= AppContext.BaseDirectory;
        foreach (var name in new[] { "shellpane-askpass.exe", "shellpane-askpass" })
        {
            var p = Path.Combine(directory, name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>
    /// Connects and does the SFTP handshake. Throws <see cref="SshConnectException"/> with ssh's raw output
    /// and a command to test the same login by hand.
    /// </summary>
    /// <param name="token">Tags this attempt's askpass prompts (see AskpassRequest.Token).</param>
    public static async Task<SftpClient> OpenAsync(SshTarget target, AskpassServer askpass, string helper, string? token = null,
                                                   string? configFile = null, IReadOnlyList<string>? extraOptions = null,
                                                   IDictionary<string, string?>? environment = null)
    {
        var host = target.Host;
        var env = askpass.Environment(helper, token);
        if (environment != null) foreach (var (k, v) in environment) env[k] = v;
        var exe = SshCommand.Executable;
        var testCommand = SshCommand.CommandLine(Path.GetFileName(exe) == "ssh.exe" ? "ssh" : exe,
                                                 SshCommand.DiagnosticArguments(target, configFile, extraOptions));
        if (Path.IsPathRooted(exe) && !File.Exists(exe))
            throw new SshConnectException(SshFailure.Missing(exe), testCommand);
        var transport = new ProcessTransport(exe, SshCommand.SftpArguments(target, configFile, extraOptions), env,
            describeExit: (status, stderr) => SshFailure.From(status, stderr, host).Message);
        var client = new SftpClient(transport);
        try
        {
            await client.ConnectAsync().ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new SshConnectException(SshFailure.Missing(exe), testCommand);
        }
        catch (Exception)
        {
            transport.Close();
            // Give the stderr reader a moment to collect ssh's last words.
            await Task.Delay(100).ConfigureAwait(false);
            var failure = SshFailure.From(255, transport.StderrText, host);
            throw new SshConnectException(failure, testCommand);
        }
        return client;
    }

    /// <summary>The failure behind a closed connection, with the raw ssh output for "Details".</summary>
    public static SshFailure FailureFor(SftpClient client, string host) => SshFailure.From(255, client.Transport.StderrText, host);
}
