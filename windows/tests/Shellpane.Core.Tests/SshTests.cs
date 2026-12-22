using Shellpane.Core.Ssh;
using Xunit;

namespace Shellpane.Core.Tests;

public class SshTargetTests
{
    [Theory]
    [InlineData("host", "host", null, null)]
    [InlineData("deploy@web1", "web1", "deploy", null)]
    [InlineData("deploy@web1:2222", "web1", "deploy", 2222)]
    [InlineData("web1:2222", "web1", null, 2222)]
    [InlineData("[::1]:2222", "::1", null, 2222)]
    [InlineData("sftp://me@example.com:2200/var/www", "example.com", "me", 2200)]
    [InlineData("  ssh://example.com  ", "example.com", null, null)]
    public void ParsesWhatPeopleType(string input, string host, string? user, int? port)
    {
        var t = SshTarget.Parse(input);
        Assert.NotNull(t);
        Assert.Equal(host, t!.Host);
        Assert.Equal(user, t.User);
        Assert.Equal(port, t.Port);
    }

    [Theory]
    [InlineData("-oProxyCommand=calc.exe")]
    [InlineData("-x@host")]
    [InlineData("host:70000")]
    [InlineData("two words")]
    [InlineData("")]
    public void RefusesWhatSshWouldMisread(string input) => Assert.Null(SshTarget.Parse(input));

    [Fact]
    public void SftpArgumentsEndWithTheHostAfterDoubleDash()
    {
        var args = SshCommand.SftpArguments(new SshTarget("web", 2222, "deploy", @"C:\keys\id"));
        Assert.Equal(["-s", "--", "web", "sftp"], args.TakeLast(4));
        Assert.Contains("-T", args);
        Assert.Contains("-a", args);
        Assert.Equal("2222", args[args.IndexOf("-p") + 1]);
        Assert.Equal("deploy", args[args.IndexOf("-l") + 1]);
        Assert.Equal(@"C:\keys\id", args[args.IndexOf("-i") + 1]);
        Assert.Contains("-oIdentitiesOnly=yes", args);
    }

    [Fact]
    public void ShellArgumentsQuoteThePath()
    {
        var args = SshCommand.ShellArguments(new SshTarget("web"), "/srv/it's here");
        Assert.Equal("cd '/srv/it'\\''s here' && exec $SHELL -l", args[^1]);
        Assert.Equal("-t", args[0]);
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("two words", "\"two words\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\dir with space\", "\"C:\\dir with space\\\\\"")]
    [InlineData("", "\"\"")]
    public void WindowsQuotingRoundTripsThroughTheCRuntimeRules(string arg, string quoted) =>
        Assert.Equal(quoted, SshCommand.WindowsQuote(arg));
}

public class SshConfigTests
{
    [Fact]
    public void ListsConcreteHostsAndFollowsIncludes()
    {
        var dir = Directory.CreateTempSubdirectory("shellpane-cfg").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "conf.d"));
            File.WriteAllText(Path.Combine(dir, "config"), """
                # comment
                Host web1 web2
                  HostName 10.0.0.1
                Host *.internal !bad
                Include conf.d/*.conf
                Host=db "quoted host"
                Host web1
                """);
            File.WriteAllText(Path.Combine(dir, "conf.d", "a.conf"), "Host fromA\n");
            File.WriteAllText(Path.Combine(dir, "conf.d", "b.conf"), "Host fromB\nInclude config\n");
            Assert.Equal(["web1", "web2", "fromA", "fromB", "db", "quoted host"], SshConfig.Hosts(Path.Combine(dir, "config")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AMissingConfigHasNoHosts() => Assert.Empty(SshConfig.Hosts(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "config")));

    [Fact]
    public void ReadsSshDashGOutput()
    {
        var r = SshConfig.ParseResolved("hostname 10.0.0.4\r\nuser deploy\r\nport 2222\r\nidentityfile ~/.ssh/id_ed25519\r\nproxyjump bastion\r\n");
        Assert.Equal("deploy@10.0.0.4:2222 via bastion", r.Summary);
        Assert.Equal(["~/.ssh/id_ed25519"], r.IdentityFiles);
        Assert.Null(SshConfig.ParseResolved("hostname h\nuser u\nport 22\nproxyjump none\n").ProxyJump);
    }
}

