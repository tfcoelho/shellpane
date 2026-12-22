using System.Text;
using Shellpane.Core.Ssh;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;
using Xunit;

namespace Shellpane.Core.Tests;

public class StorageTests
{
    static Database Db() => new(":memory:");

    [Fact]
    public void MigratesToTheSameSchemaVersionAsTheMacApp()
    {
        using var db = Db();
        var sqlFiles = Directory.GetFiles(Path.Combine(RepoRoot(), "db", "migrations"), "v*.sql").Length + 1;  // + schema.sql
        Assert.Equal(sqlFiles, db.SchemaVersion);
        Assert.Equal("\"com.apple.Terminal\"", db.Query("SELECT value FROM settings WHERE key = 'terminal_app'").Single().Text("value"));
    }

    [Fact]
    public void AnExistingDatabaseIsUpgradedInPlace()
    {
        var path = Path.Combine(Helpers.TempDir(), "s.sqlite");
        using (var v1 = new Database(path, Migrations.All.Take(1).ToList())) Assert.Equal(1, v1.SchemaVersion);
        using var now = new Database(path);
        Assert.Equal(Migrations.All.Count, now.SchemaVersion);
        new BookmarksStore(now).Add(Place.ThisPC, OperatingSystem.IsWindows() ? @"C:\Users" : "/tmp");
    }

