using System.Diagnostics;
using Ch347.Core.Usb;

namespace Ch347.Core;

/// <summary>24-series I2C EEPROM, 24C01 to 24C4096.</summary>
public sealed class I2cEepromEngine(ICh347Device dev, ChipDef chip, IOpHost host) : IChipEngine
{
    // One address byte up to 24C16, two above. Decided by size: the original's list has a 24C32 marked wrongly.
    private bool TwoByte => chip.Size > 2048;
    private int BlockSize => !TwoByte ? 256 : Is1025 ? 32768 * 2 : 65536;
    private bool Is1025 => chip.Name.Contains("1025");

    public int Size => chip.Size;
    public int ReadChunk => 128;
    public int WriteChunk => Math.Min(chip.PageSize, 128);
    public int EraseUnit => 0;

    private byte Device(int addr) => (byte)(0xA0 | (Is1025 ? addr >> 16 << 3 : addr / BlockSize << 1));
    private byte[] Header(int addr, ReadOnlySpan<byte> data = default)
    {
        byte[] h = TwoByte ? [Device(addr), (byte)(addr >> 8), (byte)addr] : [Device(addr), (byte)addr];
        return data.Length == 0 ? h : [.. h, .. data];
    }

    /// <summary>Which of the 8 possible addresses answer. Empty when none do; null when the driver can't tell.</summary>
    public static List<byte>? Scan(ICh347Device dev, int speedIndex = 1)
    {
        dev.I2cConfigure(speedIndex);
        var found = new List<byte>();
        for (int a = 0xA0; a < 0xB0; a += 2)
            switch (dev.I2cTransfer([(byte)a], []))
            {
                case null: return null;
                case true: found.Add((byte)a); break;
            }
        return found;
    }

    /// <summary>Sends the device address only. With a memory address behind it, a chip smaller than the chosen type
    /// would take the second address byte as data and store it.</summary>
    private bool Answers() => dev.I2cTransfer([Device(0)], []) != false;

    public void Begin(bool modify)
    {
        dev.I2cConfigure(1);
        if (!Answers()) throw new ProgrammerException("ErrNoEeprom");
    }

    public void End() { }

    public void Read(int addr, Span<byte> dst)
    {
        while (dst.Length > 0)
        {
            int n = Math.Min(Math.Min(dst.Length, ReadChunk), BlockSize - addr % BlockSize);
            if (dev.I2cTransfer(Header(addr), dst[..n]) == false) throw new ProgrammerException("ErrChipLost");
            addr += n;
            dst = dst[n..];
        }
    }

    public void Write(int addr, ReadOnlySpan<byte> data)
    {
        if (dev.I2cTransfer(Header(addr, data), []) == false) throw new ProgrammerException("ErrEepromWrite", $"{addr:X}");
        // The chip doesn't acknowledge while it stores the page (5 ms typical, 10 ms at most).
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var ack = dev.I2cTransfer([Device(addr)], []);
            if (ack == true) return;
            if (ack == null) { Thread.Sleep(10); return; }
            if (sw.ElapsedMilliseconds > 100) throw new ProgrammerException("ErrEepromWrite", $"{addr:X}");
        }
    }

    public void EraseAll()
    {
        var ff = new byte[WriteChunk];
        ff.AsSpan().Fill(0xFF);
        for (int a = 0; a < Size; a += ff.Length)
        {
            host.Token.ThrowIfCancellationRequested();
            Write(a, ff);
            host.Progress(a + ff.Length, Size);
        }
    }

    public void CheckPresent()
    {
        if (!Answers()) throw new ProgrammerException("ErrChipLost");
    }

    public void EraseRange(int addr, int length, bool progress = true) => throw new NotSupportedException();
}
