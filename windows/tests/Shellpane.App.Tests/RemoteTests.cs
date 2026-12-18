using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Shellpane.App.Dialogs;
using Shellpane.App.Services;
using Shellpane.App.Views;
using Shellpane.Core.Ssh;
using Shellpane.Core.Storage;
using Xunit;

namespace Shellpane.App.Tests;

/// <summary>A throwaway sshd on localhost with a passphrase-protected key, for driving the app against a real server.</summary>
public static class LocalSshd
{
    public const string Passphrase = "open sesame";
    static readonly Lazy<(string Dir, int Port, string Config)?> Server = new(Start);

    public static bool Available => File.Exists("/usr/sbin/sshd") && !OperatingSystem.IsWindows() &&
                                    File.Exists("/usr/lib/openssh/sftp-server");

    public static (string Dir, int Port, string Config)? Get() => Server.Value;

    static (string, int, string)? Start()
    {
        if (!Available) return null;
        var dir = Directory.CreateTempSubdirectory("shellpane-sshd").FullName;
        Run("/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", Path.Combine(dir, "host_key"));
        Run("/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", Passphrase, "-f", Path.Combine(dir, "id_ed25519"));
        File.Copy(Path.Combine(dir, "id_ed25519.pub"), Path.Combine(dir, "authorized_keys"));
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        File.WriteAllText(Path.Combine(dir, "sshd_config"), $"""
            Port {port}
            ListenAddress 127.0.0.1
            HostKey {dir}/host_key
            AuthorizedKeysFile {dir}/authorized_keys
            PasswordAuthentication no
            KbdInteractiveAuthentication no
            StrictModes no
            UsePAM no
            PidFile {dir}/sshd.pid
            Subsystem sftp /usr/lib/openssh/sftp-server
            """);
        var config = Path.Combine(dir, "ssh_config");
        File.WriteAllText(config, $"""
            Host testbox
              HostName 127.0.0.1
              Port {port}
              User {Environment.UserName}
              IdentityFile {dir}/id_ed25519
              IdentitiesOnly yes
              UserKnownHostsFile {dir}/known_hosts
            """);
        Directory.CreateDirectory("/run/sshd");
        var sshd = Process.Start(new ProcessStartInfo("/usr/sbin/sshd", ["-D", "-e", "-f", Path.Combine(dir, "sshd_config")])
            { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true })!;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { sshd.Kill(); } catch { } };
        for (var i = 0; i < 50; i++)
        {
            try { using var c = new TcpClient(); c.Connect(IPAddress.Loopback, port); return (dir, port, config); }
            catch { Thread.Sleep(100); }
        }
        return null;
    }

    static void Run(string exe, params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false })!;
        p.WaitForExit();
    }
}

