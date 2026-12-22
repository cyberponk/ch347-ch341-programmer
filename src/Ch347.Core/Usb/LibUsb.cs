using System.Reflection;
using System.Runtime.InteropServices;

namespace Ch347.Core.Usb;

/// <summary>The part of libusb-1.0 that both boards need.</summary>
internal static unsafe class LibUsb
{
    private const string Lib = "usb-1.0";

    [DllImport(Lib)] public static extern int libusb_init(out nint ctx);
    [DllImport(Lib)] public static extern void libusb_exit(nint ctx);
    [DllImport(Lib)] public static extern int libusb_open(nint dev, out nint h);
    [DllImport(Lib)] public static extern byte libusb_get_bus_number(nint dev);
    [DllImport(Lib)] public static extern int libusb_get_port_numbers(nint dev, byte* ports, int n);
    [DllImport(Lib)] public static extern nint libusb_get_device_list(nint ctx, out nint* list);
    [DllImport(Lib)] public static extern void libusb_free_device_list(nint* list, int unref);
    [DllImport(Lib)] public static extern int libusb_get_device_descriptor(nint dev, byte* desc);
    [DllImport(Lib)] public static extern nint libusb_get_device(nint h);
    [DllImport(Lib)] public static extern void libusb_close(nint h);
    [DllImport(Lib)] public static extern int libusb_claim_interface(nint h, int i);
    [DllImport(Lib)] public static extern int libusb_release_interface(nint h, int i);
    [DllImport(Lib)] public static extern int libusb_set_auto_detach_kernel_driver(nint h, int on);
    [DllImport(Lib)] public static extern int libusb_get_string_descriptor_ascii(nint h, byte idx, byte* buf, int len);
    [DllImport(Lib)] public static extern int libusb_bulk_transfer(nint h, byte ep, byte* data, int len, out int done, uint timeout);
    [DllImport(Lib)] public static extern int libusb_control_transfer(nint h, byte type, byte req, ushort value, ushort index, byte* data, ushort len, uint timeout);

    static LibUsb() => NativeLibrary.SetDllImportResolver(typeof(LibUsb).Assembly, Resolve);

    private static nint Resolve(string name, Assembly a, DllImportSearchPath? p)
    {
        if (name != Lib) return 0;
        foreach (var n in new[] { "libusb-1.0.so.0", "libusb-1.0.so", "libusb-1.0.dylib", "libusb-1.0.0.dylib" })
            if (NativeLibrary.TryLoad(n, out var h)) return h;
        throw new ProgrammerException("ErrNoLibusb");
    }

    /// <summary>Calls <paramref name="use"/> for every connected board until it returns true.</summary>
    private static void Each(nint ctx, Func<nint, Board, bool> use)
    {
        nint n = libusb_get_device_list(ctx, out var list);
        if (n < 0) return;
        var d = stackalloc byte[18];
        var ports = stackalloc byte[8];
        try
        {
            for (nint i = 0; i < n; i++)
            {
                if (libusb_get_device_descriptor(list[i], d) != 0 || (d[8] | d[9] << 8) != 0x1A86) continue;
                var kind = (d[10] | d[11] << 8) switch { 0x55DB => Board.Ch347, 0x5512 => Board.Ch341, _ => null };
                if (kind == null) continue;
                int k = libusb_get_port_numbers(list[i], ports, 8);
                var port = string.Join('.', new[] { (int)libusb_get_bus_number(list[i]) }.Concat(new Span<byte>(ports, Math.Max(k, 0)).ToArray().Select(x => (int)x)));
                if (use(list[i], new Board(kind, "usb:" + port, port))) return;
            }
        }
        finally { libusb_free_device_list(list, 1); }
    }

    private static nint Init() => libusb_init(out var ctx) is var r && r == 0 ? ctx : throw new ProgrammerException("ErrUsbCode", r);

    public static List<Board> List()
    {
        var ctx = Init();
        var l = new List<Board>();
        try { Each(ctx, (_, b) => { l.Add(b); return false; }); }
        finally { libusb_exit(ctx); }
        return l;
    }

    /// <summary>Opens a board and takes one interface; null when it is gone.</summary>
    public static (nint Ctx, nint Handle)? Open(string path, int iface)
    {
        var ctx = Init();
        nint h = 0;
        int r = 0;
        Each(ctx, (dev, b) => { if (b.Path != path) return false; r = libusb_open(dev, out h); return true; });
        if (r != 0 || h == 0)
        {
            libusb_exit(ctx);
            return r switch { 0 or -4 => null, -3 => throw new ProgrammerException("ErrUsbPermission"), _ => throw new ProgrammerException("ErrUsbCode", r) };
        }
        libusb_set_auto_detach_kernel_driver(h, 1);
        if (libusb_claim_interface(h, iface) != 0) { libusb_close(h); libusb_exit(ctx); throw new ProgrammerException("ErrUsbBusy"); }
        return (ctx, h);
    }
}
