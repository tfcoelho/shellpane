using System.Security.Cryptography;
using Shellpane.Core.Sftp;

namespace Shellpane.Core.Transfer;

/// <summary>
/// A remote file opened in a local editor. Download to a private temp folder, then on every save upload it back,
/// unless someone else changed the file on the server meanwhile.
/// </summary>
public sealed class RemoteEditSession
{
    public enum UploadResult { Uploaded, Unchanged, RemoteChanged }

    readonly object _lock = new();
    uint? _remoteMTime;
    ulong? _remoteSize;
    string? _lastUploadedHash;

    RemoteEditSession(string remotePath, string localPath, SftpClient client)
    {
        RemotePathValue = remotePath;
        LocalPath = localPath;
        Client = client;
    }

    public string RemotePathValue { get; }
    public string LocalPath { get; }
    /// <summary>The connection saves go through; a new one after it dropped.</summary>
    public SftpClient Client { get; set; }

    public static async Task<RemoteEditSession> OpenAsync(string remotePath, SftpClient client, string editRoot)
    {
        var dir = Path.Combine(editRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var local = Path.Combine(dir, FileNames.LocalSafe(RemotePath.LastComponent(remotePath)));
        await client.DownloadAsync(remotePath, local).ConfigureAwait(false);
        var attrs = await client.StatAsync(remotePath).ConfigureAwait(false);
        var session = new RemoteEditSession(remotePath, local, client)
        {
            _remoteMTime = attrs.ModificationTime,
            _remoteSize = attrs.Size,
            _lastUploadedHash = Hash(local),
        };
        return session;
    }

    internal static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>Call after the local file changed. <paramref name="force"/> uploads even if the server copy moved on.</summary>
    public async Task<UploadResult> UploadIfChangedAsync(bool force = false)
    {
        var hash = Hash(LocalPath);
        string? known; uint? mtime; ulong? size;
        lock (_lock) (known, mtime, size) = (_lastUploadedHash, _remoteMTime, _remoteSize);
        if (hash == known && !force) return UploadResult.Unchanged;
        if (!force)
        {
            FileAttributes? now = null;
            try { now = await Client.StatAsync(RemotePathValue).ConfigureAwait(false); } catch { }
            if (now != null && (now.ModificationTime != mtime || now.Size != size)) return UploadResult.RemoteChanged;
        }
        await Client.UploadAsync(LocalPath, RemotePathValue).ConfigureAwait(false);
        var after = await Client.StatAsync(RemotePathValue).ConfigureAwait(false);
        lock (_lock)
        {
            _lastUploadedHash = hash;
            _remoteMTime = after.ModificationTime;
            _remoteSize = after.Size;
        }
        return UploadResult.Uploaded;
    }

    /// <summary>Drops the local copy.</summary>
    public void Close()
    {
        try { Directory.Delete(Path.GetDirectoryName(LocalPath)!, true); } catch { }
    }
}
