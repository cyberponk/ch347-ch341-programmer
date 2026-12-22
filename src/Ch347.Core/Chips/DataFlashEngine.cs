using System.Diagnostics;
using System.Numerics;
using Ch347.Core.Usb;

namespace Ch347.Core;

/// <summary>AT45DB DataFlash. Pages of 264 or 528 bytes, or 256 or 512 when the chip was set to that. Its pins differ from 25 FLASH: needs an adapter.</summary>
public sealed class DataFlashEngine(ICh347Device dev, ChipDef chip, IOpHost host) : IChipEngine
{
    private readonly int _shift = BitOperations.Log2((uint)chip.PageSize - 1) + 1;

    public int Size => chip.Size;
    public int ReadChunk => chip.PageSize;
    public int WriteChunk => chip.PageSize;
    public int EraseUnit => 0;       // the write command erases the page itself

    private byte Status()
    {
        Span<byte> s = stackalloc byte[1];
        dev.SpiTransfer([0xD7], s);
        return s[0];
    }

    public void Begin(bool modify)
    {
        byte s = Status();
        if (s is 0 or 0xFF) throw new ProgrammerException("ErrNoChip");
        if (chip.Id.Length >= 4)
        {
            var id = SpiNorEngine.ReadId(dev);
            if (!Convert.ToHexString(id).StartsWith(chip.Id[..4]))
            {
                if (host.StrictId) throw new ProgrammerException("ErrWrongChip", Convert.ToHexString(id), chip.Name, chip.Id);
                host.Log(LogLevel.Warning, "LogIdDiffers", Convert.ToHexString(id), chip.Name, chip.Id);
            }
        }
        WaitReady();
        // With the wrong page size every address would be wrong.
        bool binary = (Status() & 1) != 0;
        if (binary != BitOperations.IsPow2(chip.PageSize)) throw new ProgrammerException("ErrDataFlashPage", chip.PageSize, binary ? chip.PageSize / 33 * 32 : chip.PageSize / 32 * 33);
        if (modify) dev.SpiTransfer([0x3D, 0x2A, 0x7F, 0x9A], []);     // sector protection off (until power-down)
    }

    public void End() { }

    private void WaitReady()
    {
        var sw = Stopwatch.StartNew();
        while ((Status() & 0x80) == 0)
            if (sw.ElapsedMilliseconds > 2000) throw new ProgrammerException("ErrTimeout", 2);
    }

    private byte[] Header(byte op, int addr, int dummies = 0)
    {
        int a = addr / chip.PageSize << _shift | addr % chip.PageSize;
        var b = new byte[4 + dummies];
        (b[0], b[1], b[2], b[3]) = (op, (byte)(a >> 16), (byte)(a >> 8), (byte)a);
        return b;
    }

    public void Read(int addr, Span<byte> dst)
    {
        while (dst.Length > 0)
        {
            int n = Math.Min(dst.Length, chip.PageSize - addr % chip.PageSize);
            dev.SpiTransfer(Header(0xE8, addr, 4), dst[..n]);
            addr += n;
            dst = dst[n..];
        }
    }

    public void Write(int addr, ReadOnlySpan<byte> data)
    {
        if (data.Length < chip.PageSize)
        {
            // The whole page is rewritten from the chip's buffer, so fetch the rest of it first.
            dev.SpiTransfer(Header(0x53, addr / chip.PageSize * chip.PageSize), []);
            WaitReady();
        }
        dev.SpiTransfer([.. Header(0x82, addr), .. data], []);
        WaitReady();
    }

    public void EraseAll()
    {
        for (int a = 0; a < Size; a += chip.PageSize)
        {
            host.Token.ThrowIfCancellationRequested();
            dev.SpiTransfer(Header(0x81, a), []);
            WaitReady();
            host.Progress(a + chip.PageSize, Size);
        }
    }

    public void EraseRange(int addr, int length, bool progress = true) => throw new NotSupportedException();
    public void CheckPresent() { if (Status() is 0 or 0xFF) throw new ProgrammerException("ErrChipLost"); }
}
