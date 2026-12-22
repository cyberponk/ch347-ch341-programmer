using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Ch347.Core;

namespace Ch347.App;

/// <summary>The card next to the log: checksums, contents and partitions of the buffer.</summary>
public sealed class InfoPanel : UserControl
{
    private readonly StackPanel _body = new() { Spacing = 3, Margin = new Thickness(0, 0, 14, 0) };
    private readonly DispatcherTimer _wait = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly List<Control> _needIdle = [];
    private CancellationTokenSource _stop = new();
    private ByteBuffer _buffer = null!;
    private byte[]? _shownFor;
    private bool _busy;
    private ImageInfo? _info;

    /// <summary>Where the data came from, and the chosen chip; asked for each time the card is drawn.</summary>
    public Func<string> Source = () => "";
    public Func<ChipDef?> Chip = () => null;
    public event Action<Partition>? Write, ShowPart, SavePart, LoadPart;
    public event Action? EditEnv;
    public event Action<UBootEnv, List<(string Name, string Value)>>? ApplyEnv;
    public event Action<EspBoot>? ApplyEsp;
    public event Action<int, int>? ShowPlace;
    public event Action<Bookmark>? ShowMark, RemoveMark, EditMark;
    public Func<IReadOnlyList<Bookmark>> Marks = () => [];
    public ImageInfo? Info => _info;
    private BootInfo _boot = BootInfo.None;
    /// <summary>Values typed in the boot loader card and not applied yet, by their place in the list. They survive a redraw.</summary>
    private readonly Dictionary<int, string> _typed = [];
    private EspBoot? _espTyped;
    public bool HasPending => _typed.Count > 0 || _espTyped != null;
    public void DropPending() { _typed.Clear(); _espTyped = null; }

