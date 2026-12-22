using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using static Ch347.Core.Usb.LibUsb;

namespace Ch347.Core.Usb;

/// <summary>CH347 over libusb-1.0 (Linux). Packets: command, 16-bit length, data.</summary>
public sealed unsafe class LibUsbDevice : ICh347Device
{
    private const int Interface = 2, TimeoutMs = 2000, MaxPayload = 507;
    private const byte EpOut = 0x06, EpIn = 0x86;
    private const byte CmdSpiInit = 0xC0, CmdCs = 0xC1, CmdSpiRead = 0xC3, CmdSpiWrite = 0xC4, CmdInfo = 0xCA, CmdGpio = 0xCC, CmdI2c = 0xAA;

    private nint _ctx, _h;
    private readonly byte[] _rx = new byte[512];
    private int _rxPos, _rxLen;
    private bool _dead;

    public DeviceInfo Info { get; }
    public int? VoltageSet { get; set; }
    public int MaxSpiRead => 32768;   // 25 % faster than 4096

    private LibUsbDevice(nint ctx, nint h)
    {
        _ctx = ctx; _h = h;
        var d = stackalloc byte[18];
        libusb_get_device_descriptor(libusb_get_device(h), d);
        Info = new DeviceInfo(Str(d[15]), Str(d[16]), $"{d[13]:X}.{d[12]:X2}", "libusb-1.0");
    }

    private string Str(byte idx)
    {
        if (idx == 0) return "";
        var b = stackalloc byte[128];
        int n = libusb_get_string_descriptor_ascii(_h, idx, b, 128);
        return n > 0 ? Encoding.ASCII.GetString(b, n) : "";
    }

    public static LibUsbDevice? TryOpen(string path)
    {
        if (Open(path, Interface) is not var (ctx, h)) return null;
        try
        {
            var dev = new LibUsbDevice(ctx, h);
            dev.DrainInput();
            return dev;
        }
        catch { libusb_release_interface(h, Interface); libusb_close(h); libusb_exit(ctx); throw; }
    }

    /// <summary>Throws away an answer left over from a program that was stopped half-way.</summary>
    private void DrainInput()
    {
        fixed (byte* p = _rx)
            for (int i = 0; i < 64 && libusb_bulk_transfer(_h, EpIn, p, 512, out int n, 20) == 0 && n > 0; i++) { }
        _rxPos = _rxLen = 0;
    }

    private void Check(int r)
    {
        if (r == 0) return;
        if (r == -4) _dead = true; // LIBUSB_ERROR_NO_DEVICE
        throw new ProgrammerException(_dead ? "ErrUsbGone" : r == -7 ? "ErrUsbTimeout" : "ErrUsbCode", r);
    }

    private void Send(ReadOnlySpan<byte> packet)
    {
        ObjectDisposedException.ThrowIf(_h == 0, this);
        fixed (byte* p = packet)
        {
            Check(libusb_bulk_transfer(_h, EpOut, p, packet.Length, out int n, TimeoutMs));
            if (n != packet.Length) throw new ProgrammerException("ErrUsbShort");
        }
    }

    private void Command(byte cmd, ReadOnlySpan<byte> data)
    {
        Span<byte> b = stackalloc byte[3 + data.Length];
        b[0] = cmd;
        BinaryPrimitives.WriteUInt16LittleEndian(b[1..], (ushort)data.Length);
        data.CopyTo(b[3..]);
        Send(b);
    }

    /// <summary>Reads from the input stream, whatever way the CH347 split it into USB packets.</summary>
    private void Receive(Span<byte> dst)
    {
        while (dst.Length > 0)
        {
            if (_rxPos == _rxLen)
            {
                _rxPos = _rxLen = 0;
                fixed (byte* p = _rx) Check(libusb_bulk_transfer(_h, EpIn, p, 512, out _rxLen, TimeoutMs));
                if (_rxLen == 0) continue;
            }
            int n = Math.Min(dst.Length, _rxLen - _rxPos);
            _rx.AsSpan(_rxPos, n).CopyTo(dst);
            _rxPos += n;
            dst = dst[n..];
        }
    }

    private int ReplyHeader(byte cmd)
    {
        Span<byte> h = stackalloc byte[3];
        Receive(h);
        if (h[0] != cmd) { DrainInput(); throw new ProgrammerException("ErrUsbAnswer"); }
        return h[1] | h[2] << 8;
    }

    private void Reply(byte cmd, Span<byte> dst)
    {
        int n = ReplyHeader(cmd);
        if (n != dst.Length) { DrainInput(); throw new ProgrammerException("ErrUsbAnswer"); }
        Receive(dst);
    }

