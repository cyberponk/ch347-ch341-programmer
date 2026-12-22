using System.Diagnostics;
using Ch347.Core.Usb;

namespace Ch347.Core;

public sealed record AutoOptions(bool IdCheck, bool Erase, bool BlankCheck, bool Write, bool Verify)
{
    public static readonly AutoOptions Default = new(true, true, false, true, true);
}

public sealed record DetectResult(byte[] Id, IReadOnlyList<ChipDef> Matches, Sfdp? Sfdp, byte[]? UniqueId);
public sealed record Difference(int Address, byte Expected, byte Actual);
public sealed record CompareResult(long Count, IReadOnlyList<Difference> First);

/// <summary>The operations behind the buttons. Runs on a worker thread; one operation at a time.</summary>
public sealed class Programmer(ICh347Device dev, IOpHost host)
{
    public int SpiClock { get; set; } = 2;

    private IChipEngine Engine(ChipDef chip)
    {
        if (chip.Kind == ChipKind.I2cEeprom24) return new I2cEepromEngine(dev, chip, host);
        dev.SpiConfigure(chip.Kind == ChipKind.SpiEeprom95 ? SpiEepromEngine.SpiClock : SpiClock);
        return chip.Kind switch
        {
            ChipKind.SpiEeprom95 => new SpiEepromEngine(dev, chip, host),
            ChipKind.SpiNand => new SpiNandEngine(dev, chip, host),
            ChipKind.DataFlash45 => new DataFlashEngine(dev, chip, host),
            _ => new SpiNorEngine(dev, chip, host),
        };
    }

    private T Session<T>(ChipDef chip, bool modify, Func<IChipEngine, T> work)
    {
        bool led = false;
        var e = Engine(chip);
        try
        {
            dev.SetLed(true); led = true;
            e.Begin(modify);
            return work(e);
        }
        finally
        {
            e.End();
            if (led) try { dev.SetLed(false); } catch (ProgrammerException) { }
        }
    }

    /// <summary>Set by <see cref="Detect"/>: there is no ID, but the chip behaves like a 25/95 EEPROM.</summary>
    public bool SpiEepromAnswers { get; private set; }

    /// <summary>Reads the ID (read only). Returns null when nothing answers.</summary>
    public DetectResult? Detect(ChipDatabase db)
    {
        SpiEepromAnswers = false;
        dev.SpiConfigure(SpiClock);
        dev.SetLed(true);
        try
        {
            var id = SpiNorEngine.ReadId(dev);
            if (SpiNorEngine.IsNoChip(id))
            {
                foreach (var old in SpiNorEngine.ReadAllIds(dev).Skip(1))
                    if (db.FindById(old) is { Count: > 0 } m) return new DetectResult(old, m, null, null);
                if (SpiNandEngine.Find(dev, db) is { Hits.Count: > 0 } n) return new DetectResult(n.Id, n.Hits, null, null);
                dev.SpiConfigure(Math.Max(SpiClock, SpiEepromEngine.SpiClock));
                SpiEepromAnswers = SpiEepromEngine.Answers(dev);
                return null;
            }
            // No maker has code 00 or FF: that is the line at rest before a NAND chip sends its ID.
            if ((id[0] is 0 or 0xFF || db.FindById(id).Count == 0) && SpiNandEngine.Find(dev, db) is { Hits.Count: > 0 } nand)
                return new DetectResult(nand.Id, nand.Hits, null, null);
            // A bad contact gives a different answer each time.
            for (int i = 0; i < 4; i++)
                if (!SpiNorEngine.ReadId(dev).AsSpan().SequenceEqual(id)) throw new ProgrammerException("ErrUnstableId");
            var sfdp = SpiNorEngine.ReadSfdp(dev);
            var hits = db.FindById(id).Select(c => c.Kind == ChipKind.SpiFlash25 ? WithSfdp(c, sfdp) : c).ToList();
            if (hits.Any(c => c.Kind == ChipKind.DataFlash45))
            {
                // Each type is listed with both page sizes; the chip knows which one it is set to.
                var st = new byte[1];
                dev.SpiTransfer([0xD7], st);
                hits = hits.Where(c => (c.PageSize % 256 == 0) == ((st[0] & 1) != 0)).ToList();
            }
            var uid = id[0] is 0xEF or 0xC8 or 0x68 or 0x0B or 0x85 ? SpiNorEngine.ReadUniqueId(dev) : null;
            return new DetectResult(id, hits, sfdp, uid);
        }
        finally { dev.SetLed(false); }
    }

