using Shellpane.Core.Sftp;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Services;

/// <summary>Where a pane is looking: this PC, or a server through an open session.</summary>
public abstract record Location
{
    public sealed record Local : Location;
    public sealed record Remote(RemoteSession Session) : Location;
    /// <summary>No folder open yet: the pane shows servers, folders and places to open.</summary>
    public sealed record Start : Location;

    public static readonly Location ThisPC = new Local();
    public static readonly Location NewPane = new Start();

    public IFileSystemOps Ops => this switch
    {
        Remote r => r.Session.Ops,
        _ => LocalOps.Shared,
    };

    public bool IsRemote => this is Remote;

    /// <summary>The same place with its server's connection open: one that dropped is opened again first. On the UI thread.</summary>
    public async Task<Location> LiveAsync() => this is Remote { Session.IsAlive: false } r ? new Remote(await r.Session.LiveAsync()) : this;

    public string Title => this is Remote r ? r.Session.Label : this is Start ? "New Pane" : "This PC";
    public string? Colour => this is Remote r ? r.Session.Colour : null;
}

/// <summary>An open SFTP connection to one server, shared by every pane looking at it.</summary>
public sealed class RemoteSession
{
    public RemoteSession(string key, string label, Shellpane.Core.Ssh.SshTarget target, SftpClient client, string colour, string home,
                         string? favoriteId)
    {
        Key = key;
        Label = label;
        Target = target;
        Client = client;
        Colour = colour;
        Home = home;
        FavoriteId = favoriteId;
        Ops = new RemoteOps(client, key);
    }

    public string Key { get; }
    public string Label { get; }
    public Shellpane.Core.Ssh.SshTarget Target { get; }
    public SftpClient Client { get; }
    public string Colour { get; }
    public string Home { get; }
    public string? FavoriteId { get; }
    /// <summary>The icon chosen for the server, by the name it's stored under.</summary>
    public string? Icon { get; init; }
    public RemoteOps Ops { get; }
    public bool IsAlive => !Client.IsClosed;

    /// <summary>Remembered from last time and not opened since: the pane offers Reconnect rather than logging in by itself.</summary>
    public bool IsRemembered { get; private init; }
    /// <summary>Disconnected on purpose: panes leave it, rather than trying to get it back.</summary>
    public bool ClosedOnPurpose { get; set; }
    /// <summary>A dropped connection is reopened quietly once; after that the pane asks.</summary>
    public bool TriedAgain { get; set; }
    /// <summary>The attempt to get it back that's under way, shared by every pane on it.</summary>
    public Task<RemoteSession>? Pending { get; set; }

    public static RemoteSession Remembered(string key, string label, Shellpane.Core.Ssh.SshTarget target, string colour, string home, string? favoriteId,
                                           Func<Task<RemoteSession>> open) =>
        new(key, label, target, SftpClient.NotConnected(), colour, home, favoriteId) { IsRemembered = true, Reopen = open };

    /// <summary>This connection, or a new one to the same server when it has closed. On the UI thread.</summary>
    public async Task<RemoteSession> LiveAsync()
    {
        if (IsAlive) return this;
        if (Pending is not { IsCompleted: false }) Pending = Reopen?.Invoke() ?? throw new SftpConnectionClosedException($"The connection to {Label} closed.");
        return await Pending;
    }

    /// <summary>Opens a new session to the same server (after the connection dropped).</summary>
    public Func<Task<RemoteSession>>? Reopen { get; set; }
}
