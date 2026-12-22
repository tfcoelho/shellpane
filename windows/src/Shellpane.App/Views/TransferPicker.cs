using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Shellpane.App.Services;
using Shellpane.App.Theme;

namespace Shellpane.App.Views;

/// <summary>A tab in a pane, picked as the place to copy, move or compare to.</summary>
public sealed record PickedPlace(PaneView Pane, PaneTab Tab);

/// <summary>What the picker says, and which places it offers.</summary>
public sealed class PickRequest
{
    /// <summary>On the pane the files come from: "Copying “notes.txt” from here".</summary>
    public required string SourceNote { get; init; }
    /// <summary>On the highlighted place: "Copy “notes.txt” here".</summary>
    public required string Action { get; init; }
    /// <summary>Why a place can't be picked ("Same folder"); null when it can.</summary>
    public required Func<PaneTab, string?> Refuses { get; init; }
}

/// <summary>
/// "Copy to": the window goes dark except for the places the files can go. Every other pane that can take them stays lit
/// where it is, and so does every tab, in its tab strip and listed on its pane. Click one, or press its number.
/// </summary>
sealed class TransferPicker : Panel
{
    /// <summary>One place to pick. A tab that isn't in front has a chip on its pane as well as its lit tab.</summary>
    sealed class Choice(PickedPlace place, int number)
    {
        public PickedPlace Place { get; } = place;
        public int Number { get; } = number;
        public List<Rect> Areas { get; } = [];
        public List<Action<bool>> Highlight { get; } = [];
    }

    readonly PickRequest _request;
    readonly PaneView _from;
    readonly IReadOnlyList<PaneView> _panes;
    readonly TaskCompletionSource<PickedPlace?> _done = new();
    readonly List<Choice> _choices = [];
    readonly Canvas _canvas = new();
    readonly Avalonia.Controls.Shapes.Path _dim = new() { Fill = new SolidColorBrush(Colors.Black, 0.6), IsHitTestVisible = false };
    Choice? _lit;

