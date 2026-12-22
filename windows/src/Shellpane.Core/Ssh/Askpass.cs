using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Shellpane.Core.Ssh;

public enum AskpassKind
{
    /// <summary>A password or key passphrase. Answer with the secret.</summary>
    Secret,
    /// <summary>A yes/no question, e.g. "Are you sure you want to continue connecting (yes/no/[fingerprint])?"</summary>
    HostKey,
    /// <summary>SSH_ASKPASS_PROMPT=confirm (e.g. ssh-agent confirm). Any answer = yes, null = no.</summary>
    Confirm,
    /// <summary>SSH_ASKPASS_PROMPT=none: a notice such as "touch your security key". No answer needed.</summary>
    Notice,
}

/// <summary>What ssh is asking for, sent from the shellpane-askpass helper over a named pipe.</summary>
public sealed record AskpassRequest(
    [property: JsonPropertyName("prompt")] string Prompt,
    [property: JsonPropertyName("hint")] string Hint,
    [property: JsonPropertyName("token")] string? Token = null)
{
    [JsonIgnore]
    public AskpassKind Kind => Hint switch
    {
        "confirm" => AskpassKind.Confirm,
        "none" => AskpassKind.Notice,
        _ => Prompt.Contains("(yes/no") ? AskpassKind.HostKey : AskpassKind.Secret,
    };

    /// <summary>SHA256 fingerprint from a host-key prompt, if there is one.</summary>
    [JsonIgnore]
    public string? Fingerprint => Regex.Match(Prompt, "SHA256:[A-Za-z0-9+/=]+") is { Success: true } m ? m.Value : null;

    /// <summary>"The authenticity of host '[127.0.0.1]:2222 ([127.0.0.1]:2222)' can't be established." → "[127.0.0.1]:2222"</summary>
    public static string HostName(string prompt)
    {
        var start = prompt.IndexOf('\'');
        if (start < 0) return "this server";
        var end = prompt.IndexOf('\'', start + 1);
        if (end < 0) return "this server";
        var inner = prompt[(start + 1)..end];
        var space = inner.IndexOf(' ');
        return space < 0 ? inner : inner[..space];
    }
}

public sealed record AskpassReply([property: JsonPropertyName("answer")] string? Answer);

/// <summary>
/// Listens on a private named pipe for the shellpane-askpass helper. One per app (or per test).
/// The pipe only accepts processes running as this user. The handler answers each prompt:
/// return the secret / "yes", or null to cancel.
/// </summary>
public sealed class AskpassServer : IDisposable
{
    public delegate Task<string?> Handler(AskpassRequest request);

    public const string PipeVariable = "SHELLPANE_ASKPASS_PIPE";
    public const string TokenVariable = "SHELLPANE_ASKPASS_TOKEN";

    readonly Handler _handler;
    readonly CancellationTokenSource _stop = new();

    public AskpassServer(Handler handler)
    {
        _handler = handler;
        PipeName = "shellpane-askpass-" + Guid.NewGuid().ToString("N");
        _ = Task.Run(AcceptLoop);
    }

    public string PipeName { get; }

    /// <summary>Environment for the ssh process: the user's own plus the askpass wiring.</summary>
    public Dictionary<string, string?> Environment(string helper, string? token = null)
    {
        return new Dictionary<string, string?>
        {
            [TokenVariable] = token,
            ["SSH_ASKPASS"] = helper,
            ["SSH_ASKPASS_REQUIRE"] = "force",
            [PipeVariable] = PipeName,
            // Older OpenSSH only uses askpass when DISPLAY is set.
            ["DISPLAY"] = System.Environment.GetEnvironmentVariable("DISPLAY") ?? ":0",
        };
    }

    async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                                                   PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch
            {
                return;
            }
            try
            {
                await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                if (_stop.IsCancellationRequested) return;
                continue;
            }
            _ = Task.Run(() => Serve(server));
        }
    }

    async Task Serve(NamedPipeServerStream pipe)
    {
        await using var _ = pipe;
        try
        {
            var line = await ReadLineAsync(pipe).ConfigureAwait(false);
            if (line == null) return;
            var request = JsonSerializer.Deserialize<AskpassRequest>(line);
            if (request == null) return;
            string? answer;
            try { answer = await _handler(request).ConfigureAwait(false); }
            catch { answer = null; }
            var reply = JsonSerializer.SerializeToUtf8Bytes(new AskpassReply(answer));
            await pipe.WriteAsync(reply).ConfigureAwait(false);
            pipe.WriteByte((byte)'\n');
            await pipe.FlushAsync().ConfigureAwait(false);
            if (OperatingSystem.IsWindows()) { try { pipe.WaitForPipeDrain(); } catch { } }
        }
        catch { }
    }

    internal static async Task<byte[]?> ReadLineAsync(Stream stream, int limit = 64 * 1024)
    {
        var data = new MemoryStream();
        var one = new byte[1];
        while (data.Length < limit)
        {
            var n = await stream.ReadAsync(one).ConfigureAwait(false);
            if (n <= 0) return data.Length == 0 ? null : data.ToArray();
            if (one[0] == (byte)'\n') return data.ToArray();
            data.WriteByte(one[0]);
        }
        return null;
    }

    public void Dispose()
    {
        _stop.Cancel();
    }
}

/// <summary>The helper's side, shared with the shellpane-askpass program so both speak the same protocol.</summary>
public static class AskpassClient
{
    /// <summary>Asks the app; null means cancelled (or no app to ask).</summary>
    public static string? Ask(string pipeName, AskpassRequest request, int timeoutMs = 5000)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        pipe.Connect(timeoutMs);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request);
        pipe.Write(bytes);
        pipe.WriteByte((byte)'\n');
        pipe.Flush();
        var line = AskpassServer.ReadLineAsync(pipe).GetAwaiter().GetResult();
        if (line == null) return null;
        return JsonSerializer.Deserialize<AskpassReply>(Encoding.UTF8.GetString(line))?.Answer;
    }
}
