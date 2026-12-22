using System.Text.Json;
using Shellpane.Core.Transfer;

namespace Shellpane.Core.Storage;

/// <summary>Where a favorite folder lives: this PC, a saved server, or a ~/.ssh/config host that isn't saved.</summary>
public abstract record Place
{
    public sealed record Local : Place;
    public sealed record Server(string FavoriteId) : Place;
    public sealed record Alias(string SshAlias) : Place;

    public static readonly Place ThisPC = new Local();
}

/// <summary>
/// Local folders are kept in the shared schema's "/"-rooted form, so the database and backups mean the same on every
/// system: C:\Users\me is stored as /C:/Users/me, and "This PC" (the drive list) as "/".
/// </summary>
public static class LocalPathCodec
{
    public static string ToStored(string native)
    {
        if (!OperatingSystem.IsWindows()) return native;
        if (native.Length == 0) return "/";
        var p = native.Replace('\\', '/');
        if (p.Length > 3 && p.EndsWith('/')) p = p[..^1];
        return "/" + p;
    }

    public static string FromStored(string stored)
    {
        if (!OperatingSystem.IsWindows()) return stored;
        if (stored == "/") return "";
        var p = stored.TrimStart('/').Replace('/', '\\');
        if (p.Length == 2 && p[1] == ':') p += "\\";  // "C:" alone means the current folder on that drive; we want its root
        return p;
    }
}

/// <summary>A favorite folder: a path on this PC, on a saved server, or on a ~/.ssh/config host.</summary>
public sealed record Bookmark(string Id, string Name, Place Place, string Path, int SortOrder, string? Icon = null, string? Colour = null)
{
    /// <summary>A typed path as it's kept: no spaces around it, no slash at the end.</summary>
    public static string Clean(string path)
    {
        var p = path.Trim();
        while (p.Length > 1 && p.EndsWith('/')) p = p[..^1];
        return p;
    }

    /// <summary>The name a new favorite folder gets: the folder's own name ("/" for the top).</summary>
    public static string DefaultName(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var slash = trimmed.LastIndexOfAny(['/', '\\']);
        var last = slash < 0 ? trimmed : trimmed[(slash + 1)..];
        return last.Length == 0 ? (path.Length > 0 ? path : "This PC") : last;
    }
}

public sealed class BookmarksStore
{
    readonly Database _db;

    public BookmarksStore(Database db) => _db = db;

    /// <summary>Paths come back as the place spells them: native for this PC, "/"-rooted on a server.</summary>
    public List<Bookmark> All() =>
        _db.Query("SELECT * FROM bookmarks ORDER BY sort_order, name COLLATE NOCASE").Select(r =>
        {
            Place place = r.Text("favorite_id") is string fav ? new Place.Server(fav)
                : r.Text("ssh_alias") is string alias ? new Place.Alias(alias) : Place.ThisPC;
            var stored = r.Text("path") ?? "/";
            var path = place is Place.Local ? LocalPathCodec.FromStored(stored) : stored;
            return new Bookmark(r.Text("id") ?? "", r.Text("name") ?? "", place, path, (int)(r.Int("sort_order") ?? 0),
                                r.Text("icon"), r.Text("colour"));
        }).ToList();

    static string Stored(Place place, string path) => place is Place.Local ? LocalPathCodec.ToStored(path) : path;

    /// <summary>Adds a folder at the end of the list. The same folder added twice is kept once.</summary>
    public Bookmark Add(Place place, string path, string? name = null)
    {
        var stored = Stored(place, path);
        if (!stored.StartsWith('/')) throw new ValidationException("A folder's path starts with /.");
        if (Find(place, path) is Bookmark existing) return existing;
        var trimmed = (name ?? Bookmark.DefaultName(path)).Trim();
        if (trimmed.Length == 0) throw new ValidationException("Give the folder a name.");
        var next = (int)(_db.Query("SELECT COALESCE(MAX(sort_order), 0) + 1 AS n FROM bookmarks").First().Int("n") ?? 1);
        var b = new Bookmark(Guid.NewGuid().ToString().ToUpperInvariant(), trimmed, place, path, next);
        _db.Execute("INSERT INTO bookmarks (id, name, favorite_id, ssh_alias, path, sort_order) VALUES (?, ?, ?, ?, ?, ?)",
                    b.Id, b.Name, FavoriteId(place), AliasOf(place), stored, next);
        return b;
    }

