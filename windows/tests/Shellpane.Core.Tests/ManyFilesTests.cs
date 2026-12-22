using System.Diagnostics;
using Shellpane.Core.Sftp;
using Shellpane.Core.Transfer;
using Xunit;

namespace Shellpane.Core.Tests;

/// <summary>
/// A real SFTP server wherever there is one, Windows included: Git for Windows brings OpenSSH's sftp-server along (GitHub's
/// Windows machines have it too). It names C:\x as /c/x.
/// </summary>
public sealed class AnyServerFixture : IAsyncLifetime
{
    static readonly string GitServer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "usr", "lib", "ssh", "sftp-server.exe");

    public static string? Server => OperatingSystem.IsWindows() ? (File.Exists(GitServer) ? GitServer : null) : Helpers.SftpServer;

    public static string OnServer(string path) => !OperatingSystem.IsWindows() ? path : "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/');

    public SftpClient? Client { get; private set; }
    public RemoteOps Ops => new(Client!, "test-server");

    public async Task InitializeAsync()
    {
        if (Server == null) return;
        if (OperatingSystem.IsWindows())
        {
            var bin = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(GitServer)!, "..", "..", "bin"));
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            if (!path.Contains(bin)) Environment.SetEnvironmentVariable("PATH", path + ";" + bin);  // its msys-2.0.dll
        }
        Client = new SftpClient(new ProcessTransport(Server, ["-e"]));
        await Client.ConnectAsync();
    }

    public Task DisposeAsync()
    {
        Client?.Close();
        return Task.CompletedTask;
    }
}

public sealed class FactWithAnyServer : FactAttribute
{
    public FactWithAnyServer() { if (AnyServerFixture.Server == null) Skip = "no sftp-server on this machine"; }
}

/// <summary>The paths that ask for several things at once: long listings, whole trees, big files.</summary>
public class ManyFilesTests(AnyServerFixture f) : IClassFixture<AnyServerFixture>
{
    static async Task<FileEntry> EntryAsync(IFileSystemOps ops, string path) =>
        (await ops.ListAsync(ops.Parent(path))).Single(e => e.Name == ops.LastComponent(path));

    [FactWithAnyServer]
    public async Task ALongListingArrivesWholeAndOnce()
    {
        var dir = Helpers.TempDir();
        var names = Enumerable.Range(0, 1500).Select(i => $"file {i:0000}.txt").ToList();
        foreach (var n in names) File.WriteAllText(Path.Combine(dir, n), "");
        var listed = await f.Client!.ListAsync(AnyServerFixture.OnServer(dir));
        Assert.Equal(names, listed.Select(e => e.Name).Order(StringComparer.Ordinal));
        // Several folders at once on one connection, an empty one among them.
        var empty = Directory.CreateDirectory(Path.Combine(dir, "empty")).FullName;
        var both = await Task.WhenAll(f.Client.ListAsync(AnyServerFixture.OnServer(dir)), f.Client.ListAsync(AnyServerFixture.OnServer(empty)));
        Assert.Equal([1501, 0], both.Select(b => b.Count));
        await Assert.ThrowsAsync<SftpStatusException>(() => f.Client.ListAsync(AnyServerFixture.OnServer(dir) + "/nope"));
    }

    [FactWithAnyServer]
    public async Task AClosedConnectionCountsAsClosedStraightAway()
    {
        // Whatever comes next has to see that it needs a new connection, not wait for the server's side to end.
        for (var i = 0; i < 5; i++)
        {
            var client = new SftpClient(new ProcessTransport(AnyServerFixture.Server!, []));
            await client.ConnectAsync();
            Assert.False(client.IsClosed);
            client.Close();
            Assert.True(client.IsClosed);
        }
    }

