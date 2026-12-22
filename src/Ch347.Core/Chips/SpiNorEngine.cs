using System.Diagnostics;
using Ch347.Core.Usb;

namespace Ch347.Core;

/// <summary>25-series SPI NOR flash.</summary>
public sealed class SpiNorEngine(ICh347Device dev, ChipDef chip, IOpHost host) : IChipEngine
{
    private const byte Wrsr = 0x01, PageProgram = 0x02, ReadData = 0x03, Wrdi = 0x04, Rdsr = 0x05, Wren = 0x06;
    private const byte Busy = 1, Wel = 2;
    private const byte QuadEnable = 2, Cmp = 0x40;      // status register 2

    private bool _in4Byte;
    private int _die = -1;
    private bool _wrote, _idKnown;

    public ChipDef Chip => chip;
    public int Size => chip.Size;
    public int ReadChunk => dev.MaxSpiRead;
    public int WriteChunk => chip.Flags.HasFlag(ChipFlags.AaiByte) || chip.Flags.HasFlag(ChipFlags.AaiWord) ? 1024 : chip.PageSize;
    public int EraseUnit => chip.EraseTypes.Count > 0 ? chip.EraseTypes[0].Size : 4096;

    /// <summary>The chip said itself how much each erase command erases (SFDP). Without that, nothing is certain: some 25FL parts
    /// ignore the 4 KB command, or erase 64 KB with it, and the command for 64 KB erases 32 or 256 KB in others.</summary>
    public bool EraseSizeKnown => chip.EraseTypes.Count > 0;

    private bool Opcodes4 => chip.Flags.HasFlag(ChipFlags.Opcodes4Byte);
    private bool FourByte => Opcodes4 || chip.Flags.HasFlag(ChipFlags.Enter4Byte) || chip.DieSize > 16 << 20;

    // ---- static helpers used before a chip is known ----

    public static byte[] ReadId(ICh347Device dev)
    {
        dev.SpiTransfer([0xAB], []);            // wake up from deep power-down; ignored otherwise
        var id = new byte[3];
        dev.SpiTransfer([0x9F], id);
        return id;
    }

    /// <summary>The 0x9F answer first, then what older chips give to 0x90 (SST) and 0x15 (Atmel AT25F), if 0x9F gave nothing.</summary>
    public static List<byte[]> ReadAllIds(ICh347Device dev)
    {
        var res = new List<byte[]> { ReadId(dev) };
        if (!IsNoChip(res[0])) return res;
        byte[] a = new byte[2], b = new byte[2];
        dev.SpiTransfer([0x90, 0, 0, 0], a);
        dev.SpiTransfer([0x15], b);
        if (!IsNoChip(a)) res.Add(a);
        if (!IsNoChip(b)) res.Add(b);
        return res;
    }

    private bool IsMine(byte[] id) => chip.Id.Length >= 4 && Convert.ToHexString(id).StartsWith(chip.Id[..Math.Min(id.Length * 2, chip.Id.Length)]);

    /// <summary>True while a chip erases or writes by itself.</summary>
    public static bool IsBusy(ICh347Device dev)
    {
        Span<byte> s = stackalloc byte[1];
        dev.SpiTransfer([Rdsr], s);
        return s[0] != 0xFF && (s[0] & Busy) != 0;
    }

    public static bool IsNoChip(ReadOnlySpan<byte> id) => id.IndexOfAnyExcept((byte)0) < 0 || id.IndexOfAnyExcept((byte)0xFF) < 0;

    public static Sfdp? ReadSfdp(ICh347Device dev) => Sfdp.Read((addr, len) =>
    {
        var b = new byte[len];
        dev.SpiTransfer([0x5A, (byte)(addr >> 16), (byte)(addr >> 8), (byte)addr, 0], b);
        return b;
    });

    /// <summary>64-bit factory number of Winbond, GigaDevice and similar chips.</summary>
    public static byte[]? ReadUniqueId(ICh347Device dev)
    {
        var b = new byte[8];
        dev.SpiTransfer([0x4B, 0, 0, 0, 0], b);
        return IsNoChip(b) ? null : b;
    }

    public byte ReadStatus(byte cmd = Rdsr)
    {
        Span<byte> s = stackalloc byte[1];
        dev.SpiTransfer([cmd], s);
        return s[0];
    }

