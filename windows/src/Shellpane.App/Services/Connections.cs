using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Shellpane.App.Dialogs;
using Shellpane.App.Theme;
using Shellpane.Core.Sftp;
using Shellpane.Core.Ssh;
using Shellpane.Core.Storage;

namespace Shellpane.App.Services;

/// <summary>Owns the askpass bridge and the open sessions. Used from the UI thread.</summary>
public sealed class ConnectionManager
{
    readonly AppServices _app;
    readonly Dictionary<string, RemoteSession> _sessions = new();
    /// <summary>Connections still being opened: a second request for the same server waits for the first.</summary>
    readonly Dictionary<string, Task<RemoteSession>> _opening = new();
    readonly Dictionary<string, CredentialContext> _contexts = new();
    AskpassServer? _askpass;
    static readonly string[] Rotation = ["blue", "green", "purple", "orange", "teal", "pink", "red"];

    public ConnectionManager(AppServices app) => _app = app;

    /// <summary>Raised when a session opens or closes (sidebar dots, pane banners).</summary>
    public event Action? Changed;

    /// <summary>Test hook: answers prompts without dialogs.</summary>
    public Func<AskpassRequest, CredentialContext?, string?>? TestAnswer { get; set; }

    public IEnumerable<RemoteSession> Sessions => _sessions.Values.Where(s => s.IsAlive);

    public bool IsConnected(string key) => _sessions.TryGetValue(key, out var s) && s.IsAlive;

    /// <summary>A saved server. <paramref name="typedPassword"/> comes from a Connect form.</summary>
    public Task<RemoteSession> ConnectAsync(Favorite favorite, string? typedPassword = null)
    {
        if (typedPassword == null && Sessions.FirstOrDefault(s => s.Target == favorite.Target) is RemoteSession open)
        {
            _sessions[favorite.Id] = open;
            return Task.FromResult(open);
        }
        return Once(favorite.Id, () => OpenFavoriteAsync(favorite, typedPassword));
    }

    /// <summary>A typed address or an ssh_config alias, not saved.</summary>
    public Task<RemoteSession> ConnectAsync(SshTarget target, string? typedPassword = null)
    {
        var key = "adhoc:" + target.DisplayName + ":" + (target.Port ?? 0);
        return Once(key, async () =>
        {
            var context = new CredentialContext(null, target.DisplayName, _app.Secrets, typedPassword);
            var session = await OpenAsync(target, key, target.Host, [], context, NextColour(), null);
            session.Reopen = () => ConnectAsync(target);
            _sessions[key] = session;
            return session;
        });
    }

    async Task<RemoteSession> Once(string key, Func<Task<RemoteSession>> open)
    {
        if (_sessions.TryGetValue(key, out var existing) && existing.IsAlive) return existing;
        if (_opening.TryGetValue(key, out var pending)) return await pending;
        var task = open();
        _opening[key] = task;
        try { return await task; }
        finally { _opening.Remove(key); }
    }

    async Task<RemoteSession> OpenFavoriteAsync(Favorite favorite, string? typedPassword)
    {
        var context = new CredentialContext(favorite.KeychainRef, "Shellpane: " + favorite.Name, _app.Secrets, typedPassword);
        var colour = favorite.Colour is string c && c != "none" ? c : NextColour();
        var session = await OpenAsync(favorite.Target, favorite.Id, favorite.Name, favorite.ExtraSshOptions, context, colour, favorite.Id);
        try { context.ConnectionSucceeded(); } catch { }
        try { _app.Favorites.MarkUsed(favorite.Id); } catch { }
        var id = favorite.Id;
        session.Reopen = () => ConnectAsync(_app.Favorites.Get(id) ?? favorite);
        _sessions[favorite.Id] = session;
        Changed?.Invoke();
        return session;
    }

    async Task<RemoteSession> OpenAsync(SshTarget target, string key, string label, IReadOnlyList<string> extraOptions,
                                        CredentialContext context, string colour, string? favoriteId)
    {
        var helper = SshConnection.BundledAskpassHelper()
            ?? throw new SshConnectException(new SshFailure(SshFailureKind.Other,
                "Shellpane is missing its password helper (shellpane-askpass.exe). Reinstall the app.", ""), "");
        var server = _askpass ??= new AskpassServer(request => Dispatcher.UIThread.InvokeAsync(() => AnswerAsync(request)));
        var token = Guid.NewGuid().ToString("N");
        _contexts[token] = context;
        SftpClient client;
        try
        {
            client = await SshConnection.OpenAsync(target, server, helper, token, _app.SshConfigFile, extraOptions);
        }
        catch (Exception e)
        {
            _app.Log.Record(LogOperation.Connect, label, LogResult.Failed, e.Message, favoriteId);
            throw;
        }
        finally
        {
            _contexts.Remove(token);
        }
        _app.Log.Record(LogOperation.Connect, label, LogResult.Ok, target.DisplayName, favoriteId);
        string home;
        try { home = await client.RealpathAsync("."); } catch { home = "/"; }
        var session = new RemoteSession(key, label, target, client, colour, home, favoriteId);
        client.Closed += _ => Dispatcher.UIThread.Post(() => Changed?.Invoke());
        if (favoriteId == null) Changed?.Invoke();
        return session;
    }

