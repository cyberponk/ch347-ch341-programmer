using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Ch347.Core.Usb;

/// <summary>A connected board. <paramref name="Path"/> is the system's name for it, which holds as long as it stays in the same USB port;
/// <paramref name="Port"/> is that port, e.g. "9.4".</summary>
public sealed record Board(string Kind, string Path, string Port)
{
    public const string Ch347 = "CH347", Ch341 = "CH341A";
    /// <summary>For the settings; <see cref="KindOf"/> reads the kind back.</summary>
    public string Id => $"{Kind} {Path}";
    public string Name => Port.Length > 0 ? $"{Kind} (USB {Port})" : Kind;
    public static string KindOf(string id) => id.Split(' ')[0];
}

public static class DeviceFinder
{
    /// <summary>Lists the boards without opening them, so also those that another program uses. Replaced by the tests, together with <see cref="Opener"/>.</summary>
    public static Func<IReadOnlyList<Board>> List = () => [.. (OperatingSystem.IsWindows() ? WindowsBoards.List() : LibUsb.List()).OrderByDescending(b => b.Kind == Board.Ch347)];

    /// <summary>Null when it is gone or has no SPI and I2C.</summary>
    public static Func<Board, ICh347Device?> Opener = b =>
    {
        if (b.Kind == Board.Ch347) return OperatingSystem.IsWindows() ? WindowsDllDevice.TryOpen(b.Path) : LibUsbDevice.TryOpen(b.Path);
        (ICh341Bus Bus, string Driver)? bus = OperatingSystem.IsWindows() ? Ch341DllBus.TryOpen(b.Path) : Ch341UsbBus.TryOpen(b.Path);
        if (bus is not { } x) return null;
        try { return new Ch341Device(x.Bus, x.Driver); }
        catch { x.Bus.Dispose(); throw; }
    };

    /// <summary>The boards to try, in this order. With a choice that is only the chosen one: work on another chip than expected would be worse than
    /// none. In another USB port it has another name, so one of the same kind counts as well, but not one that was there next to it.</summary>
    public static IReadOnlyList<Board> Candidates(IReadOnlyList<Board> boards, string chosen, IReadOnlyCollection<string> seenTogether)
    {
        if (chosen.Length == 0) return boards;
        if (boards.FirstOrDefault(b => b.Id == chosen) is { } same) return [same];
        var moved = boards.Where(b => b.Kind == Board.KindOf(chosen) && !seenTogether.Contains(b.Id)).ToList();
        return moved.Count == 1 ? moved : [];
    }

    /// <summary>Opens and locks the chosen board (<see cref="Board.Id"/>), or without a choice the first CH347, else the first CH341A.
    /// Null when nothing is connected.</summary>
    public static (ICh347Device Device, Board Board)? Open(string chosen = "", IReadOnlyCollection<string>? seenTogether = null)
    {
        var boards = List();
        if (boards.Count == 0) return null;
        var l = Candidates(boards, chosen, seenTogether ?? []);
        if (l.Count == 0) throw new ProgrammerException("ErrBoardAway", Board.KindOf(chosen));
        ProgrammerException? problem = null;
        foreach (var b in l)
            try { if (Open(b) is { } d) return (d, b); }
            // A board in use is not replaced by the next one, another problem (no driver) is no reason to give up.
            catch (ProgrammerException e) when (e.Key != "ErrUsbBusy") { problem ??= e; }
        return problem == null ? null : throw problem;
    }

    private static LoggingDevice? Open(Board b)
    {
        var held = BoardLock.Take(b.Id);                // before opening: that alone may disturb another program
        LoggingDevice? res = null;
        try
        {
            if (Opener(b) is not { } d) return null;
            DebugLog.Write($"Opened {b.Name}: {d.Info}");
            return res = new LoggingDevice(d, held);
        }
        finally { if (res == null) held.Dispose(); }
    }
}

/// <summary>The boards that WCH's driver serves, from the Windows device list.</summary>
internal static partial class WindowsBoards
{
    private static readonly Guid Wch = new("5446f048-98b4-4ef0-96e8-27994bac0d00");

    [StructLayout(LayoutKind.Sequential)] private struct PropKey { public Guid Set; public uint Id; }
    [DllImport("cfgmgr32", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_List_SizeW(out int n, in Guid set, string? device, int flags);
    [DllImport("cfgmgr32", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_ListW(in Guid set, string? device, [Out] char[] list, int n, int flags);
    [DllImport("cfgmgr32", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(out uint node, string device, int flags);
    [DllImport("cfgmgr32", CharSet = CharSet.Unicode)] private static extern int CM_Get_DevNode_PropertyW(uint node, in PropKey key, out uint type, [Out] char[] value, ref int bytes, int flags);

    public static List<Board> List()
    {
        for (int again = 0; again < 5; again++)         // it may grow between the two calls
        {
            if (CM_Get_Device_Interface_List_SizeW(out int n, Wch, null, 0) != 0 || n <= 1) return [];
            var c = new char[n];
            if (CM_Get_Device_Interface_ListW(Wch, null, c, n, 0) != 0) continue;
            var l = new List<Board>();
            foreach (var path in new string(c).Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(p => p.ToLowerInvariant()))
                if ((path.Contains("pid_55db") ? Board.Ch347 : path.Contains("pid_5512") ? Board.Ch341 : null) is { } kind) l.Add(new(kind, path, Port(path)));
            return l;
        }
        return [];
    }

    /// <summary>\\?\usb#vid_1a86&amp;pid_5512#6&amp;14c3ef45&amp;1&amp;3#{...} is the device USB\VID_1A86&amp;PID_5512\6&amp;14C3EF45&amp;1&amp;3; its place is PCIROOT(0)#...#USBROOT(0)#USB(9)#USB(3).</summary>
    private static string Port(string path)
    {
        var p = path.Replace(@"\\?\", "").Split('#');
        if (p.Length < 3 || CM_Locate_DevNodeW(out uint node, string.Join('\\', p.Take(3)), 0) != 0) return "";
        var c = new char[2048];
        int bytes = c.Length * 2;
        var places = new PropKey { Set = new("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 37 };
        if (CM_Get_DevNode_PropertyW(node, places, out _, c, ref bytes, 0) != 0) return "";
        return string.Join('.', UsbPort().Matches(new string(c).Split('\0')[0]).Select(m => m.Groups[1].Value));
    }

    [GeneratedRegex(@"#USB\((\d+)\)")] private static partial Regex UsbPort();
}
