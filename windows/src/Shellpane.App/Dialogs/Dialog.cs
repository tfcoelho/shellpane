using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Shellpane.App.Theme;

namespace Shellpane.App.Dialogs;

/// <summary>
/// A small modal window in Shellpane's style: a bold title, a message, optional content, and buttons on the right.
/// Enter presses the default button, Esc the cancel button.
/// </summary>
public class DialogWindow : Window
{
    readonly StackPanel _body = new() { Spacing = 10 };
    readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
    Button? _default;
    Button? _cancel;

    public DialogWindow(string title, string? message = null, double width = 440)
    {
        Title = title;
        Width = width;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Icon = MainIcon;
        var heading = new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        _body.Children.Add(heading);
        if (!string.IsNullOrEmpty(message))
            _body.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "SpTextMuted"));
        var root = new DockPanel { Margin = new Thickness(20, 18, 20, 16) };
        DockPanel.SetDock(_buttons, Dock.Bottom);
        _buttons.Margin = new Thickness(0, 16, 0, 0);
        root.Children.Add(_buttons);
        root.Children.Add(_body);
        Content = root;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _cancel != null) { Click(_cancel); e.Handled = true; }
            if (e.Key == Key.Enter && _default != null && _default.IsEnabled && e.Source is not TextBox { AcceptsReturn: true })
            {
                Click(_default);
                e.Handled = true;
            }
        };
    }

    static WindowIcon? _icon;
    internal static WindowIcon? MainIcon
    {
        get
        {
            try { return _icon ??= new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://Shellpane/Assets/shellpane.ico"))); }
            catch { return null; }
        }
    }

    static void Click(Button b) => b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    public StackPanel Body => _body;

    public void AddContent(Control c) => _body.Children.Add(c);

    /// <summary>Adds a button that closes the dialog with <paramref name="result"/>.</summary>
    public Button AddButton(string text, object? result, bool isDefault = false, bool isCancel = false, bool danger = false)
    {
        var b = new Button { Content = text, MinWidth = 84, HorizontalContentAlignment = HorizontalAlignment.Center };
        if (isDefault) b.Classes.Add("accent");
        if (danger)
        {
            b.Res(Button.BackgroundProperty, "SpDanger");
            b.Foreground = Brushes.White;
        }
        b.Click += (_, _) => Close(result);
        _buttons.Children.Add(b);
        if (isDefault) _default = b;
        if (isCancel) _cancel = b;
        return b;
    }

    /// <summary>A right-hand button that runs <paramref name="action"/> instead of closing (it closes when it's done, if it wants).</summary>
    public Button AddCommandButton(string text, Action action, bool isDefault = false)
    {
        var b = new Button { Content = text, MinWidth = 84, HorizontalContentAlignment = HorizontalAlignment.Center };
        if (isDefault) { b.Classes.Add("accent"); _default = b; }
        b.Click += (_, _) => action();
        _buttons.Children.Add(b);
        return b;
    }

    /// <summary>A button that runs <paramref name="action"/> without closing.</summary>
    public Button AddActionButton(string text, Action action, bool leading = false)
    {
        var b = new Button { Content = text };
        b.Click += (_, _) => action();
        if (leading) { b.HorizontalAlignment = HorizontalAlignment.Left; _buttons.Children.Insert(0, b); }
        else _buttons.Children.Add(b);
        return b;
    }

    public Button? DefaultButton => _default;
}

public static class Dialogs
{
    /// <summary>The window dialogs belong to. Set by the main window.</summary>
    public static Window? Owner { get; set; }

    /// <summary>Raised when a dialog has opened. Tests answer dialogs through it.</summary>
    public static event Action<DialogWindow>? Showing;

    static async Task<T?> Show<T>(DialogWindow d, Window? owner = null)
    {
        d.Opened += (_, _) => Showing?.Invoke(d);
        owner ??= Owner;
        if (owner == null || !owner.IsVisible)
        {
            var done = new TaskCompletionSource<T?>();
            d.Closed += (_, _) => done.TrySetResult(default);
            d.Show();
            return await done.Task;
        }
        return await d.ShowDialog<T?>(owner);
    }

    public static Task<T?> ShowAsync<T>(this DialogWindow d, Window? owner = null) => Show<T>(d, owner);

    /// <summary>A one-line answer, e.g. a new name. null when cancelled.</summary>
    public static async Task<string?> AskAsync(string title, string message, string initial, string okText,
                                               Func<string, string?>? validate = null, bool selectStem = false)
    {
        var d = new DialogWindow(title, message);
        var box = new TextBox { Text = initial };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false }.Res(TextBlock.ForegroundProperty, "SpDanger");
        d.AddContent(box);
        d.AddContent(error);
        d.AddButton("Cancel", null, isCancel: true);
        var ok = d.AddButton(okText, "ok", isDefault: true);
        void Check()
        {
            var problem = validate?.Invoke(box.Text ?? "");
            error.Text = problem;
            error.IsVisible = problem != null && (box.Text ?? "").Length > 0;
            ok.IsEnabled = problem == null;
        }
        box.TextChanged += (_, _) => Check();
        Check();
        d.Opened += (_, _) =>
        {
            box.Focus();
            var text = box.Text ?? "";
            var dot = selectStem ? text.LastIndexOf('.') : -1;
            box.SelectionStart = 0;
            box.SelectionEnd = dot > 0 ? dot : text.Length;
        };
        var result = await d.ShowAsync<string>();
        return result == "ok" ? box.Text : null;
    }

    public static async Task<bool> ConfirmAsync(string title, string message, string okText, bool danger = false)
    {
        var d = new DialogWindow(title, message);
        d.AddButton("Cancel", null, isCancel: true);
        d.AddButton(okText, "ok", isDefault: !danger, danger: danger);
        return await d.ShowAsync<string>() == "ok";
    }

    /// <summary>Tells the person something went wrong, with the raw text behind "Details" and an optional command to copy.</summary>
    public static async Task InformAsync(string title, string message, string? details = null, string? copyLabel = null, string? copyText = null)
    {
        var d = new DialogWindow(title, message, width: 480);
        if (!string.IsNullOrWhiteSpace(details))
        {
            var text = new TextBox
            {
                Text = details, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 180, FontFamily = Mono, FontSize = 12,
                AcceptsReturn = true,
            };
            d.AddContent(new Expander { Header = "Details", Content = text, HorizontalAlignment = HorizontalAlignment.Stretch });
        }
        if (copyText != null)
        {
            d.AddActionButton(copyLabel ?? "Copy", async () =>
            {
                if (d.Clipboard is { } cb) await cb.SetTextAsync(copyText);
            }, leading: true);
        }
        d.AddButton("OK", "ok", isDefault: true, isCancel: true);
        await d.ShowAsync<string>();
    }

    /// <summary>Several choices; returns the index of the one picked, or -1 when closed.</summary>
    public static async Task<int> ChooseAsync(string title, string message, params string[] buttons)
    {
        var d = new DialogWindow(title, message);
        for (var i = 0; i < buttons.Length; i++) d.AddButton(buttons[i], i, isDefault: i == buttons.Length - 1, isCancel: i == 0);
        var r = await d.ShowAsync<object>();
        return r is int i2 ? i2 : -1;
    }

    public static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Courier New, monospace");

    /// <summary>A label above a control, for forms.</summary>
    public static Control Field(string label, Control control, string? hint = null)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, FontSize = 12 });
        panel.Children.Add(control);
        if (hint != null) panel.Children.Add(new TextBlock { Text = hint, FontSize = 11, TextWrapping = TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "SpTextMuted"));
        return panel;
    }
}