    string NextColour() => Rotation[_sessions.Count % Rotation.Length];

    public void Disconnect(string key)
    {
        if (_sessions.Remove(key, out var s))
        {
            // Other keys may share the same session (an alias and a saved server for one destination).
            foreach (var other in _sessions.Where(kv => kv.Value == s).Select(kv => kv.Key).ToList()) _sessions.Remove(other);
            s.Client.Close();
            _app.Log.Record(LogOperation.Disconnect, s.Label, favoriteId: s.FavoriteId);
            Changed?.Invoke();
        }
    }

    public void CloseAll()
    {
        foreach (var s in _sessions.Values.Distinct()) s.Client.Close();
        _sessions.Clear();
        _askpass?.Dispose();
    }

    // Askpass: ssh's questions as dialogs, in our words, with ssh's text kept for reference.

    async Task<string?> AnswerAsync(AskpassRequest request)
    {
        _contexts.TryGetValue(request.Token ?? "", out var context);
        if (context != null && context.Decide(request) is CredentialContext.Decision.Answer a) return a.Secret;
        if (TestAnswer != null)
        {
            var answer = TestAnswer(request, context);
            if (request.Kind == AskpassKind.Secret && answer != null && context?.KeychainRef != null) context.RememberAfterSuccess(answer);
            return answer;
        }
        return request.Kind switch
        {
            AskpassKind.HostKey => await HostKeyAsync(request),
            AskpassKind.Secret => await SecretAsync(request, context),
            AskpassKind.Confirm => await Dialogs.Dialogs.ConfirmAsync("Allow this?", request.Prompt, "Allow") ? "yes" : null,
            _ => "",
        };
    }

    static async Task<string?> HostKeyAsync(AskpassRequest request)
    {
        var host = AskpassRequest.HostName(request.Prompt);
        var d = new DialogWindow($"First time connecting to {host}",
            "You haven't connected to this server from this PC before. If you have its fingerprint, check it matches:", width: 480);
        d.AddContent(new SelectableTextBlock { Text = request.Fingerprint ?? "(ssh didn't show a fingerprint)", FontFamily = Dialogs.Dialogs.Mono });
        d.AddContent(new TextBlock
        {
            Text = "Shellpane adds it to ~/.ssh/known_hosts, the same file ssh uses, and refuses to connect if it ever changes.",
            TextWrapping = TextWrapping.Wrap,
        }.Res(TextBlock.ForegroundProperty, "SpTextMuted"));
        d.AddButton("Cancel", "no", isCancel: true);
        d.AddButton("Trust and Connect", "yes", isDefault: true);
        return await d.ShowAsync<string>() ?? "no";
    }

    static async Task<string?> SecretAsync(AskpassRequest request, CredentialContext? context)
    {
        var prompt = request.Prompt.Trim();
        var retry = context?.SavedSecretWasRejected == true;
        string title, message;
        var m = System.Text.RegularExpressions.Regex.Match(prompt, "passphrase for key '([^']+)'", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (m.Success)
        {
            var path = m.Groups[1].Value;
            title = $"Unlock key “{Path.GetFileName(path.Replace('/', Path.DirectorySeparatorChar))}”";
            message = retry ? $"The saved passphrase didn't work. Enter the passphrase for {path}." : $"Enter the passphrase for {path}.";
        }
        else if (prompt.EndsWith("password:", StringComparison.OrdinalIgnoreCase))
        {
            title = "Password for " + prompt.Replace("'s password:", "").Replace("Password:", "").Trim();
            message = retry ? "The saved password didn't work. Enter it again." : "The server is asking for your password.";
        }
        else
        {
            title = "The server is asking for more information";
            message = prompt;
        }
        var d = new DialogWindow(title, message);
        var box = new TextBox { PasswordChar = '•', Watermark = "Required" };
        d.AddContent(box);
        var save = new CheckBox { Content = "Remember in Windows Credential Manager", IsChecked = true };
        if (context?.KeychainRef != null) d.AddContent(save);
        d.AddButton("Cancel", null, isCancel: true);
        d.AddButton("Continue", "ok", isDefault: true);
        d.Opened += (_, _) => box.Focus();
        if (await d.ShowAsync<string>() != "ok") return null;
        var secret = box.Text ?? "";
        if (save.IsChecked == true && context != null) context.RememberAfterSuccess(secret);
        return secret;
    }

    /// <summary>A failed connection, explained, with ssh's own words and a command to test the same login.</summary>
    public static Task ShowFailureAsync(string label, Exception e) => e switch
    {
        SshConnectException c => Dialogs.Dialogs.InformAsync($"Couldn't connect to {label}", c.Message, c.Failure.Raw,
            c.TestCommand.Length > 0 ? "Copy Test Command" : null, c.TestCommand.Length > 0 ? c.TestCommand : null),
        _ => Dialogs.Dialogs.InformAsync($"Couldn't connect to {label}", e.Message),
    };
}
