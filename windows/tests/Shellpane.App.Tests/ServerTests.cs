using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Shellpane.App.Dialogs;
using Shellpane.App.Services;
using Shellpane.App.Views;
using Shellpane.Core.Sftp;
using Shellpane.Core.Ssh;
using Shellpane.Core.Storage;
using Shellpane.Core.Transfer;
using Xunit;
using IDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Shellpane.App.Tests;

/// <summary>A real SFTP server without ssh in between: the sftp-server that comes with Git for Windows, reading this PC's files.</summary>
static class LocalSftp
{
    static readonly string? Program = new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "usr", "lib", "ssh", "sftp-server.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "apps", "git", "current", "usr", "lib", "ssh", "sftp-server.exe"),
    }.FirstOrDefault(File.Exists);

    public static bool Available => Program != null;

    public static async Task<RemoteSession> OpenAsync(string label = "box", string? favoriteId = null)
    {
        var client = new SftpClient(new ProcessTransport(Program!, []));
        await client.ConnectAsync();
        var session = new RemoteSession("test:" + label, label, new SshTarget(label + ".example.com", 2222, "deploy"), client, "blue", "/", favoriteId);
        session.Reopen = () => OpenAsync(label, favoriteId);
        return session;
    }

    /// <summary>C:\a\b as the server names it: /c/a/b.</summary>
    public static string PathOf(string local) => "/" + char.ToLowerInvariant(local[0]) + local[2..].Replace('\\', '/');
}

/// <summary>What the Mac app does with files on servers, against a real SFTP server.</summary>
public class ServerTests
{
    static string Folder(params (string Name, string Text)[] files)
    {
        var root = Ui.TempDir();
        foreach (var (name, text) in files)
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        return root;
    }

    static async Task<(MainWindow, AppServices, PaneView, RemoteSession)> OpenAsync(string folder)
    {
        var app = AppServices.CreateInMemory();
        var w = new MainWindow(app) { Width = 1300, Height = 800 };
        w.Show();
        var session = await LocalSftp.OpenAsync();
        var pane = w.ActivePane;
        await pane.NavigateAsync(new Location.Remote(session), LocalSftp.PathOf(folder));
        await Ui.Until(() => pane.Rows.Count > 0, what: "the server's folder");
        return (w, app, pane, session);
    }

    static void Click(Button b) => b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public async Task TheInspectorShowsAServerFileAndItsPermissions()
    {
        if (!LocalSftp.Available) return;
        var root = Folder(("notes.txt", "hello"), ("sub/a.txt", "12345"), ("sub/deep/b.txt", "123"));
        var (w, app, pane, _) = await OpenAsync(root);
        w.KeyPressQwerty(PhysicalKey.I, RawInputModifiers.Control | RawInputModifiers.Alt);
        Assert.NotNull(w.InspectorPanel);
        pane.Select("notes.txt");
        IEnumerable<string> Words() => w.InspectorPanel!.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "");
        await Ui.Until(() => Words().Contains("Permissions"), what: "the file's details");
        Assert.Contains(Words(), t => t.Contains("5 bytes"));
        Assert.Equal(9, w.InspectorPanel!.GetVisualDescendants().OfType<CheckBox>().Count());
        await Ui.Settle();
        Ui.Shot(w, "inspector");