    public void SpiConfigure(int clockIndex)
    {
        Span<byte> c = stackalloc byte[26];
        Command(CmdInfo, [1]);
        Reply(CmdInfo, c);
        void W(Span<byte> s, int word, int v) => BinaryPrimitives.WriteUInt16LittleEndian(s[(word * 2)..], (ushort)v);
        W(c, 0, 0);               // full duplex
        W(c, 1, 0x0104);          // master
        W(c, 2, 0);               // 8 bit
        W(c, 3, 2); W(c, 4, 1);   // CPOL=1, CPHA=1: mode 3
        W(c, 5, 0x0200);          // CS by software
        W(c, 6, Math.Clamp(clockIndex, 0, 7) * 8);
        W(c, 7, 0);               // MSB first
        W(c, 9, 0);               // no gap between bytes
        c[20] = 0xFF;             // sent while reading
        c[21] &= 0x3F;            // both chip selects active low
        Command(CmdSpiInit, c);
        Span<byte> ack = stackalloc byte[1];
        Reply(CmdSpiInit, ack);
        ChipSelect(false);
    }

    private void ChipSelect(bool active)
    {
        Span<byte> b = stackalloc byte[10];
        b.Clear();
        b[0] = active ? (byte)0x80 : (byte)0xC0;
        Command(CmdCs, b);
    }

    public void SpiTransfer(ReadOnlySpan<byte> write, Span<byte> read)
    {
        ChipSelect(true);
        try
        {
            Span<byte> ack = stackalloc byte[1];
            while (write.Length > 0)
            {
                int n = Math.Min(write.Length, MaxPayload);
                Command(CmdSpiWrite, write[..n]);
                Reply(CmdSpiWrite, ack);
                write = write[n..];
            }
            if (read.Length > 0)
            {
                Span<byte> len = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(len, read.Length);
                Command(CmdSpiRead, len);
                while (read.Length > 0)
                {
                    int n = ReplyHeader(CmdSpiRead);
                    if (n == 0 || n > read.Length) { DrainInput(); throw new ProgrammerException("ErrUsbAnswer"); }
                    Receive(read[..n]);
                    read = read[n..];
                }
            }
        }
        catch
        {
            try { if (!_dead) ChipSelect(false); } catch (ProgrammerException) { }
            throw;
        }
        ChipSelect(false);
    }

    public void I2cConfigure(int speedIndex) => Send([CmdI2c, (byte)(0x60 | speedIndex & 3), 0]);

    public bool? I2cTransfer(ReadOnlySpan<byte> write, Span<byte> read)
    {
        // Each byte written gives one answer byte (1 = acknowledged), each byte read gives itself.
        if (write.Length > 300 || read.Length > 63 * 6) throw new ArgumentOutOfRangeException(nameof(write));
        var s = new List<byte>(write.Length + 64) { CmdI2c, 0x74 };
        int acks = write.Length;
        for (int i = 0; i < write.Length; i += 63)
        {
            int n = Math.Min(63, write.Length - i);
            s.Add((byte)(0x80 | n));
            foreach (var b in write.Slice(i, n)) s.Add(b);
        }
        if (read.Length > 0)
        {
            s.Add(0x74); s.Add(0x81); s.Add((byte)(write[0] | 1));
            acks++;
            int left = read.Length;
            while (left > 1) { int n = Math.Min(63, left - 1); s.Add((byte)(0xC0 | n)); left -= n; }
            s.Add(0xC0);   // last byte, not acknowledged
        }
        s.Add(0x75); s.Add(0);
        Send(CollectionsMarshal.AsSpan(s));
        var answer = new byte[acks + read.Length];
        Receive(answer);
        for (int i = 0; i < acks; i++) if ((answer[i] & 1) == 0) return false;
        answer.AsSpan(acks).CopyTo(read);
        return true;
    }

    public (byte Dir, byte Level) GpioGet() => Gpio(stackalloc byte[8]);

    public void GpioSet(byte mask, byte dir, byte level)
    {
        Span<byte> g = stackalloc byte[8];
        g.Clear();
        for (int i = 0; i < 8; i++)
            if ((mask >> i & 1) != 0) g[i] = (byte)(0xC0 | ((dir >> i & 1) != 0 ? 0x30 : 0) | ((level >> i & 1) != 0 ? 8 : 0));
        Gpio(g);
    }

    private (byte, byte) Gpio(Span<byte> g)
    {
        Command(CmdGpio, g);
        Reply(CmdGpio, g);
        int dir = 0, lvl = 0;
        for (int i = 0; i < 8; i++) { dir |= (g[i] >> 7 & 1) << i; lvl |= (g[i] >> 6 & 1) << i; }
        return ((byte)dir, (byte)lvl);
    }

    public bool IsAlive()
    {
        if (_dead || _h == 0) return false;
        try { GpioGet(); return true; } catch (ProgrammerException) { return !_dead; }
    }

    public void Dispose()
    {
        if (_h == 0) return;
        libusb_release_interface(_h, Interface);
        libusb_close(_h);
        libusb_exit(_ctx);
        _h = _ctx = 0;
    }
}