    /// <summary>3.3 V destroys a 1.8 V chip, so this first looks at 1.8 V what is in the socket. Throws, and stays at 1.8 V, when that is
    /// a 1.8 V chip or <paramref name="chip"/> is one. Many 3.3 V chips don't answer at 1.8 V: no answer is no objection.</summary>
    public void RaiseVoltage(ChipDatabase db, ChipDef? chip = null)
    {
        if (dev.FixedMv != null) { dev.SetVoltage(3300); return; }
        if (chip?.Kind == ChipKind.I2cEeprom24) chip = null;        // the other socket
        dev.SpiConfigure(Math.Max(SpiClock, 3));
        // A chip that is still erasing needs the voltage it has.
        for (var sw = Stopwatch.StartNew(); SpiNorEngine.IsBusy(dev); Thread.Sleep(50))
        {
            host.Token.ThrowIfCancellationRequested();
            if (sw.ElapsedMilliseconds > 5000) throw new ProgrammerException("ErrTimeout", 5);
        }
        dev.SetVoltage(1800);
        if (chip?.SocketMv == 1800) throw new ProgrammerException("VoltageRaiseStop", chip.Name);
        Thread.Sleep(20);
        DetectResult? d = null;
        try { d = Detect(db); } catch (ProgrammerException e) when (e.Key == "ErrUnstableId") { }
        // Some IDs are shared by 1.8 and 3.3 V types. Then only the user can tell, by naming the chip.
        if (d?.Matches.FirstOrDefault(m => m.SocketMv == 1800) is { } low && (chip == null || d.Matches.All(m => m.SocketMv == 1800)))
            throw d.Matches.FirstOrDefault(m => m.SocketMv != 1800) is { } high
                ? new ProgrammerException("VoltageRaiseShared", low.Name, high.Name) : new ProgrammerException("VoltageRaiseStop", low.Name);
        dev.SetVoltage(3300);
        Thread.Sleep(20);
    }

    public List<SecurityRegister> ReadSecurity(ChipDef chip) => !SecurityRegisters.Possible(chip) ? throw new ProgrammerException("SecNone", chip.Name)
        : Session(chip, false, e => ((SpiNorEngine)e).ReadSecurity());

    public void WriteSecurity(ChipDef chip, int number, byte[] data, Action<byte[]>? backup)
    {
        if (!SecurityRegisters.Possible(chip)) throw new ProgrammerException("SecNone", chip.Name);
        Session(chip, false, e => { ((SpiNorEngine)e).WriteSecurity(number, data, backup); return 0; });
    }

    /// <summary>For a report: what the chip says about itself. Only reads, and leaves out its contents and its unique number.</summary>
    public List<string> Facts(ChipDef chip)
    {
        var l = new List<string>();
        if (chip.Kind == ChipKind.I2cEeprom24) return l;
        dev.SpiConfigure(chip.Kind == ChipKind.SpiEeprom95 ? SpiEepromEngine.SpiClock : SpiClock);
        l.Add("ID read: " + Convert.ToHexString(SpiNorEngine.ReadId(dev)));
        if (chip.Kind == ChipKind.SpiFlash25)
        {
            var b = new byte[256];
            dev.SpiTransfer([0x5A, 0, 0, 0, 0], b);
            if (b.AsSpan().StartsWith("SFDP"u8)) l.Add("SFDP: " + Convert.ToHexString(b.AsSpan().TrimEnd((byte)0xFF)));
        }
        foreach (var s in ChipStatus.Read(dev, chip)) if (s.Key == "StReg") l.Add($"Status {s.Args[0]}: {s.Args[1]}");
        return l;
    }

    /// <summary>The sector-erase commands come from the chip itself when it can tell.</summary>
    private static ChipDef WithSfdp(ChipDef c, Sfdp? s) =>
        s == null || s.EraseTypes.Count == 0 || s.Size != c.Size ? c : c with { EraseTypes = s.EraseTypes };

