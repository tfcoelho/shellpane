namespace Shellpane.Core.Sftp;

/// <summary>
/// An SFTP v3 client over a <see cref="ProcessTransport"/>. Requests are pipelined: many can be in flight,
/// replies are matched by request id. Safe to call from any thread.
/// </summary>
public sealed partial class SftpClient : IDisposable
{
    readonly object _lock = new();
    uint _nextId = 1;
    readonly Dictionary<uint, TaskCompletionSource<Reply>> _pending = new();
    TaskCompletionSource<(uint, Dictionary<string, string>)>? _versionWaiter;
    SftpException? _closedError;
    /// <summary>Close was called; the process may take a moment longer to end.</summary>
    bool _closing;

    /// <summary>Largest read/write we ask for. 32 KB is what every SFTP server accepts.</summary>
    public const uint ChunkSize = 32 * 1024;
    /// <summary>Outstanding reads/writes per file transfer. OpenSSH's sftp uses 64.</summary>
    public const int PipelineDepth = 64;

    internal readonly record struct Reply(PacketType Type, WireReader Reader);

    public SftpClient(ProcessTransport transport)
    {
        Transport = transport;
        transport.OnPacket = Handle;
        transport.OnClose = detail => Fail(new SftpConnectionClosedException(detail));
    }

    /// <summary>
    /// A client that has already ended, for a pane that remembers a server from last time: it's shown as not connected, and
    /// nothing connects until someone asks.
    /// </summary>
    public static SftpClient NotConnected()
    {
        var c = new SftpClient(new ProcessTransport("ssh", []));
        c._closedError = new SftpConnectionClosedException("Not connected.");
        return c;
    }

    public ProcessTransport Transport { get; }
    public uint ServerVersion { get; private set; }
    public IReadOnlyDictionary<string, string> Extensions { get; private set; } = new Dictionary<string, string>();

    public bool IsClosed
    {
        get { lock (_lock) return _closing || _closedError != null; }
    }

    /// <summary>Raised once, on a thread-pool thread, when the connection ends.</summary>
    public event Action<string>? Closed;

