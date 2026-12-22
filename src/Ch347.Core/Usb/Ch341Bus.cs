using System.Runtime.InteropServices;
using static Ch347.Core.Usb.LibUsb;

namespace Ch347.Core.Usb;

/// <summary>CH341A through WCH's driver DLL (CH341DLL.DLL, or CH341DLLA64.DLL in a 64-bit build).</summary>
public sealed unsafe class Ch341DllBus : ICh341Bus
{
    private sealed class Api(nint dll)
    {
        public readonly delegate* unmanaged[Stdcall]<uint, nint> Open = (delegate* unmanaged[Stdcall]<uint, nint>)NativeLibrary.GetExport(dll, "CH341OpenDevice");
        public readonly delegate* unmanaged[Stdcall]<uint, void> Close = (delegate* unmanaged[Stdcall]<uint, void>)NativeLibrary.GetExport(dll, "CH341CloseDevice");
        public readonly delegate* unmanaged[Stdcall]<uint, nint> Name = (delegate* unmanaged[Stdcall]<uint, nint>)NativeLibrary.GetExport(dll, "CH341GetDeviceName");
        public readonly delegate* unmanaged[Stdcall]<uint> DllVersion = (delegate* unmanaged[Stdcall]<uint>)NativeLibrary.GetExport(dll, "CH341GetVersion");
        public readonly delegate* unmanaged[Stdcall]<uint, uint> ChipVersion = (delegate* unmanaged[Stdcall]<uint, uint>)NativeLibrary.GetExport(dll, "CH341GetVerIC");
        public readonly delegate* unmanaged[Stdcall]<uint, uint*, int> Input = (delegate* unmanaged[Stdcall]<uint, uint*, int>)NativeLibrary.GetExport(dll, "CH341GetInput");
        public readonly delegate* unmanaged[Stdcall]<uint, uint, uint, int> Timeout = (delegate* unmanaged[Stdcall]<uint, uint, uint, int>)NativeLibrary.GetExport(dll, "CH341SetTimeout");
        public readonly delegate* unmanaged[Stdcall]<uint, byte*, uint*, int> Write = (delegate* unmanaged[Stdcall]<uint, byte*, uint*, int>)NativeLibrary.GetExport(dll, "CH341WriteData");
        public readonly delegate* unmanaged[Stdcall]<uint, uint, byte*, uint, uint, uint*, byte*, int> WriteRead =
            (delegate* unmanaged[Stdcall]<uint, uint, byte*, uint, uint, uint*, byte*, int>)NativeLibrary.GetExport(dll, "CH341WriteRead");
    }

    private static Api? _api;
    private static bool _missingLogged;
    private readonly uint _index;
    private bool _closed;
    private Ch341DllBus(uint index) => _index = index;

    /// <summary>Null when the driver isn't installed: most people only have a CH347.</summary>
    private static Api? Load()
    {
        if (_api != null) return _api;
        string n = Environment.Is64BitProcess ? "CH341DLLA64.DLL" : "CH341DLL.DLL";
        foreach (var path in new[] { Path.Combine(AppContext.BaseDirectory, n), n })
            if (NativeLibrary.TryLoad(path, out var dll))
            {
                DebugLog.Write($"Load {path}: ok");
                try { return _api = new Api(dll); }
                catch (EntryPointNotFoundException e) { DebugLog.Write(e.Message); }
            }
        if (!_missingLogged) DebugLog.Write($"{n} not found: a CH341A can't be used");
        _missingLogged = true;
        return null;
    }

    /// <param name="path">As in <see cref="Board.Path"/>.</param>
    public static (ICh341Bus, string)? TryOpen(string path)
    {
        if (Load() is not { } f) return null;
        for (uint i = 0; i < 16; i++)
        {
            // This DLL also opens a CH347. Only the device path tells them apart.
            var name = Marshal.PtrToStringAnsi(f.Name(i));
            if (string.IsNullOrEmpty(name)) break;
            if (!name.Equals(path, StringComparison.OrdinalIgnoreCase)) continue;
            nint h = f.Open(i);
            DebugLog.Write($"CH341 {i}: {name}, {(h is 0 or -1 ? "could not be opened" : "opened")}");
            if (h is 0 or -1) throw new ProgrammerException("ErrUsbBusy");
            f.Timeout(i, 2000, 2000);
            var bus = new Ch341DllBus(i);
            if (bus.Version() < 0x20) { bus.Dispose(); continue; }      // a CH341 that only does serial ports
            return (bus, $"DLL {f.DllVersion():X2}");
        }
        return null;
    }