    public TransferPicker(PaneView from, IReadOnlyList<PaneView> panes, PickRequest request)
    {
        _from = from;
        _panes = panes;
        _request = request;
        Background = Brushes.Transparent;  // takes every click while it's up
        Focusable = true;
        Children.Add(_dim);
        Children.Add(_canvas);
        Opacity = 0;
        Transitions = [new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(160) }];
        AttachedToVisualTree += (_, _) => { Dispatcher.UIThread.Post(() => { Opacity = 1; Build(); }, DispatcherPriority.Loaded); };
        SizeChanged += (_, _) => Build();
    }

    public Task<PickedPlace?> Result => _done.Task;

    /// <summary>The places offered, in number order.</summary>
    public IReadOnlyList<PickedPlace> Offered => _choices.Select(c => c.Place).ToList();
    public PickedPlace? Highlighted => _lit?.Place;

    public static List<PickedPlace> Places(PaneView from, IEnumerable<PaneView> panes, PickRequest request)
    {
        // Panes first, in reading order, so their numbers don't move about with the tabs behind them.
        var all = panes.ToList();
        var fronts = all.Where(p => p != from).Select(p => new PickedPlace(p, p.CurrentTab));
        var behind = all.SelectMany(p => p.Tabs.Where(t => t != p.CurrentTab).Select(t => new PickedPlace(p, t)));
        return fronts.Concat(behind).Where(p => request.Refuses(p.Tab) == null).ToList();
    }

    public void Cancel() => _done.TrySetResult(null);

    void Build()
    {
        if (Bounds.Width <= 0) return;
        var keep = _lit?.Place;
        _canvas.Children.Clear();
        _choices.Clear();
        _lit = null;
        var n = 0;
        foreach (var place in Places(_from, _panes, _request)) _choices.Add(new Choice(place, ++n));
        var holes = new GeometryGroup { FillRule = FillRule.EvenOdd };
        holes.Children.Add(new RectangleGeometry(new Rect(Bounds.Size)));
        foreach (var pane in _panes)
        {
            if (pane.TransformToVisual(this) is not { } m) continue;
            var area = new Rect(pane.Bounds.Size).TransformToAABB(m).Deflate(2);
            var front = _choices.FirstOrDefault(c => c.Place.Pane == pane && c.Place.Tab == pane.CurrentTab);
            var behind = _choices.Where(c => c.Place.Pane == pane && c != front).ToList();
            if (front != null)
            {
                holes.Children.Add(new RectangleGeometry(area) { RadiusX = 10, RadiusY = 10 });
                front.Areas.Add(area);
                Frame(front, area, 10);
            }
            Card(pane, area, front, behind);
            foreach (var c in behind)
            {
                if (pane.TabBounds(c.Place.Tab, this) is not Rect tab) continue;
                if (front == null) holes.Children.Add(new RectangleGeometry(tab) { RadiusX = 5, RadiusY = 5 });
                c.Areas.Insert(0, tab);
                Frame(c, tab, 5);
                Badge(c, tab);
            }
        }
        _dim.Data = holes;
        Hint();
        if (_choices.FirstOrDefault(c => c.Place == keep) is { } again) Light(again);
    }

    /// <summary>The lit area's edge: thin and white, thick and green when it's the one you're on.</summary>
    void Frame(Choice c, Rect at, double corner)
    {
        var b = new Border { Width = at.Width, Height = at.Height, CornerRadius = new CornerRadius(corner), IsHitTestVisible = false };
        c.Highlight.Add(on =>
        {
            b.BorderThickness = new Thickness(on ? 3 : 1);
            b.BorderBrush = on ? Accent : new SolidColorBrush(Colors.White, 0.35);
            b.Background = on ? new SolidColorBrush(((ISolidColorBrush)Accent).Color, 0.16) : new SolidColorBrush(Colors.Black, corner > 5 ? 0.18 : 0);
            b.BoxShadow = on && corner > 5 ? new BoxShadows(new BoxShadow { Blur = 22, Color = ((ISolidColorBrush)Accent).Color }) : default;
        });
        c.Highlight[^1](false);
        Place(b, at.X, at.Y);
    }

    static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#2bb39c"));

    void Place(Control c, double x, double y)
    {
        Canvas.SetLeft(c, x);
        Canvas.SetTop(c, y);
        _canvas.Children.Add(c);
    }

    static Border Number(Choice c, double size)
    {
        var text = new TextBlock
        {
            Text = c.Number <= 9 ? c.Number.ToString() : "•", FontSize = size * 0.54, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var circle = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Child = text };
        c.Highlight.Add(on => circle.Background = on ? Accent : new SolidColorBrush(Colors.White, 0.22));
        c.Highlight[^1](false);
        return circle;
    }

    void Badge(Choice c, Rect tab)
    {
        var badge = new Border { Child = Number(c, 18), Background = new SolidColorBrush(Color.Parse("#202024")), CornerRadius = new CornerRadius(9), IsHitTestVisible = false };
        Place(badge, tab.Right - 20, tab.Y + (tab.Height - 18) / 2);
    }

    /// <summary>In the middle of each pane: its number and place, its other tabs, or why it can't be picked.</summary>
    void Card(PaneView pane, Rect area, Choice? front, List<Choice> behind)
    {
        var stack = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        var width = Math.Max(120, Math.Min(area.Width - 24, 420));
        TextBlock Text(string s, double size, double opacity = 1, FontWeight weight = FontWeight.Normal) => new()
        {
            Text = s, FontSize = size, Foreground = new SolidColorBrush(Colors.White, opacity), FontWeight = weight, TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.PrefixCharacterEllipsis, MaxWidth = width - 32, HorizontalAlignment = HorizontalAlignment.Center,
        };
        if (front != null)
        {
            var number = Number(front, 48);
            number.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(number);
            stack.Children.Add(Text(PaneView.WhereIs(front.Place.Tab), 13, 1, FontWeight.Medium));
            var action = Text(_request.Action, 12);
            action.TextTrimming = TextTrimming.CharacterEllipsis;
            // Its line is kept free, so the card doesn't jump when the pointer comes by.
            front.Highlight.Add(on => action.Opacity = on ? 1 : 0);
            action.Opacity = 0;
            stack.Children.Add(action);
        }
        else if (pane == _from) stack.Children.Add(Text(_request.SourceNote, 13, 0.85));
        else stack.Children.Add(Text(_request.Refuses(pane.CurrentTab) ?? "", 13, 0.6));
        var chips = new List<(Border Chip, Choice Choice)>();
        if (behind.Count > 0)
        {
            stack.Children.Add(Text(pane == _from || front == null ? "Its other tabs:" : "or one of its other tabs:", 11, 0.7));
            foreach (var c in behind)
            {
                var row = new DockPanel();
                var number = Number(c, 22);
                number.Margin = new Thickness(0, 0, 8, 0);
                DockPanel.SetDock(number, Dock.Left);
                row.Children.Add(number);
                var place = Text(PaneView.WhereIs(c.Place.Tab), 12);
                place.HorizontalAlignment = HorizontalAlignment.Left;
                place.MaxWidth = width - 90;
                place.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(place);
                var chip = new Border { Child = row, CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 5), BorderThickness = new Thickness(1), MinWidth = Math.Min(240, width - 32) };
                c.Highlight.Add(on =>
                {
                    chip.BorderBrush = on ? Accent : new SolidColorBrush(Colors.White, 0.25);
                    chip.Background = on ? new SolidColorBrush(((ISolidColorBrush)Accent).Color, 0.3) : new SolidColorBrush(Colors.White, 0.08);
                });
                c.Highlight[^1](false);
                stack.Children.Add(chip);
                chips.Add((chip, c));
            }
        }
        var lit = front != null || behind.Count > 0;
        var card = new Border
        {
            Child = stack, CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 12), IsHitTestVisible = false,
            Background = lit ? new SolidColorBrush(Color.Parse("#e61c1c20")) : null,
        };
        card.Measure(new Size(width, double.PositiveInfinity));
        var size = card.DesiredSize;
        Place(card, area.X + (area.Width - size.Width) / 2, Math.Max(area.Y + 34, area.Y + (area.Height - size.Height) / 2));
        foreach (var (chip, c) in chips)
        {
            // Where the chips ended up is only known once they've been laid out.
            chip.LayoutUpdated += Laid;
            void Laid(object? s, EventArgs e)
            {
                if (chip.Bounds.Width <= 0 || chip.TransformToVisual(this) is not { } m) return;
                chip.LayoutUpdated -= Laid;
                c.Areas.Insert(0, new Rect(chip.Bounds.Size).TransformToAABB(m));
            }
        }
    }

    void Hint()
    {
        var text = new TextBlock
        {
            Text = _choices.Count == 1 ? "Click the lit place or press 1. Esc cancels." : "Click a lit pane or tab, or press its number. Esc cancels.",
            Foreground = Brushes.White, FontSize = 12.5,
        };
        var pill = new Border { Child = text, Background = new SolidColorBrush(Color.Parse("#e61c1c20")), CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 6), IsHitTestVisible = false };
        pill.Measure(Size.Infinity);
        Place(pill, (Bounds.Width - pill.DesiredSize.Width) / 2, Bounds.Height - pill.DesiredSize.Height - 14);
    }

    /// <summary>The place under a point: a chip or tab before the pane it's on.</summary>
    Choice? At(Point p) => _choices.Where(c => c.Areas.Any(a => a.Contains(p))).OrderBy(c => c.Areas.Where(a => a.Contains(p)).Min(a => a.Width * a.Height)).FirstOrDefault();

    void Light(Choice? c)
    {
        if (c == _lit) return;
        foreach (var h in _lit?.Highlight ?? []) h(false);
        _lit = c;
        foreach (var h in c?.Highlight ?? []) h(true);
        Cursor = c == null ? Cursor.Default : new Cursor(StandardCursorType.Hand);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Light(At(e.GetPosition(this)));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        e.Handled = true;
        _done.TrySetResult(e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ? At(e.GetPosition(this))?.Place : null);
    }

    /// <summary>Every key goes here while the picker is up.</summary>
    public void Key(KeyEventArgs e)
    {
        e.Handled = true;
        var digit = e.Key is >= Avalonia.Input.Key.D1 and <= Avalonia.Input.Key.D9 ? e.Key - Avalonia.Input.Key.D0
            : e.Key is >= Avalonia.Input.Key.NumPad1 and <= Avalonia.Input.Key.NumPad9 ? e.Key - Avalonia.Input.Key.NumPad0 : 0;
        if (digit > 0)
        {
            if (digit <= _choices.Count) _done.TrySetResult(_choices[digit - 1].Place);
            return;
        }
        switch (e.Key)
        {
            case Avalonia.Input.Key.Escape: Cancel(); break;
            case Avalonia.Input.Key.Right or Avalonia.Input.Key.Down or Avalonia.Input.Key.Tab when !e.KeyModifiers.HasFlag(KeyModifiers.Shift): Step(1); break;
            case Avalonia.Input.Key.Left or Avalonia.Input.Key.Up or Avalonia.Input.Key.Tab: Step(-1); break;
            case Avalonia.Input.Key.Enter:
                if (_lit != null) _done.TrySetResult(_lit.Place);
                else if (_choices.Count == 1) _done.TrySetResult(_choices[0].Place);
                break;
        }
    }

    void Step(int by)
    {
        if (_choices.Count == 0) return;
        var i = _lit == null ? (by > 0 ? 0 : _choices.Count - 1) : (_choices.IndexOf(_lit) + by + _choices.Count) % _choices.Count;
        Light(_choices[i]);
    }
}
