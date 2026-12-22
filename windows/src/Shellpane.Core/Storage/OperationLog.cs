namespace Shellpane.Core.Storage;

public enum LogOperation { Connect, Disconnect, Upload, Download, Copy, Move, Rename, Mkdir, Delete, Chmod, Sync, EditUpload }

public enum LogResult { Ok, Skipped, Failed }

/// <summary>What Shellpane did and how it went. Never holds secrets; messages are the same text people see.</summary>
public sealed record LogEntry(long Id, DateTimeOffset At, LogOperation Operation, string? Path, LogResult Result, string? Message,
                              string? FavoriteId);

public sealed class OperationLog
{
    readonly Database _db;

    public OperationLog(Database db) => _db = db;

    /// <summary>Called after each record, e.g. to refresh a visible log. May be raised on any thread.</summary>
    public event Action? Recorded;

    static string Raw(LogOperation op) => op == LogOperation.EditUpload ? "edit_upload" : op.ToString().ToLowerInvariant();

    static LogOperation ParseOp(string? s) =>
        s == "edit_upload" ? LogOperation.EditUpload : Enum.TryParse<LogOperation>(s, true, out var op) ? op : LogOperation.Copy;

    public void Record(LogOperation op, string? path, LogResult result = LogResult.Ok, string? message = null, string? favoriteId = null,
                       DateTimeOffset? at = null)
    {
        try
        {
            _db.Execute("""
                INSERT INTO log_entries (at, operation, path, result, message, favorite_id)
                VALUES (?, ?, ?, ?, ?, (SELECT id FROM favorites WHERE id = ?))
                """, (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds(), Raw(op), path, result.ToString().ToLowerInvariant(), message, favoriteId);
        }
        catch (DatabaseException) { }
        Recorded?.Invoke();
    }

    /// <summary>Newest first.</summary>
    public List<LogEntry> Recent(int limit = 500) =>
        _db.Query("SELECT * FROM log_entries ORDER BY at DESC, id DESC LIMIT ?", limit).Select(r => new LogEntry(
            r.Int("id") ?? 0,
            DateTimeOffset.FromUnixTimeSeconds(r.Int("at") ?? 0),
            ParseOp(r.Text("operation")),
            r.Text("path"),
            Enum.TryParse<LogResult>(r.Text("result"), true, out var res) ? res : LogResult.Ok,
            r.Text("message"),
            r.Text("favorite_id"))).ToList();

    /// <summary>Launch-time housekeeping: drop entries older than <paramref name="days"/>.</summary>
    public void Prune(int days = 30, DateTimeOffset? now = null)
    {
        try { _db.Execute("DELETE FROM log_entries WHERE at < ?", (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() - days * 86_400L); }
        catch (DatabaseException) { }
    }

    public void Clear()
    {
        try { _db.Execute("DELETE FROM log_entries"); } catch (DatabaseException) { }
        Recorded?.Invoke();
    }
}
