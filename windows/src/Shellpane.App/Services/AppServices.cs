using Shellpane.Core.Ssh;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Services;

/// <summary>Everything the windows share: storage, secrets, connections, transfers, edits. One per app.</summary>
public sealed class AppServices
{
    AppServices(Database db, ISecretStore secrets, string? storageProblem)
    {
        Database = db;
        StorageProblem = storageProblem;
        Favorites = new FavoritesStore(db);
        Groups = new GroupsStore(db);
        Bookmarks = new BookmarksStore(db);
        Appearances = new AppearancesStore(db);
        Synclets = new SyncletsStore(db);
        Settings = new SettingsStore(db);
        Log = new OperationLog(db);
        Secrets = secrets;
        Connections = new ConnectionManager(this);
        Transfers = new TransferQueue(this);
        Editing = new RemoteEditing(this);
        ApplyBandwidth();
    }

    /// <summary>Once the window is up, in the background: forgets activity older than you want kept.</summary>
    public void Housekeeping()
    {
        Views.PreviewCache.Clean();
        RemoteEditing.CleanUp();
        try { Log.Prune(Settings.Get("log_retention_days", 30)); } catch { }  // tried again at the next launch
    }

    public static AppServices Create()
    {
        ISecretStore secrets = OperatingSystem.IsWindows() ? new CredentialManagerStore() : new MemorySecretStore();
        try
        {
            return new AppServices(new Database(Database.DefaultPath()), secrets, null);
        }
        catch (Exception e)
        {
            // Saved servers then live in memory for this run; the window says so.
            return new AppServices(new Database(":memory:"), secrets, e.Message);
        }
    }

    /// <summary>For tests and screenshots: an in-memory database and secret store.</summary>
    public static AppServices CreateInMemory() => new(new Database(":memory:"), new MemorySecretStore(), null);

    public Database Database { get; }
    public string? StorageProblem { get; }
    public FavoritesStore Favorites { get; }
    public GroupsStore Groups { get; }
    public BookmarksStore Bookmarks { get; }
    public AppearancesStore Appearances { get; }
    public SyncletsStore Synclets { get; }
    public SettingsStore Settings { get; }
    public OperationLog Log { get; }
    public ISecretStore Secrets { get; }
    public ConnectionManager Connections { get; }
    public TransferQueue Transfers { get; }
    public RemoteEditing Editing { get; }

    /// <summary>Windows' network drives and shares. Replaceable for tests and screenshots.</summary>
    public Shellpane.Core.Shares.INetworkShares Shares { get; set; } = Shellpane.Core.Shares.NetworkShares.ForThisSystem();

    /// <summary>Dev and test hook: an ssh_config to use instead of ~/.ssh/config (passed to ssh as -F).</summary>
    public string? SshConfigFile { get; } = Environment.GetEnvironmentVariable("SHELLPANE_SSH_CONFIG");

    public List<string> SshConfigHosts() => SshConfig.Hosts(SshConfigFile);

    /// <summary>Raised when servers, groups, folders or syncs change, so the sidebar can redraw.</summary>
    public event Action? SavedItemsChanged;
    public void NotifySavedItemsChanged() => SavedItemsChanged?.Invoke();

    public bool ShowHidden
    {
        get => Settings.Get("show_hidden", false);
        set => Settings.Set("show_hidden", value);
    }

    /// <summary>Commander keys (F5 copy, F6 move, F7 new folder, F8 delete, Space marks) instead of File Explorer's.</summary>
    public bool CommanderKeys
    {
        get => Settings.Get("keyboard", "explorer") == "commander";
        set => Settings.Set("keyboard", value ? "commander" : "explorer");
    }

    /// <summary>Off in tests: a drag to other apps needs a real mouse.</summary>
    public bool DragsOut { get; set; } = true;

    public int ParallelTransfers => Math.Clamp(Settings.Get("parallel_per_session", 3), 1, 8);

    public void ApplyBandwidth()
    {
        BandwidthLimiter.Uploads.SetLimit(Settings.Get("bandwidth_up_kbps", 0) * 1024);
        BandwidthLimiter.Downloads.SetLimit(Settings.Get("bandwidth_down_kbps", 0) * 1024);
    }

    public void Shutdown()
    {
        Editing.StopAll();
        Transfers.CancelAll();
        Connections.CloseAll();
    }
}
