using Shellpane.Core.Sftp;
using Shellpane.Core.Transfer;
using Xunit;

namespace Shellpane.Core.Tests;

public class TransferTests : IClassFixture<SftpFixture>
{
    readonly SftpFixture _f;
    public TransferTests(SftpFixture f) => _f = f;

    static readonly LocalOps Local = LocalOps.Shared;

    static string Tree(string root, params (string Path, string Text)[] files)
    {
        foreach (var (p, text) in files)
        {
            var full = Path.Combine(root, p.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        return root;
    }

    static async Task<FileEntry> EntryAsync(IFileSystemOps ops, string path)
    {
        var list = await ops.ListAsync(ops.Parent(path));
        return list.Single(e => e.Path == path || e.Name == ops.LastComponent(path));
    }

    static Task<ConflictDecision> Answer(ConflictChoice c, bool all = false) => Task.FromResult(new ConflictDecision(c, all));

    [Fact]
    public async Task CopiesAFolderTreeLocally()
    {
        var src = Tree(Helpers.TempDir(), ("proj/a.txt", "A"), ("proj/sub/b.txt", "B"), ("proj/empty/.keep", ""));
        var dst = Helpers.TempDir();
        var progress = new List<BatchProgress>();
        var batch = new TransferBatch(TransferMode.Copy, [await EntryAsync(Local, Path.Combine(src, "proj"))], Local, Local, dst,
                                      _ => Answer(ConflictChoice.Stop), p => { lock (progress) progress.Add(p); });
        await batch.RunAsync();
        Assert.Equal(BatchState.Done, batch.Snapshot.State);
        Assert.Equal("B", File.ReadAllText(Path.Combine(dst, "proj", "sub", "b.txt")));
        Assert.True(File.Exists(Path.Combine(dst, "proj", "empty", ".keep")));
        Assert.Equal(3, batch.Snapshot.FilesTotal);
        Assert.Equal(3, batch.Snapshot.FilesDone);
        Assert.Contains(progress, p => p.State == BatchState.Running);
    }

    [Fact]
    public async Task ConflictsAskOnceWithApplyToAll()
    {
        var src = Tree(Helpers.TempDir(), ("a.txt", "new a"), ("b.txt", "new b"), ("c.txt", "new c"));
        var dst = Tree(Helpers.TempDir(), ("a.txt", "old a"), ("b.txt", "old b"), ("c.txt", "old c"));
        var asked = 0;
        var entries = (await Local.ListAsync(src)).OrderBy(e => e.Name).ToList();
        var batch = new TransferBatch(TransferMode.Copy, entries, Local, Local, dst,
                                      _ => { Interlocked.Increment(ref asked); return Answer(ConflictChoice.Skip, all: true); });
        await batch.RunAsync();
        Assert.Equal(1, asked);
        Assert.Equal(3, batch.Snapshot.Skipped);
        Assert.Equal("old b", File.ReadAllText(Path.Combine(dst, "b.txt")));
    }

    [Fact]
    public async Task KeepBothPicksAFreeName()
    {
        var src = Tree(Helpers.TempDir(), ("report.pdf", "new"));
        var dst = Tree(Helpers.TempDir(), ("report.pdf", "old"), ("report 2.pdf", "older"));
        var batch = new TransferBatch(TransferMode.Copy, await Local.ListAsync(src), Local, Local, dst, _ => Answer(ConflictChoice.KeepBoth));
        await batch.RunAsync();
        Assert.Equal("new", File.ReadAllText(Path.Combine(dst, "report 3.pdf")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(dst, "report.pdf")));
    }

    [Fact]
    public async Task ReplaceOverwritesAndStopCancels()
    {
        var src = Tree(Helpers.TempDir(), ("a.txt", "new"));
        var dst = Tree(Helpers.TempDir(), ("a.txt", "old"));
        var replace = new TransferBatch(TransferMode.Copy, await Local.ListAsync(src), Local, Local, dst, _ => Answer(ConflictChoice.Replace));
        await replace.RunAsync();
        Assert.Equal("new", File.ReadAllText(Path.Combine(dst, "a.txt")));

        File.WriteAllText(Path.Combine(dst, "a.txt"), "old");
        var stop = new TransferBatch(TransferMode.Copy, await Local.ListAsync(src), Local, Local, dst, _ => Answer(ConflictChoice.Stop));
        await stop.RunAsync();
        Assert.Equal(BatchState.Cancelled, stop.Snapshot.State);
        Assert.Equal("old", File.ReadAllText(Path.Combine(dst, "a.txt")));
    }

    [Fact]
    public async Task AFolderCantGoIntoItself()
    {
        var root = Tree(Helpers.TempDir(), ("p/x.txt", "x"));
        var batch = new TransferBatch(TransferMode.Copy, [await EntryAsync(Local, Path.Combine(root, "p"))], Local, Local,
                                      Path.Combine(root, "p"), _ => Answer(ConflictChoice.Stop));
        await batch.RunAsync();
        Assert.Equal(BatchState.Failed, batch.Snapshot.State);
        Assert.Contains("into itself", batch.Snapshot.FailureMessage);
    }

    [Fact]
    public async Task AMoveOnOneDiskIsARename()
    {
        var root = Tree(Helpers.TempDir(), ("from/f.txt", "f"));
        Directory.CreateDirectory(Path.Combine(root, "to"));
        var batch = new TransferBatch(TransferMode.Move, [await EntryAsync(Local, Path.Combine(root, "from", "f.txt"))], Local, Local,
                                      Path.Combine(root, "to"), _ => Answer(ConflictChoice.Stop));
        await batch.RunAsync();
        Assert.Equal(BatchState.Done, batch.Snapshot.State);
        Assert.True(File.Exists(Path.Combine(root, "to", "f.txt")));
        Assert.False(File.Exists(Path.Combine(root, "from", "f.txt")));
    }

    [Fact]
    public async Task PauseHoldsFilesUntilResume()
    {
        var src = Tree(Helpers.TempDir(), ("a.txt", "a"), ("b.txt", "b"));
        var dst = Helpers.TempDir();
        var batch = new TransferBatch(TransferMode.Copy, await Local.ListAsync(src), Local, Local, dst, _ => Answer(ConflictChoice.Stop));
        batch.Pause();
        var run = batch.RunAsync();
        await Task.Delay(300);
        Assert.False(run.IsCompleted);
        Assert.Empty(Directory.GetFiles(dst));
        batch.Resume();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, Directory.GetFiles(dst).Length);
    }

    [Fact]
    public async Task CancellingStopsTheBatch()
    {
        var src = Tree(Helpers.TempDir(), ("a.txt", "a"));
        var batch = new TransferBatch(TransferMode.Copy, await Local.ListAsync(src), Local, Local, Helpers.TempDir(), _ => Answer(ConflictChoice.Stop));
        batch.Pause();
        using var cts = new CancellationTokenSource();
        var run = batch.RunAsync(cts.Token);
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(BatchState.Cancelled, batch.Snapshot.State);
    }

    [SkippableFactIfNoSftpServer]
    public async Task UploadsAndDownloadsWholeFoldersThroughSftp()
    {
        var remote = new RemoteOps(_f.Client!, "test");
        var src = Tree(Helpers.TempDir(), ("site/index.html", "<h1>"), ("site/css/a.css", "body{}"));
        var serverDir = Helpers.TempDir();
        var up = new TransferBatch(TransferMode.Copy, [await EntryAsync(Local, Path.Combine(src, "site"))], Local, remote, serverDir,
                                   _ => Answer(ConflictChoice.Stop));
        await up.RunAsync();
        Assert.Equal(BatchState.Done, up.Snapshot.State);
        Assert.Equal("body{}", File.ReadAllText(Path.Combine(serverDir, "site", "css", "a.css")));

        var back = Helpers.TempDir();
        var down = new TransferBatch(TransferMode.Copy, [await EntryAsync(remote, serverDir + "/site")], remote, Local, back,
                                     _ => Answer(ConflictChoice.Stop));
        await down.RunAsync();
        Assert.Equal("<h1>", File.ReadAllText(Path.Combine(back, "site", "index.html")));
    }

    [Fact]
    public async Task UniqueNames()
    {
        var taken = new HashSet<string> { "a.txt", "a 2.txt", ".bashrc", "folder" };
        Assert.Equal("a 3.txt", await FileNames.UniqueNameAsync("a.txt", n => Task.FromResult(taken.Contains(n))));
        Assert.Equal(".bashrc 2", await FileNames.UniqueNameAsync(".bashrc", n => Task.FromResult(taken.Contains(n))));
        Assert.Equal("folder 2", await FileNames.UniqueNameAsync("folder", n => Task.FromResult(taken.Contains(n))));
        Assert.Equal("new", await FileNames.UniqueNameAsync("new", n => Task.FromResult(taken.Contains(n))));
    }

    [Fact]
    public void NameValidation()
    {
        Assert.NotNull(FileNames.ValidationError(" "));
        Assert.NotNull(FileNames.ValidationError(".."));
        Assert.NotNull(FileNames.ValidationError("a/b"));
        Assert.Null(FileNames.ValidationError("fine name.txt"));
    }

    [Fact]
    public async Task BandwidthLimitSlowsTransfers()
    {
        var limiter = new BandwidthLimiter();
        limiter.SetLimit(100_000);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 5; i++) await limiter.TakeAsync(50_000);  // 250 KB at 100 KB/s, 100 KB burst
        Assert.InRange(sw.Elapsed.TotalSeconds, 1.2, 3.0);
    }
}