    /// <summary>A usable definition for a chip that isn't in the list but describes itself.</summary>
    public static ChipDef? FromSfdp(byte[] id, Sfdp? s, int voltageMv)
    {
        if (s == null) return null;
        var hex = Convert.ToHexString(id);
        return new ChipDef(ChipKind.SpiFlash25, "SFDP", "ID " + hex, hex, s.Size, s.PageSize, voltageMv,
            (s.Size > 16 << 20 ? ChipFlags.Enter4Byte : 0) | ChipFlags.ChipEraseC7, 0, 0) { EraseTypes = s.EraseTypes, IsCustom = true };
    }

    public byte[] Read(ChipDef chip, int start, int length) => Session(chip, false, e =>
    {
        CheckRange(chip, start, length);
        return ReadCore(e, start, length, 0, length);
    });

    private byte[] ReadCore(IChipEngine e, int start, int length, long doneBefore, long total)
    {
        var buf = new byte[length];
        for (int o = 0; o < length; o += e.ReadChunk)
        {
            host.Token.ThrowIfCancellationRequested();
            int n = Math.Min(e.ReadChunk, length - o);
            e.Read(start + o, buf.AsSpan(o, n));
            host.Progress(doneBefore + o + n, total);
        }
        e.CheckPresent();
        return buf;
    }

    /// <summary>Reads the whole chip again and again until <paramref name="same"/> readings are identical, whatever goes wrong in between.
    /// Only a lost USB connection, a click on Stop or <paramref name="max"/> readings end it earlier.</summary>
    public byte[] ReadUntilSame(ChipDef chip, int same = 3, int max = int.MaxValue)
    {
        var seen = new Dictionary<string, int>();
        for (int n = 1; ; n++)
        {
            host.Token.ThrowIfCancellationRequested();
            host.Log(LogLevel.Info, "LogReadTry", n);
            host.Progress(0, chip.Size);
            byte[] d;
            try { d = Read(chip, 0, chip.Size); }
            catch (ProgrammerException e) when (e.Key != "ErrUsbGone" && n < max)
            {
                host.Log(LogLevel.Warning, "LogReadRetry", e.Localized);
                if (host.Token.WaitHandle.WaitOne(1000)) throw new OperationCanceledException();
                continue;
            }
            var key = Checksums.Sha256(d);
            int count = seen[key] = seen.GetValueOrDefault(key) + 1;
            host.Log(count == 1 && seen.Count > 1 ? LogLevel.Warning : LogLevel.Info,
                count == 1 && seen.Count > 1 ? "LogReadDiffers" : "LogReadSame", Checksums.Crc32(d), count, same);
            if (count >= same) return d;
            if (n >= max) throw new ProgrammerException("ErrReadsDiffer");
        }
    }

    /// <summary>Address of the first byte that isn't FF, or null when blank.</summary>
    public int? BlankCheck(ChipDef chip) => Session(chip, false, BlankCore);

    private int? BlankCore(IChipEngine e)
    {
        var buf = new byte[e.ReadChunk];
        for (int a = 0; a < e.Size; a += buf.Length)
        {
            host.Token.ThrowIfCancellationRequested();
            var s = buf.AsSpan(0, Math.Min(buf.Length, e.Size - a));
            e.Read(a, s);
            int i = s.IndexOfAnyExcept((byte)0xFF);
            if (i >= 0 && !e.IsBad(a)) return a + i;
            host.Progress(a + s.Length, e.Size);
        }
        e.CheckPresent();
        return null;
    }

    public void Erase(ChipDef chip) => Session(chip, true, e =>
    {
        e.EraseAll();
        var buf = new byte[Math.Min(e.ReadChunk, e.Size)];
        foreach (int a in new[] { 0, Math.Min(e.Size / 2, e.Size - buf.Length), e.Size - buf.Length })
        {
            e.Read(a, buf);
            if (buf.AsSpan().IndexOfAnyExcept((byte)0xFF) is >= 0 and var i && !e.IsBad(a)) throw new ProgrammerException("ErrEraseFailed", $"{a + i:X}");
        }
        return 0;
    });

