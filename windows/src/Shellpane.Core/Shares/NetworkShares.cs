using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Shellpane.Core.Shares;

/// <summary>
/// A network share Windows knows about: a mapped drive ("Z:" → \\nas\media), a connection without a letter
/// (\\server\share), or a remembered drive that isn't connected right now. SSHFS-Win drives (\\sshfs\…) are shares too.
/// </summary>
public sealed record NetworkShare(string? DriveLetter, string RemotePath, bool IsConnected, bool IsPersistent)
{
    /// <summary>"Z:" or "" for a share without a letter.</summary>
    public string Letter => DriveLetter ?? "";

    /// <summary>The folder a pane opens: "Z:\" or "\\server\share\".</summary>
    public string Root => DriveLetter != null ? DriveLetter + "\\" : RemotePath.TrimEnd('\\') + "\\";

    /// <summary>"media on nas (Z:)", the way Explorer names it.</summary>
    public string Title
    {
        get
        {
            var parts = RemotePath.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            var name = parts.Length >= 2 ? $"{parts[^1]} on {parts[0]}" : RemotePath;
            return DriveLetter != null ? $"{name} ({DriveLetter})" : name;
        }
    }

    public bool IsSshfs => RemotePath.StartsWith(@"\\sshfs", StringComparison.OrdinalIgnoreCase);
}

public sealed class ShareException : Exception
{
    public ShareException(string message, int code = 0) : base(message) => Code = code;
    public int Code { get; }
    /// <summary>The server wants a username and password (or other ones than Windows tried).</summary>
    public bool NeedsCredentials => Code is NetworkShares.ErrorAccessDenied or NetworkShares.ErrorLogonFailure
        or NetworkShares.ErrorBadUsername or NetworkShares.ErrorInvalidPassword;
    /// <summary>Files are open on the share; disconnecting anyway may lose unsaved work in other apps.</summary>
    public bool FilesOpen => Code is NetworkShares.ErrorOpenFiles or NetworkShares.ErrorDeviceInUse;
}

public interface INetworkShares
{
    IReadOnlyList<NetworkShare> List();
    /// <param name="letter">"Z:", or null for a connection without a letter.</param>
    /// <param name="persistent">Reconnect at sign-in.</param>
    void Map(string remotePath, string? letter, bool persistent, string? user = null, string? password = null);
    /// <param name="name">A drive letter ("Z:") or the share's path.</param>
    void Disconnect(string name, bool force = false, bool forget = true);
    /// <summary>Letters no drive is using, for the Map dialog.</summary>
    IReadOnlyList<string> FreeLetters();
}

/// <summary>Validation shared by every implementation.</summary>
public static class NetworkShares
{
    internal const int ErrorAccessDenied = 5;
    internal const int ErrorBadNetName = 67;
    internal const int ErrorAlreadyAssigned = 85;
    internal const int ErrorInvalidPassword = 86;
    internal const int ErrorBadNetPath = 53;
    internal const int ErrorDeviceInUse = 2404;
    internal const int ErrorOpenFiles = 2401;
    internal const int ErrorLogonFailure = 1326;
    internal const int ErrorBadUsername = 2202;
    internal const int ErrorSessionCredentialConflict = 1219;
    internal const int ErrorNotConnected = 2250;
    internal const int ErrorNoNetwork = 1222;

    /// <summary>Accepts \\server\share, //server/share and smb://server/share; returns \\server\share or null.</summary>
    public static string? NormalizePath(string typed)
    {
        var p = typed.Trim().Trim('"');
        if (p.StartsWith("smb://", StringComparison.OrdinalIgnoreCase)) p = "//" + p[6..];
        p = p.Replace('/', '\\').TrimEnd('\\');
        if (!p.StartsWith(@"\\")) return null;
        var parts = p[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Any(s => s.Any(c => char.IsControl(c) || "<>|\"*?".Contains(c)))) return null;
        return @"\\" + string.Join('\\', parts);
    }