    // ---- session ----

    public void Begin(bool modify)
    {
        var ids = ReadAllIds(dev);
        _idKnown = ids.Any(IsMine);
        if (!_idKnown)
        {
            // Old chips (2-byte ID) answer to various commands, so for those it's no proof of a wrong chip.
            bool strict = host.StrictId && chip.Id.Length >= 6;
            if (IsNoChip(ids[0]))
            {
                if (strict) throw new ProgrammerException("ErrNoChip");
                host.Log(LogLevel.Warning, "LogIdUnknown");
            }
            else
            {
                if (strict) throw new ProgrammerException("ErrWrongChip", Convert.ToHexString(ids[0]), chip.Name, chip.Id);
                host.Log(LogLevel.Warning, "LogIdDiffers", Convert.ToHexString(ids[0]), chip.Name, chip.Id.Length == 0 ? "?" : chip.Id);
            }
        }
        SelectDie(0);
        WaitReady(5000);
        if (modify) Unlock();
        if (FourByte && !Opcodes4) Set4ByteMode(true);
    }

    private void Set4ByteMode(bool on)
    {
        for (int d = 0; d < Math.Max(1, chip.Size / chip.DieSize); d++)
        {
            SelectDie(d);
            WriteEnable(false);                     // Micron needs WREN first, the others don't mind
            dev.SpiTransfer([on ? (byte)0xB7 : (byte)0xE9], []);
            dev.SpiTransfer([Wrdi], []);
        }
        _in4Byte = on;
    }

    public void End()
    {
        // The original program left big chips in 4-byte mode. Until the power is cut, a board can't boot from that.
        try
        {
            if (_in4Byte) Set4ByteMode(false);
            SelectDie(0);
            dev.SpiTransfer([Wrdi], []);
        }
        catch (ProgrammerException) { }
    }

    private void SelectDie(int n)
    {
        if (chip.DieSize == chip.Size || n == _die) return;
        dev.SpiTransfer([0xC2, (byte)n], []);
        _die = n;
    }

    private int Local(int addr)
    {
        if (chip.DieSize == chip.Size) return addr;
        SelectDie(addr / chip.DieSize);
        return addr % chip.DieSize;
    }

    private byte[] Cmd(byte op, int addr, ReadOnlySpan<byte> data = default)
    {
        int n = FourByte ? 5 : 4;
        var b = new byte[n + data.Length];
        b[0] = op;
        for (int i = 1; i < n; i++) b[i] = (byte)(addr >> 8 * (n - 1 - i));
        data.CopyTo(b.AsSpan(n));
        return b;
    }

    private void WriteEnable(bool check)
    {
        dev.SpiTransfer([Wren], []);
        if (!check) return;
        var s = ReadStatus();
        if ((s & Wel) == 0 || s == 0xFF) { CheckPresent(); throw new ProgrammerException("ErrWriteEnable"); }
    }

    public void CheckPresent()
    {
        if (_idKnown && !ReadAllIds(dev).Any(IsMine)) throw new ProgrammerException("ErrChipLost");
    }

    private void WaitReady(int timeoutMs, Action<long>? tick = null)
    {
        var sw = Stopwatch.StartNew();
        int ff = 0;
        while (true)
        {
            var s = ReadStatus();
            if ((s & Busy) == 0) return;
            if (s == 0xFF && ++ff % 20 == 1) CheckFloating();   // nobody is driving the data line
            if (sw.ElapsedMilliseconds > timeoutMs) { CheckPresent(); throw new ProgrammerException("ErrTimeout", timeoutMs / 1000.0); }
            if (sw.ElapsedMilliseconds > 20) Thread.Sleep(sw.ElapsedMilliseconds > 2000 ? 50 : 1);
            tick?.Invoke(sw.ElapsedMilliseconds);
        }
    }

    private void CheckFloating()
    {
        // While busy a chip still answers RDSR; a chip that is gone reads 0xFF every time.
        for (int i = 0; i < 10; i++) { if (ReadStatus() != 0xFF) return; Thread.Sleep(5); }
        throw new ProgrammerException("ErrChipLost");
    }

    // ---- write protection ----

