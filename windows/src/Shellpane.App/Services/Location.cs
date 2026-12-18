using Shellpane.Core.Sftp;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Services;

/// <summary>Where a pane is looking: this PC, or a server through an open session.</summary>
public abstract record Location
{
    public sealed record Local : Location;
    public sealed record Remote(RemoteSession Session) : Location;

    public static readonly Location ThisPC = new Local();

    public IFileSystemOps Ops => this switch
    {
        Remote r => r.Session.Ops,
        _ => LocalOps.Shared,
    };

    public bool IsRemote => this is Remote;
    public string Title => this is Remote r ? r.Session.Label : "This PC";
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
    public RemoteOps Ops { get; }
    public bool IsAlive => !Client.IsClosed;

    /// <summary>Opens a new session to the same server (after the connection dropped).</summary>
    public Func<Task<RemoteSession>>? Reopen { get; set; }
}
