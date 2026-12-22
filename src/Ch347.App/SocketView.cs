using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Ch347.App;

public enum SocketPlace { Empty, Half25, Half24 }

/// <summary>The board's 16-pin socket with the chip where it has to go. 25xx chips sit in the half away from the lever, 24xx chips in the
/// half beside it (that half always has 5 V); the notch always points to the lever, so pin 1 is at the lever's side.</summary>
public sealed class SocketView : Control
{
    private const double Pitch = 14, Left = 20, RowTop = 15, RowHeight = 17, RowBottom = 60, BodyHeight = 91;
    private static readonly IBrush Body = Brush.Parse("#1E88C9"), Dark = Brush.Parse("#0F5E92"), Slot = Brush.Parse("#0B4468"), Chip = Brush.Parse("#23272B"),
        Leg = Brush.Parse("#F1F4F6"), Metal = Brush.Parse("#AEB7BE"), Notch = Brush.Parse("#6B747C"), Pin1 = Brush.Parse("#FFD23F"), Screw = Brush.Parse("#B8C0C7"), Label = Brush.Parse("#D6ECFA");
    private static readonly IPen Frame = new Pen(Dark, 1), Rod = new Pen(Metal, 4);

    public SocketPlace Place { get; private set; }
    public string Name1 { get; private set; } = "";

    public SocketView() { Width = 200; Height = 93; ClipToBounds = true; }

    public void Show(SocketPlace place, string name) { (Place, Name1) = (place, name); InvalidateVisual(); }

    private static double HalfX(SocketPlace p) => Left + (p == SocketPlace.Half24 ? 4 * Pitch : 0);

    private static void Text(DrawingContext c, string s, double x, double y, double max, double size, IBrush b)
    {
        FormattedText t;
        do t = new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, size, b); while (t.Width > max && (size -= 0.5) >= 6);
        c.DrawText(t, new Point(x - t.Width / 2, y - t.Height / 2));
    }

    public override void Render(DrawingContext c)
    {
        c.DrawLine(Rod, new Point(138, 9), new Point(174, 9));
        c.DrawRectangle(Body, null, new Rect(0, 1, 158, BodyHeight), 5, 5);
        c.DrawLine(Rod, new Point(142, 9), new Point(174, 9));
        c.DrawRectangle(Body, Frame, new Rect(172, 1.5, 27, 15), 5, 5);
        foreach (double x in new[] { 10.0, 146 }) c.DrawEllipse(Screw, Frame, new Point(x, 46.5), 4, 4);
        foreach (var half in new[] { SocketPlace.Half25, SocketPlace.Half24 })
        {
            double x = HalfX(half);
            c.DrawRectangle(null, Frame, new Rect(x + 0.5, RowTop - 2.5, 4 * Pitch - 1, RowBottom + RowHeight - RowTop + 5));
            for (int i = 0; i < 4; i++)
                foreach (double y in new[] { RowTop, RowBottom }) c.FillRectangle(Slot, new Rect(x + i * Pitch + 4, y, 6, RowHeight));
            if (Place != half) Text(c, half == SocketPlace.Half25 ? "25xx" : "24xx", x + 2 * Pitch, 46, 50, 11, Label);
        }
        if (Place == SocketPlace.Empty) return;
        double cx = HalfX(Place);
        for (int i = 0; i < 4; i++) c.FillRectangle(Leg, new Rect(cx + i * Pitch + 3, RowTop + 2, 8, RowBottom - RowTop + RowHeight - 4));
        var chip = new Rect(cx + 1, RowTop + 11, 4 * Pitch - 2, RowBottom - RowTop - 5);
        c.DrawRectangle(Chip, null, chip, 1.5, 1.5);
        using (c.PushClip(chip)) c.DrawEllipse(Notch, null, new Point(chip.Right, chip.Center.Y), 5, 5);
        c.DrawEllipse(Pin1, null, new Point(chip.Right - 5, chip.Y + 4.5), 1.8, 1.8);
        Text(c, "1", chip.Right - 6, 7, 10, 10, Pin1);
        Text(c, Name1, chip.Center.X - 2, chip.Center.Y + 2, 44, 10, Brushes.White);
    }
}
