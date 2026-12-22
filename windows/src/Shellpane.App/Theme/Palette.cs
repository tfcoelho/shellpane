using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;

namespace Shellpane.App.Theme;

/// <summary>
/// The Mac app's design tokens (design/tokens/tokens.json), as theme resources: light and dark values for each role.
/// Standard controls keep Fluent's look; these are for what Shellpane draws itself.
/// </summary>
public static class Palette
{
    static readonly Dictionary<string, (string Light, string Dark)> Roles = new()
    {
        ["Bg"] = ("#ffffff", "#1e1e20"),
        ["Surface"] = ("#f2f2f4", "#2a2a2d"),
        ["SurfaceRaised"] = ("#ffffff", "#323236"),
        ["RowAlt"] = ("#f6f6f8", "#242427"),
        ["Border"] = ("#dcdce0", "#3e3e43"),
        ["Text"] = ("#1d1d1f", "#ececf0"),
        ["TextMuted"] = ("#66666b", "#a2a2a9"),
        ["Accent"] = ("#0a7564", "#0a7564"),
        ["AccentText"] = ("#086a5a", "#4fd1b4"),
        ["SelectionInactive"] = ("#dcdce2", "#46464c"),
        ["Danger"] = ("#c2302b", "#ff7a70"),
        ["DangerBg"] = ("#fdecea", "#3a1f1d"),
        ["Success"] = ("#1e7a45", "#5fcf8a"),
        ["Warning"] = ("#8f5b00", "#f0b443"),
        ["WarningBg"] = ("#fff4dc", "#3a2e14"),
        ["Marked"] = ("#c2302b", "#ff7a70"),
    };

    /// <summary>Per-server colour tags: a role name, not a hex, because the values differ in light and dark.</summary>
    public static readonly string[] ConnectionRoles = ["none", "red", "orange", "green", "teal", "blue", "purple", "pink"];

    static readonly Dictionary<string, (string Light, string Dark)> Connection = new()
    {
        ["none"] = ("#85858b", "#8c8c92"),
        ["red"] = ("#d0342c", "#ff6b62"),
        ["orange"] = ("#c25e00", "#f0913a"),
        ["green"] = ("#21803f", "#4cc779"),
        ["teal"] = ("#0a7f8a", "#3cc2cc"),
        ["blue"] = ("#2f62d8", "#6f9bff"),
        ["purple"] = ("#8a3fc9", "#c38bff"),
        ["pink"] = ("#c22a7a", "#ff6fb5"),
    };

    public static void Install(Application app)
    {
        var light = new ResourceDictionary();
        var dark = new ResourceDictionary();
        foreach (var (name, (l, d)) in Roles)
        {
            light["Sp" + name] = new SolidColorBrush(Color.Parse(l));
            dark["Sp" + name] = new SolidColorBrush(Color.Parse(d));
        }
        foreach (var (name, (l, d)) in Connection)
        {
            light["SpConn_" + name] = new SolidColorBrush(Color.Parse(l));
            dark["SpConn_" + name] = new SolidColorBrush(Color.Parse(d));
        }
        app.Resources.ThemeDictionaries[ThemeVariant.Light] = light;
        app.Resources.ThemeDictionaries[ThemeVariant.Dark] = dark;
    }

    /// <summary>Flat icon buttons stay flat when disabled or pressed; disabled ones just fade.</summary>
    public static Styles ExtraStyles()
    {
        var styles = new Styles();
        var flatDisabled = new Style(x => x.OfType<Button>().Class("flat").Class(":disabled").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>());
        flatDisabled.Setters.Add(new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, Brushes.Transparent));
        flatDisabled.Setters.Add(new Setter(Visual.OpacityProperty, 0.35));
        styles.Add(flatDisabled);
        var flat = new Style(x => x.OfType<Button>().Class("flat"));
        flat.Setters.Add(new Setter(Button.BackgroundProperty, Brushes.Transparent));
        flat.Setters.Add(new Setter(Button.BorderThicknessProperty, new Thickness(0)));
        styles.Add(flat);
        var header = new Style(x => x.OfType<DataGridColumnHeader>());
        header.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SpSurface")));
        header.Setters.Add(new Setter(TemplatedControl.FontSizeProperty, 12.0));
        styles.Add(header);
        return styles;
    }

    /// <summary>A role's brush for the current theme, as a dynamic resource key: "SpText", "SpConn_blue"…</summary>
    public static string Key(string role) => "Sp" + role;
    public static string ConnectionKey(string? colour) => "SpConn_" + (colour != null && Connection.ContainsKey(colour) ? colour : "none");

    public static IBrush Brush(string key)
    {
        var app = Application.Current!;
        return app.TryGetResource(key, app.ActualThemeVariant, out var v) && v is IBrush b ? b : Brushes.Gray;
    }

    public static string Title(string role) => role == "none" ? "No colour" : char.ToUpperInvariant(role[0]) + role[1..];

    /// <summary>Binds a property to a theme resource, so it follows light and dark mode.</summary>
    public static T Res<T>(this T control, AvaloniaProperty property, string key) where T : Control
    {
        control.Bind(property, control.GetResourceObservable(key));
        return control;
    }
}