    /// <summary>Block-protect bits in status register 1.</summary>
    public static byte ProtectBits(string id) => id.Length < 2 ? (byte)0x1C : (byte)(id[..2] switch
    {
        "1F" => 0x0C,       // Atmel/Adesto: read-only summary of the sector protection
        "20" => 0x5C,       // Micron: BP3 is bit 6
        "C2" or "BF" or "9D" or "1C" or "01" => 0x3C,
        _ => 0x1C,
    });

    private void Unlock()
    {
        for (int d = 0; d < Math.Max(1, chip.Size / chip.DieSize); d++) { SelectDie(d); UnlockDie(); }
    }

    private void UnlockDie()
    {
        if (ReadStatus() == 0xFF) { CheckFloating(); return; }
        byte s1 = StableStatus(Rdsr) ?? throw new ProgrammerException("ErrReadsDiffer");
        byte mask = ProtectBits(chip.Id);
        byte? s2 = null;
        if (HasStatus2(chip.Id))
        {
            // An older type without this register leaves the line floating: usually FF.
            s2 = StableStatus(0x35);
            if (s2 == null && (s1 & mask) != 0) throw new ProgrammerException("ErrReadsDiffer");
            if (s2 == 0xFF) s2 = null;
        }
        // CMP turns the meaning of the protect bits round: none set = everything locked, all set = nothing locked.
        bool Locked(byte a, byte? b) => ((b ?? 0) & Cmp) != 0 ? (a & mask) != mask : (a & mask) != 0;
        if (!Locked(s1, s2)) return;

        byte want = chip.Id.StartsWith("1F") ? (byte)0 : (byte)(s1 & ~mask & ~(Busy | Wel));
        // Only quad-enable is kept. The lock bits of the security registers are one-time: writing 0 never changes them, but a 1 that came
        // from a bad contact would stay for ever. The same goes for SRP1, which can lock the registers themselves.
        string was = $"{s1:X2}" + (s2 is { } full && (full & Cmp) != 0 ? $" {full:X2}" : "");
        if (s2 is { } old2) s2 = (byte)(old2 & QuadEnable);
        // First the volatile way (0x50): nothing is stored in the chip, the old protection returns at the next power-up.
        // Older chips need the normal write enable.
        foreach (byte enable in new byte[] { 0x50, Wren })
        {
            dev.SpiTransfer([enable], []);
            dev.SpiTransfer(s2 is { } keep ? [Wrsr, want, keep] : [Wrsr, want], []);
            WaitReady(2000);
            if (!Locked(ReadStatus(), s2 == null ? null : ReadStatus(0x35)))
            {
                host.Log(LogLevel.Warning, enable == 0x50 ? "LogUnlockedTemp" : "LogUnlocked", was);
                return;
            }
        }
        throw new ProgrammerException("ErrProtected", $"{ReadStatus():X2}" + (s2 == null ? "" : $" {ReadStatus(0x35):X2}"));
    }

    /// <summary>For values that are written back to the chip: one bad reading must not get in there. Null: they differ.</summary>
    private byte? StableStatus(byte cmd)
    {
        int ignore = cmd == Rdsr ? Busy | Wel : 0;
        byte v = ReadStatus(cmd);
        for (int i = 0; i < 7; i++) if (((ReadStatus(cmd) ^ v) & ~ignore) != 0) return null;
        return v;
    }

    /// <summary>Families whose status register 2 is lost if only one byte is written; it holds the quad-enable bit.</summary>
    public static bool HasStatus2(string id) => id.Length >= 2 && id[..2] is "EF" or "C8" or "68" or "0B" or "85" or "5E" or "A1" or "BA" or "25" or "EB";

    // ---- security registers ----

    private byte[] SecurityCmd(byte op, int n, int at, ReadOnlySpan<byte> rest)
    {
        int a = n * 0x1000 + at;
        return _in4Byte ? [op, 0, (byte)(a >> 16), (byte)(a >> 8), (byte)a, .. rest] : [op, (byte)(a >> 16), (byte)(a >> 8), (byte)a, .. rest];
    }