    public Bookmark? Find(Place place, string path)
    {
        var cmp = place is Place.Local && OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return All().FirstOrDefault(b => b.Place == place && string.Equals(b.Path.TrimEnd('\\'), path.TrimEnd('\\'), cmp));
    }

    public void Rename(string id, string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) throw new ValidationException("Give the folder a name.");
        _db.Execute("UPDATE bookmarks SET name = ?, updated_at = unixepoch() WHERE id = ?", trimmed, id);
    }

    /// <summary>Everything the edit dialog saves, together. null icon or colour is the default.</summary>
    public void Update(string id, string name, Place place, string path, string? icon, string? colour)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) throw new ValidationException("Give the folder a name.");
        var cleaned = place is Place.Local ? path.Trim() : Bookmark.Clean(path);
        var stored = Stored(place, cleaned);
        if (!stored.StartsWith('/')) throw new ValidationException("A folder's path starts with /.");
        if (Find(place, cleaned) is Bookmark other && other.Id != id) throw new ValidationException("That folder is already in Favorite Folders.");
        _db.Execute("""
            UPDATE bookmarks SET name = ?, favorite_id = ?, ssh_alias = ?, path = ?, icon = ?, colour = ?, updated_at = unixepoch()
            WHERE id = ?
            """, trimmed, FavoriteId(place), AliasOf(place), stored, icon, colour, id);
    }

    public void Delete(string id) => _db.Execute("DELETE FROM bookmarks WHERE id = ?", id);

    static string? FavoriteId(Place p) => p is Place.Server s ? s.FavoriteId : null;
    static string? AliasOf(Place p) => p is Place.Alias a ? a.SshAlias : null;
}

/// <summary>An icon and a colour chosen for something in the sidebar. null keeps its default.</summary>
public sealed record Appearance(string? Icon = null, string? Colour = null)
{
    public bool IsDefault => Icon == null && Colour == null;
}

/// <summary>What an appearance belongs to. Saved servers and favorite folders keep theirs in their own rows.</summary>
public static class AppearanceKey
{
    public static string Host(string alias) => "host:" + alias;
    public static string PlaceKey(string path) => "place:" + path;
    public static string Synclet(string id) => "synclet:" + id;
    public static string Group(string id) => "group:" + id;
}

public sealed class AppearancesStore
{
    readonly Database _db;

    public AppearancesStore(Database db) => _db = db;

    public Dictionary<string, Appearance> All() =>
        _db.Query("SELECT * FROM appearances").Where(r => r.Text("key") != null)
           .ToDictionary(r => r.Text("key")!, r => new Appearance(r.Text("icon"), r.Text("colour")));

    public void Set(string key, Appearance appearance)
    {
        if (appearance.IsDefault) { Remove(key); return; }
        _db.Execute("""
            INSERT INTO appearances (key, icon, colour) VALUES (?, ?, ?)
            ON CONFLICT(key) DO UPDATE SET icon = excluded.icon, colour = excluded.colour, updated_at = unixepoch()
            """, key, appearance.Icon, appearance.Colour);
    }

    public void Remove(string key) => _db.Execute("DELETE FROM appearances WHERE key = ?", key);
}

/// <summary>A saved sync. Each side is a local folder (FavoriteId null) or a folder on a saved server.</summary>
public sealed record Synclet(string Id, string Name, string? LeftFavoriteId, string LeftPath, string? RightFavoriteId, string RightPath,
                             SyncOptions Options)
{
    public static string NewId() => Guid.NewGuid().ToString().ToUpperInvariant();
}

public sealed class SyncletsStore
{
    readonly Database _db;

    public SyncletsStore(Database db) => _db = db;

