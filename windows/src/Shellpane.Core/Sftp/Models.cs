using System.Text;

namespace Shellpane.Core.Sftp;

public enum FileType { Directory, Regular, Symlink, Other, Unknown }

/// <summary>SFTP v3 attributes. Every field is optional, as on the wire.</summary>
public sealed record FileAttributes
{
    public ulong? Size { get; init; }
    public uint? Uid { get; init; }
    public uint? Gid { get; init; }
    public uint? Permissions { get; init; }
    public uint? AccessTime { get; init; }
    public uint? ModificationTime { get; init; }

    public FileType FileType => Permissions is not uint p ? FileType.Unknown : (p & 0xF000) switch
    {
        0x4000 => FileType.Directory,
        0x8000 => FileType.Regular,
        0xA000 => FileType.Symlink,
        _ => FileType.Other,
    };

    public DateTimeOffset? ModificationDate =>
        ModificationTime is uint t ? DateTimeOffset.FromUnixTimeSeconds(t) : null;

    /// <summary>"rwxr-xr-x"</summary>
    public string PermissionString
    {
        get
        {
            if (Permissions is not uint p) return "";
            var chars = "rwx";
            var sb = new StringBuilder(9);
            for (var i = 0; i < 9; i++) sb.Append((p & (1u << (8 - i))) != 0 ? chars[i % 3] : '-');
            return sb.ToString();
        }
    }
}

/// <summary>One item in a folder listing, on the server or on this PC.</summary>
public sealed record FileEntry
{
    public FileEntry(string name, string path, FileAttributes attributes, byte[]? rawName = null, FileType? targetType = null)
    {
        Name = name;
        Path = path;
        Attributes = attributes;
        _rawName = rawName;
        TargetType = targetType;
    }

    public string Name { get; init; }
    /// <summary>The name exactly as the server sent it.</summary>
    public byte[] RawName
    {
        get => _rawName ?? Encoding.UTF8.GetBytes(Name);
        init => _rawName = value;
    }
    /// <summary>Kept only when it came from a server: a folder of thousands of local files doesn't need every name twice.</summary>
    readonly byte[]? _rawName;
    public string Path { get; init; }
    public FileAttributes Attributes { get; init; }
    /// <summary>For symlinks: the type of what the link points to, when known.</summary>
    public FileType? TargetType { get; init; }
    /// <summary>Hidden by the filesystem rather than by a leading dot (Windows' Hidden attribute).</summary>
    public bool HiddenByAttribute { get; init; }

    public bool IsDirectory =>
        Attributes.FileType == FileType.Directory || (Attributes.FileType == FileType.Symlink && TargetType == FileType.Directory);

    public bool IsHidden => Name.StartsWith('.') || HiddenByAttribute;
}

public enum StatusCode : uint
{
    Ok = 0, Eof = 1, NoSuchFile = 2, PermissionDenied = 3, Failure = 4,
    BadMessage = 5, NoConnection = 6, ConnectionLost = 7, Unsupported = 8,
}

public class SftpException : Exception
{
    public SftpException(string message) : base(message) { }
}

/// <summary>The server answered a request with an error status.</summary>
public sealed class SftpStatusException : SftpException
{
    public SftpStatusException(StatusCode code, string serverMessage, string? path)
        : base(Describe(code, serverMessage, path))
    {
        Code = code;
        ServerMessage = serverMessage;
        RemotePathValue = path;
    }

    public StatusCode Code { get; }
    public string ServerMessage { get; }
    public string? RemotePathValue { get; }

    static string Describe(StatusCode code, string message, string? path)
    {
        var subject = path is null ? "The item" : $"“{RemotePath.LastComponent(path)}”";
        return code switch
        {
            StatusCode.NoSuchFile => $"{subject} doesn't exist on the server.",
            StatusCode.PermissionDenied => $"You don't have permission to access {subject}.",
            StatusCode.Unsupported => "The server doesn't support this operation.",
            _ => string.IsNullOrEmpty(message) ? $"The server reported an error ({code})." : message,
        };
    }
}

/// <summary>The ssh process ended: nothing more will work on this connection.</summary>
public sealed class SftpConnectionClosedException : SftpException
{
    public SftpConnectionClosedException(string detail)
        : base(string.IsNullOrWhiteSpace(detail) ? "The connection closed." : detail) => Detail = detail;

    public string Detail { get; }
}

[Flags]
public enum OpenFlags : uint
{
    Read = 0x01, Write = 0x02, Append = 0x04, Create = 0x08, Truncate = 0x10, Exclusive = 0x20,
}

public sealed class RemoteHandle
{
    internal RemoteHandle(byte[] raw) => Raw = raw;
    internal byte[] Raw { get; }
}

/// <summary>Paths on the server: always "/"-separated, whatever this PC uses.</summary>
public static class RemotePath
{
    public static string Join(string dir, string name)
    {
        if (dir.Length == 0) return name;
        return dir.EndsWith('/') ? dir + name : dir + "/" + name;
    }

    public static string Parent(string path)
    {
        if (path == "/") return "/";
        var trimmed = path.EndsWith('/') ? path[..^1] : path;
        var slash = trimmed.LastIndexOf('/');
        if (slash < 0) return ".";
        return slash == 0 ? "/" : trimmed[..slash];
    }

    public static string LastComponent(string path)
    {
        var trimmed = path.Length > 1 && path.EndsWith('/') ? path[..^1] : path;
        var slash = trimmed.LastIndexOf('/');
        return slash < 0 ? trimmed : trimmed[(slash + 1)..];
    }

    /// <summary>
    /// What someone typed into the path bar, as an absolute path: "~" and "~/x" from <paramref name="home"/>,
    /// relative paths from <paramref name="current"/>, "." and ".." worked out. With <paramref name="acceptsHostPrefix"/>,
    /// a pasted "host:/path" or "user@host:/path" counts as its path; as in scp, a relative path after "host:" starts from home.
    /// </summary>
    public static string Resolve(string typed, string current, string home, bool acceptsHostPrefix = false)
    {
        var text = typed.Trim();
        var @base = current;
        if (acceptsHostPrefix && !text.StartsWith('/') && !text.StartsWith('~'))
        {
            var colon = text.IndexOf(':');
            if (colon >= 0 && !text[..colon].Contains('/'))
            {
                text = text[(colon + 1)..];
                @base = home;
            }
        }
        if (text.Length == 0) text = @base;
        if (text == "~") text = home;
        else if (text.StartsWith("~/")) text = Join(home, text[2..]);
        else if (!text.StartsWith('/')) text = Join(@base, text);
        var parts = new List<string>();
        foreach (var part in text.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }
}

/// <summary>SFTP filenames are bytes. Decode as UTF-8, fall back to Latin-1 so any name can be shown.</summary>
public static class RemoteName
{
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }
}
