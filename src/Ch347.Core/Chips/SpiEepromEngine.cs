using System.Diagnostics;
using Ch347.Core.Usb;

namespace Ch347.Core;

/// <summary>25/95-series SPI EEPROM and FRAM: small, bytes can be overwritten without erasing. Same pins as 25 FLASH.</summary>
public sealed class SpiEepromEngine(ICh347Device dev, ChipDef chip, IOpHost host) : IChipEngine
{
    /// <summary>1.875 MHz. Many of these chips only manage 2 to 5 MHz at 3.3 V, and they are too small for speed to matter.</summary>
    public const int SpiClock = 5;
    private const byte Busy = 1, Wel = 2, Protect = 0x0C;

    public int Size => chip.Size;
    public int ReadChunk => 256;
    public int WriteChunk => Math.Min(chip.PageSize, 256);
    public int EraseUnit => 0;

    private static byte Status(ICh347Device dev)
    {
        Span<byte> s = stackalloc byte[1];
        dev.SpiTransfer([0x05], s);
        return s[0];
    }

    /// <summary>These chips have no ID. But the write-enable bit in the status goes on and off on command, which nothing else does.
    /// Stores nothing.</summary>
    public static bool Answers(ICh347Device dev)
    {
        dev.SpiTransfer([0x06], []);
        byte on = Status(dev);
        dev.SpiTransfer([0x04], []);
        byte off = Status(dev);
        return (on & (Wel | Busy)) == Wel && (off & (Wel | Busy)) == 0;
    }

    public void Begin(bool modify)
    {
        WaitReady();
        if (!Answers(dev)) throw new ProgrammerException("ErrNoSpiEeprom");
        if (chip.Id.Length >= 6)
        {
            var id = SpiNorEngine.ReadId(dev);
            if (!SpiNorEngine.IsNoChip(id) && !Convert.ToHexString(id).StartsWith(chip.Id))
            {
                if (host.StrictId) throw new ProgrammerException("ErrWrongChip", Convert.ToHexString(id), chip.Name, chip.Id);
                host.Log(LogLevel.Warning, "LogIdDiffers", Convert.ToHexString(id), chip.Name, chip.Id);
            }
        }
        if (modify) Unlock();
    }

    private void Unlock()
    {
        byte s = Status(dev);
        if ((s & Protect) == 0) return;
        dev.SpiTransfer([0x06], []);
        dev.SpiTransfer([0x01, chip.Size > 512 ? (byte)(s & 0xF0) : (byte)0], []);
        WaitReady();
        if ((Status(dev) & Protect) != 0) throw new ProgrammerException("ErrProtected", $"{Status(dev):X2}");
        host.Log(LogLevel.Warning, "LogUnlocked", $"{s:X2}");
    }

    public void End()
    {
        try { dev.SpiTransfer([0x04], []); } catch (ProgrammerException) { }
    }

    private void WaitReady()
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            byte s = Status(dev);
            if ((s & Busy) == 0) return;
            if (sw.ElapsedMilliseconds > 200) throw new ProgrammerException(s == 0xFF ? "ErrNoSpiEeprom" : "ErrTimeout", 0.2);
        }
    }

    /// <summary>One address byte up to 512 bytes (the ninth bit sits in the command), two up to 64 KB, three above.</summary>
    private byte[] Header(byte op, int a) =>
        chip.Size <= 512 ? [(byte)(op | (a > 255 ? 8 : 0)), (byte)a]
        : chip.Size <= 65536 ? [op, (byte)(a >> 8), (byte)a] : [op, (byte)(a >> 16), (byte)(a >> 8), (byte)a];

    public void Read(int addr, Span<byte> dst)
    {
        while (dst.Length > 0)
        {
            int n = Math.Min(dst.Length, 256 - addr % 256);
            dev.SpiTransfer(Header(0x03, addr), dst[..n]);
            addr += n;
            dst = dst[n..];
        }
    }

    public void Write(int addr, ReadOnlySpan<byte> data)
    {
        dev.SpiTransfer([0x06], []);
        dev.SpiTransfer([.. Header(0x02, addr), .. data], []);
        WaitReady();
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

    public void EraseRange(int addr, int length, bool progress = true) => throw new NotSupportedException();
    public void CheckPresent() { if (!Answers(dev)) throw new ProgrammerException("ErrChipLost"); }
}