    /// <summary>Erases the blocks that hold this range (whole blocks, so possibly a little more).</summary>
    public void EraseRange(ChipDef chip, int start, int length) => Session(chip, true, e =>
    {
        CheckRange(chip, start, length);
        if (e.EraseUnit == 0)
        {
            var ff = new byte[length];
            ff.AsSpan().Fill(0xFF);
            WriteCore(e, start, ff, true);
            return 0;
        }
        var (a, len) = AlignRange(chip.Size, e.EraseUnit, start, length);
        if (e is SpiNorEngine { EraseSizeKnown: false } nor)
        {
            // Only 256 KB blocks that go completely are erased directly; at both ends the neighbours are looked after.
            const int big = 256 << 10;
            int b0 = (int)Math.Min(((long)a + big - 1) / big * big, chip.Size), b1 = Math.Max(b0, (a + len) / big * big);
            void Clear(int from, int to)
            {
                if (to <= from) return;
                var ff = new byte[to - from];
                ff.AsSpan().Fill(0xFF);
                SmartGuarded(nor, from, ff);
            }
            Clear(a, Math.Min(b0, a + len));
            for (int b = b0; b < b1; b += big)
            {
                host.Token.ThrowIfCancellationRequested();
                EraseLarge(nor, b, big);
                host.Progress(b + big - b0, b1 - b0);
            }
            Clear(Math.Max(b1, a), a + len);
        }
        else e.EraseRange(a, len);
        // A chip that doesn't know the command simply ignores it, so look.
        var after = ReadCore(e, a, len, 0, len);
        for (int o = 0; o < len; o += e.EraseUnit)
            if (after.AsSpan(o, Math.Min(e.EraseUnit, len - o)).IndexOfAnyExcept((byte)0xFF) is >= 0 and var i && !e.IsBad(a + o)) throw new ProgrammerException("ErrEraseFailed", $"{a + o + i:X}");
        return 0;
    });

    public static (int Start, int Length) AlignRange(int size, int unit, int start, int length)
    {
        int a = start / unit * unit, end = (int)Math.Min(size, ((long)start + length + unit - 1) / unit * unit);
        return (a, end - a);
    }

    private static void CheckRange(ChipDef chip, int start, int length)
    {
        if (start < 0 || length <= 0 || (long)start + length > chip.Size) throw new ProgrammerException("ErrRange", chip.SizeText);
    }

    public void Write(ChipDef chip, int start, byte[] data) => Session(chip, true, e =>
    {
        CheckRange(chip, start, data.Length);
        WriteCore(e, start, data, false);
        return 0;
    });

    private void WriteCore(IChipEngine e, int start, byte[] data, bool writeFf)
    {
        int o = 0;
        while (o < data.Length)
        {
            host.Token.ThrowIfCancellationRequested();
            int addr = start + o, n = Math.Min(data.Length - o, e.WriteChunk - addr % e.WriteChunk);
            var s = data.AsSpan(o, n);
            // Erased flash already reads FF: skipping those pages saves time and wear. An EEPROM must be written.
            if (writeFf || e.EraseUnit == 0 || s.IndexOfAnyExcept((byte)0xFF) >= 0) e.Write(addr, s);
            o += n;
            host.Progress(o, data.Length);
        }
    }

    public CompareResult Verify(ChipDef chip, int start, byte[] data) => Session(chip, false, e =>
    {
        CheckRange(chip, start, data.Length);
        return VerifyCore(e, start, data);
    });

    private CompareResult VerifyCore(IChipEngine e, int start, byte[] data)
    {
        var buf = new byte[e.ReadChunk];
        var first = new List<Difference>();
        long count = 0;
        for (int o = 0, n; o < data.Length; o += n)
        {
            host.Token.ThrowIfCancellationRequested();
            n = Math.Min(buf.Length - (start + o) % buf.Length, data.Length - o);    // never across two blocks: one of them may be bad
            e.Read(start + o, buf.AsSpan(0, n));
            if (!buf.AsSpan(0, n).SequenceEqual(data.AsSpan(o, n)) && !e.IsBad(start + o))
                for (int i = 0; i < n; i++)
                    if (buf[i] != data[o + i])
                    {
                        count++;
                        if (first.Count < 4096) first.Add(new Difference(start + o + i, data[o + i], buf[i]));
                    }
            host.Progress(o + n, data.Length);
        }
        e.CheckPresent();
        return new CompareResult(count, first);
    }

    /// <summary>
    /// Rewrites only the blocks that differ from <paramref name="data"/>; everything else in the chip stays.
    /// Returns (blocks changed, blocks compared).
    /// </summary>
    public (int Changed, int Total) SmartWrite(ChipDef chip, int start, byte[] data) => Session(chip, true, e =>
    {
        CheckRange(chip, start, data.Length);
        return SmartCore(e, start, data);
    });