    [FactWithAnyServer]
    public async Task ABigFileComesBackTheSame()
    {
        var dir = Helpers.TempDir();
        var bytes = new byte[9_000_123];
        new Random(7).NextBytes(bytes);
        var original = Path.Combine(dir, "original");
        File.WriteAllBytes(original, bytes);
        ulong last = 0;
        var grew = true;
        await f.Client!.UploadAsync(original, AnyServerFixture.OnServer(dir) + "/up", (done, _) => { grew &= done >= last; last = done; });
        Assert.Equal((ulong)bytes.Length, last);
        await f.Client.DownloadAsync(AnyServerFixture.OnServer(dir) + "/up", Path.Combine(dir, "down"));
        Assert.True(grew);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(dir, "down")));
    }

    [FactWithAnyServer]
    public async Task AStoppedDownloadLeavesNothingBehind()
    {
        var dir = Helpers.TempDir();
        File.WriteAllBytes(Path.Combine(dir, "big"), new byte[6_000_000]);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Client!.DownloadAsync(AnyServerFixture.OnServer(dir) + "/big",
            Path.Combine(dir, "copy"), (done, _) => { if (done > 1_000_000) stop.Cancel(); }, null, stop.Token));
        Assert.Equal(["big"], Directory.GetFileSystemEntries(dir).Select(Path.GetFileName));
        Assert.Single(await f.Client!.ListAsync(AnyServerFixture.OnServer(dir)));  // the connection still works
    }

    [FactWithAnyServer]
    public async Task DeletingATreeOnAServerTakesAllOfIt()
    {
        var dir = Helpers.TempDir();
        for (var i = 0; i < 120; i++)
        {
            var sub = Directory.CreateDirectory(Path.Combine(dir, "tree", $"d{i % 6}", $"e{i % 3}")).FullName;
            File.WriteAllText(Path.Combine(sub, $"f{i}"), "x");
        }
        File.WriteAllText(Path.Combine(dir, "beside"), "stays");
        await Tree.DeleteAsync(AnyServerFixture.OnServer(dir) + "/tree", f.Ops);
        Assert.Equal(["beside"], Directory.GetFileSystemEntries(dir).Select(Path.GetFileName));
    }

    /// <summary>Folders inside folders used to be removed parents first, which fails while they still have something in them.</summary>
    [FactWithAnyServer]
    public async Task MovingNestedFoldersOffAServerLeavesNoEmptyFoldersThere()
    {
        var dir = Helpers.TempDir();
        Directory.CreateDirectory(Path.Combine(dir, "proj", "a", "b", "c"));
        Directory.CreateDirectory(Path.Combine(dir, "proj", "d"));
        File.WriteAllText(Path.Combine(dir, "proj", "a", "b", "c", "deep.txt"), "deep");
        File.WriteAllText(Path.Combine(dir, "proj", "top.txt"), "top");
        var to = Helpers.TempDir();
        var batch = new TransferBatch(TransferMode.Move, [await EntryAsync(f.Ops, AnyServerFixture.OnServer(dir) + "/proj")], f.Ops, LocalOps.Shared, to,
                                      _ => Task.FromResult(new ConflictDecision(ConflictChoice.Stop, false)));
        await batch.RunAsync();
        Assert.Equal(BatchState.Done, batch.Snapshot.State);
        Assert.Empty(batch.Snapshot.Failures);
        Assert.Equal("deep", File.ReadAllText(Path.Combine(to, "proj", "a", "b", "c", "deep.txt")));
        Assert.True(Directory.Exists(Path.Combine(to, "proj", "d")));
        Assert.Empty(Directory.GetFileSystemEntries(dir));
    }

    [Fact]
    public async Task DeletingALinkedFolderLeavesWhatItPointsTo()
    {
        var outside = Helpers.TempDir();
        File.WriteAllText(Path.Combine(outside, "precious.txt"), "keep me");
        var dir = Helpers.TempDir();
        var tree = Directory.CreateDirectory(Path.Combine(dir, "tree", "inner")).FullName;
        var link = Path.Combine(tree, "link");
        if (OperatingSystem.IsWindows())
        {
            // A junction: unlike a symbolic link, anyone may make one.
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"") { UseShellExecute = false, RedirectStandardOutput = true })!;
            await p.WaitForExitAsync();
        }
        else Directory.CreateSymbolicLink(link, outside);
        Assert.True(File.Exists(Path.Combine(link, "precious.txt")));
        await Tree.DeleteAsync(Path.Combine(dir, "tree"), LocalOps.Shared);
        Assert.False(Directory.Exists(Path.Combine(dir, "tree")));
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(outside, "precious.txt")));
    }
}
