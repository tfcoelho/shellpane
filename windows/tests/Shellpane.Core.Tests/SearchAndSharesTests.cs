using Shellpane.Core.Shares;
using Shellpane.Core.Transfer;
using Xunit;

namespace Shellpane.Core.Tests;

public class SearchTests : IClassFixture<SftpFixture>
{
    readonly SftpFixture _f;
    public SearchTests(SftpFixture f) => _f = f;

    static string Tree()
    {
        var root = Helpers.TempDir();
        foreach (var p in new[] { "report.pdf", "docs/Report 2024.pdf", "docs/old/report-draft.txt", "src/app.log", "src/deep/a/b/c/report.md", ".git/report" })
        {
            var full = Path.Combine(root, p.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "x");
        }
        Directory.CreateDirectory(Path.Combine(root, "reports"));
        return root;
    }

    static async Task<(List<SearchHit> Hits, SearchSummary Summary)> Find(IFileSystemOps ops, string root, SearchOptions o)
    {
        var hits = new List<SearchHit>();
        var summary = await FileSearch.RunAsync(ops, root, o, h => hits.AddRange(h));
        return (hits, summary);
    }

    [Fact]
    public async Task FindsByPartOfTheNameAtAnyDepthNearestFirst()
    {
        var root = Tree();
        var (hits, summary) = await Find(LocalOps.Shared, root, new SearchOptions { Query = "REPORT" });
        Assert.Equal(["report.pdf", "reports", "Report 2024.pdf", "report-draft.txt", "report.md"], hits.Select(h => h.Entry.Name));
        Assert.Equal(["", "", "docs", "docs/old", "src/deep/a/b/c"], hits.Select(h => h.RelativeFolder));
        Assert.False(summary.Truncated);
        Assert.Contains(hits, h => h.Entry.IsDirectory);
    }

    [Fact]
    public async Task PatternsHiddenFilesDepthAndLimits()
    {
        var root = Tree();
        Assert.Equal(["report.pdf", "Report 2024.pdf"], (await Find(LocalOps.Shared, root, new SearchOptions { Query = "*.pdf" })).Hits.Select(h => h.Entry.Name));
        Assert.Contains((await Find(LocalOps.Shared, root, new SearchOptions { Query = "report", IncludeHidden = true })).Hits, h => h.RelativeFolder == ".git");
        Assert.Equal(2, (await Find(LocalOps.Shared, root, new SearchOptions { Query = "report", MaxDepth = 0 })).Hits.Count);
        var (few, s) = await Find(LocalOps.Shared, root, new SearchOptions { Query = "report", MaxResults = 3 });
        Assert.Equal(3, few.Count);
        Assert.True(s.Truncated);
        Assert.Empty((await Find(LocalOps.Shared, root, new SearchOptions { Query = "   " })).Hits);
    }

    [Fact]
    public async Task CancellingStops()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FileSearch.RunAsync(LocalOps.Shared, Tree(), new SearchOptions { Query = "x" }, _ => { }, cancellation: cts.Token));
    }

    [SkippableFactIfNoSftpServer]
    public async Task SearchesAServerToo()
    {
        var root = Tree();
        var (hits, _) = await Find(new RemoteOps(_f.Client!, "t"), root, new SearchOptions { Query = "*.md" });
        Assert.Equal(root + "/src/deep/a/b/c/report.md", Assert.Single(hits).Entry.Path);
    }
}

public class SharesTests
{
    [Theory]
    [InlineData(@"\\nas\media", @"\\nas\media")]
    [InlineData(@"  \\nas\media\  ", @"\\nas\media")]
    [InlineData("//nas/media/films", @"\\nas\media\films")]
    [InlineData("smb://nas.local/backup", @"\\nas.local\backup")]
    [InlineData(@"\\sshfs\me@host", @"\\sshfs\me@host")]
    [InlineData(@"\\nas", null)]
    [InlineData(@"C:\folder", null)]
    [InlineData(@"\\nas\bad|name", null)]
    public void NormalizesWhatPeopleType(string typed, string? expected) => Assert.Equal(expected, NetworkShares.NormalizePath(typed));

    [Fact]
    public void NamesSharesTheWayExplorerDoes()
    {
        Assert.Equal("media on nas (Z:)", new NetworkShare("Z:", @"\\nas\media", true, true).Title);
        Assert.Equal(@"Z:\", new NetworkShare("Z:", @"\\nas\media", true, true).Root);
        Assert.Equal(@"\\nas\media\", new NetworkShare(null, @"\\nas\media", true, false).Root);
        Assert.True(new NetworkShare("S:", @"\\sshfs\me@host", true, false).IsSshfs);
    }

    [Fact]
    public void MapsAndDisconnects()
    {
        var shares = new MemoryNetworkShares();
        shares.Map("//nas/media", "Z:", persistent: true);
        Assert.DoesNotContain("Z:", shares.FreeLetters());
        Assert.Equal("Y:", shares.FreeLetters()[0]);
        var e = Assert.Throws<ShareException>(() => shares.Map(@"\\nas\other", "Z:", false));
        Assert.Contains("already in use", e.Message);
        shares.NeedingLogin.Add(@"\\nas\private");
        Assert.True(Assert.Throws<ShareException>(() => shares.Map(@"\\nas\private", "P:", false)).NeedsCredentials);
        shares.Map(@"\\nas\private", "P:", false, "me", "pw");
        shares.Busy.Add(@"\\nas\private");
        Assert.True(Assert.Throws<ShareException>(() => shares.Disconnect("P:")).FilesOpen);
        shares.Disconnect("P:", force: true);
        shares.Disconnect("Z:", forget: false);
        var remembered = Assert.Single(shares.List());
        Assert.False(remembered.IsConnected);
    }

    [Fact]
    public void ListingThisSystemsSharesDoesntThrow()
    {
        var shares = NetworkShares.ForThisSystem();
        _ = shares.List();
        Assert.NotEmpty(shares.FreeLetters());
    }
}