    private (int Changed, int Total) SmartCore(IChipEngine e, int start, byte[] data) =>
        e is SpiNorEngine { EraseSizeKnown: false } nor ? SmartGuarded(nor, start, data) : SmartKnown(e, start, data);

    private static byte[] ReadBlock(IChipEngine e, int a, int n)
    {
        var b = new byte[n];
        for (int o = 0; o < n; o += e.ReadChunk) e.Read(a + o, b.AsSpan(o, Math.Min(e.ReadChunk, n - o)));
        return b;
    }

    /// <summary>What the block has to hold: its old contents with the new data in place.</summary>
    private static byte[] Wanted(byte[] old, int a, int start, byte[] data)
    {
        var want = (byte[])old.Clone();
        int from = Math.Max(a, start), to = (int)Math.Min(a + (long)old.Length, (long)start + data.Length);
        data.AsSpan(from - start, to - from).CopyTo(want.AsSpan(from - a));
        return want;
    }

    private static bool NeedsErase(IChipEngine e, ReadOnlySpan<byte> old, ReadOnlySpan<byte> want)
    {
        if (e.EraseUnit == 0) return false;
        if (e.RewriteNeedsErase) return old.IndexOfAnyExcept((byte)0xFF) >= 0;
        for (int i = 0; i < old.Length; i++) if ((old[i] & want[i]) != want[i]) return true;
        return false;
    }

    /// <summary>What was read goes back into the chip, so one wrong byte from a bad contact would become permanent. Read it again first.</summary>
    private static void MustReadTheSame(IChipEngine e, int a, byte[] old)
    {
        if (!ReadBlock(e, a, old.Length).AsSpan().SequenceEqual(old)) throw new ProgrammerException("ErrReadsDiffer");
    }

    /// <summary>Writes the pages that differ from what is there now, then checks the whole block.</summary>
    private static void FillBlock(IChipEngine e, int a, byte[] now, byte[] want)
    {
        for (int o = 0; o < want.Length; o += e.WriteChunk)
        {
            int n = Math.Min(e.WriteChunk, want.Length - o);
            if (!want.AsSpan(o, n).SequenceEqual(now.AsSpan(o, n))) e.Write(a + o, want.AsSpan(o, n));
        }
        int bad = ReadBlock(e, a, want.Length).AsSpan().CommonPrefixLength(want);
        if (bad < want.Length) throw new ProgrammerException("ErrVerifyAt", $"{a + bad:X}");
    }

    private static void MustBeBlank(ReadOnlySpan<byte> b, int a)
    {
        if (b.IndexOfAnyExcept((byte)0xFF) is >= 0 and var x) throw new ProgrammerException("ErrEraseFailed", $"{a + x:X}");
    }

    private (int Changed, int Total) SmartKnown(IChipEngine e, int start, byte[] data)
    {
        int unit = e.EraseUnit > 0 ? e.EraseUnit : e.WriteChunk;
        var (a0, len) = AlignRange(e.Size, unit, start, data.Length);
        int changed = 0, total = (len + unit - 1) / unit;
        for (int k = 0; k < total; k++)
        {
            host.Token.ThrowIfCancellationRequested();
            int a = a0 + k * unit;
            var old = ReadBlock(e, a, Math.Min(unit, e.Size - a));
            var want = Wanted(old, a, start, data);
            if (!want.AsSpan().SequenceEqual(old) && !e.IsBad(a))
            {
                MustReadTheSame(e, a, old);
                // Not stopped half-way through a block: that would lose the data around the change.
                if (NeedsErase(e, old, want))
                    Risky(a, old, () =>
                    {
                        e.EraseRange(a, unit, false);
                        var now = ReadBlock(e, a, old.Length);
                        MustBeBlank(now, a);
                        FillBlock(e, a, now, want);
                    });
                else FillBlock(e, a, old, want);
                changed++;
            }
            host.Progress(k + 1, total);
        }
        return (changed, total);
    }

    /// <summary>From here until the end of the work the only complete copy of this data is in memory.</summary>
    private void Risky(int address, byte[] old, Action work)
    {
        try { work(); }
        catch { host.Rescue(address, old); throw; }
    }

