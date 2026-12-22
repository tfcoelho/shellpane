using Shellpane.App.Services;
using Shellpane.Core;
using Shellpane.Core.Ssh;
using Shellpane.Core.Storage;

namespace Shellpane.App.Views;

/// <summary>
/// The panes as they were, for the next launch: where they sit, their tabs, view and size. A server's tab keeps its address
/// (never a password) and comes back not connected, with a button to reconnect.
/// </summary>
static class PaneMemory
{
    const string Key = "panes";

    public sealed record SavedTab(string Kind, string Path, string? Server = null, string? Host = null, int? Port = null, string? User = null,
                                  string? KeyFile = null, string? Label = null, string? Colour = null, string? Home = null);
    public sealed record SavedPane(List<SavedTab> Tabs, int Current, string View, double Size);
    public sealed record SavedNode(int? Pane = null, bool Row = false, List<SavedNode>? Children = null, List<double>? Sizes = null);
    public sealed record SavedPanes(SavedNode Layout, List<SavedPane> Panes, int Active);

    public static SavedPanes? Read(SettingsStore settings)
    {
        try
        {
            var saved = settings.Get<SavedPanes?>(Key, null);
            return saved is { Panes.Count: > 0 and <= PaneLayout.MaxPanes, Layout: not null } && saved.Panes.All(p => p.Tabs is { Count: > 0 }) ? saved : null;
        }
        catch { return null; }
    }

    public static void Save(SettingsStore settings, PaneArea area, PaneView active)
    {
        var panes = area.Ordered.ToList();
        SavedNode Node(PaneLayout l) => l switch
        {
            PaneLayout.Split s => new SavedNode(null, s.Axis == Axis.Row, s.Children.Select(Node).ToList(), s.Sizes.ToList()),
            PaneLayout.Pane p => new SavedNode(panes.FindIndex(v => v.Id == p.Id)),
            _ => new SavedNode(),
        };
        var saved = new SavedPanes(Node(area.Layout), panes.Select(p => new SavedPane(p.Tabs.Select(Tab).ToList(), p.CurrentTabIndex, p.View.ToString(), p.ZoomFactor)).ToList(), panes.IndexOf(active));
        try { settings.Set(Key, saved); } catch { }  // the next change tries again
    }

    static SavedTab Tab(PaneTab t) => t.Location switch
    {
        Location.Remote { Session: var s } => new SavedTab("server", t.Path, s.FavoriteId, s.Target.Host, s.Target.Port, s.Target.User, s.Target.IdentityFile, s.Label, s.Colour, s.Home),
        Location.Start => new SavedTab("start", ""),
        _ => new SavedTab("local", t.Path),
    };

    /// <summary>The folders on this PC the window opens with, so they can be read while the window is still being made.</summary>
    public static List<string> LocalFolders(SettingsStore settings) =>
        Read(settings)?.Panes.Select(p => p.Tabs[Math.Clamp(p.Current, 0, p.Tabs.Count - 1)]).Where(t => t.Kind == "local").Select(t => t.Path).Distinct().ToList() ?? [];

    /// <summary>The panes and their layout as they were; null when nothing is remembered (or it can't be read).</summary>
    public static (PaneLayout Layout, List<PaneView> Panes, PaneView Active)? Restore(IPaneHost host)
    {
        if (Read(host.App.Settings) is not { } saved) return null;
        var sessions = new Dictionary<string, RemoteSession>();
        PaneTab Tab(SavedTab t)
        {
            if (t.Kind == "start") return new PaneTab(Location.NewPane, "");
            if (t.Kind != "server" || string.IsNullOrEmpty(t.Host)) return new PaneTab(Location.ThisPC, t.Path) { Restored = true };
            var target = new SshTarget(t.Host, t.Port, t.User, t.KeyFile);
            var key = t.Server ?? ConnectionManager.KeyOf(target);
            if (!sessions.TryGetValue(key, out var session))
            {
                var connections = host.App.Connections;
                var id = t.Server;
                Task<RemoteSession> Open() => id != null && host.App.Favorites.Get(id) is { } favorite ? connections.ConnectAsync(favorite) : connections.ConnectAsync(target);
                sessions[key] = session = RemoteSession.Remembered(key, t.Label ?? target.DisplayName, target, t.Colour ?? "none", t.Home ?? "/", id, Open);
            }
            return new PaneTab(new Location.Remote(session), t.Path);
        }
        try
        {
            var panes = saved.Panes.Select(p => new PaneView(host, p.Tabs.Select(Tab).ToList(), p.Current, Enum.TryParse<ViewMode>(p.View, out var v) ? v : ViewMode.List,
                                                             Math.Clamp(p.Size, Zoom.Steps[0], Zoom.Steps[^1]))).ToList();
            PaneLayout Node(SavedNode n) => n.Pane is int i ? new PaneLayout.Pane(panes[i].Id)
                : new PaneLayout.Split(n.Row ? Axis.Row : Axis.Column, n.Children!.Select(Node).ToList(), n.Sizes!);
            var layout = Node(saved.Layout);
            if (layout.PaneIds.Count != panes.Count || layout.PaneIds.Distinct().Count() != panes.Count) return null;
            return (layout, panes, panes[Math.Clamp(saved.Active, 0, panes.Count - 1)]);
        }
        catch { return null; }
    }
}
