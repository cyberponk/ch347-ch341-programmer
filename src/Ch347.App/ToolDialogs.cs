using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Ch347.Core;

namespace Ch347.App;

static partial class Dialogs
{
    private static TextBox Mono(string text, double height) => new()
    {
        Text = text, AcceptsReturn = true, Height = height, FontFamily = MonoFont, FontSize = 12.5, TextWrapping = TextWrapping.NoWrap, VerticalContentAlignment = VerticalAlignment.Top,
    };

    // ---- memory module ----

    /// <summary>Editor for an SPD. Returns the new data, or null.</summary>
    public static async Task<byte[]?> SpdEdit(Window owner, Spd spd)
    {
        var v = spd.Values;
        var g = new Grid { ColumnDefinitions = new("Auto,180,*"), RowSpacing = 6, ColumnSpacing = 12 };
        void Put(Control c, int col) { Grid.SetRow(c, g.RowDefinitions.Count - 1); Grid.SetColumn(c, col); g.Children.Add(c); }
        TextBox? Field(string label, string? value, string hint, out TextBlock note)
        {
            note = new TextBlock { Text = hint, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush.Parse("#5A6068") };
            if (value == null) return null;
            g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Put(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }, 0);
            var t = new TextBox { Text = value, Name = "Spd" + g.RowDefinitions.Count };
            Put(t, 1); Put(note, 2);
            return t;
        }
        var maker = Field(L.T("SpdMaker"), v.Manufacturer, Spd.MakerName(v.Manufacturer), out var makerNote);
        if (maker != null) maker.TextChanged += (_, _) => makerNote.Text = Spd.MakerName(maker.Text?.Trim());
        var part = Field(L.T("SpdPart"), v.PartNumber, "", out _);
        var serial = Field(L.T("SpdSerial"), v.Serial, L.T("SpdHex"), out _);
        var date = Field(L.T("SpdDate"), v.Date, L.T("SpdDateHint"), out _);
        var times = v.Timings.Select(t => (t.Name, Box: Field(t.Name, t.Ps.ToString(), "ps", out _)!)).ToList();
        var head = string.Join(", ", new[] { spd.Type, spd.Capacity > 0 ? Gigabytes(spd.Capacity) : "", spd.Speed > 0 ? $"{spd.Type}-{spd.Speed}" : "" }.Where(s => s.Length > 0));
        var sums = new TextBlock { Text = L.T(spd.SumsOk ? "SpdSumOk" : "SpdSumBad"), TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse(spd.SumsOk ? "#1E8449" : "#C0392B") };
        var err = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        Window w = null!;
        byte[]? r = null;
        void Accept()
        {
            try
            {
                var l = new List<(string, int)>();
                foreach (var (name, box) in times) l.Add((name, int.TryParse(box.Text?.Trim(), out int ps) ? ps : throw new ProgrammerException("SpdTimingBad", name)));
                r = spd.Build(new(maker?.Text, part?.Text, serial?.Text, date?.Text, l));
                w.Close();
            }
            catch (ProgrammerException e) { err.Text = e.Localized; err.IsVisible = true; }
        }
        var body = new StackPanel { Spacing = 10, Children = { new TextBlock { Text = head, FontWeight = FontWeight.SemiBold }, sums, g } };
        if (v.PartNumber == null) body.Children.Add(Para(L.T("SpdShort")));
        if (times.Count > 0) body.Children.Add(Para(L.T("SpdTimingNote")));
        body.Children.Add(Para(L.T("SpdVoltageNote")));
        body.Children.Add(err);
        w = Make(L.T("SpdDots").TrimEnd('.'), body, Row(Btn(L.T("BootApply"), Accept), Btn(L.T("Cancel"), () => w.Close(), true, true)), 520);
        await w.ShowDialog(owner);
        return r;
    }

    private static string Gigabytes(long n) => n >= 1 << 30 ? $"{n / (double)(1 << 30):0.##} GB" : $"{n >> 20} MB";

    // ---- security registers ----

    private static string HexRows(byte[] d) => string.Join('\n', d.Chunk(16).Select(r => string.Join(' ', r.Select(b => b.ToString("X2")))));

    /// <summary>Shows the three registers. Returns the one to write with its new contents, or null.</summary>
    public static async Task<(int Number, byte[] Data)?> Security(Window owner, string chip, IReadOnlyList<SecurityRegister> regs, Func<byte[], int, Task> save, Func<Task<byte[]?>> load)
    {
        var which = new ComboBox { MinWidth = 300, ItemsSource = regs.Select(r => L.T("SecItem", r.Number, r.Data.Length) + (r.Locked ? ", " + L.T("SecItemLocked") : r.Data.All(b => b == 0xFF) ? ", " + L.T("SecItemBlank") : "")).ToList() };
        var texts = regs.Select(r => HexRows(r.Data)).ToArray();
        var box = Mono("", 330);
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        var state = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Window w = null!;
        (int, byte[])? res = null;
        byte[]? made = null;
        Button write = null!, loadButton = null!;
        void Check()
        {
            var r = regs[Math.Max(0, which.SelectedIndex)];
            made = null;
            var s = string.Concat((box.Text ?? "").Where(c => !char.IsWhiteSpace(c)));
            string? problem = r.Locked ? L.T("SecLocked", r.Number) : s.Length % 2 != 0 || !s.All(char.IsAsciiHexDigit) ? L.T("BadHex")
                : s.Length / 2 > r.Max ? L.T("SecTooBig", r.Max) : null;
            if (problem == null) made = Convert.FromHexString(s);
            bool changed = made != null && !(made.Length <= r.Data.Length && r.Data.AsSpan(0, made.Length).SequenceEqual(made));
            state.Text = problem ?? (changed ? L.T("SecChanged", made!.Length) : "");
            state.Foreground = problem != null ? Brushes.Firebrick : Brush.Parse("#5A6068");
            write.IsEnabled = changed;
            loadButton.IsEnabled = !r.Locked;
        }
        write = Btn(L.T("Write"), () => { if (made != null) { res = (regs[which.SelectedIndex].Number, made); w.Close(); } });
        loadButton = Btn(L.T("PartLoad"), async () => { if (await load() is { } d) box.Text = HexRows(d.Length > SecurityRegisters.MaxSize ? d[..(SecurityRegisters.MaxSize + 1)] : d); });
        int shown = -1;
        void Show()
        {
            if (shown >= 0) texts[shown] = box.Text ?? "";
            shown = which.SelectedIndex;
            box.IsReadOnly = regs[shown].Locked;
            box.Text = texts[shown];
            Check();
        }
        w = Make(L.T("SecDots").TrimEnd('.'), new StackPanel { Spacing = 8, Children = { Para(L.T("SecHint", chip)), which, box, state } },
            Row(Btn(L.T("PartSave"), async () => await save(regs[which.SelectedIndex].Data, regs[which.SelectedIndex].Number)), loadButton, write, Btn(L.T("Close"), () => w.Close(), true, true)), 600);
        which.SelectedIndex = 0;
        Show();
        which.SelectionChanged += (_, _) => Show();
        box.TextChanged += (_, _) => Check();
        await w.ShowDialog(owner);
        return res;
    }

    // ---- report ----

    public enum ReportAnswer { No, Open, Copy, Never }

    /// <summary>Shows exactly what a report contains. Whether it goes anywhere is up to the user.</summary>
    /// <param name="asked">False when the program offers it by itself: then it can also be told not to.</param>
    public static async Task<(ReportAnswer Answer, string Text)> Report(Window owner, string intro, string text, bool canOpen, bool asked)
    {
        var box = Mono(text, 250);
        box.TextWrapping = TextWrapping.Wrap;
        Window w = null!;
        var r = ReportAnswer.No;
        void End(ReportAnswer a) { r = a; w.Close(); }
        var b = new List<Control>();
        if (canOpen) b.Add(Btn(L.T("ReportOpen"), () => End(ReportAnswer.Open)));
        b.Add(Btn(L.T("ReportCopy"), () => End(ReportAnswer.Copy)));
        if (!asked) b.Add(Btn(L.T("ReportNever"), () => End(ReportAnswer.Never)));
        b.Add(Btn(L.T("ReportNo"), () => w.Close(), true, true));
        w = Make(L.T("ReportDots").TrimEnd('.'), new StackPanel { Spacing = 10, Children = { Para(intro), box, Para(L.T(canOpen ? "ReportConsent" : "ReportConsentCopy")) } }, Row([.. b]), 620);
        await w.ShowDialog(owner);
        return (r, box.Text ?? "");
    }
}
