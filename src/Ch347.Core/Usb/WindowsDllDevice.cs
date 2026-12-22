using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Ch347.Core.Usb;

/// <summary>CH347 through WCH's driver DLL (CH347DLL.DLL, or CH347DLLA64.DLL in a 64-bit build).</summary>
public sealed unsafe class WindowsDllDevice : ICh347Device
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SpiCfg
    {
        public byte Mode, Clock, ByteOrder;
        public ushort WriteReadInterval;
        public byte OutDefault;
        public uint ChipSelect;
        public byte Cs1Polarity, Cs2Polarity;
        public ushort AutoDeactivateCs, ActiveDelay;
        public uint DelayDeactive;
    }

    private const int InfoFuncType = 262, InfoChipMode = 327, InfoSize = 4096;

    /// <summary>Behind a handle, so 4 bytes further in a 64-bit program.</summary>
    private static readonly int InfoProduct = 336 + sizeof(nint);

    private static nint _dll;
    private static bool _missingLogged;
    private readonly uint _index;
    private bool _dead, _closed;
    private readonly byte[] _buf = new byte[8192];
    public DeviceInfo Info { get; }
    public int? VoltageSet { get; set; }
    public int MaxSpiRead => 4096;    // what the original uses with this DLL

    private static nint Dll()
    {
        if (_dll != 0) return _dll;
        string[] names = Environment.Is64BitProcess ? ["CH347DLLA64.DLL"] : ["CH347DLL.DLL"];
        foreach (var n in names)
            foreach (var path in new[] { Path.Combine(AppContext.BaseDirectory, n), n })
            {
                bool ok = NativeLibrary.TryLoad(path, out _dll);
                if (ok || !_missingLogged) DebugLog.Write($"Load {path}: {(ok ? "ok" : "not found")}");
                if (ok) return _dll;
            }
        _missingLogged = true;
        throw new ProgrammerException("ErrNoDll", names[0]);
    }

    private static nint F(string name) => NativeLibrary.TryGetExport(Dll(), name, out var p) ? p : throw new ProgrammerException("ErrNoDll", name);

    private static readonly Lazy<Api> Fn = new(() => new Api(), LazyThreadSafetyMode.PublicationOnly);   // tried again after a failure: the driver may be installed meanwhile
    private sealed class Api
    {
        public readonly delegate* unmanaged[Stdcall]<uint, nint> Open = (delegate* unmanaged[Stdcall]<uint, nint>)F("CH347OpenDevice");
        public readonly delegate* unmanaged[Stdcall]<uint, int> Close = (delegate* unmanaged[Stdcall]<uint, int>)F("CH347CloseDevice");
        public readonly delegate* unmanaged[Stdcall]<uint, byte*, int> GetInfo = (delegate* unmanaged[Stdcall]<uint, byte*, int>)F("CH347GetDeviceInfor");
        public readonly delegate* unmanaged[Stdcall]<uint, byte*, byte*, byte*, byte*, int> GetVersion = (delegate* unmanaged[Stdcall]<uint, byte*, byte*, byte*, byte*, int>)F("CH347GetVersion");
        public readonly delegate* unmanaged[Stdcall]<uint, uint, uint, int> SetTimeout = (delegate* unmanaged[Stdcall]<uint, uint, uint, int>)F("CH347SetTimeout");
        public readonly delegate* unmanaged[Stdcall]<uint, SpiCfg*, int> SpiGetCfg = (delegate* unmanaged[Stdcall]<uint, SpiCfg*, int>)F("CH347SPI_GetCfg");
        public readonly delegate* unmanaged[Stdcall]<uint, SpiCfg*, int> SpiInit = (delegate* unmanaged[Stdcall]<uint, SpiCfg*, int>)F("CH347SPI_Init");
        public readonly delegate* unmanaged[Stdcall]<uint, ushort, ushort, uint, uint, uint, int> SetCs = (delegate* unmanaged[Stdcall]<uint, ushort, ushort, uint, uint, uint, int>)F("CH347SPI_SetChipSelect");
        public readonly delegate* unmanaged[Stdcall]<uint, uint, uint, uint, byte*, int> SpiWrite = (delegate* unmanaged[Stdcall]<uint, uint, uint, uint, byte*, int>)F("CH347SPI_Write");
        public readonly delegate* unmanaged[Stdcall]<uint, uint, uint, uint*, byte*, int> SpiRead = (delegate* unmanaged[Stdcall]<uint, uint, uint, uint*, byte*, int>)F("CH347SPI_Read");
        public readonly delegate* unmanaged[Stdcall]<uint, uint, uint, byte*, int> SpiWriteRead = (delegate* unmanaged[Stdcall]<uint, uint, uint, byte*, int>)F("CH347SPI_WriteRead");
        public readonly delegate* unmanaged[Stdcall]<uint, uint, int> I2cSet = (delegate* unmanaged[Stdcall]<uint, uint, int>)F("CH347I2C_Set");
        public readonly delegate* unmanaged[Stdcall]<uint, uint, byte*, uint, byte*, int> I2c = (delegate* unmanaged[Stdcall]<uint, uint, byte*, uint, byte*, int>)F("CH347StreamI2C");
        public readonly delegate* unmanaged[Stdcall]<uint, uint, byte*, uint, byte*, uint*, int> I2cAck =
            NativeLibrary.TryGetExport(Dll(), "CH347StreamI2C_RetACK", out var p) ? (delegate* unmanaged[Stdcall]<uint, uint, byte*, uint, byte*, uint*, int>)p : null;
        public readonly delegate* unmanaged[Stdcall]<uint, byte*, byte*, int> GpioGet = (delegate* unmanaged[Stdcall]<uint, byte*, byte*, int>)F("CH347GPIO_Get");
        public readonly delegate* unmanaged[Stdcall]<uint, byte, byte, byte, int> GpioSet = (delegate* unmanaged[Stdcall]<uint, byte, byte, byte, int>)F("CH347GPIO_Set");
    }

    private WindowsDllDevice(uint index, DeviceInfo info) { _index = index; Info = info; }

    /// <param name="path">As in <see cref="Board.Path"/>.</param>
    public static WindowsDllDevice? TryOpen(string path)
    {
        var f = Fn.Value;
        var info = stackalloc byte[InfoSize];
        // The DLL only tells the path of a board after opening it, and has them in the order of the Windows list. Starting with the right one
        // leaves the others alone.
        int at = Math.Max(0, WindowsBoards.List().Where(b => b.Kind == Board.Ch347).ToList().FindIndex(b => b.Path == path));
        foreach (uint i in Enumerable.Range(0, 16).OrderBy(i => i != at).Select(i => (uint)i))
        {
            nint h = f.Open(i);
            if (h == -1 || h == 0) continue;
            new Span<byte>(info, InfoSize).Clear();
            int ok = f.GetInfo(i, info);
            DebugLog.Write($"Open {i}: GetDeviceInfor={ok}, mode {info[InfoChipMode]} (1 is needed), CH347StreamI2C_RetACK {(f.I2cAck != null ? "present" : "missing")}");
            if (ok == 0 || info[InfoChipMode] != 1 || !Encoding.ASCII.GetString(info + 1, 256).Split('\0')[0].Equals(path, StringComparison.OrdinalIgnoreCase)) { f.Close(i); continue; }
            f.SetTimeout(i, 2000, 2000);
            byte drv = 0, dll = 0, bcd = 0, type = 0;
            f.GetVersion(i, &drv, &dll, &bcd, &type);
            string Text(int off, int max)
            {
                int n = 0;
                while (n < max && info[off + n] is >= 32 and < 127) n++;
                return Encoding.ASCII.GetString(info + off, n);
            }
            string product = Text(InfoProduct, 64);
            // The chip type says more than the product name ("USB To UART+SPI+I2C"), which only the newer DLLs give.
            string chip = type switch { 1 => "CH347T", 2 => "CH347F", _ => product.Length > 0 ? product : "CH347" };
            // The DLL doesn't give the serial number.
            return new WindowsDllDevice(i, new DeviceInfo(chip, "-", $"{bcd >> 4:X}.{bcd & 15:X}", $"DLL {dll:X2}, driver {drv:X2}"));
        }
        return null;
    }

    private void Check(int ok, [CallerArgumentExpression(nameof(ok))] string call = "")
    {
        if (ok != 0) return;
        bool alive = IsAlive();
        DebugLog.Write($"DLL returned 0: {call}, board {(alive ? "still answers" : "is gone")}");
        throw new ProgrammerException(alive ? "ErrUsbDll" : "ErrUsbGone");
    }

    public void SpiConfigure(int clockIndex)
    {
        SpiCfg c = default;
        Check(Fn.Value.SpiGetCfg(_index, &c));
        c.Mode = 3; c.Clock = (byte)Math.Clamp(clockIndex, 0, 7); c.ByteOrder = 1;
        c.WriteReadInterval = 0; c.OutDefault = 0xFF; c.ChipSelect = 0x80;
        c.Cs1Polarity = c.Cs2Polarity = 0; c.ActiveDelay = 0; c.DelayDeactive = 0;
        Check(Fn.Value.SpiInit(_index, &c));
        Check(Fn.Value.SetCs(_index, 1, 0, 0, 0, 0));
    }

    public void SpiTransfer(ReadOnlySpan<byte> write, Span<byte> read)
    {
        if (write.Length + read.Length > _buf.Length) throw new ArgumentOutOfRangeException(nameof(read));
        write.CopyTo(_buf);
        fixed (byte* p = _buf)
        {
            if (read.Length == 0) Check(Fn.Value.SpiWrite(_index, 0x80, (uint)write.Length, (uint)write.Length, p));
            else if (write.Length + read.Length <= 64)
            {
                _buf.AsSpan(write.Length, read.Length).Fill(0xFF);
                Check(Fn.Value.SpiWriteRead(_index, 0x80, (uint)(write.Length + read.Length), p));
                _buf.AsSpan(write.Length, read.Length).CopyTo(read);
            }
            else
            {
                uint n = (uint)read.Length;
                Check(Fn.Value.SpiRead(_index, 0x80, (uint)write.Length, &n, p));
                if (n != read.Length) throw new ProgrammerException("ErrUsbShort");
                _buf.AsSpan(0, read.Length).CopyTo(read);
            }
        }
    }

    public void I2cConfigure(int speedIndex) => Check(Fn.Value.I2cSet(_index, (uint)speedIndex & 3));

    public bool? I2cTransfer(ReadOnlySpan<byte> write, Span<byte> read)
    {
        // Both DLL generations return 0 when a byte isn't acknowledged, the same as for a real failure. So 0 with
        // the board still there means "no chip". The old DLL (22h) has no RetACK, but it does check every
        // acknowledge itself: 1 means that all bytes were accepted.
        // When reading, the old DLL first puts one acknowledge byte per byte sent in front of the data and then moves
        // the data down. It needs that much extra room, so it must never get the caller's buffer.
        if (write.Length > 300 || read.Length > 300) throw new ArgumentOutOfRangeException(nameof(read));
        int ok;
        uint acks = (uint)write.Length;
        fixed (byte* w = write) fixed (byte* r = _buf)
        {
            if (Fn.Value.I2cAck != null)
            {
                acks = 0;
                ok = Fn.Value.I2cAck(_index, (uint)write.Length, w, (uint)read.Length, r, &acks);
            }
            else ok = Fn.Value.I2c(_index, (uint)write.Length, w, (uint)read.Length, r);
        }
        if (ok == 0 && !IsAlive()) throw new ProgrammerException("ErrUsbGone");
        if (ok == 0 || acks < write.Length) return false;
        _buf.AsSpan(0, read.Length).CopyTo(read);
        return true;
    }

    public (byte Dir, byte Level) GpioGet()
    {
        byte d = 0, l = 0;
        Check(Fn.Value.GpioGet(_index, &d, &l));
        return (d, l);
    }

    public void GpioSet(byte mask, byte dir, byte level) => Check(Fn.Value.GpioSet(_index, mask, dir, level));

    public bool IsAlive()
    {
        if (_dead || _closed) return false;
        for (int i = 0; i < 2; i++)
        {
            byte d = 0, l = 0;
            if (Fn.Value.GpioGet(_index, &d, &l) == 0) continue;
            if ((d | l) != 0) return true;
            // After the board was pulled out the DLL goes on saying "ok" for the pins, with zeros, also when the board is back: that
            // connection stays dead. The SPI settings can't be read then.
            SpiCfg c = default;
            if (Fn.Value.SpiGetCfg(_index, &c) != 0) return true;
        }
        _dead = true;
        return false;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        Fn.Value.Close(_index);
    }
}
