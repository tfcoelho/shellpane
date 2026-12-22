using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Shellpane.Core.Sftp;
using Shellpane.Core.Ssh;
using Shellpane.Core.Storage;
using Xunit;

namespace Shellpane.Core.Tests;

/// <summary>
/// A throwaway sshd on localhost with its own host key and a passphrase-protected client key, so a real ssh goes through
/// the real askpass helper: the first-time host key question, then the passphrase. Linux/macOS only (needs sshd).
/// </summary>
public sealed class SshdFixture : IAsyncLifetime
{
    public string Dir { get; } = Helpers.TempDir();
    public int Port { get; private set; }
    public string ConfigFile => Path.Combine(Dir, "ssh_config");
    public string Key => Path.Combine(Dir, "id_ed25519");
    public const string Passphrase = "correct horse";
    Process? _sshd;

    public static bool Available => File.Exists("/usr/sbin/sshd") && File.Exists("/usr/bin/ssh-keygen") && !OperatingSystem.IsWindows();

    public async Task InitializeAsync()
    {
        if (!Available) return;
        Run("/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", Path.Combine(Dir, "host_key"));
        Run("/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", Passphrase, "-f", Key);
        File.Copy(Key + ".pub", Path.Combine(Dir, "authorized_keys"));
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        Port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        File.WriteAllText(Path.Combine(Dir, "sshd_config"), $"""
            Port {Port}
            ListenAddress 127.0.0.1
            HostKey {Dir}/host_key
            AuthorizedKeysFile {Dir}/authorized_keys
            PasswordAuthentication no
            KbdInteractiveAuthentication no
            PubkeyAuthentication yes
            StrictModes no
            UsePAM no
            PidFile {Dir}/sshd.pid
            Subsystem sftp {Helpers.SftpServer}
            """);
        File.WriteAllText(ConfigFile, $"""
            Host testbox
              HostName 127.0.0.1
              Port {Port}
              User {Environment.UserName}
              IdentityFile {Key}
              IdentitiesOnly yes
              UserKnownHostsFile {Dir}/known_hosts
              StrictHostKeyChecking ask
            """);
        Directory.CreateDirectory("/run/sshd");
        _sshd = Process.Start(new ProcessStartInfo("/usr/sbin/sshd", ["-D", "-e", "-f", Path.Combine(Dir, "sshd_config")])
                              { RedirectStandardError = true, UseShellExecute = false });
        for (var i = 0; i < 50; i++)
        {
            try { using var c = new TcpClient(); await c.ConnectAsync(IPAddress.Loopback, Port); return; }
            catch { await Task.Delay(100); }
        }
    }

    static void Run(string exe, params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false })!;
        p.WaitForExit();
    }

    public Task DisposeAsync()
    {
        try { _sshd?.Kill(); } catch { }
        try { Directory.Delete(Dir, true); } catch { }
        return Task.CompletedTask;
    }
}

public sealed class FactIfSshdAttribute : FactAttribute
{
    public FactIfSshdAttribute()
    {
        if (!SshdFixture.Available || Helpers.SftpServer == null) Skip = "needs a local sshd";
    }
}

public class EndToEndTests : IClassFixture<SshdFixture>
{
    readonly SshdFixture _f;
    public EndToEndTests(SshdFixture f) => _f = f;

    /// <summary>The helper as ssh runs it: an executable script calling the built helper with dotnet.</summary>
    string HelperScript()
    {
        var script = Path.Combine(_f.Dir, "askpass.sh");
        File.WriteAllText(script, $"#!/bin/sh\nexec dotnet '{Helpers.HelperPath}' \"$@\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    [FactIfSshd]
    public async Task ConnectsThroughSshAnsweringTheHostKeyAndPassphraseViaAskpass()
    {
        var asked = new List<AskpassRequest>();
        var store = new MemorySecretStore();
        var ctx = new CredentialContext("ref1", "Test box", store);
        using var askpass = new AskpassServer(r =>
        {
            lock (asked) asked.Add(r);
            if (ctx.Decide(r) is CredentialContext.Decision.Answer a) return Task.FromResult<string?>(a.Secret);
            if (r.Kind == AskpassKind.Secret) ctx.RememberAfterSuccess(SshdFixture.Passphrase);
            return Task.FromResult<string?>(r.Kind == AskpassKind.HostKey ? "yes" : r.Kind == AskpassKind.Secret ? SshdFixture.Passphrase : null);
        });
        var client = await SshConnection.OpenAsync(new SshTarget("testbox"), askpass, HelperScript(), token: "tok", configFile: _f.ConfigFile);
        try
        {
            ctx.ConnectionSucceeded();
            Assert.Equal(AskpassKind.HostKey, asked[0].Kind);
            Assert.NotNull(asked[0].Fingerprint);
            Assert.Contains(asked, r => r.Kind == AskpassKind.Secret && r.Prompt.Contains("passphrase"));
            Assert.All(asked, r => Assert.Equal("tok", r.Token));
            Assert.Equal(SshdFixture.Passphrase, store.Get("ref1"));
            var home = await client.RealpathAsync(".");
            Assert.StartsWith("/", home);
            Assert.NotEmpty(await client.ListAsync(_f.Dir));
        }
        finally { client.Close(); }

        // The second time: the host is known and the saved passphrase is used without asking anyone.
        asked.Clear();
        var ctx2 = new CredentialContext("ref1", "Test box", store);
        using var askpass2 = new AskpassServer(r =>
        {
            lock (asked) asked.Add(r);
            return Task.FromResult(ctx2.Decide(r) is CredentialContext.Decision.Answer a ? a.Secret : null);
        });
        var again = await SshConnection.OpenAsync(new SshTarget("testbox"), askpass2, HelperScript(), configFile: _f.ConfigFile);
        again.Close();
        Assert.DoesNotContain(asked, r => r.Kind == AskpassKind.HostKey);
        Assert.False(ctx2.SavedSecretWasRejected);
    }

    [FactIfSshd]
    public async Task ARefusedLoginSaysWhyAndHowToTestIt()
    {
        using var askpass = new AskpassServer(r => Task.FromResult<string?>(r.Kind == AskpassKind.HostKey ? "yes" : "wrong passphrase"));
        var e = await Assert.ThrowsAsync<SshConnectException>(() =>
            SshConnection.OpenAsync(new SshTarget("testbox", User: "nobody-here"), askpass, HelperScript(), configFile: _f.ConfigFile));
        Assert.Equal(SshFailureKind.AuthFailed, e.Failure.Kind);
        Assert.Contains("-v", e.TestCommand);
        Assert.Contains("testbox", e.TestCommand);
    }

    [FactIfSshd]
    public async Task DecliningTheHostKeyStopsTheConnection()
    {
        File.Delete(Path.Combine(_f.Dir, "known_hosts"));
        using var askpass = new AskpassServer(r => Task.FromResult<string?>(r.Kind == AskpassKind.HostKey ? "no" : null));
        var e = await Assert.ThrowsAsync<SshConnectException>(() =>
            SshConnection.OpenAsync(new SshTarget("testbox"), askpass, HelperScript(), configFile: _f.ConfigFile));
        Assert.Equal(SshFailureKind.HostKeyNotTrusted, e.Failure.Kind);
    }

    [FactIfSshd]
    public async Task ResolvesAnAliasWithSshDashG()
    {
        var r = await SshConfig.ResolveAsync("testbox", _f.ConfigFile);
        Assert.Equal("127.0.0.1", r!.Hostname);
        Assert.Equal(_f.Port, r.Port);
    }
}