    public InfoPanel()
    {
        Content = new ScrollViewer { Content = _body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        _wait.Tick += (_, _) => { _wait.Stop(); Analyze(); };
    }

    public void Attach(ByteBuffer b)
    {
        _buffer = b;
        b.Changed += () =>
        {
            _stop.Cancel();
            // New data: never leave the old partitions (and their Write buttons) next to it.
            if (_shownFor != b.Data) { _info = null; _shownFor = null; _boot = BootInfo.None; DropPending(); Draw(); }
            _wait.Stop(); _wait.Start();
        };
        Draw();
    }

    public void SetBusy(bool busy) { _busy = busy; foreach (var c in _needIdle) c.IsEnabled = !busy; }

    /// <summary>Shows the new state at once instead of after a pause.</summary>
    public void Refresh() { _wait.Stop(); Analyze(); }

    private async void Analyze()
    {
        var d = _buffer.Data;
        if (d.Length == 0) return;
        _stop = new CancellationTokenSource();
        var t = _stop.Token;
        ImageInfo i;
        BootInfo boot;
        try { (i, boot) = await Task.Run(() => (ImageInfo.Analyze(d, t), BootInfo.Analyze(d, t)), t); }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { DebugLog.Write("Analyzing the buffer failed: " + e); return; }
        if (t.IsCancellationRequested) return;
        // Typed values only fit the same list of settings.
        if (!Names(Shown(_boot)).SequenceEqual(Names(Shown(boot)))) _typed.Clear();
        if (boot.Esp?.Start != _boot.Esp?.Start) _espTyped = null;
        _info = i; _boot = boot; _shownFor = d;
        Draw();
    }

    private static TextBlock Head(string s) => new() { Text = s, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#256F94"), Margin = new Thickness(0, 0, 0, 2) };

    private void Row(string label, string value, bool mono = false, string? color = null)
    {
        var l = new TextBlock { Text = label, Foreground = Brush.Parse("#5A6068"), FontSize = 12.5 };
        var v = new SelectableTextBlock { Text = value, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        if (mono) v.FontFamily = new FontFamily("Consolas, DejaVu Sans Mono, Liberation Mono, Courier New, monospace");
        if (color != null) v.Foreground = Brush.Parse(color);
        Grid.SetColumn(v, 1);
        _body.Children.Add(new Grid { ColumnDefinitions = new("84,*"), Children = { l, v } });
    }

    public void Draw()
    {
        _body.Children.Clear();
        _needIdle.Clear();
        _body.Children.Add(Head(L.T("Info")));
        if (_info is not { } i || _buffer.Length == 0)
        {
            MarkRows();
            _body.Children.Add(new TextBlock { Text = _buffer.Length == 0 ? L.T("InfoEmpty") : "...", TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#70757C") });
            return;
        }
        string Num(double v, string f) => v.ToString(f, System.Globalization.CultureInfo.InvariantCulture);
        if (Source() is { Length: > 0 } s) Row(L.T("InfoSource"), s + (_buffer.Modified && !s.EndsWith(')') ? " " + L.T("InfoEdited") : ""));
        Row(L.T("InfoSize"), $"{ChipDef.FormatSize(i.Size)} ({i.Size:N0} B)");
        if (Chip() is { } c)
        {
            if (c.Size == i.Size) Row(L.T("InfoFits"), L.T("InfoFitsYes", c.Name), color: "#1E8449");
            else Row(L.T("InfoFits"), L.T("InfoFitsNo", c.Name, ChipDef.FormatSize(Math.Abs((long)c.Size - i.Size))), color: "#B9770E");
        }
        Row(L.T("InfoUsed"), L.T("InfoUsedText", Num(i.UsedPercent, "0.#")));
        foreach (var (label, value) in i.Facts) Row(label, value);
        Row("CRC32", i.Crc32, true);
        Row("SUM32", i.Sum.ToString("X8"), true);

        var h = Head(i.Table != null ? L.T("InfoTable", i.Table) : L.T(i.Partitions.Count > 0 ? "InfoFound" : "InfoNone"));
        h.Margin = new Thickness(0, 8, 0, 2);
        _body.Children.Add(h);
        foreach (var p in i.Partitions) _body.Children.Add(PartRow(p));
        MarkRows();
        h = Head(L.T("Checksums").TrimEnd('.'));
        h.Margin = new Thickness(0, 8, 0, 2);
        _body.Children.Add(h);
        Row("MD5", i.Md5, true);
        Row("SHA-256", i.Sha256, true);
        _body.Children.Add(BootCard());
        SetBusy(_busy);
    }

    /// <summary>The settings U-Boot really uses: the saved ones that are in use, else the built-in ones.</summary>
    private static UBootEnv? Shown(BootInfo b) => b.Envs.FirstOrDefault(e => !e.BuiltIn && e.Active) ?? b.Envs.FirstOrDefault();
    private static IEnumerable<string> Names(UBootEnv? e) => e == null ? [] : e.Vars.Select(v => v.Name).Prepend($"{e.Start}");

    private Border BootCard()
    {
        var p = new StackPanel { Spacing = 5, Children = { Head(L.T("Boot")) } };
        if (_boot.Loaders.Count == 0 && _boot.Envs.Count == 0) p.Children.Add(new TextBlock { Text = L.T("BootNone"), Foreground = Brush.Parse("#70757C"), TextWrapping = TextWrapping.Wrap });
        foreach (var l in _boot.Loaders)
        {
            var name = new HyperlinkButton { Content = new TextBlock { Text = l.Name, FontWeight = FontWeight.SemiBold }, Padding = new Thickness(0), Tag = l };
            ToolTip.SetTip(name, L.T("PartGoTo"));
            name.Click += (_, _) => ShowPlace?.Invoke(l.Start, l.Length);
            var about = Small((l.Version.Length > 0 ? l.Version + ", " : "") + $"{l.Start:X}h");
            about.TextWrapping = TextWrapping.Wrap;
            p.Children.Add(new StackPanel { Children = { name, about } });
        }
        if (_boot.Esp is { } esp) EspRows(p, esp);
        if (Shown(_boot) is { } env) EnvRows(p, env);
        return new Border { Name = "BootCard", Margin = new Thickness(0, 10, 0, 4), Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = Brush.Parse("#C9CDD3"), Background = Brush.Parse("#FAFBFC"), Child = p };
    }

    private static Grid Field(string label, Control c)
    {
        var l = new TextBlock { Text = label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(l, label);
        Grid.SetColumn(c, 1);
        return new Grid { ColumnDefinitions = new("104,*"), ColumnSpacing = 6, Children = { l, c } };
    }

    /// <summary>Apply, Discard and a line of text. Returns what shows the state again after a change.</summary>
    private Action Buttons(StackPanel p, Func<bool> changed, Func<string?> problem, Action apply, Action discard, Button? extra = null)
    {
        Button B(string key, Action run) { var b = new Button { Content = L.T(key), Padding = new Thickness(12, 4) }; b.Click += (_, _) => run(); return b; }
        var state = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        Button ok = B("BootApply", apply), no = B("BootDiscard", discard);
        ok.Classes.Add("accent");
        ToolTip.SetTip(ok, L.T("BootApplyHint"));
        var row = new WrapPanel { ItemSpacing = 6, LineSpacing = 6, Children = { ok, no } };
        if (extra != null) row.Children.Add(extra);
        p.Children.Add(state); p.Children.Add(row);
        void Update()
        {
            bool c = changed();
            var bad = c ? problem() : null;
            state.IsVisible = c;
            state.Text = bad ?? L.T("BootChanged");
            state.Foreground = Brush.Parse(bad != null ? "#C0392B" : "#B9770E");
            ok.IsEnabled = c && bad == null;
            no.IsEnabled = c;
        }
        Update();
        return Update;
    }

    private void EspRows(StackPanel p, EspBoot esp)
    {
        if (esp.Signed) p.Children.Add(new TextBlock { Text = L.T("EspSigned"), FontSize = 12, TextWrapping = TextWrapping.Wrap });
        if (!esp.Editable) return;
        var now = _espTyped ?? esp;
        Action update = () => { };
        void Choice(string key, string[] items, int at, Func<EspBoot, int, EspBoot> set)
        {
            var c = new ComboBox { ItemsSource = items, SelectedIndex = at, FontSize = 12.5, MinHeight = 28, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 120, Name = key };
            c.SelectionChanged += (_, _) =>
            {
                if (c.SelectedIndex < 0) return;
                var n = set(_espTyped ?? esp, c.SelectedIndex);
                _espTyped = n == esp ? null : n;
                update();
            };
            _needIdle.Add(c);
            p.Children.Add(Field(L.T(key), c));
        }
        Choice("EspMode", EspBoot.Modes, now.Mode, (e, i) => e with { Mode = i });
        Choice("EspSize", EspBoot.Sizes, now.SizeCode, (e, i) => e with { SizeCode = i });
        if (esp.FreqKnown) Choice("EspFreq", [.. EspBoot.Freqs.Select(f => f.Text)], Array.FindIndex(EspBoot.Freqs, f => f.Code == now.FreqCode), (e, i) => e with { FreqCode = EspBoot.Freqs[i].Code });
        update = Buttons(p, () => _espTyped != null, () => null, () => { if (!_busy && _espTyped is { } e) ApplyEsp?.Invoke(e); }, () => { _espTyped = null; Draw(); });
    }

    private void EnvRows(StackPanel p, UBootEnv env)
    {
        var place = Small(L.T(env.BuiltIn ? "BootBuiltIn" : "BootSaved", $"{env.Start:X}", ChipDef.FormatSize(env.Size)));
        place.TextWrapping = TextWrapping.Wrap;
        p.Children.Add(place);
        List<(string, string)> Values() => env.Vars.Select((v, i) => (v.Name, _typed.TryGetValue(i, out var t) ? UBootEnv.ParseValue(t, i + 1) : v.Value)).ToList();
        string? Problem() { try { env.Build(Values()); return null; } catch (ProgrammerException e) { return e.Localized; } }
        Action update = () => { };
        for (int i = 0; i < env.Vars.Count; i++)
        {
            int at = i;
            var (name, value) = env.Vars[i];
            var was = UBootEnv.OneLine(value);
            var box = new TextBox { Text = _typed.GetValueOrDefault(i, was), FontSize = 12, MinHeight = 26, Padding = new Thickness(6, 3), TextWrapping = TextWrapping.Wrap, Tag = name,
                FontFamily = new FontFamily("Consolas, DejaVu Sans Mono, Liberation Mono, Courier New, monospace") };
            box.TextChanged += (_, _) =>
            {
                if ((box.Text ?? "") == was) _typed.Remove(at); else _typed[at] = box.Text ?? "";
                update();
            };
            _needIdle.Add(box);
            p.Children.Add(Field(name, box));
        }
        var all = new Button { Content = L.T("BootAsText"), Padding = new Thickness(12, 4) };
        all.Click += (_, _) => EditEnv?.Invoke();
        _needIdle.Add(all);
        update = Buttons(p, () => _typed.Count > 0, Problem, () => { if (!_busy && Problem() == null) ApplyEnv?.Invoke(env, Values()); }, () => { _typed.Clear(); Draw(); }, all);
    }

    private static TextBlock Small(string s) => new() { Text = s, FontSize = 11.5, Foreground = Brush.Parse("#5A6068"), TextTrimming = TextTrimming.CharacterEllipsis };
    private static Border Line(Control c) => new() { BorderBrush = Brush.Parse("#E3E6EA"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 4), Child = c };

    private void MarkRows()
    {
        var marks = Marks();
        if (marks.Count == 0) return;
        var h = Head(L.T("Bookmarks"));
        h.Margin = new Thickness(0, 8, 0, 2);
        _body.Children.Add(h);
        foreach (var m in marks)
        {
            var name = new HyperlinkButton { Content = new TextBlock { Text = m.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis }, Padding = new Thickness(0), Tag = m };
            name.Click += (_, _) => ShowMark?.Invoke(m);
            var del = new Button { Content = "×", Padding = new Thickness(8, 2), VerticalAlignment = VerticalAlignment.Center, Tag = m };
            ToolTip.SetTip(del, L.T("BookmarkRemove"));
            del.Click += (_, _) => RemoveMark?.Invoke(m);
            var color = new Button { Name = "MarkColor", Background = MarkColors.Swatch[m.Color], Width = 16, Height = 16, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center };
            // The theme's grey under the mouse would hide the colour.
            foreach (var state in new[] { "ButtonBackgroundPointerOver", "ButtonBackgroundPressed", "ButtonBackgroundDisabled" }) color.Resources[state] = MarkColors.Swatch[m.Color];
            ToolTip.SetTip(color, L.T("BookmarkEdit"));
            color.Click += (_, _) => EditMark?.Invoke(m);
            Grid.SetColumn(del, 2);
            _body.Children.Add(Line(new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8, Children = { color, new StackPanel { [Grid.ColumnProperty] = 1, Children = { name, Small($"{m.Start:X}h, {ChipDef.FormatSize(m.Length)}") } }, del } }));
        }
    }

    private Control PartRow(Partition p)
    {
        var name = new HyperlinkButton { Content = new TextBlock { Text = p.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis }, Padding = new Thickness(0), Tag = p };
        ToolTip.SetTip(name, L.T("PartGoTo"));
        name.Click += (_, _) => ShowPart?.Invoke(p);
        var where = new TextBlock { Text = $"{p.Start:X}h - {p.End - 1:X}h, {ChipDef.FormatSize(p.Length)}" + (p.Contents.Length > 0 ? $", {p.Contents}" : ""), FontSize = 11.5, Foreground = Brush.Parse("#5A6068"), TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(where, where.Text);
        var write = new Button { Content = L.T("Write"), Padding = new Thickness(10, 3), VerticalAlignment = VerticalAlignment.Center, Tag = p };
        ToolTip.SetTip(write, L.T("PartWriteHint"));
        write.Click += (_, _) => Write?.Invoke(p);
        MenuItem M(string key, Action<Partition>? run, bool idle)
        {
            var m = new MenuItem { Header = L.T(key) };
            m.Click += (_, _) => run?.Invoke(p);
            if (idle) _needIdle.Add(m);
            return m;
        }
        var more = new Button
        {
            Content = "...", Padding = new Thickness(8, 3), VerticalAlignment = VerticalAlignment.Center,
            Flyout = new MenuFlyout { Items = { M("PartSave", SavePart, false), M("PartLoad", LoadPart, true) } },
        };
        _needIdle.Add(write);
        Grid.SetColumn(write, 1); Grid.SetColumn(more, 2);
        return new Border
        {
            BorderBrush = Brush.Parse("#E3E6EA"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 4),
            Child = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 6, Children = { new StackPanel { Children = { name, where } }, write, more } },
        };
    }
}
