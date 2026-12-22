using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Ch347.Core;

namespace Ch347.App;

/// <summary>Looks and works like a drop-down list, with a search box on top of the list. Every word typed must occur somewhere in the text.</summary>
public sealed class SearchList : Button
{
    private readonly TextBlock _text = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _search = new();
    private readonly ListBox _list = new() { MaxHeight = 340, Background = Brushes.Transparent };
    private readonly Popup _popup;
    private List<object> _items = [];
    private object? _selected;
    private string _placeholder = "";

    protected override Type StyleKeyOverride => typeof(Button);
    public event Action? SelectionChanged;

    public SearchList()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Background = Brushes.White;
        BorderBrush = Brush.Parse("#8A8F96");
        BorderThickness = new Thickness(1);
        Height = 32;
        Padding = new Thickness(10, 0, 8, 0);
        var arrow = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M0,0 L5,5 L10,0"), Stroke = Brush.Parse("#5A6068"), StrokeThickness = 1.2, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(arrow, 1);
        _popup = new Popup
        {
            PlacementTarget = this, Placement = PlacementMode.BottomEdgeAlignedLeft, IsLightDismissEnabled = true,
            Child = new Border
            {
                Background = Brushes.White, BorderBrush = Brush.Parse("#C9CDD3"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(4),
                Child = new StackPanel { Spacing = 4, Children = { _search, _list } },
            },
        };
        Content = new Grid { ColumnDefinitions = new("*,Auto"), Children = { _text, arrow, _popup } };
        Click += (_, _) => Open("");
        _search.TextChanged += (_, _) => Filter();
        _search.AddHandler(KeyDownEvent, OnSearchKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _list.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Accept(); e.Handled = true; } else if (e.Key == Key.Escape) { _popup.Close(); e.Handled = true; } };
        _list.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left && (e.Source as StyledElement)?.FindLogicalParent() != null) Accept(); };
        Show();
    }

    public IEnumerable? ItemsSource
    {
        get => _items;
        set { _items = value?.Cast<object>().ToList() ?? []; _selected = null; Show(); }
    }

    public object? SelectedItem
    {
        get => _selected;
        set
        {
            value = _items.FirstOrDefault(i => i.Equals(value));
            if (Equals(value, _selected)) return;
            _selected = value;
            Show();
            SelectionChanged?.Invoke();
        }
    }

    public string PlaceholderText { get => _placeholder; set { _placeholder = value; Show(); } }
    public IReadOnlyList<object> Shown => _list.ItemsSource as IReadOnlyList<object> ?? [];
    public bool IsOpen => _popup.IsOpen;

    private void Show()
    {
        _text.Text = _selected?.ToString() ?? _placeholder;
        _text.Foreground = _selected == null ? Brush.Parse("#70757C") : Brushes.Black;
    }

    public void Open(string search)
    {
        if (_items.Count == 0) return;
        _search.Watermark = L.T("SearchList");
        ((Control)_popup.Child!).Width = Math.Max(Bounds.Width, 240);
        _search.Text = search;
        Filter();
        _popup.Open();
        _search.Focus();
        _search.CaretIndex = search.Length;
    }

    private void Filter()
    {
        var words = (_search.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = _items.Where(i => words.All(w => i.ToString()!.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        _list.ItemsSource = hits;
        _list.SelectedItem = _selected != null && hits.Contains(_selected) ? _selected : hits.FirstOrDefault();
        if (_list.SelectedItem is { } s) _list.ScrollIntoView(s);
    }

    private void OnSearchKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter: Accept(); break;
            case Key.Escape: _popup.Close(); break;
            case Key.Down or Key.Up:
                _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, Math.Max(0, _list.ItemCount - 1));
                if (_list.SelectedItem is { } s) _list.ScrollIntoView(s);
                break;
            default: return;
        }
        e.Handled = true;
    }

    public void Accept()
    {
        if (_list.SelectedItem is not { } s) return;
        _popup.Close();
        Focus();
        SelectedItem = s;
    }

    /// <summary>Typing while the closed list has the focus opens it with that letter.</summary>
    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (_popup.IsOpen || string.IsNullOrWhiteSpace(e.Text) || !IsEffectivelyEnabled) return;
        Open(e.Text);
        e.Handled = true;
    }
}

file static class Logical
{
    /// <summary>The list row an element belongs to; null for the scroll bar and the empty space.</summary>
    public static ListBoxItem? FindLogicalParent(this StyledElement e)
    {
        for (StyledElement? x = e; x != null; x = (x as Visual) is { } v ? Avalonia.VisualTree.VisualExtensions.GetVisualParent(v) as StyledElement : null)
            if (x is ListBoxItem i) return i;
        return null;
    }
}
