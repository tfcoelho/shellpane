using Shellpane.Core.Ssh;

namespace Shellpane.Core.Storage;

public enum AuthMethod { Auto, Password, Key, Agent }

public static class AuthMethods
{
    public static string Raw(this AuthMethod a) => a.ToString().ToLowerInvariant();

    public static AuthMethod Parse(string? s) => s switch
    {
        "password" => AuthMethod.Password, "key" => AuthMethod.Key, "agent" => AuthMethod.Agent, _ => AuthMethod.Auto,
    };

    public static string Title(this AuthMethod a) => a switch
    {
        AuthMethod.Auto => "Automatic (SSH config & agent)",
        AuthMethod.Password => "Password",
        AuthMethod.Key => "Key file",
        _ => "SSH agent only",
    };
}

public sealed class ValidationException : Exception
{
    public ValidationException(string message) : base(message) { }
}

/// <summary>A saved server. Colour is a role name ("blue"); the UI maps it to a colour.</summary>
public sealed record Favorite
{
    public string Id { get; init; } = Guid.NewGuid().ToString().ToUpperInvariant();
    public string? GroupId { get; init; }
    public string Name { get; init; } = "";
    public string? SshAlias { get; init; }
    public string? Host { get; init; }
    public int? Port { get; init; }
    public string? Username { get; init; }
    public AuthMethod Auth { get; init; } = AuthMethod.Auto;
    public string? KeyPath { get; init; }
    /// <summary>The Credential Manager entry for the password or passphrase (a random id, so renames never orphan it).</summary>
    public string? KeychainRef { get; init; }
    public string? InitialPath { get; init; }
    public string? Colour { get; init; }
    /// <summary>The sidebar icon name. null = the default server icon.</summary>
    public string? Icon { get; init; }
    public int SortOrder { get; init; }
    public DateTimeOffset? LastUsedAt { get; init; }

    /// <summary>What ssh is told. An alias lets ssh_config fill in everything not overridden here.</summary>
    public SshTarget Target => new(SshAlias.NilIfEmpty() ?? Host.NilIfEmpty() ?? "", Port, Username.NilIfEmpty(),
                                   Auth == AuthMethod.Key ? KeyPath.NilIfEmpty() : null);

    public IReadOnlyList<string> ExtraSshOptions => Auth switch
    {
        AuthMethod.Password => ["-oPreferredAuthentications=password,keyboard-interactive", "-oPubkeyAuthentication=no"],
        AuthMethod.Agent => ["-oIdentitiesOnly=no", "-oPreferredAuthentications=publickey"],
        _ => [],
    };

    public string Subtitle
    {
        get
        {
            if (SshAlias != null && Host == null && Username == null && Port == null) return $"~/.ssh/config: {SshAlias}";
            var s = Target.DisplayName;
            if (Port is int p && p != 22) s += $":{p}";
            return s;
        }
    }

    public static string ExpandHome(string path) =>
        path.StartsWith("~/") || path.StartsWith("~\\") ? System.IO.Path.Combine(SshConfig.Home, path[2..]) : path;

    public List<string> Validate(Func<string, bool>? fileExists = null)
    {
        fileExists ??= p => File.Exists(ExpandHome(p));
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Name)) errors.Add("Give the server a name.");
        var server = SshAlias.NilIfEmpty() ?? Host.NilIfEmpty() ?? "";
        if (server.Length == 0) errors.Add("Enter a server address, or pick a host from your SSH config.");
        else if (!SshTarget.IsSafeHost(server)) errors.Add("That server address has characters SSH won't accept.");
        if (Username.NilIfEmpty() is string user && !SshTarget.IsSafeUser(user)) errors.Add("That username has characters SSH won't accept.");
        if (Port is int port && (port < 1 || port > 65535)) errors.Add("The port must be a number from 1 to 65535.");
        // Same rule as the database's: a short icon name, lowercase letters, digits and dots.
        if (Icon != null && (Icon.Length == 0 || Icon.Length > 64 || Icon.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.'))))
            errors.Add("Choose an icon from the list.");
        if (Auth == AuthMethod.Key)
        {
            if (KeyPath.NilIfEmpty() is string key) { if (!fileExists(key)) errors.Add($"There's no key file at {key}."); }
            else errors.Add("Choose a key file, or switch Authentication to Automatic.");
        }
        return errors;
    }
}

public static class StringExtensions
{
    public static string? NilIfEmpty(this string? s)
    {
        var t = s?.Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }
}

/// <summary>CRUD for saved servers. The secret behind KeychainRef is the caller's to manage via ISecretStore.</summary>
public sealed class FavoritesStore
{
    readonly Database _db;

    public FavoritesStore(Database db) => _db = db;

    public List<Favorite> All() =>
        _db.Query("SELECT * FROM favorites ORDER BY sort_order, name COLLATE NOCASE").Select(Decode).ToList();

    public Favorite? Get(string id) => _db.Query("SELECT * FROM favorites WHERE id = ?", id).Select(Decode).FirstOrDefault();

