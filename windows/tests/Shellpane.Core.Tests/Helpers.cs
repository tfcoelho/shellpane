using System.Diagnostics;
using Shellpane.Core.Ssh;

namespace Shellpane.Core.Tests;

static class Helpers
{
    /// <summary>The built shellpane-askpass, run the way ssh runs it.</summary>
    public static string HelperPath
    {
        get
        {
            var dir = AppContext.BaseDirectory;
            var dll = Path.Combine(dir, "shellpane-askpass.dll");
            return File.Exists(dll) ? dll : throw new FileNotFoundException("shellpane-askpass.dll not built next to the tests");
        }
    }

    public static async Task<(int Code, string Stdout)> RunHelper(AskpassServer server, string prompt, string hint = "", string? token = null)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(HelperPath);
        info.ArgumentList.Add(prompt);
        foreach (var (k, v) in server.Environment("unused", token)) if (v != null) info.Environment[k] = v;
        if (hint.Length > 0) info.Environment["SSH_ASKPASS_PROMPT"] = hint;
        using var p = Process.Start(info)!;
        var stdout = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, stdout);
    }

    /// <summary>OpenSSH's sftp-server, when this machine has it (Linux CI and dev boxes); tests that need it are skipped otherwise.</summary>
    public static string? SftpServer =>
        new[] { "/usr/lib/openssh/sftp-server", "/usr/libexec/sftp-server", "/usr/libexec/openssh/sftp-server" }.FirstOrDefault(File.Exists);

    public static string TempDir()
    {
        var d = Directory.CreateTempSubdirectory("shellpane-test").FullName;
        return d;
    }
}