    /// <summary>For NOR flash that doesn't tell how much its commands erase. Looks at the surroundings before and after an erase, puts back
    /// whatever else disappeared, and goes on with larger blocks when the small ones turn out to be missing.</summary>
    private (int Changed, int Total) SmartGuarded(SpiNorEngine e, int start, byte[] data)
    {
        const int small = 4096, medium = 64 << 10, large = 256 << 10;
        var changed = new HashSet<int>();
        var proven = new HashSet<int>();                // places where an erase left the data around it alone
        int total = AlignRange(e.Size, small, start, data.Length) is var t ? (t.Length + small - 1) / small : 0;
        for (int unit = small; ;)
        {
            int bigger = 0;
            var (a0, len) = AlignRange(e.Size, unit, start, data.Length);
            for (int a = a0; a < a0 + len && bigger == 0; a += unit)
            {
                host.Token.ThrowIfCancellationRequested();
                int n = Math.Min(unit, a0 + len - a), at = a, u = unit;
                var old = ReadBlock(e, a, n);
                var want = Wanted(old, a, start, data);
                if (!want.AsSpan().SequenceEqual(old))
                {
                    MustReadTheSame(e, a, old);
                    if (!NeedsErase(e, old, want)) FillBlock(e, a, old, want);
                    else bigger = GuardedRewrite(at, u, old, want);
                    if (bigger >= 0) for (int o = 0; o < n; o += small)
                    {
                        int m = Math.Min(small, n - o);
                        if (!old.AsSpan(o, m).SequenceEqual(want.AsSpan(o, m))) changed.Add((a + o) / small);
                    }
                    bigger = Math.Abs(bigger);
                }
                host.Progress(a + n - a0, len);
            }
            if (bigger == 0) return (changed.Count, total);
            unit = bigger;
            proven.Clear();
        }

        // Returns 0 when all went as expected, the next block size when more was erased (all of it is back), or minus that size when nothing happened.
        int GuardedRewrite(int a, int unit, byte[] old, byte[] want)
        {
            int zone = unit == small ? medium : large, half = zone / 2, n = old.Length;
            bool sure = unit == large || proven.Contains(a / zone);
            int look = unit == small && proven.Count > 0 ? medium : large;
            int r0 = sure ? a : a / look * look, at = a - r0;
            var before = old;
            if (!sure)
            {
                // This copy may be needed to repair the chip, so it has to be right.
                before = ReadBlock(e, r0, Math.Min(look, e.Size - r0));
                if (!before.AsSpan(at, n).SequenceEqual(old)) throw new ProgrammerException("ErrReadsDiffer");
                MustReadTheSame(e, r0, before);
            }
            int result = 0;
            Risky(r0, before, () =>
            {
                if (unit == small) e.EraseOnce(a, false); else EraseLarge(e, a, n);
                var after = ReadBlock(e, r0, before.Length);
                bool lost = false, blank = after.AsSpan(at, n).IndexOfAnyExcept((byte)0xFF) < 0;
                for (int i = 0; i < before.Length; i++)
                {
                    if (i == at) { i += n - 1; continue; }
                    if (after[i] == before[i]) continue;
                    if (after[i] != 0xFF) throw new ProgrammerException("ErrReadsDiffer");
                    lost = true;
                }
                if (!blank)
                {
                    if (unit != small || lost || !after.AsSpan(at, n).SequenceEqual(old)) MustBeBlank(after.AsSpan(at, n), a);
                    host.Log(LogLevel.Info, "LogNoSmallErase");
                    result = -medium;
                    return;
                }
                var whole = (byte[])before.Clone();
                want.CopyTo(whole, at);
                if (lost)
                {
                    result = unit == small ? medium : large;
                    host.Log(LogLevel.Warning, "LogErasesMore", ChipDef.FormatSize(unit));
                    FillBlock(e, r0, after, whole);
                    return;
                }
                FillBlock(e, a, after[at..(at + n)], want);
                // Proof needs data that a larger erase would have taken along.
                int h0 = Math.Max(0, a / half * half - r0), h1 = Math.Min(before.Length, a / half * half - r0 + half);
                if (!sure && (after.AsSpan(h0, at - h0).IndexOfAnyExcept((byte)0xFF) >= 0 || at + n < h1 && after.AsSpan(at + n, h1 - at - n).IndexOfAnyExcept((byte)0xFF) >= 0)) proven.Add(a / zone);
            });
            return result;
        }
    }

