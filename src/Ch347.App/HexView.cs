using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Ch347.Core;

namespace Ch347.App;

/// <summary>Hex and ASCII editor. Draws only the visible rows, so size doesn't matter.
/// A row has as many groups of 8 bytes as fit in the width, so nothing ever has to be scrolled sideways.</summary>
public sealed class HexView : Control
{
    private static readonly Typeface Mono = new("Consolas, DejaVu Sans Mono, Liberation Mono, Courier New, monospace");
    private static readonly IBrush Header = new SolidColorBrush(Color.Parse("#EDEFF2")), AddressBrush = new SolidColorBrush(Color.Parse("#2B5F9E")),
        Selection = new SolidColorBrush(Color.Parse("#BBD7F5")), Dim = new SolidColorBrush(Color.Parse("#A0A4AA")), DiffBack = new SolidColorBrush(Color.Parse("#FFD5D2")),
        Grid = new SolidColorBrush(Color.Parse("#D4D7DC"));
    private const double FontSize = 13;
    private const int MaxCopy = 4 << 20;

    private readonly double _cw, _rh;
    private int _cursor, _anchor, _nibble;
    private int _cols = 16;
    /// <summary>Address the user scrolled to. Kept apart from the scroll bar, so resizing back and forth returns to the same place.</summary>
    private long _topAddress;
    private bool _layingOut;
    private readonly double _baseline;
    private readonly IGlyphTypeface _font = Mono.GlyphTypeface;
    private readonly ushort[] _glyphs = new ushort[128];
    private bool _ascii, _dragging;
    private HashSet<int> _diff = [];
    private IReadOnlyList<Bookmark> _marks = [];
    private ByteBuffer? _buffer;

    public ScrollBar? Bar { get; private set; }
    public bool ReadOnly { get; set; }
    public event Action? CursorMoved;
    /// <summary>Something the user should know, as a text key.</summary>
    public event Action<string>? Notice;
    public int Columns => _cols;
    public long TopAddress => Top * _cols;
    /// <summary>Anything the overview shows has changed: place, contents, selection, bookmarks, differences.</summary>
    public event Action? ViewChanged;
    public byte[] Data => _buffer?.Data ?? [];
    public IReadOnlyList<Bookmark> Marks => _marks;
    public IReadOnlySet<int> Differences => _diff;
    public long Rows => ((_buffer?.Length ?? 0) + _cols - 1L) / _cols;
    public long TopRow => Top;
    public void ScrollTo(long row) => SetTop(row);
    public void ScrollBy(double wheel) => SetTop(Top - (long)(wheel * 3));
    private void Redraw() { InvalidateVisual(); ViewChanged?.Invoke(); }
    public new int Cursor => _cursor;
    public (int Start, int Length) SelectedRange => _buffer is not { Length: > 0 } ? (0, 0) : (Math.Min(_cursor, _anchor), Math.Abs(_cursor - _anchor) + 1);

    public HexView()
    {
        Focusable = true;
        ClipToBounds = true;
        var t = Text("0", Brushes.Black);
        _cw = t.WidthIncludingTrailingWhitespace;
        _rh = Math.Ceiling(t.Height) + 2;
        _baseline = t.Baseline;
        for (int i = 32; i < 127; i++) _glyphs[i] = _font.GetGlyph((uint)i);
    }