public class SyncTests
{
    static readonly LocalOps Local = LocalOps.Shared;

    static void Write(string root, string rel, string text, DateTime? when = null)
    {
        var p = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        if (when is DateTime w) File.SetLastWriteTimeUtc(p, w);
    }

    static readonly DateTime Old = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), New = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task PlansAddsUpdatesAndConflictsThenDoesThem()
    {
        var l = Helpers.TempDir();
        var r = Helpers.TempDir();
        Write(l, "new.txt", "n", Old);
        Write(l, "changed.txt", "left", New);
        Write(r, "changed.txt", "right", Old);
        Write(l, "same.txt", "s", Old);
        Write(r, "same.txt", "s", Old);
        Write(l, "older-here.txt", "l", Old);
        Write(r, "older-here.txt", "r", New);
        Write(l, "dir/inner.txt", "i", Old);
        Write(l, ".hidden", "h", Old);
        Write(l, "skip.log", "x", Old);
        var options = new SyncOptions { Excludes = ["*.log"] };
        var plan = await SyncEngine.CompareAsync(Local, l, Local, r, options);
        Assert.Equal(2, plan.Adds);         // new.txt, dir/inner.txt
        Assert.Equal(1, plan.Updates);      // changed.txt
        Assert.Equal(1, plan.Conflicts);    // older-here.txt
        Assert.Equal(1, plan.Same);
        Assert.DoesNotContain(plan.Items, i => i.RelativePath is ".hidden" or "skip.log");

        var result = await SyncEngine.ExecuteAsync(plan, Local, l, Local, r);
        Assert.Empty(result.Failures);
        Assert.Equal("left", File.ReadAllText(Path.Combine(r, "changed.txt")));
        Assert.Equal("i", File.ReadAllText(Path.Combine(r, "dir", "inner.txt")));
        Assert.Equal("r", File.ReadAllText(Path.Combine(r, "older-here.txt")));
        Assert.False(File.Exists(Path.Combine(r, ".hidden")));
    }

    [Fact]
    public async Task DeletesOrphansOnlyWhenAsked()
    {
        var l = Helpers.TempDir();
        var r = Helpers.TempDir();
        Write(r, "orphan/x.txt", "x");
        var keep = await SyncEngine.CompareAsync(Local, l, Local, r, new SyncOptions());
        Assert.False(keep.HasChanges);
        var plan = await SyncEngine.CompareAsync(Local, l, Local, r, new SyncOptions { DeleteOrphans = true });
        Assert.Equal(1, plan.Deletes);
        await SyncEngine.ExecuteAsync(plan, Local, l, Local, r);
        Assert.False(Directory.Exists(Path.Combine(r, "orphan")));
    }

    [Fact]
    public async Task TwoWayCopiesTheNewerSideAndRefusesDeletes()
    {
        var l = Helpers.TempDir();
        var r = Helpers.TempDir();
        Write(l, "a.txt", "left new", New);
        Write(r, "a.txt", "right old", Old);
        Write(l, "b.txt", "left old", Old);
        Write(r, "b.txt", "right new", New);
        var plan = await SyncEngine.CompareAsync(Local, l, Local, r, new SyncOptions { Direction = SyncDirection.Both });
        await SyncEngine.ExecuteAsync(plan, Local, l, Local, r);
        Assert.Equal("left new", File.ReadAllText(Path.Combine(r, "a.txt")));
        Assert.Equal("right new", File.ReadAllText(Path.Combine(l, "b.txt")));
        await Assert.ThrowsAsync<SyncException>(() =>
            SyncEngine.CompareAsync(Local, l, Local, r, new SyncOptions { Direction = SyncDirection.Both, DeleteOrphans = true }));
    }

    [Fact]
    public async Task SkipEmptyFoldersDropsFolderOnlyCreations()
    {
        var l = Helpers.TempDir();
        Directory.CreateDirectory(Path.Combine(l, "empty", "deeper"));
        Write(l, "full/f.txt", "f");
        var plan = await SyncEngine.CompareAsync(Local, l, Local, Helpers.TempDir(), new SyncOptions { SkipEmptyFolders = true });
        Assert.Equal(["full", "full/f.txt"], plan.Items.Select(i => i.RelativePath).OrderBy(x => x));
    }

    [Theory]
    [InlineData("*.log", "a.log", true)]
    [InlineData("*.log", "dir/a.log", true)]
    [InlineData("node_modules", "node_modules", true)]
    [InlineData("cache/*", "cache/x/y", true)]
    [InlineData("?.txt", "ab.txt", false)]
    [InlineData("[ab].txt", "b.txt", true)]
    [InlineData("[!ab].txt", "b.txt", false)]
    public void GlobsMatchLikeFnmatch(string pattern, string text, bool match) => Assert.Equal(match, Glob.Match(pattern, text));

    [Fact]
    public void UnicodeSpellingsCountAsTheSameName() =>
        Assert.Equal(SyncEngine.Key("cafe\u0301"), SyncEngine.Key("caf\u00e9"));
}