    /// <summary>Uses the large erase command until all is blank, whatever size it has in this chip.</summary>
    private static void EraseLarge(SpiNorEngine e, int a, int length)
    {
        for (int o = 0, last = -1; o < length;)
        {
            int n = Math.Min(32 << 10, length - o);
            if (ReadBlock(e, a + o, n).AsSpan().IndexOfAnyExcept((byte)0xFF) is not (>= 0 and var x)) { o += n; continue; }
            if (o == last) throw new ProgrammerException("ErrEraseFailed", $"{a + o + x:X}");
            e.EraseOnce(a + o, true);
            last = o;
        }
    }

    /// <summary>Makes sure that the data can be written without an erase.</summary>
    private void CheckRoom(ChipDef chip, int start, byte[] data) => Session(chip, false, e =>
    {
        if (e.EraseUnit == 0) return 0;
        for (int o = 0, n; o < data.Length; o += n)
        {
            host.Token.ThrowIfCancellationRequested();
            n = Math.Min(e.ReadChunk - (start + o) % e.ReadChunk, data.Length - o);
            var want = data.AsSpan(o, n);
            if (want.IndexOfAnyExcept((byte)0xFF) >= 0)
            {
                var old = ReadBlock(e, start + o, n);
                if (NeedsErase(e, old, want) && !e.IsBad(start + o)) throw new ProgrammerException("ErrNotBlank", $"{start + o:X}");
            }
            host.Progress(o + n, data.Length);
        }
        e.CheckPresent();
        return 0;
    });

    /// <summary>The Auto button. Returns true when every step passed.</summary>
    public bool Auto(ChipDef chip, int start, byte[]? data, AutoOptions opt, Action<byte[]>? backup = null)
    {
        if ((opt.Write || opt.Verify) && (data == null || data.Length == 0)) throw new ProgrammerException("ErrNoData");
        if (data != null) CheckRange(chip, start, data.Length);
        bool Step(string key, Func<bool> f)
        {
            host.Token.ThrowIfCancellationRequested();
            host.Log(LogLevel.Info, key);
            var sw = Stopwatch.StartNew();
            bool ok = f();
            if (ok) host.Log(LogLevel.Success, key + "Ok", Seconds(sw));
            return ok;
        }
        if (opt.IdCheck && chip.Id.Length > 0)
        {
            // Every step checks the ID as well; this one runs even if nothing else is ticked.
            if (!Step("LogIdCheck", () => { Session(chip, false, _ => 0); return true; })) return false;
        }
        if (backup != null && !Step("LogBackup", () => { backup(ReadUntilSame(chip, 2, 5)); return true; })) return false;
        if (opt.Erase && !Step("LogErase", () => { Erase(chip); return true; })) return false;
        if (opt.BlankCheck && !Step("LogBlank", () =>
            {
                var a = BlankCheck(chip);
                if (a is { } x) host.Log(LogLevel.Error, "LogBlankNo", $"{x:X}");
                return a == null;
            })) return false;
        // Writing over other data gives a mixture of both and spoils what was there.
        if (opt.Write && !opt.Erase && !opt.BlankCheck && !Step("LogRoom", () => { CheckRoom(chip, start, data!); return true; })) return false;
        if (opt.Write && !Step("LogWrite", () => { Write(chip, start, data!); return true; })) return false;
        if (opt.Verify && !Step("LogVerify", () => ReportVerify(Verify(chip, start, data!)))) return false;
        return true;
    }

    /// <summary>Protection and status of the chip, read only.</summary>
    public List<StatusLine> Status(ChipDef chip)
    {
        Session(chip, false, _ => 0);       // the right chip, ready, and left as it was
        return ChipStatus.Read(dev, chip);
    }

    public CompareResult? LastVerify { get; private set; }

    public bool ReportVerify(CompareResult r)
    {
        LastVerify = r;
        if (r.Count == 0) return true;
        var d = r.First[0];
        host.Log(LogLevel.Error, "LogVerifyFail", r.Count, $"{d.Address:X}", $"{d.Expected:X2}", $"{d.Actual:X2}");
        return false;
    }

    public static string Seconds(Stopwatch sw) => sw.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
}
