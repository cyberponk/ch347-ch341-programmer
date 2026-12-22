using System.Diagnostics;
using Ch347.Core.Usb;

namespace Ch347.Core;

/// <summary>SPI NAND flash with its own error correction: 2 KB pages, 64 pages per block.
/// Only the data area is read and written, without the spare bytes. Address = block × 128 KB + offset, also when there are bad
/// blocks before it; bad blocks are left alone and reported.</summary>
public sealed class SpiNandEngine(ICh347Device dev, ChipDef chip, IOpHost host) : IChipEngine
{
    private const byte Protection = 0xA0, Config = 0xB0, StatusReg = 0xC0;
    private const byte Busy = 1, EraseFail = 4, ProgramFail = 8, EccOn = 0x10;
    public const int PagesPerBlock = 64;

    private readonly Dictionary<int, bool> _bad = [];
    private byte? _oldConfig;
    private int _eccBad;

    private int Page => chip.PageSize;
    private int Block => chip.PageSize * PagesPerBlock;
    public int Size => chip.Size;
    public int ReadChunk => Page;
    public int WriteChunk => Page;
    public int EraseUnit => Block;
    public bool RewriteNeedsErase => true;

    /// <summary>NAND chips send their ID after one more byte than NOR flash.</summary>
    public static byte[] ReadId(ICh347Device dev)
    {
        var id = new byte[3];
        dev.SpiTransfer([0x9F, 0], id);
        return id;
    }

    /// <summary>A few GigaDevice types answer at once, like NOR flash.</summary>
    private static IEnumerable<byte[]> ReadIds(ICh347Device dev) => [ReadId(dev), SpiNorEngine.ReadId(dev)];

    public static (byte[] Id, IReadOnlyList<ChipDef> Hits) Find(ICh347Device dev, ChipDatabase db)
    {
        foreach (var id in ReadIds(dev))
            if (db.FindById(id, ChipKind.SpiNand) is { Count: > 0 } hits) return (id, hits);
        return ([], []);
    }

    private bool IsMine() => ReadIds(dev).Any(id => Convert.ToHexString(id).StartsWith(chip.Id));

    private byte Get(byte reg)
    {
        Span<byte> s = stackalloc byte[1];
        dev.SpiTransfer([0x0F, reg], s);
        return s[0];
    }

    private void Set(byte reg, byte v) => dev.SpiTransfer([0x1F, reg, v], []);

    public void Begin(bool modify)
    {
        if (!IsMine())
        {
            var id = ReadId(dev);
            if (SpiNorEngine.IsNoChip(id)) throw new ProgrammerException("ErrNoChip");
            if (host.StrictId) throw new ProgrammerException("ErrWrongChip", Convert.ToHexString(id), chip.Name, chip.Id);
            host.Log(LogLevel.Warning, "LogIdDiffers", Convert.ToHexString(id), chip.Name, chip.Id);
        }
        WaitReady();
        // Error correction on; Winbond also needs "buffer read" (bit 3). Bits 5 to 7 can lock parts of the chip for ever: always 0.
        byte old = Get(Config), want = (byte)(old & 0x1F | EccOn | (chip.Id.StartsWith("EF") ? 8 : 0));
        if (old != want) { _oldConfig = (byte)(old & 0x1F); Set(Config, want); }
        if ((Get(Config) & EccOn) == 0) throw new ProgrammerException("ErrNandEcc");
        if (!modify) return;
        byte p = Get(Protection);
        if (p == 0) return;
        Set(Protection, 0);          // all chips start up locked; this lasts until power-down
        if ((Get(Protection) & 0x78) != 0) throw new ProgrammerException("ErrProtected", $"{Get(Protection):X2}");
    }

    public void End()
    {
        try
        {
            dev.SpiTransfer([0x04], []);
            if (_oldConfig is { } c) Set(Config, c);
        }
        catch (ProgrammerException) { }
        if (_eccBad > 0) host.Log(LogLevel.Warning, "LogNandEccSum", _eccBad);
    }

    private byte WaitReady()
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            byte s = Get(StatusReg);
            if ((s & Busy) == 0) return s;
            if (sw.ElapsedMilliseconds > 1000) { CheckPresent(); throw new ProgrammerException("ErrTimeout", 1); }
        }
    }

    private static byte[] Row(byte op, int page) => [op, (byte)(page >> 16), (byte)(page >> 8), (byte)page];

    private byte LoadPage(int page)
    {
        dev.SpiTransfer(Row(0x13, page), []);
        return WaitReady();
    }

    private void FromCache(int column, Span<byte> dst) => dev.SpiTransfer([0x03, (byte)(column >> 8), (byte)column, 0], dst);

    /// <summary>The maker marks a bad block in the first spare byte of its first page.</summary>
    public bool IsBad(int addr)
    {
        int b = addr / Block;
        if (_bad.TryGetValue(b, out var bad)) return bad;
        Span<byte> mark = stackalloc byte[1];
        LoadPage(b * PagesPerBlock);
        FromCache(Page, mark);
        _bad[b] = bad = mark[0] != 0xFF;
        if (bad) { CheckPresent(); host.Log(LogLevel.Warning, "LogBadBlock", $"{b * Block:X}"); }
        return bad;
    }

    public void Read(int addr, Span<byte> dst)
    {
        while (dst.Length > 0)
        {
            int col = addr % Page, n = Math.Min(dst.Length, Page - col);
            byte s = LoadPage(addr / Page);
            // 2 means "could not be corrected" with every maker; the other values differ but are all readable.
            bool lost = (s >> 4 & 3) == 2;
            FromCache(col, dst[..n]);
            if (lost && !IsBad(addr) && _eccBad++ < 5) host.Log(LogLevel.Warning, "LogNandEcc", $"{addr - col:X}");
            addr += n;
            dst = dst[n..];
        }
    }

    public void Write(int addr, ReadOnlySpan<byte> data)
    {
        if (IsBad(addr)) return;
        int col = addr % Page;
        dev.SpiTransfer([0x06], []);
        dev.SpiTransfer([0x02, (byte)(col >> 8), (byte)col, .. data], []);
        dev.SpiTransfer(Row(0x10, addr / Page), []);
        if ((WaitReady() & ProgramFail) != 0) throw new ProgrammerException("ErrVerifyAt", $"{addr:X}");
    }

    public void EraseAll() => EraseRange(0, Size);

    public void EraseRange(int addr, int length, bool progress = true)
    {
        for (int o = 0; o < length; o += Block)
        {
            host.Token.ThrowIfCancellationRequested();
            if (!IsBad(addr + o))       // erasing it would also erase the mark
            {
                dev.SpiTransfer([0x06], []);
                dev.SpiTransfer(Row(0xD8, (addr + o) / Page), []);
                if ((WaitReady() & EraseFail) != 0) throw new ProgrammerException("ErrEraseFailed", $"{addr + o:X}");
            }
            if (progress) host.Progress(o + Block, length);
        }
    }

    public void CheckPresent() { if (host.StrictId && !IsMine()) throw new ProgrammerException("ErrChipLost"); }
}