    public static string Describe(int code, string remotePath) => code switch
    {
        ErrorBadNetName or ErrorBadNetPath => $"Windows couldn't find {remotePath}. Check the name, and that you're on the right network or VPN.",
        ErrorAccessDenied or ErrorLogonFailure or ErrorBadUsername or ErrorInvalidPassword => $"{remotePath} didn't accept the login. Check the username and password.",
        ErrorAlreadyAssigned => "That drive letter is already in use. Choose another.",
        ErrorSessionCredentialConflict => $"You're already connected to that server as someone else. Disconnect its other shares first, or use the same username.",
        ErrorOpenFiles or ErrorDeviceInUse => "Files on this share are open in other apps.",
        ErrorNotConnected => "That share isn't connected.",
        ErrorNoNetwork => "There's no network connection.",
        _ => new Win32Exception(code).Message,
    };

    public static INetworkShares ForThisSystem() => OperatingSystem.IsWindows() ? new WindowsNetworkShares() : new MemoryNetworkShares();
}

/// <summary>Windows' own network connections (WNet), the same list as `net use` and Explorer's "Map network drive".</summary>
public sealed class WindowsNetworkShares : INetworkShares
{
    public IReadOnlyList<NetworkShare> List()
    {
        var byKey = new Dictionary<string, NetworkShare>(StringComparer.OrdinalIgnoreCase);
        foreach (var (local, remote) in Enumerate(RESOURCE_CONNECTED))
            byKey[local ?? remote] = new NetworkShare(local, remote, true, false);
        // Remembered drives: reconnected at sign-in. Some aren't connected right now (the server is away).
        foreach (var (local, remote) in Enumerate(RESOURCE_REMEMBERED))
        {
            var key = local ?? remote;
            byKey[key] = byKey.TryGetValue(key, out var connected) ? connected with { IsPersistent = true }
                : new NetworkShare(local, remote, false, true);
        }
        return byKey.Values.OrderBy(s => s.DriveLetter == null).ThenBy(s => s.DriveLetter ?? s.RemotePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IReadOnlyList<string> FreeLetters()
    {
        var used = DriveInfo.GetDrives().Select(d => d.Name[..2].ToUpperInvariant()).ToHashSet();
        foreach (var s in List()) if (s.DriveLetter != null) used.Add(s.DriveLetter.ToUpperInvariant());
        // Explorer offers letters from Z down; A and B are floppies by tradition, C is the system.
        return Enumerable.Range('D', 'Z' - 'D' + 1).Reverse().Select(c => $"{(char)c}:").Where(l => !used.Contains(l)).ToList();
    }

    public void Map(string remotePath, string? letter, bool persistent, string? user = null, string? password = null)
    {
        var path = NetworkShares.NormalizePath(remotePath) ?? throw new ShareException($"“{remotePath}” isn't a share. Use the form \\\\server\\share.");
        var resource = new NETRESOURCE { dwType = RESOURCETYPE_DISK, lpLocalName = letter, lpRemoteName = path };
        var flags = persistent ? CONNECT_UPDATE_PROFILE : CONNECT_TEMPORARY;
        var rc = WNetAddConnection2(ref resource, string.IsNullOrEmpty(password) ? null : password, string.IsNullOrEmpty(user) ? null : user, flags);
        if (rc != 0) throw new ShareException(NetworkShares.Describe(rc, path), rc);
    }

    public void Disconnect(string name, bool force = false, bool forget = true)
    {
        var rc = WNetCancelConnection2(name, forget ? CONNECT_UPDATE_PROFILE : 0, force);
        if (rc != 0) throw new ShareException(NetworkShares.Describe(rc, name), rc);
    }

    static List<(string? Local, string Remote)> Enumerate(uint scope)
    {
        var result = new List<(string?, string)>();
        if (WNetOpenEnum(scope, RESOURCETYPE_DISK, 0, IntPtr.Zero, out var handle) != 0) return result;
        var size = 16 * 1024;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            while (true)
            {
                var count = -1;
                var bytes = size;
                var rc = WNetEnumResource(handle, ref count, buffer, ref bytes);
                if (rc != 0) break;  // ERROR_NO_MORE_ITEMS (259) or an error: either way, done
                var stride = Marshal.SizeOf<NETRESOURCE>();
                for (var i = 0; i < count; i++)
                {
                    var r = Marshal.PtrToStructure<NETRESOURCE>(buffer + i * stride);
                    if (string.IsNullOrEmpty(r.lpRemoteName)) continue;
                    result.Add((string.IsNullOrEmpty(r.lpLocalName) ? null : r.lpLocalName.ToUpperInvariant(), r.lpRemoteName));
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            WNetCloseEnum(handle);
        }
        return result;
    }

    const uint RESOURCE_CONNECTED = 1, RESOURCE_REMEMBERED = 3, RESOURCETYPE_DISK = 1;
    const uint CONNECT_UPDATE_PROFILE = 1, CONNECT_TEMPORARY = 4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NETRESOURCE
    {
        public uint dwScope;
        public uint dwType;
        public uint dwDisplayType;
        public uint dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetAddConnection2W")]
    static extern int WNetAddConnection2(ref NETRESOURCE resource, string? password, string? user, uint flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetCancelConnection2W")]
    static extern int WNetCancelConnection2(string name, uint flags, [MarshalAs(UnmanagedType.Bool)] bool force);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetOpenEnumW")]
    static extern int WNetOpenEnum(uint scope, uint type, uint usage, IntPtr resource, out IntPtr handle);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetEnumResourceW")]
    static extern int WNetEnumResource(IntPtr handle, ref int count, IntPtr buffer, ref int bufferSize);

    [DllImport("mpr.dll")]
    static extern int WNetCloseEnum(IntPtr handle);
}

/// <summary>For tests, screenshots and systems without Windows networking: shares that live in memory.</summary>
public sealed class MemoryNetworkShares : INetworkShares
{
    readonly List<NetworkShare> _shares = [];

    /// <summary>Paths Map refuses with "access denied" unless a username is given (for testing the credentials flow).</summary>
    public HashSet<string> NeedingLogin { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Shares Disconnect refuses (without force) because "files are open".</summary>
    public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Add(NetworkShare share) { lock (_shares) _shares.Add(share); }

    public IReadOnlyList<NetworkShare> List() { lock (_shares) return _shares.ToList(); }

    public IReadOnlyList<string> FreeLetters()
    {
        lock (_shares)
        {
            var used = _shares.Select(s => s.DriveLetter).ToHashSet();
            return Enumerable.Range('D', 'Z' - 'D' + 1).Reverse().Select(c => $"{(char)c}:").Where(l => !used.Contains(l)).ToList();
        }
    }

    public void Map(string remotePath, string? letter, bool persistent, string? user = null, string? password = null)
    {
        var path = NetworkShares.NormalizePath(remotePath) ?? throw new ShareException($"“{remotePath}” isn't a share. Use the form \\\\server\\share.");
        if (NeedingLogin.Contains(path) && string.IsNullOrEmpty(user))
            throw new ShareException(NetworkShares.Describe(NetworkShares.ErrorAccessDenied, path), NetworkShares.ErrorAccessDenied);
        lock (_shares)
        {
            if (letter != null && _shares.Any(s => s.DriveLetter == letter))
                throw new ShareException(NetworkShares.Describe(NetworkShares.ErrorAlreadyAssigned, path), NetworkShares.ErrorAlreadyAssigned);
            _shares.RemoveAll(s => s.DriveLetter == null && letter == null && s.RemotePath == path);
            _shares.Add(new NetworkShare(letter, path, true, persistent));
        }
    }

    public void Disconnect(string name, bool force = false, bool forget = true)
    {
        lock (_shares)
        {
            var share = _shares.FirstOrDefault(s => string.Equals(s.DriveLetter, name, StringComparison.OrdinalIgnoreCase) ||
                                                    string.Equals(s.RemotePath, name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ShareException(NetworkShares.Describe(NetworkShares.ErrorNotConnected, name), NetworkShares.ErrorNotConnected);
            if (Busy.Contains(share.RemotePath) && !force)
                throw new ShareException(NetworkShares.Describe(NetworkShares.ErrorOpenFiles, name), NetworkShares.ErrorOpenFiles);
            _shares.Remove(share);
            if (!forget && share.IsPersistent) _shares.Add(share with { IsConnected = false });
        }
    }
}
