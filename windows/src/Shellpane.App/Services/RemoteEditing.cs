using Avalonia.Threading;
using Shellpane.Core.Sftp;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;

namespace Shellpane.App.Services;

/// <summary>
/// Edit a server file in your own editor: download it to a private temp folder, open it, and upload it back each time it's
/// saved, unless someone else changed it on the server meanwhile (then ask). Polls modification times once a second.
/// </summary>
public sealed class RemoteEditing
{
    readonly AppServices _app;
    readonly Dictionary<string, (RemoteEditSession Edit, RemoteSession Session, (DateTime, long) LastWrite)> _open = new();
    readonly HashSet<string> _busy = new();
    DispatcherTimer? _timer;

    public RemoteEditing(AppServices app) => _app = app;

    /// <summary>Something to tell in the status bar: a file opened for editing, or saved back.</summary>
    public event Action<string>? Said;
    /// <summary>A file was saved back to its server: panes showing its folder read it again.</summary>
    public event Action<RemoteSession, string>? Uploaded;

    /// <summary>When and how big: an editor that keeps the date still changes the size.</summary>
    static (DateTime, long) Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? (file.LastWriteTimeUtc, file.Length) : default;
    }

    /// <summary>At launch: copies left by a crash more than a week ago. Only Shellpane writes in this folder.</summary>
    public static void CleanUp()
    {
        try
        {
            if (!Directory.Exists(EditRoot)) return;
            foreach (var old in new DirectoryInfo(EditRoot).EnumerateDirectories().Where(d => d.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-7)))
                try { old.Delete(recursive: true); } catch { }
        }
        catch { }
    }

    public static string EditRoot => Path.Combine(Path.GetTempPath(), "Shellpane", "edits");

    /// <param name="with">Opens the copy; null is the editor from Options, or Windows' default app.</param>
    public async Task EditAsync(FileEntry entry, RemoteSession session, Action<string>? with = null)
    {
        with ??= path => Launcher.Open(path, _app.Settings.Get<string?>("default_editor", null));
        session = await session.LiveAsync();
        var key = session.Key + ":" + entry.Path;
        if (_open.TryGetValue(key, out var existing))
        {
            with(existing.Edit.LocalPath);
            return;
        }
        var edit = await RemoteEditSession.OpenAsync(entry.Path, session.Client, EditRoot);
        _open[key] = (edit, session, Stamp(edit.LocalPath));
        _timer ??= StartTimer();
        with(edit.LocalPath);
        Said?.Invoke($"Editing {entry.Name}: each time you save it, it goes back to {session.Label}");
    }

    DispatcherTimer StartTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        t.Tick += (_, _) => Poll();
        t.Start();
        return t;
    }

    void Poll()
    {
        foreach (var (key, (edit, session, last)) in _open.ToList())
        {
            if (_busy.Contains(key)) continue;
            (DateTime, long) now;
            try { now = Stamp(edit.LocalPath); } catch { continue; }
            if (now == last || now == default) continue;
            _open[key] = (edit, session, now);
            _ = UploadAsync(key, force: false);
        }
    }

    async Task UploadAsync(string key, bool force)
    {
        if (!_open.TryGetValue(key, out var item)) return;
        var (edit, session, _) = item;
        var name = Path.GetFileName(edit.LocalPath);
        _busy.Add(key);
        try
        {
            if (!session.IsAlive)
            {
                // Dropped while the file was open: connect again, then save.
                session = await session.LiveAsync();
                edit.Client = session.Client;
                if (_open.TryGetValue(key, out var now)) _open[key] = (edit, session, now.LastWrite);
            }
            var result = await Task.Run(() => edit.UploadIfChangedAsync(force));
            switch (result)
            {
                case RemoteEditSession.UploadResult.Uploaded:
                    _app.Log.Record(LogOperation.EditUpload, edit.RemotePathValue, favoriteId: session.FavoriteId);
                    Said?.Invoke($"Saved {name} to {session.Label}");
                    Uploaded?.Invoke(session, session.Ops.Parent(edit.RemotePathValue));
                    break;
                case RemoteEditSession.UploadResult.RemoteChanged:
                    var replace = await Dialogs.Dialogs.ConfirmAsync($"“{name}” changed on {session.Label}",
                        "Someone changed this file on the server since you opened it. Replace their version with yours?", "Replace", danger: true);
                    if (replace) { _busy.Remove(key); await UploadAsync(key, force: true); }
                    else Said?.Invoke($"Not saved: {name} changed on {session.Label}. Your copy is still open.");
                    break;
            }
        }
        catch (Exception e)
        {
            _app.Log.Record(LogOperation.EditUpload, edit.RemotePathValue, LogResult.Failed, e.Message, session.FavoriteId);
            await Dialogs.Dialogs.InformAsync($"“{name}” wasn't saved to {session.Label}", e.Message + "\n\nYour copy is still open: saving it again tries again.");
        }
        finally
        {
            _busy.Remove(key);
        }
    }

    public int OpenCount => _open.Count;

    public void StopAll()
    {
        _timer?.Stop();
        foreach (var (edit, _, _) in _open.Values) edit.Close();
        _open.Clear();
    }
}