    public List<Synclet> All() => _db.Query("SELECT * FROM synclets ORDER BY name COLLATE NOCASE").Select(Decode).ToList();

    /// <summary>Local paths are kept "/"-rooted like favorite folders'.</summary>
    public void Save(Synclet s)
    {
        if (!s.Options.IsValid) throw new SyncException();
        var o = s.Options;
        var left = s.LeftFavoriteId == null ? LocalPathCodec.ToStored(s.LeftPath) : s.LeftPath;
        var right = s.RightFavoriteId == null ? LocalPathCodec.ToStored(s.RightPath) : s.RightPath;
        _db.Execute("""
            INSERT INTO synclets (id, name, left_favorite_id, left_path, right_favorite_id, right_path, direction,
                                  subfolders, include_hidden, add_missing, skip_empty_dirs, update_by, delete_orphans,
                                  time_offset_s, excludes)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            ON CONFLICT(id) DO UPDATE SET
              name = excluded.name, left_favorite_id = excluded.left_favorite_id, left_path = excluded.left_path,
              right_favorite_id = excluded.right_favorite_id, right_path = excluded.right_path,
              direction = excluded.direction, subfolders = excluded.subfolders, include_hidden = excluded.include_hidden,
              add_missing = excluded.add_missing, skip_empty_dirs = excluded.skip_empty_dirs, update_by = excluded.update_by,
              delete_orphans = excluded.delete_orphans, time_offset_s = excluded.time_offset_s, excludes = excluded.excludes,
              updated_at = unixepoch()
            """,
            s.Id, s.Name, s.LeftFavoriteId, left, s.RightFavoriteId, right, o.Direction.Raw(), o.Subfolders, o.IncludeHidden,
            o.AddMissing, o.SkipEmptyFolders, o.UpdateBy.Raw(), o.DeleteOrphans, o.TimeOffset, JsonSerializer.Serialize(o.Excludes));
    }

    public void Delete(string id) => _db.Execute("DELETE FROM synclets WHERE id = ?", id);

    static Synclet Decode(Row r)
    {
        List<string> excludes;
        try { excludes = JsonSerializer.Deserialize<List<string>>(r.Text("excludes") ?? "[]") ?? []; }
        catch (JsonException) { excludes = []; }
        var o = new SyncOptions
        {
            Direction = SyncEnumNames.ParseDirection(r.Text("direction")),
            Subfolders = r.Int("subfolders") != 0,
            IncludeHidden = r.Int("include_hidden") == 1,
            AddMissing = r.Int("add_missing") != 0,
            SkipEmptyFolders = r.Int("skip_empty_dirs") == 1,
            UpdateBy = SyncEnumNames.ParseUpdateBy(r.Text("update_by")),
            DeleteOrphans = r.Int("delete_orphans") == 1,
            TimeOffset = (int)(r.Int("time_offset_s") ?? 0),
            Excludes = excludes,
        };
        var leftFav = r.Text("left_favorite_id");
        var rightFav = r.Text("right_favorite_id");
        var left = r.Text("left_path") ?? "";
        var right = r.Text("right_path") ?? "";
        return new Synclet(r.Text("id") ?? "", r.Text("name") ?? "", leftFav, leftFav == null ? LocalPathCodec.FromStored(left) : left,
                           rightFav, rightFav == null ? LocalPathCodec.FromStored(right) : right, o);
    }
}

/// <summary>Key/value settings (the settings table: JSON values).</summary>
public sealed class SettingsStore
{
    readonly Database _db;

    public SettingsStore(Database db) => _db = db;

    public T Get<T>(string key, T fallback)
    {
        var raw = _db.Query("SELECT value FROM settings WHERE key = ?", key).FirstOrDefault()?.Text("value");
        if (raw == null) return fallback;
        try { return JsonSerializer.Deserialize<T>(raw) ?? fallback; }
        catch (JsonException) { return fallback; }
    }

    public void Set<T>(string key, T value) =>
        _db.Execute("INSERT INTO settings (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                    key, JsonSerializer.Serialize(value));
}