        // The digits and the boxes are the same thing.
        var digits = w.InspectorPanel!.GetVisualDescendants().OfType<TextBox>().Single();
        digits.Text = "640";
        Assert.Equal([true, true, false, true, false, false, false, false, false],
            w.InspectorPanel!.GetVisualDescendants().OfType<CheckBox>().Select(b => b.IsChecked == true));
        w.InspectorPanel!.GetVisualDescendants().OfType<CheckBox>().First(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Everyone: Read").IsChecked = true;
        Assert.Equal("644", digits.Text);
        Click(w.InspectorPanel!.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Apply"));
        await Ui.Until(() => app.Log.Recent().Any(e => e.Operation == LogOperation.Chmod && e.Result == LogResult.Ok), what: "the change");

        // A folder's size is counted on request.
        pane.Select("sub");
        Button? Calculate() => w.InspectorPanel!.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Content as string == "Calculate");
        await Ui.Until(() => Calculate() != null, what: "the folder's details");
        Click(Calculate()!);
        await Ui.Until(() => Words().Any(t => t.Contains("8 bytes, 2 files")), what: "the folder's size");

        // The log is the other tab.
        w.InspectorPanel!.GetVisualDescendants().OfType<RadioButton>().First(b => b.Content as string == "Log").IsChecked = true;
        await Ui.Until(() => Words().Any(t => t.StartsWith("Changed permissions of notes.txt")), what: "the log");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task QuickLookFetchesAServerFileAndStepsThroughTheList()
    {
        if (!LocalSftp.Available) return;
        var root = Folder(("a.txt", "first file"), ("b.txt", "second file"));
        var (w, _, pane, _) = await OpenAsync(root);
        pane.Select("a.txt");
        pane.FocusList();
        await Ui.Settle();
        w.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await Ui.Until(() => pane.Looking?.Shown is TextBox { Text: "first file" }, what: "the file's text");
        var look = pane.Looking!;
        Ui.Shot(look, "quick-look");
        look.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        await Ui.Until(() => look.Shown is TextBox { Text: "second file" }, what: "the next file");
        Assert.Equal("b.txt", pane.CurrentRow?.Name);
        look.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        await Ui.Settle();
        Assert.Null(pane.Looking);
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task EditsAreSavedBackEvenAfterTheConnectionDropped()
    {
        if (!LocalSftp.Available) return;
        var root = Folder(("page.html", "old"));
        var (w, app, pane, session) = await OpenAsync(root);
        string? copy = null;
        var said = new List<string>();
        app.Editing.Said += said.Add;
        await app.Editing.EditAsync(pane.Rows.Single().Entry, session, path => copy = path);
        Assert.Equal("old", File.ReadAllText(copy!));
        File.WriteAllText(copy!, "newer");
        await Ui.Until(() => File.ReadAllText(Path.Combine(root, "page.html")) == "newer", what: "the first save");
        await Ui.Until(() => said.Contains("Saved page.html to box"), what: "the message");

        session.Client.Close();
        await Ui.Settle(300);
        File.WriteAllText(copy!, "newest of all");
        await Ui.Until(() => File.ReadAllText(Path.Combine(root, "page.html")) == "newest of all", what: "the save after reconnecting");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task CopiesReconnectFirst()
    {
        if (!LocalSftp.Available) return;
        var root = Folder(("big.bin", new string('x', 100_000)));
        var to = Ui.TempDir();
        var (w, app, pane, session) = await OpenAsync(root);
        var entry = pane.Rows.Single().Entry;
        session.Client.Close();
        app.Transfers.Start(TransferMode.Copy, [entry], new Location.Remote(session), Location.ThisPC, to);
        await Ui.Until(() => File.Exists(Path.Combine(to, "big.bin")), what: "the copy");
        await pane.ReloadAsync();
        await Ui.Until(() => pane.Location is Location.Remote { Session.IsAlive: true }, what: "the pane to be back");
        await Ui.Finish(w);
    }

    [AvaloniaFact]
    public async Task FavoritesOnAnUnsavedAddressSayToSaveItFirst()
    {
        if (!LocalSftp.Available) return;
        var (w, app, pane, _) = await OpenAsync(Folder(("a.txt", "a")));
        DialogWindow? shown = null;
        void Showing(DialogWindow d) => shown = d;
        Dialogs.Dialogs.Showing += Showing;
        var adding = pane.ToggleBookmarkAsync();
        await Ui.Until(() => shown != null, what: "the explanation");
        Dialogs.Dialogs.Showing -= Showing;
        Assert.Empty(app.Bookmarks.All());
        shown!.Close();
        await adding;

        // Saved, it's a favorite on that server.
        app.Favorites.Save(new Favorite { Name = "Box", Host = "box.example.com", Port = 2222, Username = "deploy" });
        await pane.ToggleBookmarkAsync();
        Assert.IsType<Place.Server>(app.Bookmarks.All().Single().Place);
        await Ui.Finish(w);
    }

    // Dragging out: the drop is done by Windows' own code for folders, as in Explorer.

    [AvaloniaFact]
    public async Task ExplorerTakesADropOfServerFiles()
    {
        if (!LocalSftp.Available) return;
        var root = Folder(("one.txt", "first"), ("empty.txt", ""), ("dir/two.txt", "second"), ("dir/inner/three.bin", new string('z', 300_000)));
        var to = Ui.TempDir();
        using var session = (await LocalSftp.OpenAsync()).Client;
        var ops = new RemoteOps(session, "drag");
        var entries = await ops.ListAsync(LocalSftp.PathOf(root));
        if (!OperatingSystem.IsWindows()) return;
        Exception? problem = null;
        var done = false;
        var data = new VirtualFiles(ops, entries, PaneView.DragFormat, "key");
        // Explorer's folders live on threads of their own kind (STA) with a message loop.
        var thread = new Thread(() =>
        {
            try { ShellDrop.Onto(to, data, () => File.Exists(Path.Combine(to, "dir", "inner", "three.bin")) && File.Exists(Path.Combine(to, "one.txt"))); }
            catch (Exception e) { problem = e; }
            done = true;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        await Ui.Until(() => done, 40_000, "the drop");
        Assert.Null(problem);
        Assert.Equal("first", File.ReadAllText(Path.Combine(to, "one.txt")));
        Assert.Equal("", File.ReadAllText(Path.Combine(to, "empty.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(to, "dir", "two.txt")));
        Assert.Equal(300_000, new FileInfo(Path.Combine(to, "dir", "inner", "three.bin")).Length);
        Assert.Equal(File.GetLastWriteTime(Path.Combine(root, "one.txt")), File.GetLastWriteTime(Path.Combine(to, "one.txt")), TimeSpan.FromSeconds(2));
    }

    static class ShellDrop
    {
        public static void Onto(string folder, IDataObject data, Func<bool> arrived)
        {
            Marshal.ThrowExceptionForHR(OleInitialize(IntPtr.Zero) is var hr && hr > 0 ? 0 : hr);
            var iidItem = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(folder, IntPtr.Zero, ref iidItem, out var item));
            var target = typeof(IDropTarget).GUID;
            var bind = new Guid("3981e225-f559-11d3-8e3a-00c04f6837d5");  // BHID_SFUIObject
            Marshal.ThrowExceptionForHR(item.BindToHandler(IntPtr.Zero, ref bind, ref target, out var found));
            var drop = (IDropTarget)found;
            uint effect = 1;
            Marshal.ThrowExceptionForHR(drop.DragEnter(data, 1, 0, ref effect));
            if (effect != 1) throw new InvalidOperationException($"the folder won't take it (effect {effect})");
            Marshal.ThrowExceptionForHR(drop.Drop(data, 0, 0, ref effect));
            // The copy goes on in the background, and needs this thread's messages.
            var until = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < until && !arrived())
            {
                while (PeekMessage(out var m, IntPtr.Zero, 0, 0, 1)) { TranslateMessage(ref m); DispatchMessage(ref m); }
                Thread.Sleep(10);
            }
            var settle = DateTime.UtcNow.AddMilliseconds(700);
            while (DateTime.UtcNow < settle)
            {
                while (PeekMessage(out var m, IntPtr.Zero, 0, 0, 1)) { TranslateMessage(ref m); DispatchMessage(ref m); }
                Thread.Sleep(10);
            }
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object found);
        }

        [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDropTarget
        {
            [PreserveSig] int DragEnter(IDataObject data, uint keys, long at, ref uint effect);
            [PreserveSig] int DragOver(uint keys, long at, ref uint effect);
            [PreserveSig] int DragLeave();
            [PreserveSig] int Drop(IDataObject data, uint keys, long at, ref uint effect);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MSG { public IntPtr Window; public uint Message; public IntPtr W, L; public uint Time; public int X, Y; }

        [DllImport("ole32.dll")] static extern int OleInitialize(IntPtr reserved);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IShellItem item);
        [DllImport("user32.dll")] static extern bool PeekMessage(out MSG m, IntPtr window, uint min, uint max, uint remove);
        [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
        [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG m);
    }
}
