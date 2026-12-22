// shellpane-askpass: ssh runs this (SSH_ASKPASS) when it needs a password, a passphrase or a yes/no.
// It forwards the prompt to Shellpane over the named pipe in SHELLPANE_ASKPASS_PIPE and prints the answer.
// Exit 0 = answered, 1 = cancelled. Never logs or stores what it relays.
// Deliberately standalone (no reference to Shellpane.Core) and reflection-free, so it compiles ahead of time
// to a small .exe that starts instantly.

using System.IO.Pipes;
using System.Text;
using System.Text.Json;

var pipeName = Environment.GetEnvironmentVariable("SHELLPANE_ASKPASS_PIPE");
if (string.IsNullOrEmpty(pipeName))
{
    Console.Error.WriteLine("shellpane-askpass: not started by Shellpane");
    return 1;
}
var prompt = args.Length > 0 ? args[0] : "";
var hint = Environment.GetEnvironmentVariable("SSH_ASKPASS_PROMPT") ?? "";
var token = Environment.GetEnvironmentVariable("SHELLPANE_ASKPASS_TOKEN");

try
{
    using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
    pipe.Connect(5000);

    var request = new MemoryStream();
    using (var json = new Utf8JsonWriter(request))
    {
        json.WriteStartObject();
        json.WriteString("prompt", prompt);
        json.WriteString("hint", hint);
        if (token != null) json.WriteString("token", token); else json.WriteNull("token");
        json.WriteEndObject();
    }
    request.WriteByte((byte)'\n');
    pipe.Write(request.ToArray());
    pipe.Flush();

    var response = new MemoryStream();
    int b;
    while ((b = pipe.ReadByte()) >= 0 && b != '\n') response.WriteByte((byte)b);

    using var doc = JsonDocument.Parse(response.ToArray());
    if (!doc.RootElement.TryGetProperty("answer", out var answer) || answer.ValueKind != JsonValueKind.String) return 1;
    if (hint != "confirm" && hint != "none")
    {
        using var stdout = Console.OpenStandardOutput();
        stdout.Write(Encoding.UTF8.GetBytes(answer.GetString() + "\n"));
        stdout.Flush();
    }
    return 0;
}
catch
{
    return 1;
}
