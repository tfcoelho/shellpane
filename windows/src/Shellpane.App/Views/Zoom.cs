using Avalonia;
using Avalonia.Controls;

namespace Shellpane.App.Views;

/// <summary>A pane's size (Ctrl + and Ctrl -): inherited by everything in it, so rows, names and icons grow together.</summary>
static class Zoom
{
    /// <summary>The Mac app's steps.</summary>
    public static readonly double[] Steps = [0.85, 1, 1.15, 1.3, 1.5, 1.75, 2];

    public static readonly AttachedProperty<double> FactorProperty =
        AvaloniaProperty.RegisterAttached<Control, double>("Factor", typeof(Zoom), 1.0, inherits: true);

    public static double GetFactor(AvaloniaObject o) => o.GetValue(FactorProperty);
    public static void SetFactor(AvaloniaObject o, double value) => o.SetValue(FactorProperty, value);

    /// <summary>The step after (or before) this size; the same size at either end.</summary>
    public static double Next(double now, int direction)
    {
        var i = Array.FindIndex(Steps, s => Math.Abs(s - now) < 0.01);
        if (i < 0) i = 1;
        return Steps[Math.Clamp(i + direction, 0, Steps.Length - 1)];
    }

    /// <summary>Keeps a text's size in step with the pane it's in.</summary>
    public static T Zoomed<T>(this T text, double size) where T : TextBlock
    {
        text.PropertyChanged += (_, e) => { if (e.Property == FactorProperty) text.FontSize = size * GetFactor(text); };
        text.FontSize = size * GetFactor(text);
        return text;
    }
}
