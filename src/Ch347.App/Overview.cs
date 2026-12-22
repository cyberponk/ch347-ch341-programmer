using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Ch347.App;

/// <summary>The part of the buffer around the hex view, zoomed out: every row of the hex view is a thin line, every hex digit a shaded cell.
/// The box is what the hex view shows. Click to go there, drag the box to scroll.
/// The place of the box follows the scroll position exactly, as on a scroll bar. In a big buffer one pixel of it is thousands of rows, so the
/// picture is a different one at every step; it is faded over instead of replaced, and drawn in whole screen pixels: otherwise it flickers.</summary>
public sealed class Overview : Control
{
    private const double DragStart = 3;
    private const uint White = 0xFFFFFFFF, Border = 0xFFD4D7DC, SelColor = 0xFF1F78D8, DiffColor = 0xFFD9302A, BoxColor = 0xFF256F94;
    /// <summary>Per byte value: colour of the first digit, of the second, of both together.</summary>
    private static readonly uint[] Palette = MakePalette();

    private HexView? _hex;
    private WriteableBitmap? _image;
    private uint[] _shown = [];
    private int _shownWidth;
    private long _shownFirst;
    private int _fade;
    private readonly DispatcherTimer _fadeTimer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private double? _dragY;
    private long _dragTop;
    private bool _moved;

    public Overview()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Arrow);
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
        ToolTip.SetShowDelay(this, 1000);
        _fadeTimer.Tick += (_, _) => { if (--_fade <= 0) _fadeTimer.Stop(); InvalidateVisual(); };
    }

    public void Attach(HexView hex) { _hex = hex; hex.ViewChanged += InvalidateVisual; }

    private double Scale => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
    /// <summary>Height of a line in screen pixels.</summary>
    private int LinePixels => Math.Max(1, (int)(2 * Scale));
    public double LineHeight => LinePixels / Scale;
    public int Lines => Math.Max(1, (int)(Bounds.Height / LineHeight + 0.001));
    public long FirstRow => _hex is not { } h ? 0 : Place(h.TopRow, h.Rows, h.VisibleRows, Lines);

    /// <summary>First row in the overview: the box is at the top at the start of the buffer, at the bottom at its end, and evenly in between.</summary>
    public static long Place(long top, long rows, int visible, int lines) =>
        rows <= lines || rows <= visible ? 0 : (long)Math.Round((double)Math.Clamp(top, 0, rows - visible) / (rows - visible) * (rows - lines));

    /// <summary>Rows to scroll when the box moves by one line.</summary>
    public static double RowsPerLine(long rows, int visible, int lines) => rows <= lines || lines <= visible ? 1 : (double)(rows - visible) / (lines - visible);

    /// <summary>What the hex view shows.</summary>
    public Rect ViewBox => _hex is not { Rows: > 0 } h ? default : new Rect(0, (h.TopRow - FirstRow) * LineHeight, Bounds.Width, Math.Min(h.VisibleRows, h.Rows) * LineHeight);

    /// <summary>b over a; part 0..100.</summary>
    public static uint Mix(uint a, uint b, int part)
    {
        uint r = 0xFF000000;
        for (int s = 0; s < 24; s += 8) r |= (uint)(((a >> s & 255) * (100 - part) + (b >> s & 255) * part) / 100) << s;
        return r;
    }

    private static uint[] MakePalette()
    {
        var p = new uint[256 * 3];
        for (int v = 0; v < 256; v++)
        {
            // The kind of byte gives the hue, the digit how dark it is.
            var (light, dark) = v switch
            {
                0 => (0xFFE6E9EDu, 0xFFE6E9EDu),
                0xFF => (White, White),
                >= 'A' and <= 'Z' or >= 'a' and <= 'z' => (0xFFB4D0EEu, 0xFF124F98u),
                >= 32 and < 127 => (0xFFB5DFD6u, 0xFF12705Fu),
                < 32 or 127 => (0xFFDDD0F0u, 0xFF6A3FA6u),
                _ => (0xFFCFD3D8u, 0xFF353C46u),
            };
            p[v * 3] = Mix(light, dark, (v >> 4) * 100 / 15);
            p[v * 3 + 1] = Mix(light, dark, (v & 15) * 100 / 15);
            p[v * 3 + 2] = Mix(light, dark, ((v >> 4) + (v & 15)) * 100 / 30);
        }
        return p;
    }

    /// <summary>For each pixel across: byte in the row * 3 + part of the palette, or -1 between groups of 8 bytes.</summary>
    public static int[] Across(int width, int cols)
    {
        var x = new int[Math.Max(0, width)];
        int groups = cols / 8, gap = width / groups >= 12 ? 2 : 0;
        double group = (width + gap) / (double)groups, inner = group - gap;
        for (int i = 0; i < x.Length; i++)
        {
            int g = Math.Min(groups - 1, (int)(i / group));
            double at = (i - g * group) / inner;
            x[i] = at >= 1 ? -1 : inner >= 16 ? (g * 8 + (int)(at * 16) / 2) * 3 + (int)(at * 16) % 2 : (g * 8 + (int)(at * 8)) * 3 + 2;
        }
        return x;
    }

    public override void Render(DrawingContext c)
    {
        double scale = Scale;
        int w = (int)Math.Round(Bounds.Width * scale), hgt = (int)Math.Round(Bounds.Height * scale), line = LinePixels, left = (int)Math.Ceiling(4 * scale);
        if (w < 2 * left || hgt < line) return;
        var p = new uint[w * hgt];
        Array.Fill(p, White);
        if (_hex is { Rows: > 0 } h)
        {
            var data = h.Data;
            int cols = h.Columns, visible = (int)Math.Min(h.VisibleRows, h.Rows);
            long first = FirstRow, boxTop = h.TopRow - first;
            var across = Across(w - 2 * left, cols);
            var (s0, sl) = h.SelectedRange;
            // 1: selection, 2: difference, from 3 on: bookmark colours
            var tint = new byte[cols];
            for (int r = 0; r * line < hgt && first + r < h.Rows; r++)
            {
                long a0 = (first + r) * cols;
                Array.Clear(tint);
                void Tint(long from, long length, byte kind)
                {
                    long end = Math.Min(cols, from + length - a0);
                    for (long i = Math.Max(0, from - a0); i < end; i++) tint[i] = kind;
                }
                foreach (var m in h.Marks) Tint(m.Start, m.Length, (byte)(3 + m.Color));
                Tint(s0, sl, 1);
                if (h.Differences.Count > 0) for (int i = 0; i < cols; i++) if (h.Differences.Contains((int)(a0 + i))) tint[i] = 2;
                int o = r * line * w;
                for (int i = 0; i < across.Length; i++)
                {
                    if (across[i] < 0) continue;
                    int col = across[i] / 3;
                    if (a0 + col >= data.Length) break;
                    uint v = Palette[data[a0 + col] * 3 + across[i] % 3];
                    p[o + left + i] = tint[col] switch { 0 => v, 1 => Mix(v, SelColor, 55), 2 => DiffColor, var k => Mix(v, MarkColors.Strong[k - 3], 65) };
                }
                for (int y = 1; y < line && (r * line + y) < hgt; y++) Array.Copy(p, o, p, o + y * w, w);
            }
            Fade(p, w, first, hgt / line);
            int y0 = (int)Math.Max(0, boxTop * line), y1 = (int)Math.Min(hgt, (boxTop + visible) * line) - 1;
            for (int y = y0; y <= y1; y++)
                for (int x = 1; x < w; x++)
                    p[y * w + x] = Mix(p[y * w + x], BoxColor, y == y0 || y == y1 || x == 1 || x == w - 1 ? 85 : 14);
        }
        for (int y = 0; y < hgt; y++) p[y * w] = Border;

        _image?.Dispose();
        _image = new WriteableBitmap(new PixelSize(w, hgt), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var f = _image.Lock())
            for (int y = 0; y < hgt; y++) Marshal.Copy((int[])(object)p, y * w, f.Address + y * f.RowBytes, w);
        c.DrawImage(_image, new Rect(0, 0, w, hgt), new Rect(0, 0, w / scale, hgt / scale));
    }

    /// <summary>After a jump to a place with nothing in common, the new picture comes in over some steps.</summary>
    private void Fade(uint[] p, int w, long first, int lines)
    {
        bool same = _shown.Length == p.Length && _shownWidth == w;
        if (same && Math.Abs(first - _shownFirst) > lines / 4) { _fade = 8; _fadeTimer.Start(); }
        if (same && _fade > 0) for (int i = 0; i < p.Length; i++) if (p[i] != _shown[i]) p[i] = Mix(_shown[i], p[i], 30);
        (_shown, _shownWidth, _shownFirst) = ((uint[])p.Clone(), w, first);
    }

    /// <summary>No hint while the strip is being used: it would open and close under the mouse.</summary>
    private void HideHint() { ToolTip.SetIsOpen(this, false); ToolTip.SetServiceEnabled(this, false); }
    protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); ToolTip.SetServiceEnabled(this, true); }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        HideHint();
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _hex is not { Rows: > 0 } h) return;
        double y = e.GetPosition(this).Y;
        if (!ViewBox.Contains(new Point(1, y))) h.ScrollTo(FirstRow + (long)(y / LineHeight) - h.VisibleRows / 2);
        (_dragY, _dragTop, _moved) = (y, h.TopRow, false);
        e.Pointer.Capture(this);
        h.Focus();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragY is not { } y0 || _hex is not { Rows: > 0 } h) return;
        double d = e.GetPosition(this).Y - y0;
        if (!_moved && Math.Abs(d) < DragStart) return;
        _moved = true;
        h.ScrollTo(_dragTop + (long)Math.Round(d / LineHeight * RowsPerLine(h.Rows, h.VisibleRows, Lines)));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); _dragY = null; e.Pointer.Capture(null); }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); _dragY = null; }
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e) { base.OnPointerWheelChanged(e); HideHint(); _hex?.ScrollBy(e.Delta.Y); e.Handled = true; }
}