    /// <summary>Insert or update. New favorites go to the end of the list.</summary>
    public void Save(Favorite f)
    {
        var errors = f.Validate(_ => true);  // key existence is a UI warning, not a storage rule
        if (errors.Count > 0) throw new ValidationException(errors[0]);
        _db.Transaction(() =>
        {
            var fav = f;
            if (Get(f.Id) == null && f.SortOrder == 0)
            {
                var max = _db.Query("SELECT COALESCE(MAX(sort_order), 0) AS m FROM favorites").First().Int("m") ?? 0;
                fav = fav with { SortOrder = (int)max + 1 };
            }
            _db.Execute("""
                INSERT INTO favorites (id, group_id, name, protocol, ssh_alias, host, port, username, auth,
                                       key_path, keychain_ref, initial_path, colour, icon, sort_order, last_used_at)
                VALUES (?, ?, ?, 'sftp', ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                ON CONFLICT(id) DO UPDATE SET
                  group_id = excluded.group_id, name = excluded.name, ssh_alias = excluded.ssh_alias,
                  host = excluded.host, port = excluded.port, username = excluded.username, auth = excluded.auth,
                  key_path = excluded.key_path, keychain_ref = excluded.keychain_ref,
                  initial_path = excluded.initial_path, colour = excluded.colour, icon = excluded.icon,
                  sort_order = excluded.sort_order,
                  updated_at = unixepoch()
                """,
                fav.Id, fav.GroupId, fav.Name.Trim(), fav.SshAlias.NilIfEmpty(), fav.Host.NilIfEmpty(), fav.Port,
                fav.Username.NilIfEmpty(), fav.Auth.Raw(), fav.KeyPath.NilIfEmpty(), fav.KeychainRef, fav.InitialPath.NilIfEmpty(),
                fav.Colour, fav.Icon, fav.SortOrder, fav.LastUsedAt?.ToUnixTimeSeconds());
        });
    }

    public void Delete(string id) => _db.Execute("DELETE FROM favorites WHERE id = ?", id);

    public void MarkUsed(string id, DateTimeOffset? at = null) =>
        _db.Execute("UPDATE favorites SET last_used_at = ? WHERE id = ?", (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds(), id);

    public void Move(string id, int toIndex)
    {
        var list = All();
        var from = list.FindIndex(f => f.Id == id);
        if (from < 0) return;
        var item = list[from];
        list.RemoveAt(from);
        list.Insert(Math.Clamp(toIndex, 0, list.Count), item);
        _db.Transaction(() =>
        {
            for (var i = 0; i < list.Count; i++) _db.Execute("UPDATE favorites SET sort_order = ? WHERE id = ?", i + 1, list[i].Id);
        });
    }

    static Favorite Decode(Row r) => new()
    {
        Id = r.Text("id") ?? "",
        GroupId = r.Text("group_id"),
        Name = r.Text("name") ?? "",
        SshAlias = r.Text("ssh_alias"),
        Host = r.Text("host"),
        Port = r.Int("port") is long p ? (int)p : null,
        Username = r.Text("username"),
        Auth = AuthMethods.Parse(r.Text("auth")),
        KeyPath = r.Text("key_path"),
        KeychainRef = r.Text("keychain_ref"),
        InitialPath = r.Text("initial_path"),
        Colour = r.Text("colour"),
        Icon = r.Text("icon"),
        SortOrder = (int)(r.Int("sort_order") ?? 0),
        LastUsedAt = r.Int("last_used_at") is long t ? DateTimeOffset.FromUnixTimeSeconds(t) : null,
    };
}

/// <summary>Sidebar folders for saved servers ("Clients", "Staging"…). Deleting one keeps its servers, ungrouped.</summary>
public sealed record FavoriteGroup(string Id, string Name, int SortOrder);

public sealed class GroupsStore
{
    readonly Database _db;

    public GroupsStore(Database db) => _db = db;

    public List<FavoriteGroup> All() =>
        _db.Query("SELECT * FROM favorite_groups ORDER BY sort_order, name COLLATE NOCASE")
           .Select(r => new FavoriteGroup(r.Text("id") ?? "", r.Text("name") ?? "", (int)(r.Int("sort_order") ?? 0))).ToList();

    public FavoriteGroup Create(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) throw new ValidationException("Give the group a name.");
        var next = (int)(_db.Query("SELECT COALESCE(MAX(sort_order), 0) + 1 AS n FROM favorite_groups").First().Int("n") ?? 1);
        var g = new FavoriteGroup(Guid.NewGuid().ToString().ToUpperInvariant(), trimmed, next);
        _db.Execute("INSERT INTO favorite_groups (id, name, sort_order) VALUES (?, ?, ?)", g.Id, g.Name, next);
        return g;
    }

    public void Rename(string id, string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) throw new ValidationException("Give the group a name.");
        _db.Execute("UPDATE favorite_groups SET name = ?, updated_at = unixepoch() WHERE id = ?", trimmed, id);
    }

    /// <summary>Its servers stay, ungrouped (the schema sets their group_id to NULL).</summary>
    public void Delete(string id) => _db.Execute("DELETE FROM favorite_groups WHERE id = ?", id);

    public void Move(string favoriteId, string? groupId) =>
        _db.Execute("UPDATE favorites SET group_id = ?, updated_at = unixepoch() WHERE id = ?", groupId, favoriteId);
}
