using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace Shellpane.Core.Sftp;

/// <summary>
/// Runs a child process that speaks SFTP on stdin/stdout: <c>ssh.exe … -s host sftp</c> in the app,
/// <c>sftp-server</c> in tests. Packets are framed by a uint32 length.
/// </summary>
public sealed class ProcessTransport : IDisposable
{
    public delegate string ExitDescriber(int status, string stderr);

    readonly Process _process;
    readonly ExitDescriber _describeExit;
    readonly object _lock = new();
    /// <summary>Concurrent senders would interleave packets.</summary>
    readonly SemaphoreSlim _sendLock = new(1, 1);
    readonly StringBuilder _stderr = new();
    bool _finished;
    bool _started;
    Task? _stderrTask;

    internal Action<byte[]>? OnPacket;
    internal Action<string>? OnClose;

    public ProcessTransport(string executable, IEnumerable<string> arguments, IDictionary<string, string?>? environment = null,
                            string? workingDirectory = null, ExitDescriber? describeExit = null)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in arguments) info.ArgumentList.Add(a);
        if (environment != null)
        {
            foreach (var (k, v) in environment)
            {
                if (v is null) info.Environment.Remove(k); else info.Environment[k] = v;
            }
        }
        if (workingDirectory != null) info.WorkingDirectory = workingDirectory;
        _process = new Process { StartInfo = info };
        _describeExit = describeExit ?? DefaultDescription;
        CommandLine = new[] { executable }.Concat(info.ArgumentList).ToArray();
    }

    public static string DefaultDescription(int status, string stderr)
    {
        var text = stderr.Trim();
        return text.Length == 0 ? $"The connection closed (exit code {status})." : text;
    }

    /// <summary>The program and its arguments, for diagnostics.</summary>
    public IReadOnlyList<string> CommandLine { get; }

    /// <summary>Everything the process has written to stderr so far.</summary>
    public string StderrText
    {
        get { lock (_lock) return _stderr.ToString(); }
    }

    public int ProcessId => _started ? _process.Id : 0;

    internal void Start()
    {
        _process.Start();
        _started = true;
        _stderrTask = Task.Run(async () =>
        {
            var buffer = new char[4096];
            var reader = _process.StandardError;
            while (true)
            {
                int n;
                try { n = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false); }
                catch { break; }
                if (n <= 0) break;
                lock (_lock) { if (_stderr.Length < 256 * 1024) _stderr.Append(buffer, 0, n); }
            }
        });
        var thread = new Thread(ReadLoop) { IsBackground = true, Name = "SFTP reader" };
        thread.Start();
    }

    internal async Task SendAsync(ReadOnlyMemory<byte> packet)
    {
        lock (_lock)
        {
            if (_finished) throw new SftpConnectionClosedException("The connection is closed.");
        }
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var stream = _process.StandardInput.BaseStream;
            await stream.WriteAsync(packet).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new SftpConnectionClosedException("The connection closed while sending.");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public void Close()
    {
        try { _process.StandardInput.Close(); } catch { }
        try { if (_started && !_process.HasExited) _process.Kill(true); } catch { }
    }

    public void Dispose() => Close();

    void ReadLoop()
    {
        var stream = _process.StandardOutput.BaseStream;
        var buffer = new byte[256 * 1024];
        var pending = new MemoryStream();
        var header = new byte[4];
        try
        {
            while (true)
            {
                var n = stream.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                pending.Write(buffer, 0, n);
                // Take whole packets off the front.
                var data = pending.GetBuffer();
                var length = (int)pending.Length;
                var offset = 0;
                var garbage = false;
                while (length - offset >= 4)
                {
                    var size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
                    if (size > 34 * 1024 * 1024) { garbage = true; break; }  // not an SFTP server
                    if (length - offset - 4 < size) break;
                    var body = data.AsSpan(offset + 4, (int)size).ToArray();
                    offset += 4 + (int)size;
                    OnPacket?.Invoke(body);
                }
                if (garbage) break;
                if (offset > 0)
                {
                    var rest = length - offset;
                    Buffer.BlockCopy(data, offset, data, 0, rest);
                    pending.SetLength(rest);
                }
            }
        }
        catch { }
        Finish();
    }

    void Finish()
    {
        try { if (!_process.HasExited) _process.Kill(true); } catch { }
        try { _process.WaitForExit(5000); } catch { }
        try { _stderrTask?.Wait(2000); } catch { }
        string text;
        int status;
        lock (_lock)
        {
            _finished = true;
            text = _stderr.ToString();
        }
        try { status = _process.ExitCode; } catch { status = -1; }
        OnClose?.Invoke(_describeExit(status, text));
    }
}