    /// <summary>All 1024 bytes, whatever size the register has.</summary>
    private byte[] SecurityRaw(int n)
    {
        byte[] a = new byte[SecurityRegisters.MaxSize], b = new byte[a.Length];
        // In one go: past the end it begins again. Asked for a page that doesn't exist, a real W25Q128JV gives 00 or FF instead.
        dev.SpiTransfer(SecurityCmd(0x48, n, 0, [0]), a);
        dev.SpiTransfer(SecurityCmd(0x48, n, 0, [0]), b);
        return a.AsSpan().SequenceEqual(b) ? a : throw new ProgrammerException("ErrReadsDiffer");
    }

    public List<SecurityRegister> ReadSecurity()
    {
        byte s2 = StableStatus(0x35) ?? throw new ProgrammerException("ErrReadsDiffer");
        if (!SecurityRegisters.Possible(chip) || s2 == 0xFF) throw new ProgrammerException("SecNone", chip.Name);
        return [.. Enumerable.Range(1, SecurityRegisters.Count).Select(n =>
        {
            var d = SecurityRaw(n);
            int known = SecurityRegisters.KnownSize(chip), size = known > 0 ? known : SecurityRegisters.SizeOf(d);
            return new SecurityRegister(n, d[..size], (s2 >> 2 + n & 1) != 0, known > 0 || d.AsSpan().IndexOfAnyExcept((byte)0xFF) >= 0 ? size : SecurityRegisters.MaxSize);
        })];
    }

    /// <summary>Replaces one register. <paramref name="backup"/> gets the old contents before anything changes; when it throws, nothing does.</summary>
    public void WriteSecurity(int n, byte[] data, Action<byte[]>? backup)
    {
        var all = ReadSecurity();
        var old = all[n - 1];
        if (old.Locked) throw new ProgrammerException("SecLocked", n);
        if (data.Length > old.Max) throw new ProgrammerException("SecTooBig", old.Max);
        // Shorter data must not lose what is behind it: the erase takes all of it.
        var want = data.Length >= old.Data.Length ? data : [.. data, .. old.Data[data.Length..]];
        if (want.AsSpan().SequenceEqual(old.Data)) return;
        if (old.Data.AsSpan().IndexOfAnyExcept((byte)0xFF) >= 0) backup?.Invoke(old.Data);

        WriteEnable(true);
        dev.SpiTransfer(SecurityCmd(0x44, n, 0, []), []);
        WaitReady(5000);
        if (SecurityRaw(n).AsSpan(0, want.Length).IndexOfAnyExcept((byte)0xFF) >= 0) throw new ProgrammerException("ErrEraseFailed", $"{n * 0x1000:X}");
        for (int o = 0; o < want.Length; o += 256)
        {
            var part = want.AsSpan(o, Math.Min(256, want.Length - o));
            if (part.IndexOfAnyExcept((byte)0xFF) < 0) continue;
            WriteEnable(true);
            dev.SpiTransfer(SecurityCmd(0x42, n, o, part), []);
            WaitReady(2000);
        }
        var now = SecurityRaw(n);
        int bad = now.AsSpan().CommonPrefixLength(want);
        if (bad < want.Length) throw new ProgrammerException("SecVerify", n, $"{bad:X}");
        // A chip with another layout could have changed the wrong one.
        foreach (var o in all) if (o.Number != n && !SecurityRaw(o.Number).AsSpan(0, o.Data.Length).SequenceEqual(o.Data)) throw new ProgrammerException("SecOther", n, o.Number);
    }

    // ---- data ----

    public void Read(int addr, Span<byte> dst)
    {
        while (dst.Length > 0)
        {
            int n = Math.Min(dst.Length, chip.DieSize - addr % chip.DieSize);
            dev.SpiTransfer(Cmd(Opcodes4 ? (byte)0x13 : ReadData, Local(addr)), dst[..n]);
            addr += n;
            dst = dst[n..];
        }
    }

    public void Write(int addr, ReadOnlySpan<byte> data)
    {
        if (chip.Flags.HasFlag(ChipFlags.AaiWord)) { WriteAaiWord(addr, data); return; }
        if (chip.Flags.HasFlag(ChipFlags.AaiByte)) { WriteBytes(addr, data); return; }
        int a = Local(addr);
        WriteEnable(!_wrote || (addr & 0xFFFF) == 0);   // now and then make sure the chip still listens
        _wrote = true;
        dev.SpiTransfer(Cmd(Opcodes4 ? (byte)0x12 : PageProgram, a, data), []);
        WaitReady(1000);
    }