/// <summary>Hex view, overview and scroll bar side by side. The overview gets the width the hex view can't use for another group of bytes.</summary>
public sealed class HexPanel : Panel
{
    public const double MinMap = 72, MaxMap = 130;

    private (double Hex, double Map, double Bar) Split(double width)
    {
        double bar = Children[2].DesiredSize.Width, room = Math.Max(0, width - bar);
        double map = Math.Clamp(Math.Floor(room - ((HexView)Children[0]).WidthNeeded(room - MinMap)), MinMap, MaxMap);
        return (Math.Max(0, room - map), map, bar);
    }

    protected override Size MeasureOverride(Size size)
    {
        Children[2].Measure(size);
        if (double.IsInfinity(size.Width)) return Children[2].DesiredSize;
        var (hex, map, _) = Split(size.Width);
        Children[0].Measure(size.WithWidth(hex));
        Children[1].Measure(size.WithWidth(map));
        return new Size(0, 0);
    }

    protected override Size ArrangeOverride(Size size)
    {
        var (hex, map, bar) = Split(size.Width);
        Children[0].Arrange(new Rect(0, 0, hex, size.Height));
        Children[1].Arrange(new Rect(hex, 0, map, size.Height));
        Children[2].Arrange(new Rect(hex + map, 0, bar, size.Height));
        return size;
    }
}
