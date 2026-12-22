using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Shellpane.App.Services;
using Shellpane.App.Theme;
using Shellpane.Core;
using Shellpane.Core.Sftp;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Views;

/// <summary>The address bar, and sending files to another pane or tab.</summary>
public sealed partial class PaneView
{
    void ShowPath()
    {
        UpdateColumns();
        _pathBox.IsVisible = false;
        _crumbBar.IsVisible = true;
        _pathBox.Text = PathText;
        _colourBar.Res(Border.BackgroundProperty, Location is Location.Remote r ? Palette.ConnectionKey(r.Session.Colour) : "SpSurface");
        var folderName = IsStartPage ? "" : IsThisPCRoot ? "This PC" : Location.Ops.LastComponent(CurrentPath);
        _findBox.IsEnabled = !IsStartPage;
        _findBox.Watermark = IsStartPage ? "Search" : $"Search {(string.IsNullOrEmpty(folderName) || folderName == "/" ? Location.Title : folderName)}";
        ToolTip.SetTip(_crumbBar, IsStartPage ? "Type a folder's path to open it" : WhereIs(Tab));
        RenderCrumbs();
    }

    string PathText => IsStartPage ? "" : IsThisPCRoot ? "This PC" : CurrentPath;

    async Task CommitPathAsync()
    {
        var typed = (_pathBox.Text ?? "").Trim().Trim('"');
        var (place, path) = Location is Location.Remote r
            ? (Location, RemotePath.Resolve(typed, CurrentPath, r.Session.Home, acceptsHostPrefix: true))
            : (Location.ThisPC, LocalPath(typed));
        if (typed.Length == 0 && IsStartPage) { ShowPath(); FocusView(); return; }
        // A file's path opens its folder with the file selected; a path that isn't there keeps the box open to correct it.
        bool? isFolder;
        try
        {
            var ops = place.Ops;
            isFolder = await Task.Run(async () =>
            {
                if (!place.IsRemote) return path.Length == 0 || Directory.Exists(path) ? true : File.Exists(path) ? false : (bool?)null;
                if (await ops.LstatAsync(path) is not { } found) return null;
                if (found.FileType == FileType.Symlink)
                {
                    try { await ops.ListAsync(path); return true; } catch (SftpConnectionClosedException) { throw; } catch { return false; }
                }
                return found.FileType == FileType.Directory;
            });
        }
        catch { isFolder = true; }  // opening it says what's wrong
        if (isFolder == null)
        {
            Say($"There's no “{path}” on {place.Title}");
            if (!_pathBox.IsVisible) EditPath();
            _pathBox.Text = typed;
            _pathBox.Focus();
            _pathBox.SelectAll();
            return;
        }
        if (isFolder == true) await NavigateAsync(place, path);
        else
        {
            await NavigateAsync(place, place.Ops.Parent(path));
            Select(place.Ops.LastComponent(path));
        }
        FocusView();
    }

    string LocalPath(string typed)
    {
        if (typed is "" or "This PC") return LocalOps.Root;
        var path = typed == "~" ? HomeFolder : typed.StartsWith("~/") || typed.StartsWith("~\\") ? Path.Combine(HomeFolder, typed[2..])
            : Path.IsPathRooted(typed) ? typed : Path.Combine(CurrentPath.Length == 0 ? HomeFolder : CurrentPath, Environment.ExpandEnvironmentVariables(typed));
        try { path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path)); } catch { }
        return path;
    }

    /// <summary>Right-click on the address bar.</summary>
    internal ContextMenu PathMenu()
    {
        _host.PaneActivated(this);
        var open = !IsStartPage;
        var items = new List<Control>
        {
            MenuEntry("Edit Path…", EditPath, Icons.Rename, "Ctrl+L"),
            MenuEntry("Copy Path", open ? () => _ = CopyFolderPathAsync() : null, Icons.Copy),
        };
        if (Location is Location.Remote) items.Add(MenuEntry("Copy as host:path (for scp and rsync)", () => _ = CopyWithSayAsync(ScpPath(CurrentPath), "Copied the path for scp and rsync")));
        items.Add(new Separator());
        if (open) items.Add(MenuEntry(FindBookmark(Tab) != null ? "Remove from Favorites" : "Add to Favorites", () => _ = ToggleBookmarkAsync(), Icons.Star, "Ctrl+D"));
        if (open) items.Add(new Separator());
        items.Add(MenuEntry("New Pane on the Right", () => _host.Split(this, Edge.Right), Icons.Split));
        items.Add(MenuEntry("New Pane Below", () => _host.Split(this, Edge.Bottom)));
        items.Add(MenuEntry("Close Pane", () => _host.ClosePane(this), Icons.Close));
        return new ContextMenu { ItemsSource = items };
    }

    /// <summary>"deploy@web1:/var/www": what scp and rsync take.</summary>
    string ScpPath(string path) => Location is Location.Remote r ? $"{r.Session.Target.DisplayName}:{path}" : path;

    Task CopyFolderPathAsync() => CopyWithSayAsync(IsThisPCRoot ? "This PC" : CurrentPath, "Copied the folder's path");

    async Task CopyWithSayAsync(string text, string say)
    {
        await CopyTextAsync(text);
        Say(say);
    }

    // Copy to, move to

    /// <summary>
    /// Sends the selection to another pane or tab. With exactly one other pane (and <paramref name="ask"/> off) it goes
    /// straight there; otherwise the places it can go light up to pick from.
    /// </summary>
    public async Task CopyToOtherPaneAsync(TransferMode mode, bool ask = false)
    {
        var targets = Targets();
        if (targets.Count == 0 || IsThisPCRoot || IsStartPage)
        {
            Say(mode == TransferMode.Copy ? "Select what to copy first" : "Select what to move first");
            return;
        }
        var what = targets.Count == 1 ? $"“{targets[0].Name}”" : $"{targets.Count} items";
        var from = Location;
        var folder = CurrentPath;
        var request = new PickRequest
        {
            SourceNote = $"{(mode == TransferMode.Copy ? "Copying" : "Moving")} {what} from here",
            Action = $"{(mode == TransferMode.Copy ? "Copy" : "Move")} {what} here",
            Refuses = tab => WhyNot(tab, from, folder),
        };
        PickedPlace? to;
        if (!ask && _host.OnlyOtherPane(this) is { } only && request.Refuses(only.CurrentTab) == null) to = new PickedPlace(only, only.CurrentTab);
        else to = await _host.PickPlaceAsync(this, request);
        FocusView();
        if (to == null) return;
        StartTransfer(mode, targets, from, to.Tab.Location, to.Tab.Path);
        Say($"{(mode == TransferMode.Copy ? "Copying" : "Moving")} {what} to {WhereIs(to.Tab)}");
        ClearMarks();
    }

    /// <summary>Why files from this folder can't go to a tab; null when they can.</summary>
    internal static string? WhyNot(PaneTab tab, Location from, string folder)
    {
        if (tab.Location is Location.Start) return "No folder open here yet";
        if (tab.Location is Location.Local && tab.Path.Length == 0) return "Open a drive or folder here first";
        if (tab.Location is Location.Remote { Session.IsAlive: false } r) return $"Not connected to {r.Session.Label}";
        var comparison = tab.Location.IsRemote ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return tab.Location.Ops.Identity == from.Ops.Identity && string.Equals(tab.Path.TrimEnd('/', '\\'), folder.TrimEnd('/', '\\'), comparison) ? "Same folder" : null;
    }
}
