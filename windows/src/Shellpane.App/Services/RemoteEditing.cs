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
    readonly Dictionary<string, (RemoteEditSession Edit, RemoteSession Session, DateTime LastWrite)> _open = new();
    readonly HashSet<string> _busy = new();
    DispatcherTimer? _timer;

    public RemoteEditing(AppServices app) => _app = app;

    public static string EditRoot => Path.Combine(Path.GetTempPath(), "Shellpane", "edits");

    public async Task EditAsync(FileEntry entry, RemoteSession session)
    {
        var key = session.Key + ":" + entry.Path;
        if (_open.TryGetValue(key, out var existing))
        {
            Launcher.Open(existing.Edit.LocalPath, _app.Settings.Get<string?>("default_editor", null));
            return;
        }
        var edit = await RemoteEditSession.OpenAsync(entry.Path, session.Client, EditRoot);
        _open[key] = (edit, session, File.GetLastWriteTimeUtc(edit.LocalPath));
        Launcher.Open(edit.LocalPath, _app.Settings.Get<string?>("default_editor", null));
        _timer ??= StartTimer();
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
            DateTime now;
            try { now = File.GetLastWriteTimeUtc(edit.LocalPath); } catch { continue; }
            if (now == last || !File.Exists(edit.LocalPath)) continue;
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
                await Dialogs.Dialogs.InformAsync($"“{name}” wasn't saved to {session.Label}",
                    "The connection to the server closed. Reconnect, then save the file again.");
                return;
            }
            var result = await Task.Run(() => edit.UploadIfChangedAsync(force));
            switch (result)
            {
                case RemoteEditSession.UploadResult.Uploaded:
                    _app.Log.Record(LogOperation.EditUpload, edit.RemotePathValue, favoriteId: session.FavoriteId);
                    break;
                case RemoteEditSession.UploadResult.RemoteChanged:
                    var replace = await Dialogs.Dialogs.ConfirmAsync($"“{name}” changed on {session.Label}",
                        "Someone changed this file on the server since you opened it. Replace their version with yours?", "Replace", danger: true);
                    if (replace) { _busy.Remove(key); await UploadAsync(key, force: true); }
                    break;
            }
        }
        catch (Exception e)
        {
            _app.Log.Record(LogOperation.EditUpload, edit.RemotePathValue, LogResult.Failed, e.Message, session.FavoriteId);
            await Dialogs.Dialogs.InformAsync($"“{name}” wasn't saved to {session.Label}", e.Message);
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