public class RemoteTests
{
    [AvaloniaFact]
    public async Task ConnectsBrowsesUploadsAndReconnectsThroughTheApp()
    {
        if (!LocalSshd.Available) return;  // needs sshd: runs on Linux CI and dev machines
        var (dir, _, config) = LocalSshd.Get()!.Value;
        File.Delete(Path.Combine(dir, "known_hosts"));  // so the first-time question comes up
        Environment.SetEnvironmentVariable("SHELLPANE_SSH_CONFIG", config);
        var app = AppServices.CreateInMemory();
        app.CommanderKeys = true;  // F5 copies to the other pane
        var asked = new List<AskpassKind>();
        app.Connections.TestAnswer = (r, _) =>
        {
            asked.Add(r.Kind);
            return r.Kind switch { AskpassKind.HostKey => "yes", AskpassKind.Secret => LocalSshd.Passphrase, _ => null };
        };
        var serverDir = Path.Combine(dir, "www");
        Directory.CreateDirectory(Path.Combine(serverDir, "html"));
        File.WriteAllText(Path.Combine(serverDir, "html", "index.html"), "<h1>hi</h1>");
        File.WriteAllText(Path.Combine(serverDir, "nginx.conf"), "server {}");
        var fav = new Favorite { Name = "Test box", SshAlias = "testbox", Colour = "blue", InitialPath = serverDir, KeychainRef = "TESTREF" };
        app.Favorites.Save(fav);

        var local = Ui.TempDir();
        File.WriteAllText(Path.Combine(local, "deploy.sh"), "echo deploy");
        var w = new MainWindow(app) { Width = 1280, Height = 720 };
        w.Show();
        var left = w.ActivePane;
        var right = w.Area.Ordered.Last();
        await left.NavigateAsync(Location.ThisPC, local);

        // Open the saved server in the right pane, as clicking it in the sidebar does.
        w.PaneActivated(right);
        await w.OpenFavoriteAsync(fav);
        Assert.IsType<Location.Remote>(right.Location);
        Assert.Equal(serverDir, right.CurrentPath);
        await Ui.Until(() => right.Rows.Count == 2, what: "the server listing");
        Assert.Equal(["html", "nginx.conf"], right.Rows.Select(r => r.Name));
        Assert.Contains(AskpassKind.HostKey, asked);
        Assert.Contains(AskpassKind.Secret, asked);
        Assert.Equal(LocalSshd.Passphrase, app.Secrets.Get("TESTREF"));  // remembered once it worked
        Assert.True(app.Connections.IsConnected(fav.Id));

        // F5 from the local pane uploads to the server pane.
        left.FocusList();
        left.Select("deploy.sh");
        Action<DialogWindow> confirm = d => Avalonia.Threading.Dispatcher.UIThread.Post(() => d.DefaultButton!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)));
        Dialogs.Dialogs.Showing += confirm;
        w.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None);
        await Ui.Until(() => File.Exists(Path.Combine(serverDir, "deploy.sh")), what: "the upload");
        Dialogs.Dialogs.Showing -= confirm;
        await Ui.Until(() => right.Rows.Any(r => r.Name == "deploy.sh"), what: "the server pane to reload");
        Assert.Equal("echo deploy", File.ReadAllText(Path.Combine(serverDir, "deploy.sh")));
        await Ui.Settle(300);
        right.FocusList();
        right.Select("deploy.sh");
        await Ui.Settle(300);
        Ui.Shot(w, "remote-pane");

        // A dropped connection shows Reconnect; reconnecting uses the saved passphrase without asking.
        asked.Clear();
        var session = ((Location.Remote)right.Location).Session;
        session.Client.Close();
        await Ui.Until(() => !session.IsAlive);
        await right.ReloadAsync();
        await Ui.Settle(200);
        Ui.Shot(w, "remote-disconnected");
        var fresh = await session.Reopen!();
        Assert.DoesNotContain(AskpassKind.Secret, asked);
        Assert.True(fresh.IsAlive);
        app.Connections.CloseAll();
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task AFailedLoginExplainsItself()
    {
        if (!LocalSshd.Available) return;
        var (_, _, config) = LocalSshd.Get()!.Value;
        Environment.SetEnvironmentVariable("SHELLPANE_SSH_CONFIG", config);
        var app = AppServices.CreateInMemory();
        app.Connections.TestAnswer = (r, _) => r.Kind == AskpassKind.HostKey ? "yes" : null;  // cancel the passphrase
        var w = new MainWindow(app);
        w.Show();
        DialogWindow? shown = null;
        Action<DialogWindow> capture = d => { shown = d; };
        Dialogs.Dialogs.Showing += capture;
        var open = w.OpenFavoriteAsync(new Favorite { Name = "Wrong user", SshAlias = "testbox", Username = "nobody-here" });
        await Ui.Until(() => shown != null, 20000, "the failure dialog");
        Dialogs.Dialogs.Showing -= capture;
        Assert.Equal("Couldn't connect to Wrong user", shown!.Title);
        await Ui.Settle(200);
        Ui.Shot(shown, "connect-failure");
        shown.Close();
        await open;
        await Ui.Finish(w);
    }
}
