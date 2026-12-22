using System.Buffers.Binary;
using System.Text;

namespace Shellpane.Core.Sftp;

// SFTP v3 wire format (draft-ietf-secsh-filexfer-02): big-endian integers, strings as uint32 length + raw bytes.

internal sealed class WireWriter
{
    readonly MemoryStream _data;

    /// <param name="capacity">Room for the whole packet, when the caller knows it: a 32 KB write then isn't copied as it grows.</param>
    public WireWriter(int capacity = 128)
    {
        _data = new MemoryStream(capacity + 4);
        _data.SetLength(4);  // the packet's length goes here, see Framed
        _data.Position = 4;
    }

    public void Byte(byte v) => _data.WriteByte(v);

    public void UInt32(uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        _data.Write(b);
    }

    public void UInt64(ulong v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, v);
        _data.Write(b);
    }

    public void String(ReadOnlySpan<byte> bytes)
    {
        UInt32((uint)bytes.Length);
        _data.Write(bytes);
    }

    public void String(string s) => String(Encoding.UTF8.GetBytes(s));

    public void Attributes(FileAttributes a)
    {
        uint flags = 0;
        if (a.Size != null) flags |= AttrFlag.Size;
        if (a.Uid != null && a.Gid != null) flags |= AttrFlag.UidGid;
        if (a.Permissions != null) flags |= AttrFlag.Permissions;
        if (a.AccessTime != null && a.ModificationTime != null) flags |= AttrFlag.AcModTime;
        UInt32(flags);
        if (a.Size is ulong size) UInt64(size);
        if (a.Uid is uint uid && a.Gid is uint gid) { UInt32(uid); UInt32(gid); }
        if (a.Permissions is uint p) UInt32(p);
        if (a.AccessTime is uint at && a.ModificationTime is uint mt) { UInt32(at); UInt32(mt); }
    }

    /// <summary>Prefixed with the uint32 packet length.</summary>
    public ReadOnlyMemory<byte> Framed()
    {
        var packet = _data.GetBuffer().AsMemory(0, (int)_data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(packet.Span, (uint)(packet.Length - 4));
        return packet;
    }
}

internal sealed class WireReader
{
    readonly byte[] _data;
    int _offset;

    public WireReader(byte[] data, int offset = 0)
    {
        _data = data;
        _offset = offset;
    }

    public bool IsAtEnd => _offset >= _data.Length;

    ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || _data.Length - _offset < n) throw new SftpException("The server sent something unexpected: truncated packet");
        var span = _data.AsSpan(_offset, n);
        _offset += n;
        return span;
    }

    public byte Byte() => Take(1)[0];
    public uint UInt32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
    public ulong UInt64() => BinaryPrimitives.ReadUInt64BigEndian(Take(8));

    public byte[] Bytes()
    {
        var n = UInt32();
        if (n > 64 * 1024 * 1024) throw new SftpException($"The server sent something unexpected: string too long ({n})");
        return Take((int)n).ToArray();
    }

    public string String() => RemoteName.Decode(Bytes());

    public FileAttributes Attributes()
    {
        var flags = UInt32();
        ulong? size = null; uint? uid = null, gid = null, perms = null, at = null, mt = null;
        if ((flags & AttrFlag.Size) != 0) size = UInt64();
        if ((flags & AttrFlag.UidGid) != 0) { uid = UInt32(); gid = UInt32(); }
        if ((flags & AttrFlag.Permissions) != 0) perms = UInt32();
        if ((flags & AttrFlag.AcModTime) != 0) { at = UInt32(); mt = UInt32(); }
        if ((flags & AttrFlag.Extended) != 0)
        {
            var count = UInt32();
            for (var i = 0; i < count; i++) { Bytes(); Bytes(); }
        }
        return new FileAttributes { Size = size, Uid = uid, Gid = gid, Permissions = perms, AccessTime = at, ModificationTime = mt };
    }
}

internal static class AttrFlag
{
    public const uint Size = 0x0000_0001;
    public const uint UidGid = 0x0000_0002;
    public const uint Permissions = 0x0000_0004;
    public const uint AcModTime = 0x0000_0008;
    public const uint Extended = 0x8000_0000;
}

internal enum PacketType : byte
{
    Init = 1, Version = 2,
    Open = 3, Close = 4, Read = 5, Write = 6, Lstat = 7, Fstat = 8,
    Setstat = 9, Fsetstat = 10, Opendir = 11, Readdir = 12, Remove = 13,
    Mkdir = 14, Rmdir = 15, Realpath = 16, Stat = 17, Rename = 18,
    Readlink = 19, Symlink = 20,
    Status = 101, Handle = 102, Data = 103, Name = 104, Attrs = 105,
    Extended = 200, ExtendedReply = 201,
}
