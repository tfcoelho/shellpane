using Shellpane.Core.Sftp;
using Shellpane.Core.Transfer;
using Xunit;

namespace Shellpane.Core.Tests;

/// <summary>A real SFTP server on pipes: OpenSSH's sftp-server, run directly, serving this machine's disk.</summary>
public sealed class SftpFixture : IAsyncLifetime
{
    public SftpClient? Client { get; private set; }
    public string Root { get; } = Helpers.TempDir();

    public async Task InitializeAsync()
    {
        if (Helpers.SftpServer is not string server) return;
        Client = new SftpClient(new ProcessTransport(server, ["-e"]));
        await Client.ConnectAsync();
    }

    public Task DisposeAsync()
    {
        Client?.Close();
        try { Directory.Delete(Root, true); } catch { }
        return Task.CompletedTask;
    }
}

public class SftpTests : IClassFixture<SftpFixture>
{
    readonly SftpFixture _f;

    public SftpTests(SftpFixture f) => _f = f;

    string Dir()
    {
        var d = Path.Combine(_f.Root, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    [SkippableFactIfNoSftpServer]
    public async Task ListsStatsAndRealpaths()
    {
        var c = _f.Client!;
        var dir = Dir();
        File.WriteAllText(Path.Combine(dir, "a.txt"), "hello");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.CreateSymbolicLink(Path.Combine(dir, "link"), Path.Combine(dir, "sub"));
        var entries = (await c.ListAsync(dir)).OrderBy(e => e.Name).ToList();
        Assert.Equal(["a.txt", "link", "sub"], entries.Select(e => e.Name));
        Assert.Equal(5UL, entries[0].Attributes.Size);
        Assert.Equal(FileType.Symlink, entries[1].Attributes.FileType);
        Assert.True(entries[1].IsDirectory);
        Assert.True(entries[2].IsDirectory);
        Assert.Equal(dir, await c.RealpathAsync(dir + "/sub/.."));
        var st = await c.StatAsync(dir + "/a.txt");
        Assert.Equal(FileType.Regular, st.FileType);
    }

    [SkippableFactIfNoSftpServer]
    public async Task ErrorsSayWhatWentWrong()
    {
        var e = await Assert.ThrowsAsync<SftpStatusException>(() => _f.Client!.StatAsync(_f.Root + "/nope/x.txt"));
        Assert.Equal(StatusCode.NoSuchFile, e.Code);
        Assert.Equal("“x.txt” doesn't exist on the server.", e.Message);
    }

    [SkippableFactIfNoSftpServer]
    public async Task MkdirRenameRemove()
    {
        var c = _f.Client!;
        var dir = Dir();
        await c.MkdirAsync(dir + "/new");
        File.WriteAllText(Path.Combine(dir, "new", "f"), "x");
        await c.RenameAsync(dir + "/new/f", dir + "/new/g");
        Assert.True(File.Exists(Path.Combine(dir, "new", "g")));
        File.WriteAllText(Path.Combine(dir, "new", "h"), "y");
        await Assert.ThrowsAsync<SftpStatusException>(() => c.RenameAsync(dir + "/new/g", dir + "/new/h"));
        await c.PosixRenameAsync(dir + "/new/g", dir + "/new/h");
        Assert.Equal("x", File.ReadAllText(Path.Combine(dir, "new", "h")));
        await c.RemoveAsync(dir + "/new/h");
        await c.RmdirAsync(dir + "/new");
        Assert.False(Directory.Exists(Path.Combine(dir, "new")));
    }

    [SkippableFactIfNoSftpServer]
    public async Task DownloadsAndUploadsBigFilesIntactWithTheirDates()
    {
        var c = _f.Client!;
        var dir = Dir();
        var data = new byte[5 * 1024 * 1024 + 123];
        new Random(7).NextBytes(data);
        var src = Path.Combine(dir, "big.bin");
        File.WriteAllBytes(src, data);
        var when = new DateTime(2021, 5, 4, 3, 2, 1, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(src, when);

        var local = Path.Combine(dir, "down.bin");
        ulong last = 0;
        await c.DownloadAsync(src, local, (done, _) => last = done);
        Assert.Equal(data, File.ReadAllBytes(local));
        Assert.Equal((ulong)data.Length, last);
        Assert.Equal(when, File.GetLastWriteTimeUtc(local));
        Assert.Empty(Directory.GetFiles(dir, "*" + PartialFiles.Suffix));

        var up = dir + "/up.bin";
        await c.UploadAsync(local, up);
        Assert.Equal(data, File.ReadAllBytes(up));
        Assert.Equal(when, File.GetLastWriteTimeUtc(up));
    }

    [SkippableFactIfNoSftpServer]
    public async Task EmptyFilesTransferToo()
    {
        var c = _f.Client!;
        var dir = Dir();
        File.WriteAllBytes(Path.Combine(dir, "empty"), []);
        await c.DownloadAsync(dir + "/empty", Path.Combine(dir, "empty2"));
        Assert.Equal(0, new FileInfo(Path.Combine(dir, "empty2")).Length);
    }

    [SkippableFactIfNoSftpServer]
    public async Task AClosedConnectionFailsEveryRequest()
    {
        var c = new SftpClient(new ProcessTransport(Helpers.SftpServer!, []));
        await c.ConnectAsync();
        var closed = new TaskCompletionSource<string>();
        c.Closed += m => closed.TrySetResult(m);
        c.Close();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(c.IsClosed);
        await Assert.ThrowsAsync<SftpConnectionClosedException>(() => c.RealpathAsync("."));
    }

    [Fact]
    public async Task AProgramThatIsntAnSftpServerFailsTheHandshake()
    {
        var exe = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        string[] args = OperatingSystem.IsWindows() ? ["/c", "echo not sftp 1>&2"] : ["-c", "echo not sftp >&2"];
        var c = new SftpClient(new ProcessTransport(exe, args));
        var e = await Assert.ThrowsAsync<SftpConnectionClosedException>(() => c.ConnectAsync());
        Assert.Contains("not sftp", e.Message);
    }

    [Fact]
    public void PartialNamesStayUnder255Bytes()
    {
        Assert.Equal("a.txt.shellpane-part", PartialFiles.NameFor("a.txt"));
        var longName = new string('é', 200) + ".txt";
        var part = PartialFiles.NameFor(longName);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(part) <= 255);
        Assert.EndsWith(PartialFiles.Suffix, part);
        Assert.NotEqual(part, PartialFiles.NameFor(new string('é', 200) + ".txu"));
    }

    [Theory]
    [InlineData("/a/b", "/a")]
    [InlineData("/a", "/")]
    [InlineData("/", "/")]
    [InlineData("/a/b/", "/a")]
    public void RemoteParents(string path, string parent) => Assert.Equal(parent, RemotePath.Parent(path));

    [Theory]
    [InlineData("~", "/srv", "/home/me", false, "/home/me")]
    [InlineData("~/x/../y", "/srv", "/home/me", false, "/home/me/y")]
    [InlineData("logs", "/srv", "/home/me", false, "/srv/logs")]
    [InlineData("..", "/srv/a", "/home/me", false, "/srv")]
    [InlineData("web1:/etc", "/srv", "/home/me", true, "/etc")]
    [InlineData("me@web1:notes", "/srv", "/home/me", true, "/home/me/notes")]
    [InlineData("//etc///nginx/", "/", "/", false, "/etc/nginx")]
    public void ResolvesTypedPaths(string typed, string current, string home, bool hostPrefix, string expected) =>
        Assert.Equal(expected, RemotePath.Resolve(typed, current, home, hostPrefix));

    [Fact]
    public void PermissionStrings()
    {
        Assert.Equal("rwxr-xr-x", new FileAttributes { Permissions = 0x41ED }.PermissionString);
        Assert.Equal(FileType.Directory, new FileAttributes { Permissions = 0x41ED }.FileType);
        Assert.Equal("", new FileAttributes().PermissionString);
    }

    [Fact]
    public void NamesThatArentUtf8StillShow() =>
        Assert.Equal("caf\u00e9", RemoteName.Decode([0x63, 0x61, 0x66, 0xE9]));
}

/// <summary>Skipped where OpenSSH's sftp-server isn't installed (e.g. a Windows runner).</summary>
public sealed class SkippableFactIfNoSftpServerAttribute : FactAttribute
{
    public SkippableFactIfNoSftpServerAttribute()
    {
        if (Helpers.SftpServer == null) Skip = "OpenSSH sftp-server isn't installed here";
    }
}
