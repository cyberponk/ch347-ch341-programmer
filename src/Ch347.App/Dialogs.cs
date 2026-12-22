using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Ch347.Core;

namespace Ch347.App;

/// <summary>Small windows, all built the same way.</summary>
static partial class Dialogs
{
    private static Window Make(string title, Control body, Control buttons, double width) => new()
    {
        Title = title, Width = width, SizeToContent = SizeToContent.Height, CanResize = false, ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Content = new StackPanel { Margin = new Thickness(16), Spacing = 14, Children = { body, buttons } },
    };

    private static Button Btn(string text, Action click, bool isDefault = false, bool cancel = false)
    {
        var b = new Button { Content = text, MinWidth = 84, HorizontalContentAlignment = HorizontalAlignment.Center, IsDefault = isDefault, IsCancel = cancel };
        if (isDefault) b.Classes.Add("accent");
        b.Click += (_, _) => click();
        return b;
    }

    private static StackPanel Row(params Control[] c)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        p.Children.AddRange(c);
        return p;
    }

    private static SelectableTextBlock Para(string s) => new() { Text = s, TextWrapping = TextWrapping.Wrap };

    public static async Task Show(Window owner, string title, string text, double width = 460)
    {
        Window w = null!;
        w = Make(title, Para(text), Row(Btn(L.T("Close"), () => w.Close(), true, true)), width);
        await w.ShowDialog(owner);
    }

    /// <summary>The Auto steps as check boxes. True when the user chose and clicked Start.</summary>
    public static async Task<bool> AutoSteps(Window owner, IReadOnlyList<(string Key, Func<bool> Get, Action<bool> Set)> steps)
    {
        var boxes = steps.Select(s => new CheckBox { Content = L.T(s.Key), IsChecked = s.Get(), MinHeight = 28 }).ToList();
        var body = new StackPanel { Spacing = 2, Children = { Para(L.T("AutoSetupText")) } };
        body.Children.AddRange(boxes);
        var err = new TextBlock { Foreground = Brushes.Firebrick, IsVisible = false, Text = L.T("AutoNothing") };
        body.Children.Add(err);
        Window w = null!;
        bool ok = false;
        w = Make(L.T("AutoSetup"), body, Row(
            Btn(L.T("Start"), () =>
            {
                if (boxes.All(b => b.IsChecked != true)) { err.IsVisible = true; return; }
                for (int i = 0; i < boxes.Count; i++) steps[i].Set(boxes[i].IsChecked == true);
                ok = true;
                w.Close();
            }),
            Btn(L.T("Cancel"), () => w.Close(), true, true)), 440);
        await w.ShowDialog(owner);
        return ok;
    }

    /// <summary>What Write has to do. <paramref name="erase"/> is null for types that need no erase. Null when cancelled.</summary>
    public static async Task<(bool Erase, bool Verify)?> WriteOptions(Window owner, string what, bool? erase, bool verify)
    {
        static ToggleSwitch Switch(string key, bool on) => new() { Content = L.T(key), IsChecked = on, OnContent = L.T("Yes"), OffContent = L.T("No"), Name = key };
        var body = new StackPanel { Spacing = 10, Children = { Para(what) } };
        ToggleSwitch? e = null;
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = Brush.Parse("#5A6068") };
        if (erase is { } on)
        {
            e = Switch("WriteErase", on);
            void Note() { note.Text = L.T(e.IsChecked == true ? "WriteEraseOn" : "WriteEraseOff"); note.Foreground = Brush.Parse(e.IsChecked == true ? "#C0392B" : "#5A6068"); }
            e.IsCheckedChanged += (_, _) => Note();
            Note();
            body.Children.Add(e);
        }
        else note.Text = L.T("WriteNoErase");
        body.Children.Add(note);
        var v = Switch("WriteVerify", verify);
        body.Children.Add(v);
        Window w = null!;
        (bool, bool)? r = null;
        w = Make(L.T("Write"), body, Row(
            Btn(L.T("Write"), () => { r = (e?.IsChecked == true, v.IsChecked == true); w.Close(); }),
            Btn(L.T("Cancel"), () => w.Close(), true, true)), 440);
        await w.ShowDialog(owner);
        return r;
    }

    /// <summary>Status registers in words.</summary>
    public static async Task Status(Window owner, string head, IEnumerable<StatusLine> lines)
    {
        var body = new StackPanel { Spacing = 6, Children = { new TextBlock { Text = head, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) } } };
        foreach (var l in lines)
        {
            var t = Para(L.T(l.Key, l.Args));
            if (l.Warn) { t.Foreground = Brush.Parse("#C0392B"); t.FontWeight = FontWeight.SemiBold; }
            if (l.Key == "StReg") t.FontFamily = MonoFont;
            body.Children.Add(t);
        }
        Window w = null!;
        w = Make(L.T("StatusDots").TrimEnd('.'), body, Row(Btn(L.T("Close"), () => w.Close(), true, true)), 480);
        await w.ShowDialog(owner);
    }

    private static readonly FontFamily MonoFont = new("Consolas, DejaVu Sans Mono, Liberation Mono, Courier New, monospace");

    public enum FindAction { Next, Previous, All }

    /// <summary><paramref name="run"/> gets the search and returns an error text, or null to close the window.</summary>
    public static async Task Find(Window owner, string text, TextKind kind, bool ignoreCase, Func<string, TextKind, bool, FindAction, string?> run)
    {
        var box = new TextBox { Text = text };
        RadioButton[] kinds = [new() { Content = L.T("AsHex") }, new() { Content = L.T("AsText") }, new() { Content = L.T("AsText16") }];
        kinds[(int)kind].IsChecked = true;
        var ign = new CheckBox { Content = L.T("IgnoreCase"), IsChecked = ignoreCase };
        void Enable() => ign.IsEnabled = kinds[0].IsChecked != true;
        foreach (var k in kinds) { k.GroupName = "find"; k.IsCheckedChanged += (_, _) => Enable(); }
        Enable();
        var err = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        Window w = null!;
        Button B(string key, FindAction a, bool isDefault = false) => Btn(L.T(key), () =>
        {
            var m = run(box.Text ?? "", (TextKind)Array.FindIndex(kinds, k => k.IsChecked == true), ign.IsChecked == true, a);
            if (m == null) w.Close(); else { err.Text = m; err.IsVisible = true; }
        }, isDefault);
        var body = new StackPanel { Spacing = 6, Children = { new TextBlock { Text = L.T("FindWhat") }, box } };
        body.Children.AddRange(kinds);
        body.Children.Add(ign); body.Children.Add(err);
        w = Make(L.T("Find"), body, Row(B("FindNext", FindAction.Next, true), B("FindPrevious", FindAction.Previous), B("FindAll", FindAction.All), Btn(L.T("Cancel"), () => w.Close(), false, true)), 480);
        w.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        await w.ShowDialog(owner);
    }

    /// <summary>All places found, next to the main window, which stays usable.</summary>
    public static Window Results(Window owner, string head, IReadOnlyList<(int Address, string Text)> hits, Action<int> go)
    {
        var list = new ListBox
        {
            Height = 340, FontFamily = MonoFont, FontSize = 12.5, ItemsSource = hits,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<(int Address, string Text)>((h, _) => new TextBlock { Text = $"{h.Address:X8}h  {h.Text}" }),
        };
        list.SelectionChanged += (_, _) => { if (list.SelectedItem is ValueTuple<int, string> h) go(h.Item1); };
        Window w = null!;
        w = Make(L.T("FindAll"), new StackPanel { Spacing = 8, Children = { Para(head), list } }, Row(Btn(L.T("Close"), () => w.Close(), false, true)), 480);
        w.Show(owner);
        return w;
    }

    /// <summary>Editor for the U-Boot settings.</summary>
    public static async Task<(UBootEnv Env, List<(string Name, string Value)> Vars)?> Env(Window owner, IReadOnlyList<UBootEnv> envs)
    {
        var which = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 260, IsVisible = envs.Count > 1,
            ItemsSource = envs.Select(e => L.T("EnvPlace", $"{e.Start:X}", ChipDef.FormatSize(e.Size)) + (e.BuiltIn ? ", " + L.T("EnvBuiltInTag") : e.Flag == null ? "" : ", " + L.T(e.Active ? "EnvInUse" : "EnvOld"))).ToList(),
        };
        var box = new TextBox { AcceptsReturn = true, Height = 380, FontFamily = MonoFont, FontSize = 12.5, TextWrapping = TextWrapping.NoWrap, VerticalContentAlignment = VerticalAlignment.Top };
        ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        var state = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Window w = null!;
        Button ok = null!;
        (UBootEnv, List<(string, string)>)? r = null;
        List<(string, string)>? made = null;
        void Check()
        {
            made = null;
            var e = envs[which.SelectedIndex];
            try
            {
                var vars = UBootEnv.ParseText(box.Text ?? "");
                e.Build(vars);             // throws when it doesn't fit
                made = vars;
                (state.Text, state.Foreground) = (L.T("EnvUsed", UBootEnv.BytesFor(vars), e.Room), Brush.Parse("#5A6068"));
            }
            catch (ProgrammerException x) { (state.Text, state.Foreground) = (x.Localized, Brushes.Firebrick); }
            ok.IsEnabled = made != null;
        }
        void Fill()
        {
            var e = envs[which.SelectedIndex];
            var text = e.ToText();
            bool same;
            try { same = UBootEnv.ParseText(text).SequenceEqual(e.Vars); } catch (ProgrammerException) { same = false; }
            box.IsReadOnly = !same;
            box.Text = text;
            Check();
            if (!same) { (state.Text, state.Foreground) = (L.T("EnvOdd"), Brushes.Firebrick); ok.IsEnabled = false; }
        }
        ok = Btn(L.T("Ok"), () => { if (made != null && !box.IsReadOnly) { r = (envs[which.SelectedIndex], made); w.Close(); } });
        w = Make(L.T("EnvTitle"), new StackPanel { Spacing = 8, Children = { Para(L.T("EnvHint")), which, box, state } }, Row(ok, Btn(L.T("Cancel"), () => w.Close(), false, true)), 760);
        which.SelectedIndex = Math.Max(0, envs.ToList().FindIndex(e => e.Active));
        Fill();
        which.SelectionChanged += (_, _) => Fill();
        box.TextChanged += (_, _) => { if (!box.IsReadOnly) Check(); };
        await w.ShowDialog(owner);
        return r;
    }

    public const string Author = "Cyberponk", Profile = "https://github.com/cyberponk";
    private static string Repository => ChipReport.Repository;

    public static async Task About(Window owner, string version)
    {
        static HyperlinkButton Link(string text, string url)
        {
            var b = new HyperlinkButton { Content = text, NavigateUri = new Uri(url), Padding = new Thickness(0, 2) };
            ToolTip.SetTip(b, url);
            return b;
        }
        var body = new StackPanel { Spacing = 8, Children = { Para(L.T("AboutText", version)), new TextBlock { Text = L.T("AboutBy", Author), FontWeight = FontWeight.SemiBold }, Link(Profile["https://".Length..], Profile) } };
        if (Repository.Length > 0) body.Children.Add(Link(L.T("AboutSource") + ": " + Repository["https://".Length..], Repository));
        body.Children.Add(Para(L.T("AboutLicense")));
        body.Children.Add(Link("www.gnu.org/licenses/gpl-3.0", "https://www.gnu.org/licenses/gpl-3.0.html"));
        body.Children.Add(Para(L.T("AboutThanks")));
        Window w = null!;
        w = Make(L.T("About"), body, Row(Btn(L.T("Close"), () => w.Close(), true, true)), 480);
        await w.ShowDialog(owner);
    }

    /// <summary>true = yes, false = no, null = closed or cancelled. Enter never picks the risky answer.</summary>
    public static async Task<bool?> Ask(Window owner, string text, string? yes = null, bool withNo = false)
    {
        Window w = null!;
        bool? r = null;
        var b = new List<Control> { Btn(yes ?? L.T("Yes"), () => { r = true; w.Close(); }) };
        if (withNo) b.Add(Btn(L.T("No"), () => { r = false; w.Close(); }));
        b.Add(Btn(L.T("Cancel"), () => w.Close(), true, true));
        w = Make(L.T("AppTitle"), Para(text), Row([.. b]), 440);
        await w.ShowDialog(owner);
        return r;
    }

    /// <summary>Labelled text boxes. <paramref name="check"/> returns an error text or null when all is fine.</summary>
    public static async Task<bool> Form(Window owner, string title, IReadOnlyList<(string Label, Control Field)> fields, Func<string?> check)
    {
        var g = new Grid { ColumnDefinitions = new("Auto,*"), RowSpacing = 8, ColumnSpacing = 12 };
        for (int i = 0; i < fields.Count; i++)
        {
            g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var l = new TextBlock { Text = fields[i].Label, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(l, i); Grid.SetRow(fields[i].Field, i); Grid.SetColumn(fields[i].Field, 1);
            g.Children.Add(l); g.Children.Add(fields[i].Field);
        }
        var err = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        Window w = null!;
        bool ok = false;
        w = Make(title, new StackPanel { Spacing = 8, Children = { g, err } }, Row(
            Btn(L.T("Ok"), () => { if (check() is { } m) { err.Text = m; err.IsVisible = true; } else { ok = true; w.Close(); } }, true),
            Btn(L.T("Cancel"), () => w.Close(), false, true)), 420);
        w.Opened += (_, _) => { fields[0].Field.Focus(); (fields[0].Field as TextBox)?.SelectAll(); };
        await w.ShowDialog(owner);
        return ok;
    }

    public static async Task<ChipDef?> PickChip(Window owner, string title, Func<string, IEnumerable<ChipDef>> search, bool withSearch)
    {
        var box = new TextBox { Watermark = L.T("SearchHint"), IsVisible = withSearch };
        var list = new ListBox
        {
            Height = 320,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<ChipDef>((c, _) => c == null ? null : new Grid
            {
                ColumnDefinitions = new("150,190,80,80,*"),
                Children = { Cell(c.Manufacturer, 0), Cell(c.Name, 1, true), Cell(c.SizeText, 2), Cell(c.Kind == ChipKind.I2cEeprom24 ? "5V" : c.VoltageText, 3), Cell(c.Id, 4) },
            }),
        };
        static TextBlock Cell(string t, int col, bool bold = false)
        {
            var b = new TextBlock { Text = t, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal };
            Grid.SetColumn(b, col);
            return b;
        }
        void Fill() { list.ItemsSource = search(box.Text ?? "").Take(500).ToList(); if (list.ItemCount > 0) list.SelectedIndex = 0; }
        Fill();
        box.TextChanged += (_, _) => Fill();
        Window w = null!;
        ChipDef? r = null;
        void Accept() { if (list.SelectedItem is ChipDef c) { r = c; w.Close(); } }
        list.DoubleTapped += (_, _) => Accept();
        w = Make(title, new StackPanel { Spacing = 8, Children = { box, list } }, Row(Btn(L.T("Ok"), Accept, true), Btn(L.T("Cancel"), () => w.Close(), false, true)), 640);
        if (withSearch) w.Opened += (_, _) => box.Focus();
        await w.ShowDialog(owner);
        return r;
    }

    public static async Task<(List<ImageFile.MergePart> Parts, byte Fill)?> Merge(Window owner, Func<Task<IReadOnlyList<string>>> pick)
    {
        var rows = new StackPanel { Spacing = 6 };
        var items = new List<(string Path, long Size, TextBox Addr, Control Row)>();
        var fill = new TextBox { Text = "FF", Width = 60, MaxLength = 2 };
        var err = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap };
        async Task Add(string path)
        {
            long size;
            try { size = await Task.Run(() => new FileInfo(path).Length); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { err.Text = e.Message; return; }
            long next = 0;
            if (items.Count > 0 && ByteBuffer.ParseAddress(items[^1].Addr.Text) is { } a) next = a + items[^1].Size;
            var tb = new TextBox { Text = next.ToString("X"), Width = 110 };
            var name = new TextBlock { Text = $"{System.IO.Path.GetFileName(path)}  ({ChipDef.FormatSize(size)})", Width = 330, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { name, tb } };
            row.Children.Add(Btn(L.T("Remove"), () => { items.RemoveAll(x => x.Row == row); rows.Children.Remove(row); }));
            items.Add((path, size, tb, row));
            rows.Children.Add(row);
        }
        Window w = null!;
        (List<ImageFile.MergePart>, byte)? res = null;
        var body = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Para(L.T("MergeHint")),
                new ScrollViewer { MaxHeight = 260, Content = rows },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = {
                    Btn(L.T("Add"), async () => { foreach (var p in await pick()) await Add(p); }),
                    new TextBlock { Text = L.T("FillValue"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20, 0, 0, 0) }, fill } },
                err,
            },
        };
        w = Make(L.T("MergeTitle"), body, Row(Btn(L.T("Ok"), () =>
        {
            var parts = new List<ImageFile.MergePart>();
            foreach (var i in items)
            {
                if (ByteBuffer.ParseAddress(i.Addr.Text) is not { } a) { err.Text = L.T("BadAddress"); return; }
                parts.Add(new(i.Path, a));
            }
            if (parts.Count < 2) { err.Text = L.T("ErrMergeCount"); return; }
            if (ByteBuffer.ParseHex((fill.Text ?? "").Trim().PadLeft(2, '0')) is not { Length: 1 } f) { err.Text = L.T("BadHex"); return; }
            res = (parts, f[0]);
            w.Close();
        }, true), Btn(L.T("Cancel"), () => w.Close(), false, true)), 620);
        await w.ShowDialog(owner);
        return res;
    }
}