public class SshFailureTests
{
    [Theory]
    [InlineData("@@@ WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED! @@@\nHost key verification failed.", SshFailureKind.HostKeyChanged)]
    [InlineData("Host key verification failed.", SshFailureKind.HostKeyNotTrusted)]
    [InlineData("ssh: Could not resolve hostname nope: No such host is known.", SshFailureKind.UnknownHost)]
    [InlineData("ssh: connect to host h port 22: Connection refused", SshFailureKind.Refused)]
    [InlineData("ssh: connect to host h port 22: Connection timed out", SshFailureKind.Timeout)]
    [InlineData("me@h: Permission denied (publickey,password).", SshFailureKind.AuthFailed)]
    [InlineData("subsystem request failed on channel 0", SshFailureKind.SftpUnavailable)]
    [InlineData("", SshFailureKind.Other)]
    public void ClassifiesWhatSshSays(string stderr, SshFailureKind kind) => Assert.Equal(kind, SshFailure.From(255, stderr, "h").Kind);

    [Fact]
    public void IgnoresKnownHostsNotes()
    {
        var f = SshFailure.From(255, "Warning: Permanently added '[127.0.0.1]:2222' (ED25519) to the list of known hosts.\n", "h");
        Assert.Equal("The connection to h closed (ssh exit code 255).", f.Message);
    }

    [Fact]
    public void KeepsTheRawTextAndUsesTheLastLineOtherwise()
    {
        var f = SshFailure.From(1, "debug noise\nsomething odd happened\n", "h");
        Assert.Equal("something odd happened", f.Message);
        Assert.Equal("debug noise\nsomething odd happened", f.Raw);
    }
}

public class AskpassTests
{
    [Theory]
    [InlineData("me@host's password:", "", AskpassKind.Secret)]
    [InlineData("Enter passphrase for key 'C:\\Users\\me/.ssh/id_ed25519':", "", AskpassKind.Secret)]
    [InlineData("Are you sure you want to continue connecting (yes/no/[fingerprint])?", "", AskpassKind.HostKey)]
    [InlineData("Allow use of key?", "confirm", AskpassKind.Confirm)]
    [InlineData("Confirm user presence for key", "none", AskpassKind.Notice)]
    public void KnowsWhatKindOfQuestion(string prompt, string hint, AskpassKind kind) =>
        Assert.Equal(kind, new AskpassRequest(prompt, hint).Kind);

    [Fact]
    public void FindsTheHostAndFingerprint()
    {
        var r = new AskpassRequest("The authenticity of host '[127.0.0.1]:2222 ([127.0.0.1]:2222)' can't be established.\nED25519 key fingerprint is SHA256:abc+/def=.\nAre you sure (yes/no/[fingerprint])?", "");
        Assert.Equal("SHA256:abc+/def=", r.Fingerprint);
        Assert.Equal("[127.0.0.1]:2222", AskpassRequest.HostName(r.Prompt));
    }

    [Fact]
    public async Task TheHelperRelaysThePromptAndPrintsTheAnswer()
    {
        AskpassRequest? seen = null;
        using var server = new AskpassServer(r => { seen = r; return Task.FromResult<string?>("s3cret"); });
        var (code, stdout) = await Helpers.RunHelper(server, "me@host's password:", token: "T1");
        Assert.Equal(0, code);
        Assert.Equal("s3cret\n", stdout);
        Assert.Equal("me@host's password:", seen?.Prompt);
        Assert.Equal("T1", seen?.Token);
    }

    [Fact]
    public async Task CancellingExitsWithOneAndPrintsNothing()
    {
        using var server = new AskpassServer(_ => Task.FromResult<string?>(null));
        var (code, stdout) = await Helpers.RunHelper(server, "password:");
        Assert.Equal(1, code);
        Assert.Equal("", stdout);
    }

    [Fact]
    public async Task ConfirmAnswersByExitCodeAlone()
    {
        using var server = new AskpassServer(_ => Task.FromResult<string?>("yes"));
        var (code, stdout) = await Helpers.RunHelper(server, "Allow?", hint: "confirm");
        Assert.Equal(0, code);
        Assert.Equal("", stdout);
    }

    [Fact]
    public void TheClientInTheLibrarySpeaksTheSameProtocol()
    {
        using var server = new AskpassServer(r => Task.FromResult<string?>(r.Prompt.ToUpperInvariant()));
        Assert.Equal("HELLO", AskpassClient.Ask(server.PipeName, new AskpassRequest("hello", "")));
    }
}