    /// <summary>Starts the process and does the SFTP handshake.</summary>
    public async Task ConnectAsync()
    {
        var waiter = new TaskCompletionSource<(uint, Dictionary<string, string>)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) _versionWaiter = waiter;
        Transport.Start();
        var w = new WireWriter();
        w.Byte((byte)PacketType.Init);
        w.UInt32(3);
        // If the program has already exited, the send fails; the reader then reports why it exited (ssh's own words),
        // which says more than "closed while sending", so leave the waiter to it.
        try { await Transport.SendAsync(w.Framed()).ConfigureAwait(false); }
        catch (SftpConnectionClosedException) { }
        catch (Exception e) { TakeVersionWaiter()?.TrySetException(e); }
        var (version, ext) = await waiter.Task.ConfigureAwait(false);
        if (version < 3) throw new SftpException($"The server sent an unexpected reply: server speaks SFTP version {version}");
        lock (_lock)
        {
            ServerVersion = version;
            Extensions = ext;
        }
    }

    public void Close()
    {
        lock (_lock) _closing = true;
        Transport.Close();
    }
    public void Dispose() => Close();

    // Plumbing

    TaskCompletionSource<(uint, Dictionary<string, string>)>? TakeVersionWaiter()
    {
        lock (_lock)
        {
            var w = _versionWaiter;
            _versionWaiter = null;
            return w;
        }
    }

    void Handle(byte[] packet)
    {
        var r = new WireReader(packet);
        try
        {
            var raw = r.Byte();
            if (!Enum.IsDefined(typeof(PacketType), raw)) return;
            var type = (PacketType)raw;
            if (type == PacketType.Version)
            {
                var version = r.UInt32();
                var ext = new Dictionary<string, string>();
                while (!r.IsAtEnd) ext[r.String()] = r.String();
                TakeVersionWaiter()?.TrySetResult((version, ext));
                return;
            }
            var id = r.UInt32();
            TaskCompletionSource<Reply>? c;
            lock (_lock)
            {
                _pending.Remove(id, out c);
            }
            c?.TrySetResult(new Reply(type, r));
        }
        catch (SftpException)
        {
            Fail(new SftpException("The server sent something unexpected: unreadable packet"));
            Transport.Close();
        }
    }

    void Fail(SftpException error)
    {
        List<TaskCompletionSource<Reply>> waiters;
        TaskCompletionSource<(uint, Dictionary<string, string>)>? version;
        bool first;
        lock (_lock)
        {
            first = _closedError == null;
            _closedError ??= error;
            waiters = _pending.Values.ToList();
            _pending.Clear();
            version = _versionWaiter;
            _versionWaiter = null;
        }
        foreach (var c in waiters) c.TrySetException(error);
        version?.TrySetException(error);
        if (first) Closed?.Invoke(error.Message);
    }

    async Task<Reply> RequestAsync(PacketType type, string? path, Action<WireWriter> build, int capacity = 128)
    {
        var w = new WireWriter(capacity);
        w.Byte((byte)type);
        var completion = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint id;
        lock (_lock)
        {
            if (_closedError != null) throw _closedError;
            id = _nextId++;
            _pending[id] = completion;
        }
        w.UInt32(id);
        build(w);
        try
        {
            await Transport.SendAsync(w.Framed()).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            lock (_lock) _pending.Remove(id);
            completion.TrySetException(e);
        }
        var reply = await completion.Task.ConfigureAwait(false);
        if (reply.Type == PacketType.Status)
        {
            var r = reply.Reader;
            var code = (StatusCode)r.UInt32();
            string message;
            try { message = r.String(); } catch (SftpException) { message = ""; }
            if (code is StatusCode.Ok or StatusCode.Eof) return new Reply(reply.Type, new WireReader(Rewind(code)));
            throw new SftpStatusException(code, message, path);
        }
        return reply;
    }

    /// <summary>A status reply's reader positioned at the code, so callers can check for EOF.</summary>
    static byte[] Rewind(StatusCode code)
    {
        var b = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, (uint)code);
        return b;
    }

    static void ExpectStatus(Reply reply)
    {
        if (reply.Type != PacketType.Status) throw new SftpException($"The server sent an unexpected reply: {reply.Type} instead of status");
    }

    static bool IsEof(Reply reply)
    {
        if (reply.Type != PacketType.Status) return false;
        try { return reply.Reader.UInt32() == (uint)StatusCode.Eof; } catch { return false; }
    }

    // Operations

    public async Task<string> RealpathAsync(string path)
    {
        var reply = await RequestAsync(PacketType.Realpath, path, w => w.String(path)).ConfigureAwait(false);
        if (reply.Type != PacketType.Name || reply.Reader.UInt32() < 1)
            throw new SftpException($"The server sent an unexpected reply: realpath returned {reply.Type}");
        return reply.Reader.String();
    }

    public Task<FileAttributes> StatAsync(string path) => AttrsAsync(PacketType.Stat, path);
    public Task<FileAttributes> LstatAsync(string path) => AttrsAsync(PacketType.Lstat, path);

    async Task<FileAttributes> AttrsAsync(PacketType type, string path)
    {
        var reply = await RequestAsync(type, path, w => w.String(path)).ConfigureAwait(false);
        if (reply.Type != PacketType.Attrs) throw new SftpException($"The server sent an unexpected reply: {type} returned {reply.Type}");
        return reply.Reader.Attributes();
    }

    public async Task<FileAttributes> FstatAsync(RemoteHandle handle)
    {
        var reply = await RequestAsync(PacketType.Fstat, null, w => w.String(handle.Raw)).ConfigureAwait(false);
        if (reply.Type != PacketType.Attrs) throw new SftpException($"The server sent an unexpected reply: fstat returned {reply.Type}");
        return reply.Reader.Attributes();
    }

    public async Task<RemoteHandle> OpenAsync(string path, OpenFlags flags, FileAttributes? attributes = null)
    {
        var reply = await RequestAsync(PacketType.Open, path, w =>
        {
            w.String(path);
            w.UInt32((uint)flags);
            w.Attributes(attributes ?? new FileAttributes());
        }).ConfigureAwait(false);
        if (reply.Type != PacketType.Handle) throw new SftpException($"The server sent an unexpected reply: open returned {reply.Type}");
        return new RemoteHandle(reply.Reader.Bytes());
    }

    public async Task CloseAsync(RemoteHandle handle) =>
        ExpectStatus(await RequestAsync(PacketType.Close, null, w => w.String(handle.Raw)).ConfigureAwait(false));

    /// <summary>null at end of file. May return fewer bytes than asked for.</summary>
    public async Task<byte[]?> ReadAsync(RemoteHandle handle, ulong offset, uint length)
    {
        var reply = await RequestAsync(PacketType.Read, null, w =>
        {
            w.String(handle.Raw);
            w.UInt64(offset);
            w.UInt32(length);
        }).ConfigureAwait(false);
        if (IsEof(reply)) return null;
        if (reply.Type != PacketType.Data) throw new SftpException($"The server sent an unexpected reply: read returned {reply.Type}");
        return reply.Reader.Bytes();
    }

    public async Task WriteAsync(RemoteHandle handle, ulong offset, ReadOnlyMemory<byte> data)
    {
        ExpectStatus(await RequestAsync(PacketType.Write, null, w =>
        {
            w.String(handle.Raw);
            w.UInt64(offset);
            w.String(data.Span);
        }, data.Length + handle.Raw.Length + 32).ConfigureAwait(false));
    }

    /// <summary>Most folder reads asked for at once. Each brings about 100 names from OpenSSH.</summary>
    const int ReaddirDepth = 16;

    /// <summary>
    /// Lists a directory, without "." and "..". Symlinks get their target type filled in. Reads are pipelined, starting
    /// with two (a small folder's names, and "that was all") and doubling, so a big folder on a faraway server takes a
    /// few round trips rather than one per hundred files.
    /// </summary>
    public async Task<List<FileEntry>> ListAsync(string path)
    {
        var reply = await RequestAsync(PacketType.Opendir, path, w => w.String(path)).ConfigureAwait(false);
        if (reply.Type != PacketType.Handle) throw new SftpException($"The server sent an unexpected reply: opendir returned {reply.Type}");
        var handle = new RemoteHandle(reply.Reader.Bytes());
        var entries = new List<FileEntry>();
        try
        {
            var asked = new Queue<Task<Reply>>();
            var depth = 2;
            var ended = false;
            while (true)
            {
                while (!ended && asked.Count < depth) asked.Enqueue(RequestAsync(PacketType.Readdir, path, w => w.String(handle.Raw)));
                if (asked.Count == 0) break;
                Reply batch;
                try { batch = await asked.Dequeue().ConfigureAwait(false); }
                catch (SftpStatusException) when (ended) { continue; }  // asked past the end: some servers call that an error
                catch
                {
                    // The other reads fail the same way; look at each so none is reported as an error nobody handled.
                    foreach (var t in asked) _ = t.ContinueWith(x => x.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    throw;
                }
                if (IsEof(batch)) { ended = true; continue; }
                depth = Math.Min(depth * 2, ReaddirDepth);
                if (batch.Type != PacketType.Name) throw new SftpException($"The server sent an unexpected reply: readdir returned {batch.Type}");
                var count = batch.Reader.UInt32();
                for (var i = 0; i < count; i++)
                {
                    var raw = batch.Reader.Bytes();
                    batch.Reader.Bytes();  // longname: ls -l style, not parsed
                    var attrs = batch.Reader.Attributes();
                    var name = RemoteName.Decode(raw);
                    if (name is "." or "..") continue;
                    entries.Add(new FileEntry(name, RemotePath.Join(path, name), attrs, raw));
                }
            }
        }
        finally
        {
            // The names are here: no need to wait another round trip for the server to say it closed the folder.
            _ = CloseAsync(handle).ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        // Resolve symlink targets in parallel; a dangling link just stays a link.
        var links = Enumerable.Range(0, entries.Count).Where(i => entries[i].Attributes.FileType == FileType.Symlink).ToList();
        if (links.Count > 0)
        {
            var types = await Task.WhenAll(links.Select(async i =>
            {
                try { return (i, (FileType?)(await StatAsync(entries[i].Path).ConfigureAwait(false)).FileType); }
                catch { return (i, (FileType?)null); }
            })).ConfigureAwait(false);
            foreach (var (i, t) in types)
                if (t != null) entries[i] = entries[i] with { TargetType = t };
        }
        return entries;
    }

    public async Task MkdirAsync(string path, uint? permissions = null) =>
        ExpectStatus(await RequestAsync(PacketType.Mkdir, path, w =>
        {
            w.String(path);
            w.Attributes(new FileAttributes { Permissions = permissions });
        }).ConfigureAwait(false));

    public async Task RmdirAsync(string path) =>
        ExpectStatus(await RequestAsync(PacketType.Rmdir, path, w => w.String(path)).ConfigureAwait(false));

    public async Task RemoveAsync(string path) =>
        ExpectStatus(await RequestAsync(PacketType.Remove, path, w => w.String(path)).ConfigureAwait(false));

    /// <summary>Fails if <paramref name="to"/> exists (SFTP v3 semantics). Use PosixRenameAsync to overwrite.</summary>
    public async Task RenameAsync(string from, string to) =>
        ExpectStatus(await RequestAsync(PacketType.Rename, from, w =>
        {
            w.String(from);
            w.String(to);
        }).ConfigureAwait(false));

    public bool SupportsPosixRename
    {
        get { lock (_lock) return Extensions.ContainsKey("posix-rename@openssh.com"); }
    }

    /// <summary>Atomic rename that replaces <paramref name="to"/> (OpenSSH extension). Falls back to remove + rename.</summary>
    public async Task PosixRenameAsync(string from, string to)
    {
        if (SupportsPosixRename)
        {
            ExpectStatus(await RequestAsync(PacketType.Extended, from, w =>
            {
                w.String("posix-rename@openssh.com");
                w.String(from);
                w.String(to);
            }).ConfigureAwait(false));
        }
        else
        {
            try { await RemoveAsync(to).ConfigureAwait(false); } catch { }
            await RenameAsync(from, to).ConfigureAwait(false);
        }
    }

    public async Task SetstatAsync(string path, FileAttributes attributes) =>
        ExpectStatus(await RequestAsync(PacketType.Setstat, path, w =>
        {
            w.String(path);
            w.Attributes(attributes);
        }).ConfigureAwait(false));

    public async Task<string> ReadlinkAsync(string path)
    {
        var reply = await RequestAsync(PacketType.Readlink, path, w => w.String(path)).ConfigureAwait(false);
        if (reply.Type != PacketType.Name || reply.Reader.UInt32() < 1)
            throw new SftpException($"The server sent an unexpected reply: readlink returned {reply.Type}");
        return reply.Reader.String();
    }
}
