using System.Text.Json;
using System.Text.Json.Serialization;
using Shellpane.Core.Transfer;

namespace Shellpane.Core.Storage;

/// <summary>
/// Servers, groups and saved syncs as a file, to back up or move to another computer. The same format as the Mac app's
/// "Export Servers…", so a file exported on one opens on the other. Never contains passwords, passphrases or
/// Credential Manager references: the new computer asks once on first connect.
/// </summary>
public sealed class Backup
{
    public sealed class Group
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
    }

    public sealed class Server
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("groupID")] public string? GroupId { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("sshAlias")] public string? SshAlias { get; set; }
        [JsonPropertyName("host")] public string? Host { get; set; }
        [JsonPropertyName("port")] public int? Port { get; set; }
        [JsonPropertyName("username")] public string? Username { get; set; }
        [JsonPropertyName("auth")] public string Auth { get; set; } = "auto";
        [JsonPropertyName("keyPath")] public string? KeyPath { get; set; }
        [JsonPropertyName("initialPath")] public string? InitialPath { get; set; }
        [JsonPropertyName("colour")] public string? Colour { get; set; }
        [JsonPropertyName("icon")] public string? Icon { get; set; }
    }

    public sealed class Sync
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("leftServerID")] public string? LeftServerId { get; set; }
        [JsonPropertyName("leftPath")] public string LeftPath { get; set; } = "";
        [JsonPropertyName("rightServerID")] public string? RightServerId { get; set; }
        [JsonPropertyName("rightPath")] public string RightPath { get; set; } = "";
        [JsonPropertyName("options")] public SyncOptions Options { get; set; } = new();
    }

    [JsonPropertyName("format")] public string Format { get; set; } = "shellpane-backup";
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("groups")] public List<Group> Groups { get; set; } = [];
    [JsonPropertyName("servers")] public List<Server> Servers { get; set; } = [];
    [JsonPropertyName("syncs")] public List<Sync> Syncs { get; set; } = [];

    public sealed record ImportResult(int Groups, int Servers, int Syncs, int Skipped);
}

public static class BackupIO
{
    static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Export(FavoritesStore favorites, GroupsStore groups, SyncletsStore synclets)
    {
        var b = new Backup
        {
            Groups = groups.All().Select(g => new Backup.Group { Id = g.Id, Name = g.Name }).ToList(),
            Servers = favorites.All().Select(f => new Backup.Server
            {
                Id = f.Id, GroupId = f.GroupId, Name = f.Name, SshAlias = f.SshAlias, Host = f.Host, Port = f.Port, Username = f.Username,
                Auth = f.Auth.Raw(), KeyPath = f.KeyPath, InitialPath = f.InitialPath, Colour = f.Colour, Icon = f.Icon,
            }).ToList(),
            Syncs = synclets.All().Select(s => new Backup.Sync
            {
                Id = s.Id, Name = s.Name,
                LeftServerId = s.LeftFavoriteId, LeftPath = s.LeftFavoriteId == null ? LocalPathCodec.ToStored(s.LeftPath) : s.LeftPath,
                RightServerId = s.RightFavoriteId, RightPath = s.RightFavoriteId == null ? LocalPathCodec.ToStored(s.RightPath) : s.RightPath,
                Options = s.Options,
            }).ToList(),
        };
        return JsonSerializer.SerializeToUtf8Bytes(b, Options);
    }

    /// <summary>Adds what isn't there yet. A server with the same name and destination counts as already there.</summary>
    public static Backup.ImportResult Import(byte[] data, FavoritesStore favorites, GroupsStore groups, SyncletsStore synclets)
    {
        Backup? b;
        try { b = JsonSerializer.Deserialize<Backup>(data, Options); }
        catch (JsonException e) { throw new ValidationException("This isn't a Shellpane servers file: " + e.Message); }
        if (b == null || b.Format != "shellpane-backup" || b.Version != 1)
            throw new ValidationException("This isn't a Shellpane servers file, or it comes from a newer version of Shellpane.");
        int addedGroups = 0, addedServers = 0, addedSyncs = 0, skipped = 0;
        var groupMap = new Dictionary<string, string>();
        var existingGroups = groups.All();
        foreach (var g in b.Groups)
        {
            if (existingGroups.FirstOrDefault(e => e.Name == g.Name) is FavoriteGroup same) { groupMap[g.Id] = same.Id; continue; }
            groupMap[g.Id] = groups.Create(g.Name).Id;
            addedGroups++;
        }
        var serverMap = new Dictionary<string, string>();
        var existing = favorites.All();
        foreach (var s in b.Servers)
        {
            var f = new Favorite
            {
                Name = s.Name, SshAlias = s.SshAlias, Host = s.Host, Port = s.Port, Username = s.Username, Auth = AuthMethods.Parse(s.Auth),
                KeyPath = s.KeyPath, KeychainRef = Guid.NewGuid().ToString().ToUpperInvariant(), InitialPath = s.InitialPath,
                Colour = s.Colour, Icon = s.Icon, GroupId = s.GroupId != null && groupMap.TryGetValue(s.GroupId, out var gid) ? gid : null,
            };
            if (existing.FirstOrDefault(e => e.Name == f.Name && e.Target == f.Target) is Favorite same)
            {
                serverMap[s.Id] = same.Id;
                skipped++;
                continue;
            }
            favorites.Save(f);
            serverMap[s.Id] = f.Id;
            addedServers++;
        }
        var existingSyncs = synclets.All();
        foreach (var y in b.Syncs)
        {
            string? Map(string? id) => id != null && serverMap.TryGetValue(id, out var v) ? v : null;
            var left = Map(y.LeftServerId);
            var right = Map(y.RightServerId);
            var leftPath = left == null ? LocalPathCodec.FromStored(y.LeftPath) : y.LeftPath;
            var rightPath = right == null ? LocalPathCodec.FromStored(y.RightPath) : y.RightPath;
            if (existingSyncs.Any(e => e.Name == y.Name && e.LeftPath == leftPath && e.RightPath == rightPath)) { skipped++; continue; }
            synclets.Save(new Synclet(Synclet.NewId(), y.Name, left, leftPath, right, rightPath, y.Options));
            addedSyncs++;
        }
        return new Backup.ImportResult(addedGroups, addedServers, addedSyncs, skipped);
    }
}