    public void Attach(ByteBuffer b, ScrollBar bar)
    {
        _buffer = b; Bar = bar;
        b.Changed += () => { Clamp(); UpdateBar(); _topAddress = Top * _cols; Redraw(); };
        bar.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            if (!_layingOut) _topAddress = Top * _cols;
            Redraw();
        };
        UpdateBar();
    }

    /// <summary>Addresses to show in red.</summary>
    public void SetDifferences(IEnumerable<int> addresses) { _diff = [.. addresses]; Redraw(); }

    /// <summary>Bookmarked ranges, each shown in its colour.</summary>
    public void SetMarks(IReadOnlyList<Bookmark> marks) { _marks = marks; Redraw(); }

    /// <param name="toTop">Puts the start in the first row; otherwise the view only moves when the start isn't visible.</param>
    public void Select(int start, int length, bool toTop = false)
    {
        if (_buffer is not { Length: > 0 }) return;
        _anchor = Math.Clamp(start + length - 1, 0, _buffer.Length - 1);
        _cursor = Math.Clamp(start, 0, _buffer.Length - 1);
        _nibble = 0;
        long row = _cursor / _cols, top = Top;
        if (toTop) SetTop(row);
        else if (row < top || row >= top + VisibleRows) SetTop(row - VisibleRows / 3);
        Redraw();
        CursorMoved?.Invoke();
    }

    private int VisibleRowsIn(double height) => Math.Max(1, (int)((height - _rh - 4) / _rh));
    public int VisibleRows => VisibleRowsIn(Bounds.Height);
    private long Top => (long)(Bar?.Value ?? 0);
    private void SetTop(long v) { if (Bar != null) Bar.Value = Math.Clamp(v, 0, (long)Bar.Maximum); }

    private void Clamp()
    {
        int max = Math.Max(0, (_buffer?.Length ?? 0) - 1);
        _cursor = Math.Min(_cursor, max); _anchor = Math.Min(_anchor, max);
    }

    private void UpdateBar()
    {
        if (Bar == null || _buffer == null) return;
        _layingOut = true;
        Bar.Maximum = Math.Max(0, Rows - VisibleRows);
        Bar.ViewportSize = VisibleRows;
        Bar.LargeChange = VisibleRows;
        Bar.SmallChange = 1;
        SetTop(_topAddress / _cols);
        _layingOut = false;
    }

    /// <summary>Address, then per group 8 x 3 characters and a gap, then the text column: 11 + 33 characters per group.</summary>
    public static int ColumnsFor(double width, double charWidth) => 8 * Math.Clamp((int)((width - 12) / charWidth - 11) / 33, 1, 32);

    /// <summary>The width in which as many bytes fit in a row as in the given one.</summary>
    public double WidthNeeded(double width) => Math.Ceiling(12 + _cw * (11 + 33 * (ColumnsFor(width, _cw) / 8))) + 1;

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        bool cursorSeen = _cursor >= Top * _cols && _cursor < (Top + VisibleRowsIn(e.PreviousSize.Height)) * _cols;
        _cols = ColumnsFor(e.NewSize.Width, _cw);
        UpdateBar();
        long row = _cursor / _cols;
        if (cursorSeen && (row < Top || row >= Top + VisibleRows))
        {
            _layingOut = true;
            SetTop(row < Top ? row : row - VisibleRows + 1);
            _layingOut = false;
        }
        Redraw();
    }

    private static FormattedText Text(string s, IBrush b) => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, FontSize, b);

    /// <summary>The characters of one colour in one row, each at its own place. Drawn in one go: a wide window shows
    /// thousands of bytes, and a text object for each of them made scrolling slow.</summary>
    private sealed class RowText(HexView v, IBrush brush)
    {
        private readonly List<(char Char, double X)> _l = [];

        public void Add(char c, double x) => _l.Add((c, x));
        public void Add(byte b, double x) { Add(HexDigits[b >> 4], x); Add(HexDigits[b & 15], x + v._cw); }

        public void Draw(DrawingContext c, double y)
        {
            if (_l.Count == 0) return;
            var chars = new char[_l.Count];
            var glyphs = new GlyphInfo[_l.Count];
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = _l[i].Char;
                glyphs[i] = new GlyphInfo(v._glyphs[chars[i]], i, i + 1 < chars.Length ? _l[i + 1].X - _l[i].X : v._cw);
            }
            using var run = new GlyphRun(v._font, FontSize, chars, glyphs, new Point(_l[0].X, y + v._baseline));
            c.DrawGlyphRun(brush, run);
            _l.Clear();
        }
    }
    private const string HexDigits = "0123456789ABCDEF";

    private double HexX(int col) => 8 + _cw * (10 + col * 3 + col / 8);
    private double AscX(int col) => 8 + _cw * (10 + _cols * 3 + _cols / 8 + 1 + col);

    public override void Render(DrawingContext c)
    {
        c.FillRectangle(Brushes.White, new Rect(Bounds.Size));
        c.FillRectangle(Header, new Rect(0, 0, Bounds.Width, _rh + 2));
        RowText address = new(this, AddressBrush), normal = new(this, Brushes.Black), dim = new(this, Dim), wrong = new(this, Brushes.Firebrick);
        for (int i = 0; i < _cols; i++) address.Add((byte)i, HexX(i));
        address.Draw(c, 2);
        c.DrawText(Text("ASCII", AddressBrush), new Point(AscX(0), 2));
        c.DrawLine(new Pen(Grid), new Point(0, _rh + 2.5), new Point(Bounds.Width, _rh + 2.5));
        if (_buffer is not { Length: > 0 })
        {
            var t = new FormattedText(L.T("DropHint"), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 14, Dim);
            c.DrawText(t, new Point(Math.Max(8, (Bounds.Width - t.Width) / 2), Bounds.Height / 2 - 10));
            return;
        }
        var data = _buffer.Data;
        var (s0, sl) = SelectedRange;
        for (int r = 0; r <= VisibleRows; r++)
        {
            long a0 = (Top + r) * _cols;
            if (a0 >= data.Length) break;
            double y = _rh + 4 + r * _rh;
            for (int i = 0; i < 4; i++) address.Add((byte)(a0 >> 8 * (3 - i)), 8 + 2 * i * _cw);
            address.Draw(c, y);
            foreach (var (_, start, length, color) in _marks)
            {
                int m0 = (int)Math.Max(0, start - a0), m1 = (int)Math.Min(_cols, Math.Min(start + (long)length, data.Length) - a0);
                if (m1 <= m0) continue;
                c.FillRectangle(MarkColors.Back[color], new Rect(HexX(m0) - 1, y, HexX(m1 - 1) - HexX(m0) + _cw * 2 + 2, _rh));
                c.FillRectangle(MarkColors.Back[color], new Rect(AscX(m0), y, _cw * (m1 - m0), _rh));
            }
            for (int i = 0; i < _cols && a0 + i < data.Length; i++)
            {
                int a = (int)a0 + i;
                bool sel = a >= s0 && a < s0 + sl, diff = _diff.Contains(a);
                double hx = HexX(i), ax = AscX(i);
                if (sel || diff)
                {
                    var b = sel ? Selection : DiffBack;
                    bool joined = sel && i < _cols - 1 && a + 1 < s0 + sl;
                    c.FillRectangle(b, new Rect(hx - 1, y, joined ? HexX(i + 1) - hx + 1 : _cw * 2 + 2, _rh));
                    c.FillRectangle(b, new Rect(ax, y, _cw, _rh));
                }
                if (a == _cursor && IsFocused)
                    c.DrawRectangle(new Pen(AddressBrush), _ascii ? new Rect(ax, y, _cw, _rh - 1) : new Rect(hx - 1 + _nibble * _cw, y, _cw * (2 - _nibble) + 2, _rh - 1));
                byte v = data[a];
                (diff ? wrong : v == 0xFF ? dim : normal).Add(v, hx);
            }
            for (int i = 0; i < _cols && a0 + i < data.Length; i++)
            {
                byte v = data[a0 + i];
                (_diff.Contains((int)a0 + i) ? wrong : v == 0xFF ? dim : normal).Add(v is >= 32 and < 127 ? (char)v : '.', AscX(i));
            }
            normal.Draw(c, y); dim.Draw(c, y); wrong.Draw(c, y);
        }
    }

    protected override void OnGotFocus(GotFocusEventArgs e) { base.OnGotFocus(e); Redraw(); }
    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e) { base.OnLostFocus(e); Redraw(); }

    private int? Hit(Point p)
    {
        if (_buffer is not { Length: > 0 }) return null;
        int row = (int)Math.Floor((p.Y - _rh - 4) / _rh), col;
        if (p.X >= AscX(0) - _cw) { _ascii = true; col = (int)((p.X - AscX(0)) / _cw); }
        else { _ascii = false; col = 0; for (int i = 1; i < _cols; i++) if (p.X >= HexX(i) - _cw / 2) col = i; }
        long a = (Top + row) * _cols + Math.Clamp(col, 0, _cols - 1);
        return (int)Math.Clamp(a, 0, _buffer.Length - 1);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            // The menu is for the selection; a click outside it selects that byte first.
            var (s, n) = SelectedRange;
            bool ascii = _ascii;
            if (Hit(e.GetPosition(this)) is { } r) { if (r < s || r >= s + n) MoveTo(r, false); else _ascii = ascii; }
            return;
        }
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || Hit(e.GetPosition(this)) is not { } a) return;
        MoveTo(a, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        _dragging = true;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging && Hit(e.GetPosition(this)) is { } a) MoveTo(a, true);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); _dragging = false; e.Pointer.Capture(null); }
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e) { base.OnPointerWheelChanged(e); ScrollBy(e.Delta.Y); e.Handled = true; }

    private void MoveTo(long a, bool extend)
    {
        if (_buffer is not { Length: > 0 } b) return;
        _cursor = (int)Math.Clamp(a, 0, b.Length - 1);
        if (!extend) _anchor = _cursor;
        _nibble = 0;
        long row = _cursor / _cols;
        if (row < Top) SetTop(row); else if (row >= Top + VisibleRows) SetTop(row - VisibleRows + 1);
        Redraw();
        CursorMoved?.Invoke();
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift), ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        long page = (long)VisibleRows * _cols;
        long? to = e.Key switch
        {
            Key.Left => _cursor - 1L, Key.Right => _cursor + 1L, Key.Up => _cursor - (long)_cols, Key.Down => _cursor + (long)_cols,
            Key.PageUp => _cursor - page, Key.PageDown => _cursor + page,
            Key.Home => ctrl ? 0 : _cursor - _cursor % _cols, Key.End => ctrl ? long.MaxValue / 2 : _cursor - _cursor % _cols + _cols - 1,
            _ => null,
        };
        if (to is { } t)
        {
            if (e.Key is Key.Up or Key.Down && (t < 0 || t >= (_buffer?.Length ?? 0))) t = _cursor;
            MoveTo(t, shift); e.Handled = true;
        }
        else if (e.Key == Key.Tab && !ctrl && !shift) { _ascii = !_ascii; _nibble = 0; Redraw(); e.Handled = true; }
        else if (ctrl && e.Key == Key.A && _buffer is { Length: > 0 }) { _anchor = 0; _cursor = _buffer.Length - 1; Redraw(); CursorMoved?.Invoke(); e.Handled = true; }
        else if (ctrl && e.Key is Key.C or Key.V && _buffer is { Length: > 0 } && TopLevel.GetTopLevel(this)?.Clipboard is { } clip)
        {
            e.Handled = true;
            // The clipboard belongs to all programs: another one can have it locked.
            try
            {
                if (e.Key == Key.C)
                {
                    var (s, n) = SelectedRange;
                    if (n > MaxCopy) { Notice?.Invoke("CopyTooBig"); return; }
                    var part = _buffer.Data.AsSpan(s, n).ToArray();
                    await clip.SetTextAsync(_ascii ? new string(part.Select(b => b is >= 32 and < 127 ? (char)b : '.').ToArray()) : string.Join(' ', part.Select(b => b.ToString("X2"))));
                }
                else if (!ReadOnly && await clip.TryGetTextAsync() is { Length: > 0 } text)
                {
                    var bytes = _ascii ? text.Select(ch => ch < 256 ? (byte)ch : (byte)'?').ToArray() : ByteBuffer.ParseHex(text);
                    int start = SelectedRange.Start;
                    if (bytes == null) { Notice?.Invoke("BadHex"); return; }
                    if (ReadOnly || _buffer.Length == 0) return;         // an operation began while the clipboard was read
                    bytes = bytes[..Math.Min(bytes.Length, _buffer.Length - start)];
                    _buffer.Set(start, bytes);
                    Select(start, bytes.Length);
                }
            }
            catch (Exception x) { DebugLog.Write("Clipboard: " + x); Notice?.Invoke("ErrClipboard"); }
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (ReadOnly || _buffer is not { Length: > 0 } b || string.IsNullOrEmpty(e.Text)) return;
        e.Handled = true;
        char ch = e.Text[0];
        if (_ascii)
        {
            if (ch is < ' ' or > '~') return;
            b.Set(_cursor, [(byte)ch]);
            MoveTo(_cursor + 1L, false);
            return;
        }
        if (!char.IsAsciiHexDigit(ch)) return;
        int d = Convert.ToInt32(ch.ToString(), 16), old = b.Data[_cursor];
        b.Set(_cursor, [(byte)(_nibble == 0 ? d << 4 | old & 15 : old & 0xF0 | d)]);
        if (_nibble == 0) { _nibble = 1; _anchor = _cursor; Redraw(); } else MoveTo(_cursor + 1L, false);
    }
}