    private void WriteBytes(int addr, ReadOnlySpan<byte> data)
    {
        // One plain byte-program per byte. The original sent two bytes with the one-byte AAI command, which corrupts data.
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] == 0xFF) continue;
            WriteEnable(false);
            dev.SpiTransfer(Cmd(PageProgram, addr + i, data.Slice(i, 1)), []);
            WaitReady(100);
        }
    }

    private void WriteAaiWord(int addr, ReadOnlySpan<byte> data)
    {
        if ((addr & 1) != 0) { WriteBytes(addr, data[..1]); addr++; data = data[1..]; }
        int even = data.Length & ~1;
        if (even > 0)
        {
            WriteEnable(false);
            dev.SpiTransfer(Cmd(0xAD, addr, data[..2]), []);
            WaitReady(100);
            for (int i = 2; i < even; i += 2)
            {
                dev.SpiTransfer([0xAD, data[i], data[i + 1]], []);
                WaitReady(100);
            }
            dev.SpiTransfer([Wrdi], []);
        }
        if (even < data.Length) WriteBytes(addr + even, data[even..]);
    }

    // ---- erase ----

    public void EraseAll()
    {
        int dies = Math.Max(1, chip.Size / chip.DieSize);
        // The original gave up after a fixed time. Allow for a slow, worn chip: 60 s plus 30 s per MB.
        int limit = Math.Max(chip.EraseTimeMs, 60_000 + (int)Math.Min(30_000L * chip.DieSize / (1 << 20), 3_600_000));
        int expected = Math.Max(1000, chip.DieSize / 1024 * 4);  // typical; only for the progress bar
        for (int d = 0; d < dies; d++)
        {
            SelectDie(d);
            WriteEnable(true);
            dev.SpiTransfer([chip.Flags.HasFlag(ChipFlags.ChipEraseC7) ? (byte)0xC7 : (byte)0x60], []);
            if ((ReadStatus() & (Busy | Wel)) == Wel)
            {
                // Not accepted. Large Micron parts only know block erase.
                dev.SpiTransfer([Wrdi], []);
                host.Log(LogLevel.Info, "LogBlockErase");
                EraseRange(d * chip.DieSize, chip.DieSize);
                continue;
            }
            int done = d;
            try
            {
                WaitReady(limit, ms =>
                {
                    host.Progress((long)(1000 * (done + 1 - Math.Exp(-(double)ms / expected * 2))), 1000L * dies);
                    host.Token.ThrowIfCancellationRequested();
                });
            }
            catch (OperationCanceledException)
            {
                host.Log(LogLevel.Warning, "LogEraseContinues");
                throw;
            }
        }
        host.Progress(1, 1);
    }

    /// <summary>One erase command: 20h (4 KB) or D8h (usually 64 KB).</summary>
    public void EraseOnce(int addr, bool large)
    {
        int a = Local(addr);
        WriteEnable(true);
        dev.SpiTransfer(Cmd(large ? Opcodes4 ? (byte)0xDC : (byte)0xD8 : Opcodes4 ? (byte)0x21 : (byte)0x20, a), []);
        WaitReady(10_000);
    }

    public void EraseRange(int addr, int length, bool progress = true)
    {
        var types = chip.EraseTypes.Count > 0 ? chip.EraseTypes : [(4096, (byte)0x20), (65536, (byte)0xD8)];
        int end = addr + length, start = addr;
        while (addr < end)
        {
            host.Token.ThrowIfCancellationRequested();
            var t = types.Where(x => addr % x.Size == 0 && addr + x.Size <= end).DefaultIfEmpty(types[0]).Last();
            byte op = Opcodes4 ? t.Opcode switch { 0x20 => (byte)0x21, 0x52 => (byte)0x5C, 0xD8 => (byte)0xDC, var o => o } : t.Opcode;
            int a = Local(addr);
            WriteEnable(true);
            dev.SpiTransfer(Cmd(op, a), []);
            WaitReady(10_000);
            addr += t.Size;
            if (progress) host.Progress(addr - start, length);
        }
    }
}