    static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "db", "migrations"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }

    [Fact]
    public void SavesServersInOrderAndValidates()
    {
        using var db = Db();
        var store = new FavoritesStore(db);
        var a = new Favorite { Name = "Web", Host = "web.example.com", Username = "deploy", Port = 2222 };
        var b = new Favorite { Name = "Box", SshAlias = "box" };
        store.Save(a);
        store.Save(b);
        Assert.Equal(["Web", "Box"], store.All().Select(f => f.Name));
        Assert.Equal("deploy@web.example.com:2222", store.Get(a.Id)!.Subtitle);
        Assert.Equal("~/.ssh/config: box", store.Get(b.Id)!.Subtitle);
        store.Move(b.Id, 0);
        Assert.Equal(["Box", "Web"], store.All().Select(f => f.Name));
        store.Save(store.Get(a.Id)! with { Name = "Web 2" });
        Assert.Equal("Web 2", store.Get(a.Id)!.Name);
        Assert.Throws<ValidationException>(() => store.Save(new Favorite { Name = "x", Host = "-oProxyCommand=calc" }));
        Assert.Throws<ValidationException>(() => store.Save(new Favorite { Name = "", Host = "h" }));
        store.MarkUsed(a.Id);
        Assert.NotNull(store.Get(a.Id)!.LastUsedAt);
    }

    [Fact]
    public void AuthMethodsChangeWhatSshIsTold()
    {
        var f = new Favorite { Name = "k", Host = "h", Auth = AuthMethod.Key, KeyPath = @"C:\k" };
        Assert.Equal(new SshTarget("h", null, null, @"C:\k"), f.Target);
        Assert.Contains("-oPubkeyAuthentication=no", (f with { Auth = AuthMethod.Password }).ExtraSshOptions);
        Assert.Null((f with { Auth = AuthMethod.Auto }).Target.IdentityFile);
        Assert.Contains("Choose a key file, or switch Authentication to Automatic.", (f with { KeyPath = null }).Validate());
    }

    [Fact]
    public void DeletingAGroupKeepsItsServers()
    {
        using var db = Db();
        var groups = new GroupsStore(db);
        var favs = new FavoritesStore(db);
        var g = groups.Create("Clients");
        var f = new Favorite { Name = "A", Host = "a", GroupId = g.Id };
        favs.Save(f);
        groups.Delete(g.Id);
        Assert.Null(favs.Get(f.Id)!.GroupId);
    }

    [Fact]
    public void FavoriteFoldersKeepLocalPathsInTheSharedForm()
    {
        using var db = Db();
        var store = new BookmarksStore(db);
        var local = OperatingSystem.IsWindows() ? @"C:\Users\me\Projects" : "/home/me/Projects";
        var b = store.Add(Place.ThisPC, local);
        Assert.Equal("Projects", b.Name);
        Assert.Equal(b.Id, store.Add(Place.ThisPC, local).Id);  // adding it again keeps the one there
        Assert.Single(store.All());
        Assert.Equal(local, store.All()[0].Path);
        var stored = db.Query("SELECT path FROM bookmarks").Single().Text("path");
        Assert.StartsWith("/", stored);
        if (OperatingSystem.IsWindows()) Assert.Equal("/C:/Users/me/Projects", stored);

        var server = new FavoritesStore(db);
        var f = new Favorite { Name = "S", Host = "s" };
        server.Save(f);
        store.Add(new Place.Server(f.Id), "/var/www");
        Assert.Throws<ValidationException>(() => store.Add(new Place.Alias("x"), "relative"));
        server.Delete(f.Id);
        Assert.Single(store.All());  // a deleted server takes its folders with it
    }

    [Theory]
    [InlineData(@"C:\Users\me", "/C:/Users/me")]
    [InlineData(@"D:\", "/D:/")]
    [InlineData("", "/")]
    public void LocalPathCodecRoundTripsOnWindows(string native, string stored)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(stored, LocalPathCodec.ToStored(native));
        Assert.Equal(native, LocalPathCodec.FromStored(stored));
    }

    [Fact]
    public void SyncletsRoundTripTheirOptions()
    {
        using var db = Db();
        var store = new SyncletsStore(db);
        var o = new SyncOptions { Direction = SyncDirection.RightToLeft, Excludes = ["*.log", "node_modules"], TimeOffset = 3600, UpdateBy = SyncUpdateBy.DateOrSize };
        // Both sides on this PC, in this system's own spelling.
        var s = new Synclet(Synclet.NewId(), "Site", null, OperatingSystem.IsWindows() ? @"C:\site" : "/site", null,
                            OperatingSystem.IsWindows() ? @"D:\backup\site" : "/srv", o);
        store.Save(s);
        Assert.Equal(s, store.All().Single());
        Assert.StartsWith("/", db.Query("SELECT right_path FROM synclets WHERE id = ?", s.Id).Single().Text("right_path"));
        Assert.Throws<SyncException>(() => store.Save(s with { Options = new SyncOptions { Direction = SyncDirection.Both, DeleteOrphans = true } }));
    }

    [Fact]
    public void TheLogKeepsNewestFirstAndPrunes()
    {
        using var db = Db();
        var log = new OperationLog(db);
        log.Record(LogOperation.Connect, "web", at: DateTimeOffset.UtcNow.AddDays(-40));
        log.Record(LogOperation.EditUpload, "/etc/hosts", LogResult.Failed, "nope");
        var recent = log.Recent();
        Assert.Equal(LogOperation.EditUpload, recent[0].Operation);
        Assert.Equal(LogResult.Failed, recent[0].Result);
        log.Prune(30);
        Assert.Single(log.Recent());
    }

    [Fact]
    public void AppearancesStoreOnlyChanges()
    {
        using var db = Db();
        var store = new AppearancesStore(db);
        store.Set(AppearanceKey.Host("web"), new Appearance("server.rack", "blue"));
        Assert.Equal("blue", store.All()["host:web"].Colour);
        store.Set(AppearanceKey.Host("web"), new Appearance());
        Assert.Empty(store.All());
    }

    [Fact]
    public void SettingsAreJson()
    {
        using var db = Db();
        var s = new SettingsStore(db);
        Assert.False(s.Get("show_hidden", true));
        Assert.Equal(3, s.Get("parallel_per_session", 1));
        s.Set("show_hidden", true);
        Assert.True(s.Get("show_hidden", false));
    }

    /// <summary>What the Mac app's Export Servers… writes (sorted keys, all options).</summary>
    const string MacBackup = """
    {
      "format" : "shellpane-backup",
      "groups" : [ { "id" : "G1", "name" : "Clients" } ],
      "servers" : [
        { "auth" : "auto", "colour" : "blue", "groupID" : "G1", "host" : "web.example.com", "id" : "S1", "name" : "Web", "port" : 2222, "username" : "deploy" },
        { "auth" : "key", "id" : "S2", "keyPath" : "~/.ssh/id_ed25519", "name" : "Box", "sshAlias" : "box", "icon" : "server.rack" }
      ],
      "syncs" : [
        { "id" : "Y1", "leftPath" : "/Users/me/site", "name" : "Site", "options" : { "addMissing" : true, "deleteOrphans" : false,
          "direction" : "left_to_right", "excludes" : [ "*.log" ], "includeHidden" : false, "skipEmptyFolders" : false,
          "subfolders" : true, "timeOffset" : 0, "tolerance" : 2, "updateBy" : "date_or_size" },
          "rightPath" : "/var/www", "rightServerID" : "S1" }
      ],
      "version" : 1
    }
    """;

    [Fact]
    public void ImportsAMacBackupAndSkipsWhatsAlreadyThere()
    {
        using var db = Db();
        var (f, g, s) = (new FavoritesStore(db), new GroupsStore(db), new SyncletsStore(db));
        var first = BackupIO.Import(Encoding.UTF8.GetBytes(MacBackup), f, g, s);
        Assert.Equal(new Backup.ImportResult(1, 2, 1, 0), first);
        var web = f.All().Single(x => x.Name == "Web");
        Assert.Equal(2222, web.Port);
        Assert.NotNull(web.GroupId);
        Assert.NotNull(web.KeychainRef);
        var sync = s.All().Single();
        Assert.Equal(web.Id, sync.RightFavoriteId);
        Assert.Equal(SyncUpdateBy.DateOrSize, sync.Options.UpdateBy);
        Assert.Equal(["*.log"], sync.Options.Excludes);

        var again = BackupIO.Import(Encoding.UTF8.GetBytes(MacBackup), f, g, s);
        Assert.Equal(new Backup.ImportResult(0, 0, 0, 3), again);
    }

    [Fact]
    public void ExportsTheSameFormatBack()
    {
        using var db = Db();
        var (f, g, s) = (new FavoritesStore(db), new GroupsStore(db), new SyncletsStore(db));
        BackupIO.Import(Encoding.UTF8.GetBytes(MacBackup), f, g, s);
        var json = Encoding.UTF8.GetString(BackupIO.Export(f, g, s));
        Assert.Contains("\"format\": \"shellpane-backup\"", json);
        Assert.Contains("\"updateBy\": \"date_or_size\"", json);
        Assert.Contains("\"groupID\"", json);
        Assert.DoesNotContain("keychain", json, StringComparison.OrdinalIgnoreCase);

        using var other = Db();
        var result = BackupIO.Import(Encoding.UTF8.GetBytes(json), new FavoritesStore(other), new GroupsStore(other), new SyncletsStore(other));
        Assert.Equal(2, result.Servers);
    }

    [Fact]
    public void RejectsOtherFiles()
    {
        using var db = Db();
        Assert.Throws<ValidationException>(() => BackupIO.Import("{\"format\":\"other\"}"u8.ToArray(), new FavoritesStore(db), new GroupsStore(db), new SyncletsStore(db)));
        Assert.Throws<ValidationException>(() => BackupIO.Import("not json"u8.ToArray(), new FavoritesStore(db), new GroupsStore(db), new SyncletsStore(db)));
    }

    [Fact]
    public void ASavedSecretIsOfferedOnceThenThePersonIsAsked()
    {
        var store = new MemorySecretStore();
        store.Set("old", "ref", "label");
        var ctx = new CredentialContext("ref", "label", store);
        var prompt = new AskpassRequest("me@h's password:", "");
        Assert.Equal(new CredentialContext.Decision.Answer("old"), ctx.Decide(prompt));
        Assert.IsType<CredentialContext.Decision.AskUser>(ctx.Decide(prompt));
        Assert.True(ctx.SavedSecretWasRejected);
        ctx.RememberAfterSuccess("new");
        Assert.Equal("old", store.Get("ref"));  // not until it works
        ctx.ConnectionSucceeded();
        Assert.Equal("new", store.Get("ref"));
    }

    [Fact]
    public void ATypedPasswordGoesFirstAndHostKeysAlwaysAsk()
    {
        var ctx = new CredentialContext(null, "l", new MemorySecretStore(), "typed");
        Assert.IsType<CredentialContext.Decision.AskUser>(ctx.Decide(new AskpassRequest("continue connecting (yes/no)?", "")));
        Assert.Equal(new CredentialContext.Decision.Answer("typed"), ctx.Decide(new AskpassRequest("password:", "")));
    }

    [Fact]
    public void CredentialManagerRoundTrips()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new CredentialManagerStore("ShellpaneTest/");
        var r = Guid.NewGuid().ToString();
        Assert.Null(store.Get(r));
        store.Set("pässwörd", r, "test");
        Assert.Equal("pässwörd", store.Get(r));
        store.Delete(r);
        Assert.Null(store.Get(r));
    }
}