    public int Version()
    {
        uint pins;
        if (_closed || _api!.Input(_index, &pins) == 0) return 0;       // really asks the chip
        return (int)(_api.ChipVersion(_index) & 0xFF);
    }

    public void Send(ReadOnlySpan<byte> packets)
    {
        uint n = (uint)packets.Length;
        fixed (byte* p = packets) if (_api!.Write(_index, p, &n) == 0) throw new ProgrammerException("ErrUsbDll");
        if (n != packets.Length) throw new ProgrammerException("ErrUsbShort");
    }

    public void Exchange(ReadOnlySpan<byte> packets, Span<byte> answer, int step)
    {
        int times = (answer.Length + step - 1) / step;
        var buf = new byte[times * 32 + 64];
        uint n = 0;
        fixed (byte* p = packets) fixed (byte* r = buf)
            if (_api!.WriteRead(_index, (uint)packets.Length, p, (uint)step, (uint)times, &n, r) == 0) throw new ProgrammerException("ErrUsbDll");
        if (n != answer.Length) { DebugLog.Write($"CH341: {n} bytes instead of {answer.Length}"); throw new ProgrammerException("ErrUsbShort"); }
        buf.AsSpan(0, answer.Length).CopyTo(answer);
    }

    public void Dispose() { if (!_closed) { _closed = true; _api!.Close(_index); } }
}

/// <summary>CH341A over libusb-1.0 (Linux).</summary>
public sealed unsafe class Ch341UsbBus : ICh341Bus
{
    private const int TimeoutMs = 2000;
    private const byte EpOut = 0x02, EpIn = 0x82;
    private nint _ctx, _h;

    private Ch341UsbBus(nint ctx, nint h) { _ctx = ctx; _h = h; }

    public static (ICh341Bus, string)? TryOpen(string path)
    {
        if (Open(path, 0) is not var (ctx, h)) return null;
        var bus = new Ch341UsbBus(ctx, h);
        bus.Drain();
        return (bus, "libusb-1.0");
    }

    /// <summary>Throws away an answer left over from a program that was stopped half-way.</summary>
    private void Drain()
    {
        var p = stackalloc byte[32];
        for (int i = 0; i < 300 && libusb_bulk_transfer(_h, EpIn, p, 32, out int n, 20) == 0 && n > 0; i++) { }
    }

    private static void Check(int r)
    {
        if (r != 0) throw new ProgrammerException(r == -4 ? "ErrUsbGone" : r == -7 ? "ErrUsbTimeout" : "ErrUsbCode", r);
    }

    public int Version()
    {
        if (_h == 0) return 0;
        var v = stackalloc byte[2];
        return libusb_control_transfer(_h, 0xC0, 0x5F, 0, 0, v, 2, TimeoutMs) == 2 ? v[0] : 0;
    }

    public void Send(ReadOnlySpan<byte> packets)
    {
        fixed (byte* p = packets) Check(Out(p, packets.Length));
    }

    private int Out(byte* p, int length)
    {
        int r = libusb_bulk_transfer(_h, EpOut, p, length, out int n, TimeoutMs + (uint)length);
        return r == 0 && n != length ? -7 : r;
    }

    public void Exchange(ReadOnlySpan<byte> packets, Span<byte> answer, int step)
    {
        // The chip holds only a little data, so it stops taking commands until its answers are fetched: both at the same time.
        var cmd = packets.ToArray();
        int sent = 0;
        var writer = new Thread(() => { fixed (byte* p = cmd) sent = Out(p, cmd.Length); });
        writer.Start();
        int got = 0, r = 0;
        try
        {
            var b = stackalloc byte[32];
            while (got < answer.Length)
            {
                r = libusb_bulk_transfer(_h, EpIn, b, 32, out int n, TimeoutMs);
                if (r != 0) break;
                if (n > answer.Length - got) { r = -8; break; }
                new Span<byte>(b, n).CopyTo(answer[got..]);
                got += n;
            }
        }
        finally { writer.Join(); }
        if (r != 0 || sent != 0) { if (r != -4 && sent != -4) Drain(); Check(sent != 0 ? sent : r); }
    }

    public void Dispose()
    {
        if (_h == 0) return;
        libusb_release_interface(_h, 0);
        libusb_close(_h);
        libusb_exit(_ctx);
        _h = _ctx = 0;
    }
}
