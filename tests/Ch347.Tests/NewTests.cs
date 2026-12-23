using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using Ch347.Core;
using Ch347.Core.Usb;
using Xunit;

namespace Ch347.Tests;

/// <summary>A CH341A down to its USB packets, with a flash or an EEPROM behind it. Complains about anything the real chip couldn't do.</summary>
sealed class SimCh341 : ICh341Bus
{
    public SimFlash? Flash;
    public SimEeprom? Eeprom;
    public bool Gone, SdaLow, Closed;
    public int FailExchange = int.MaxValue;
    public int Released, Speed = -1;
    public readonly List<string> Violations = [];
    private readonly List<byte> _spi = [];
    private bool _cs;                       // true = low = selected
    // I2C: what was sent since the last START
    private readonly List<byte> _i2c = [];
    private bool _started, _acked;
    private byte[] _reading = []; private int _readPos;

    static byte Rev(byte b) { int r = 0; for (int i = 0; i < 8; i++) r |= (b >> i & 1) << 7 - i; return (byte)r; }
    public int Version() => Gone ? 0 : 0x30;
    public void Send(ReadOnlySpan<byte> p) { if (Run(p).Count > 0) Violations.Add("answer nobody reads"); }
    public void Dispose() => Closed = true;

    public void Exchange(ReadOnlySpan<byte> p, Span<byte> answer, int step)
    {
        if (--FailExchange < 0) throw new ProgrammerException("ErrUsbTimeout");
        if (p.Length > 4096) Violations.Add("more than the DLL passes on");
        var packets = Run(p);
        // The DLL counts reads, each of at most one packet: every packet but the last must be full.
        for (int i = 0; i < packets.Count - 1; i++) if (packets[i].Length != step) Violations.Add($"short answer packet {packets[i].Length}/{step}");
        var all = packets.SelectMany(x => x).ToArray();
        if (all.Length != answer.Length) throw new ProgrammerException("ErrUsbShort");
        all.CopyTo(answer);
    }

    List<byte[]> Run(ReadOnlySpan<byte> p)
    {
        if (Gone) throw new ProgrammerException("ErrUsbTimeout");
        var res = new List<byte[]>();
        for (int o = 0; o < p.Length; o += 32)
        {
            var one = p.Slice(o, Math.Min(32, p.Length - o)).ToArray();
            var r = new List<byte>();
            switch (one[0])
            {
                case 0xA8:
                    if (!_cs) Violations.Add("SPI data without chip select");
                    foreach (var b in one[1..]) { _spi.Add(Rev(b)); }
                    // Full duplex: ask the chip what it would have said so far.
                    r.AddRange(SpiAnswer(one.Length - 1).Select(Rev));
                    break;
                case 0xAB: Pins(one); break;
                case 0xAA: I2c(one, r); break;
                default: Violations.Add($"unknown packet {one[0]:X2}"); break;
            }
            if (r.Count > 32) Violations.Add("answer longer than a packet");
            if (r.Count > 0) res.Add([.. r]);
        }
        return res;
    }

    static int HeaderLength(byte op, int all) => op switch { 0x9F or 0x05 or 0x35 or 0x15 => 1, 0x03 or 0x90 => 4, 0x5A or 0x4B => 5, _ => all };

    byte[] SpiAnswer(int n)
    {
        var d = new byte[n];
        d.AsSpan().Fill(0xFF);
        if (Flash == null || _spi.Count == 0) return d;
        int h = HeaderLength(_spi[0], int.MaxValue), from = _spi.Count - n;
        if (h == int.MaxValue || _spi.Count <= h) return d;
        if (_spi[0] is 0x05) { byte[] s = new byte[1]; Flash.Transfer([0x05], s); d.AsSpan(Math.Max(0, h - from)).Fill(s[0]); return d; }
        var all = new byte[_spi.Count - h];
        Flash.Transfer(_spi.Take(h).ToArray(), all);
        for (int i = 0; i < n; i++) if (from + i >= h) d[i] = all[from + i - h];
        return d;
    }

    void Pins(byte[] c)
    {
        foreach (var b in c[1..])
        {
            if (b == 0x20) break;
            if ((b & 0xC0) == 0x40) { if ((b & 0x3F) == 0) Released++; continue; }
            if ((b & 0xC0) != 0x80) { Violations.Add($"pin command {b:X2}"); continue; }
            if ((b & 8) != 0) Violations.Add("clock not low");
            bool cs = (b & 1) == 0;
            if (_cs && !cs && _spi.Count > 0 && Flash != null && HeaderLength(_spi[0], -1) < 0) Flash.Transfer(_spi.ToArray(), []);
            if (cs != _cs) _spi.Clear();
            _cs = cs;
        }
    }

    void EndI2c()       // STOP: only now is data stored
    {
        if (_started && _acked && (_i2c[0] & 1) == 0 && Eeprom != null) Eeprom.Transfer(_i2c.ToArray(), []);
        _started = false; _i2c.Clear();
    }

    void I2c(byte[] c, List<byte> r)
    {
        int i = 1;
        void Out(byte b)
        {
            if (!_started) { Violations.Add("I2C byte without START"); return; }
            _i2c.Add(b);
            if (_i2c.Count == 1)
            {
                // A look at the chip without changing it: a busy or missing one doesn't answer.
                _acked = Eeprom != null && Eeprom.Transfer([(byte)(b & 0xFE)], []);
                if ((b & 1) != 0 && _acked) { _reading = new byte[600]; Eeprom!.Transfer([(byte)(b & 0xFE)], _reading); _readPos = 0; }
            }
        }
        while (i < c.Length)
        {
            byte k = c[i++];
            if (k == 0) return;
            if (k == 0x74)
            {
                // Repeated START after an address: the chip keeps the address, and no data is stored.
                if (_started && _acked && _i2c.Count > 1) Eeprom!.Transfer(_i2c.ToArray(), new byte[0].AsSpan());
                _i2c.Clear(); _started = true;
            }
            else if (k == 0x75) EndI2c();
            else if ((k & 0xF0) == 0x60) Speed = k & 3;
            else if (k is 0x4A) { }
            else if ((k & 0xC0) == 0x80)
            {
                int n = k & 0x3F;
                if (n == 0) { Out(c[i++]); r.Add((byte)(SdaLow || _acked ? 0x01 : 0x81)); }
                else { if (i + n > c.Length) { Violations.Add("I2C data across packets"); return; } while (n-- > 0) Out(c[i++]); }
            }
            else if ((k & 0xC0) == 0xC0) { int n = Math.Max(1, k & 0x3F); while (n-- > 0) r.Add(_acked ? _reading[_readPos++] : (byte)0xFF); }
            else Violations.Add($"I2C command {k:X2}");
        }
    }
}

public class Ch341Tests
{
    static byte[] Noise(int n, int seed = 1) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }

    [Fact]
    public void FlashOverUsbPackets()
    {
        var sim = new SimCh341 { Flash = new SimFlash([0xEF, 0x40, 0x14], 1 << 20) { HasSfdp = true } };
        var h = new Host();
        using (var dev = new LoggingDevice(new Ch341Device(sim, "test")))
        {
            Assert.Equal(("CH341A", "3.0", 3300, 3300), (dev.Info.Name, dev.Info.Firmware, dev.FixedMv, dev.GetVoltage()));
            Assert.True(dev.SpeedFixed);
            dev.SetVoltage(3300);
            Assert.Equal("ErrVoltageFixed", Assert.Throws<ProgrammerException>(() => dev.SetVoltage(1800)).Key);
            var p = new Programmer(dev, h);
            var c = p.Detect(ChipDatabase.Load())!.Matches[0];
            var data = Noise(100_001);
            Assert.True(p.Auto(c, 0x123, data, AutoOptions.Default));
            Assert.Equal(data, sim.Flash.Mem[0x123..(0x123 + data.Length)]);
            Assert.Equal(sim.Flash.Mem, p.Read(c, 0, c.Size));
            Assert.Equal(2, p.SmartWrite(c, 0x1FF0, Noise(32, 5)).Changed);
        }
        Assert.Empty(sim.Violations); Assert.Empty(sim.Flash.Violations);
        Assert.True(sim.Closed); Assert.Equal(1, sim.Released);
    }

    [Theory]
    [InlineData(1, 0), InlineData(4, 27), InlineData(4, 28), InlineData(31, 0), InlineData(32, 0), InlineData(1, 31), InlineData(4, 2048), InlineData(5, 2112)]
    public void EveryLength(int w, int r)
    {
        var sim = new SimCh341();
        var dev = new Ch341Device(sim, "");
        dev.SpiTransfer(new byte[w], new byte[r]);
        Assert.Empty(sim.Violations);
    }

    [Theory]
    [InlineData("24C02"), InlineData("24C16"), InlineData("24C64"), InlineData("24C512"), InlineData("24C1024")]
    public void Eeprom(string name)
    {
        var c = ChipDatabase.Load().Chips.First(x => x.Kind == ChipKind.I2cEeprom24 && x.Name.EndsWith(name));
        var sim = new SimCh341 { Eeprom = new SimEeprom(c.Size, c.PageSize) };
        var dev = new Ch341Device(sim, "");
        Assert.NotEmpty(I2cEepromEngine.Scan(dev)!);
        var p = new Programmer(dev, new Host());
        var data = Noise(c.Size);
        Assert.True(p.Auto(c, 0, data, AutoOptions.Default));
        Assert.Equal(data, sim.Eeprom.Mem);
        Assert.Empty(sim.Violations);
    }

    [Fact]
    public void EmptySocketAndHeldLine()
    {
        var sim = new SimCh341();
        var dev = new Ch341Device(sim, "");
        Assert.Empty(I2cEepromEngine.Scan(dev)!);
        Assert.False(dev.I2cTransfer([0xA0, 0], new byte[4]));
        // A data line stuck low must not look like a chip at every address.
        dev = new Ch341Device(new SimCh341 { SdaLow = true }, "");
        Assert.Empty(I2cEepromEngine.Scan(dev)!);
        Assert.Null(new Programmer(dev, new Host()).Detect(ChipDatabase.Load()));
        Assert.Equal(0, Diagnostics.Run(dev, 2, _ => { }));
    }

    [Fact]
    public void UnpluggedOrFailing()
    {
        var sim = new SimCh341 { Flash = new SimFlash([0xEF, 0x40, 0x14], 1 << 20) };
        var dev = new Ch341Device(sim, "");
        sim.FailExchange = 0;
        Assert.Equal("ErrUsbTimeout", Assert.Throws<ProgrammerException>(() => dev.SpiTransfer([0x9F], new byte[3])).Key);
        sim.FailExchange = int.MaxValue;
        var id = new byte[3];
        dev.SpiTransfer([0x9F], id);            // chip select was released, so the next command works
        Assert.Equal(sim.Flash.Id, id);
        sim.Gone = true;
        Assert.Equal("ErrUsbGone", Assert.Throws<ProgrammerException>(() => dev.SpiTransfer([0x9F], id)).Key);
        Assert.False(dev.IsAlive());
        dev.Dispose(); dev.Dispose();
    }
}

public class GuardTests
{
    static readonly ChipDatabase Db = ChipDatabase.Load();
    static byte[] Noise(int n, int seed = 1) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }
    static ChipDef Chip(int size) => new(ChipKind.SpiFlash25, "X", "X", "012018", size, 256, 3300, ChipFlags.ChipEraseC7, 0, 0);

    static (SimFlash F, Programmer P, Host H) Make(int size, int small, int large)
    {
        var f = new SimFlash([0x01, 0x20, 0x18], size) { SmallErase = small, LargeErase = large, ProtectMask = 0x3C };
        Noise(size, 9).CopyTo(f.Mem, 0);
        var h = new Host();
        return (f, new Programmer(new SimulatedDevice { Flash = f }, h), h);
    }

    /// <summary>4 KB erase missing or larger than expected, and 32, 64 or 256 KB sectors: nothing around the change may be lost.</summary>
    [Theory]
    [InlineData(4096, 65536), InlineData(0, 65536), InlineData(65536, 65536), InlineData(0, 262144), InlineData(262144, 262144), InlineData(0, 32768), InlineData(32768, 32768), InlineData(65536, 262144)]
    public void NeighboursSurvive(int small, int large)
    {
        foreach (var (start, len) in new[] { (0x1234, 10), (0x0FFFF, 2), (0x3F000, 0x3000), (0x7FF00, 0x100), (0, 0x80000), (0x10000, 0x45678) })
        {
            var (f, p, _) = Make(0x80000, small, large);
            var want = (byte[])f.Mem.Clone();
            var d = Noise(len, 3);
            d.CopyTo(want, start);
            var r = p.SmartWrite(Chip(0x80000), start, d);
            Assert.Equal(want, f.Mem);
            Assert.True(r.Changed <= r.Total && r.Changed > 0, r.ToString());
            Assert.Empty(f.Violations);

            (f, p, _) = Make(0x80000, small, large);
            want = (byte[])f.Mem.Clone();
            var (a, n) = Programmer.AlignRange(0x80000, 4096, start, len);
            want.AsSpan(a, n).Fill(0xFF);
            p.EraseRange(Chip(0x80000), start, len);
            Assert.Equal(want, f.Mem);
        }
    }

    [Fact]
    public void KnownChipsAreNotSlowedDown()
    {
        var (f, p, h) = Make(0x100000, 4096, 65536);
        int reads = 0;
        var dev = new SimulatedDevice { Flash = f, Disturb = (w, _) => { if (w[0] == 3) reads++; } };
        new Programmer(dev, h).SmartWrite(Chip(0x100000), 0, Noise(0x100000));
        Assert.Equal(256, f.SectorErases);
        Assert.InRange(reads, 0, 256 * 8);
    }

    [Fact]
    public void LostDataIsSavedWhenItGoesWrong()
    {
        foreach (bool sfdp in new[] { false, true })
        {
            var (f, _, _) = Make(0x80000, 4096, 65536);
            var before = (byte[])f.Mem.Clone();
            var h = new Host();
            var dev = new SimulatedDevice { Flash = f };
            dev.Disturb = (w, _) => { if (w[0] == 0x02) dev.Unplugged = true; };       // the cable is pulled at the first page
            var c = Chip(0x80000);
            if (sfdp) c = c with { EraseTypes = [(4096, 0x20)] };
            Assert.Throws<ProgrammerException>(() => new Programmer(dev, h).SmartWrite(c, 0x5000, [1, 2, 3]));
            var (a, d) = Assert.Single(h.Rescued);
            Assert.Equal(before.AsSpan(a, d.Length).ToArray(), d);
            Assert.InRange(0x5000, a, a + d.Length - 1);
        }
    }

    /// <summary>The cable is pulled, or the chip answers rubbish, at any moment: every old byte is still in the chip or in the rescue file.</summary>
    [Fact]
    public void NothingIsEverLostForGood()
    {
        var rnd = new Random(7);
        int cut = 0, saved = 0;
        for (int run = 0; run < 500; run++)
        {
            var (small, large) = new[] { (4096, 65536), (0, 65536), (65536, 65536), (0, 262144), (0, 32768) }[run % 5];
            var (f, _, _) = Make(0x80000, small, large);
            var before = (byte[])f.Mem.Clone();
            var h = new Host();
            int start = rnd.Next(0x7F000), len = rnd.Next(1, 9000);
            len = Math.Min(len, 0x80000 - start);
            var data = Noise(len, run);
            var dev = new SimulatedDevice { Flash = f, TransfersUntilUnplug = rnd.Next(5, 1500) };
            if (run % 3 == 0) dev.Disturb = (w, r) => { if (w[0] == 3 && rnd.Next(150) == 0) r[rnd.Next(r.Length)] ^= 4; };
            bool ok = false;
            var c = Chip(0x80000);
            if (run % 10 == 0) c = c with { EraseTypes = [(4096, 0x20)] };
            try { new Programmer(dev, h).SmartWrite(c, start, data); ok = true; } catch (ProgrammerException) { cut++; }
            saved += h.Rescued.Count;
            for (int a = 0; a < f.Mem.Length; a++)
            {
                bool inside = a >= start && a < start + len;
                if (inside && f.Mem[a] == data[a - start]) continue;
                if (f.Mem[a] == before[a] && !(ok && inside)) continue;
                bool there = h.Rescued.Any(r => a >= r.Address && a < r.Address + r.Data.Length && (r.Data[a - r.Address] == before[a] || inside && r.Data[a - r.Address] == data[a - start]));
                Assert.True(there, $"run {run}: byte {a:X} is lost ({small}/{large}, {start:X}+{len:X}, ok={ok})");
            }
        }
        Assert.True(cut > 80 && saved > 15, $"{cut} {saved}");
    }

    [Fact]
    public void BackupNeedsTwoEqualReadings()
    {
        var c = Db.Chips.First(x => x.Name == "W25Q80BV");
        var f = new SimFlash([0xEF, 0x40, 0x14], c.Size);
        var orig = Noise(c.Size);
        orig.CopyTo(f.Mem, 0);
        var rnd = new Random(4);
        bool always = true; int bad = 1;
        var dev = new SimulatedDevice { Flash = f, Disturb = (w, r) => { if (w[0] == 3 && (always || bad-- > 0)) r[rnd.Next(r.Length)] ^= 1; } };
        byte[]? saved = null;
        Assert.Equal("ErrReadsDiffer", Assert.Throws<ProgrammerException>(() => new Programmer(dev, new Host()).Auto(c, 0, new byte[100], AutoOptions.Default, b => saved = b)).Key);
        Assert.Null(saved);
        Assert.Equal(orig, f.Mem);          // nothing was erased
        always = false;                     // one bad reading, then good ones
        Assert.True(new Programmer(dev, new Host()).Auto(c, 0, new byte[100], AutoOptions.Default, b => saved = b));
        Assert.Equal(orig, saved);
    }

    [Fact]
    public void WritingWithoutEraseNeedsRoom()
    {
        var c = Db.Chips.First(x => x.Name == "W25Q80BV");
        var f = new SimFlash([0xEF, 0x40, 0x14], c.Size);
        f.Mem[5000] = 0;
        var p = new Programmer(new SimulatedDevice { Flash = f }, new Host());
        var opt = new AutoOptions(false, false, false, true, true);
        var before = (byte[])f.Mem.Clone();
        Assert.Equal("ErrNotBlank", Assert.Throws<ProgrammerException>(() => p.Auto(c, 0, Noise(9000), opt)).Key);
        Assert.Equal(before, f.Mem);
        Assert.True(p.Auto(c, 0x4000, Noise(9000), opt));
        var hole = Noise(9000); hole[5000] = 0;
        Assert.True(p.Auto(c, 0, hole, opt));       // the one byte there already fits
    }

    [Fact]
    public void SaveChecked()
    {
        foreach (var ext in new[] { ".bin", ".hex", ".cap" })
        {
            var f = Path.GetTempFileName() + ext;
            var d = Noise(5000);
            ImageFile.SaveChecked(f, d);
            Assert.True(File.Exists(f));
            File.Delete(f);
        }
    }
}

public class StatusTests
{
    [Theory]
    // Winbond W25Q64 data sheet, tables 7.1.13 and 7.1.14: SR1, SR2 -> first and number of protected bytes
    [InlineData(0x04, 0, 0x7E0000, 0x20000), InlineData(0x18, 0, 0x400000, 0x400000), InlineData(0x1C, 0, 0, 0x800000), InlineData(0x24, 0, 0, 0x20000)]
    [InlineData(0x44, 0, 0x7FF000, 0x1000), InlineData(0x50, 0, 0x7F8000, 0x8000), InlineData(0x64, 0, 0, 0x1000), InlineData(0x00, 0, 0, 0)]
    [InlineData(0x04, 0x40, 0, 0x7E0000), InlineData(0x24, 0x40, 0x20000, 0x7E0000), InlineData(0x44, 0x40, 0, 0x7FF000), InlineData(0x64, 0x40, 0x1000, 0x7FF000), InlineData(0x00, 0x40, 0, 0x800000), InlineData(0x1C, 0x40, 0, 0)]
    public void Range64MBit(int s1, int s2, int start, int length) => Assert.Equal((start, length), ChipStatus.ProtectedRange(8 << 20, (byte)s1, (byte)s2));

    static readonly ChipDatabase Db = ChipDatabase.Load();

    [Fact]
    public void ReadsWithoutChangingAnything()
    {
        var sent = new HashSet<byte>();
        foreach (var c in Db.Chips.Where(c => c.Kind == ChipKind.SpiFlash25 && c.Id.Length == 6).DistinctBy(c => c.Id))
        {
            sent.Clear();
            var f = new SimFlash(Convert.FromHexString(c.Id), Math.Min(c.Size, 1 << 20)) { Sr1 = 0xFC & 0x7C, Sr2 = 0x3B };
            var dev = new SimulatedDevice { Flash = f, Disturb = (w, _) => sent.Add(w[0]) };
            var l = new Programmer(dev, new Host()).Status(c);
            Assert.NotEmpty(l);
            foreach (var x in l) { Assert.DoesNotContain("{", L.En(x.Key, x.Args)); Assert.NotEqual(x.Key, L.En(x.Key, x.Args)); }
            Assert.Equal((0x7C, 0x3B), (f.Sr1, f.Sr2));
            Assert.DoesNotContain((byte)0x01, sent);
            // 35h switches these to four data lines; the chip would then look dead until the power is cut.
            if (c.Id[..2] is "C2" or "9D" or "20" && !c.Id.StartsWith("2040")) Assert.DoesNotContain((byte)0x35, sent);
        }
    }

    [Fact]
    public void Meanings()
    {
        List<StatusLine> Get(byte s1, byte s2, byte s3 = 0)
        {
            var f = new SimFlash([0xEF, 0x40, 0x17], 8 << 20) { Sr1 = s1, Sr2 = s2, Sr3 = s3 };
            return new Programmer(new SimulatedDevice { Flash = f }, new Host()).Status(Db.Chips.First(c => c.Id == "EF4017"));
        }
        bool Has(List<StatusLine> l, string k) => l.Any(x => x.Key == k);
        var a = Get(0, 2);
        Assert.True(Has(a, "StFree") && Has(a, "StQuadOn") && Has(a, "StRegFree") && !a.Any(x => x.Warn));
        a = Get(0x84, 0x09);
        Assert.True(Has(a, "StLocked") && Has(a, "StForEver") && Has(a, "StOtpLocked"));
        Assert.True(Has(Get(0x80, 0), "StWpPin"));
        Assert.True(Has(Get(0, 1), "StUntilPower"));
    }

    [Fact]
    public void OtherTypes()
    {
        var e = Db.Chips.First(c => c.Kind == ChipKind.I2cEeprom24);
        Assert.Equal("StNone", Assert.Single(new Programmer(new SimulatedDevice { Eeprom = new SimEeprom(e.Size, e.PageSize) }, new Host()).Status(e)).Key);
    }
}

public class EnvTests
{
    static byte[] Env(int size, string text, byte pad = 0, byte? flag = null, bool be = false)
    {
        var b = new byte[size];
        b.AsSpan().Fill(pad);
        int h = flag == null ? 4 : 5;
        var t = Encoding.Latin1.GetBytes(text.Replace('|', '\0') + "\0\0");
        t.CopyTo(b, h);
        if (flag is { } f) b[4] = f;
        uint c = Crc32.HashToUInt32(b.AsSpan(h));
        if (be) BinaryPrimitives.WriteUInt32BigEndian(b, c); else BinaryPrimitives.WriteUInt32LittleEndian(b, c);
        return b;
    }

    static byte[] Chip(params (int At, byte[] D)[] parts)
    {
        var b = new byte[1 << 20];
        new Random(2).NextBytes(b);
        foreach (var (a, d) in parts) d.CopyTo(b, a);
        return b;
    }

    const string Text = "bootcmd=sf probe 0; bootm|bootargs=console=ttyS0,115200 mtdparts=x:256k(boot)|empty=|baudrate=115200";

    [Theory]
    [InlineData(0x1000, 0, false), InlineData(0x10000, 0xFF, false), InlineData(0x40000, 0, true), InlineData(0x1F00, 0xFF, true)]
    public void FindAndRebuild(int size, int pad, bool be)
    {
        var d = Chip((0x40000, Env(size, Text, (byte)pad, null, be)));
        var e = Assert.Single(UBootEnv.Find(d));
        Assert.Equal((0x40000, size, null, 4), (e.Start, e.Size, e.Flag, e.Vars.Count));
        var same = UBootEnv.ParseText(e.ToText());
        Assert.Equal(d[0x40000..(0x40000 + size)], e.Build(same));
        same[3] = ("baudrate", "57600"); same.Add(("new", "1"));
        var n = e.Build(same);
        Assert.Equal(Env(size, Text.Replace("115200", "57600").Replace("ttyS0,57600", "ttyS0,115200") + "|new=1", (byte)pad, null, be), n);
        n.CopyTo(d, 0x40000);
        Assert.Equal(same, Assert.Single(UBootEnv.Find(d)).Vars);
        Assert.Equal([0, 0], Assert.Single(UBootEnv.Find(d)).Build([])[4..6]);
    }

    [Theory]
    [InlineData(1, 0, true), InlineData(0, 1, false), InlineData(7, 6, true), InlineData(255, 0, false), InlineData(0, 255, true), InlineData(98, 99, false)]
    public void TwoCopies(int f1, int f2, bool first)
    {
        var l = UBootEnv.Find(Chip((0x10000, Env(0x2000, Text, 0, (byte)f1)), (0x20000, Env(0x2000, Text, 0, (byte)f2))));
        Assert.Equal(2, l.Count);
        Assert.Equal((first, !first), (l[0].Active, l[1].Active));
        Assert.Equal(((byte?)f1, (byte?)f2), (l[0].Flag, l[1].Flag));
    }

    [Fact]
    public void DamagedOrMissing()
    {
        var e = Env(0x1000, Text); e[100] ^= 1;
        Assert.Empty(UBootEnv.Find(Chip((0x3000, e))));
        Assert.Empty(UBootEnv.Find([]));
        Assert.Empty(UBootEnv.Find(new byte[100_000]));
        Assert.Empty(UBootEnv.Find(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("a=b\0", 5000)))));
        var cut = Env(0x1000, Text)[..0x800];
        Assert.Empty(UBootEnv.Find(cut));
    }

    [Fact]
    public void BuiltIn()
    {
        var t = Encoding.ASCII.GetBytes("some message\0bootargs=a b\0bootcmd=c;d\0x=1\0\0");
        var d = new byte[1000];
        t.CopyTo(d, 200); d[200 + t.Length] = 0x2C; d[199] = 0x90;
        var e = Assert.Single(UBootEnv.FindAll(d));
        Assert.Equal((213, t.Length - 13, true, 3), (e.Start, e.Size, e.BuiltIn, e.Vars.Count));
        Assert.True(e.IsStillIn(d));
        Assert.Equal(d[213..(213 + e.Size)], e.Build(e.Vars));
        var n = e.Build([("bootargs", "a"), ("bootcmd", "c;d"), ("x", "1")]);          // shorter: the rest is zero, and nothing moves
        Assert.Equal(e.Size, n.Length);
        n.CopyTo(d, e.Start);
        Assert.False(e.IsStillIn(d));
        Assert.Equal("a", Assert.Single(UBootEnv.FindAll(d)).Vars[0].Value);
        Assert.Equal(0x2C, d[200 + t.Length]);
        Assert.Equal("EnvTooLong", Assert.Throws<ProgrammerException>(() => e.Build([.. e.Vars, ("y", "2")])).Key);
        Assert.Empty(UBootEnv.FindAll(new byte[50]));
        Assert.Empty(UBootEnv.FindAll(Encoding.ASCII.GetBytes("bootcmd=x\0a=b")));       // no end
        // Together with a saved block: that one comes first and isn't found twice.
        var both = Chip((0x1000, d), (0x40000, Env(0x1000, Text)));
        Assert.Equal([false, true], UBootEnv.FindAll(both).Select(x => x.BuiltIn));
    }

    [Fact]
    public void ValuesOnOneLine()
    {
        Assert.Equal("a\u240Ab\u2409", UBootEnv.OneLine("a\nb\t"));
        Assert.Equal("a\nb\t\\", UBootEnv.ParseValue("a\u240Ab\u2409\\", 1));
        Assert.Equal("EnvBadChar", Assert.Throws<ProgrammerException>(() => UBootEnv.ParseValue("\u4E2D", 1)).Key);
    }

    static byte[] UImage(byte[] body)
    {
        var b = new byte[64 + body.Length];
        body.CopyTo(b, 64);
        BinaryPrimitives.WriteUInt32BigEndian(b, 0x27051956);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(12), (uint)body.Length);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(24), Crc32.HashToUInt32(body));
        b[30] = 5;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), Crc32.HashToUInt32(b.AsSpan(0, 64)));
        return b;
    }

    /// <summary>U-Boot inside a U-Boot image, also one inside another: every checksum is right after a change.</summary>
    [Theory]
    [InlineData(1), InlineData(2)]
    public void ImageChecksumsFollow(int layers)
    {
        byte[] Whole(string args)
        {
            var body = new byte[5000];
            Encoding.ASCII.GetBytes($"bootargs={args}\0bootcmd=c\0\0").CopyTo(body, 1000);
            for (int i = 0; i < layers; i++) body = UImage(body);
            var d = new byte[0x4000];
            body.CopyTo(d, 0x100);
            return d;
        }
        var d = Whole("abc");
        var e = Assert.Single(UBootEnv.FindAll(d));
        var (a, b) = BootInfo.WithImageChecksums(d, e.Start, e.Build([("bootargs", "xyz"), ("bootcmd", "c")]));
        b.CopyTo(d, a);
        Assert.Equal(Whole("xyz"), d);
        d[0x100 + 26]++;                    // an image that was already wrong is left alone
        e = Assert.Single(UBootEnv.FindAll(d));
        Assert.Equal(e.Start, layers == 1 ? BootInfo.WithImageChecksums(d, e.Start, e.Build(e.Vars)).Start : e.Start);
    }

    [Fact]
    public void TextRules()
    {
        void Bad(string key, string t) => Assert.Equal(key, Assert.Throws<ProgrammerException>(() => UBootEnv.ParseText(t)).Key);
        Bad("EnvBadLine", "a=1\nnothing"); Bad("EnvBadLine", "=x"); Bad("EnvBadLine", "a b=1"); Bad("EnvTwice", "a=1\nb=2\na=3"); Bad("EnvBadChar", "a=\u4E2D");
        Assert.Equal([("a", "1\n2"), ("b", "x=y")], UBootEnv.ParseText("a=1\\\r\n2\r\n\r\nb=x=y\r\n"));
        var e = Assert.Single(UBootEnv.Find(Chip((0, Env(0x1000, "a=line1\nline2|b=\t\rend|c=é")))));
        Assert.Equal(e.Vars, UBootEnv.ParseText(e.ToText()));
        Assert.Equal("EnvTooLong", Assert.Throws<ProgrammerException>(() => e.Build([("a", new string('x', 0x1000))])).Key);
        var full = new List<(string, string)> { ("a", new string('x', e.Room - 4)) };
        Assert.Equal(e.Room, UBootEnv.BytesFor(full));
        Assert.Equal(full, Assert.Single(UBootEnv.Find(Chip((0, e.Build(full))))).Vars);
    }
}

public class SearchTests
{
    static readonly byte[] D = Encoding.Latin1.GetBytes("Linux linux LINUX..L\0i\0N\0u\0x\0 end linux");

    [Fact]
    public void AllKinds()
    {
        List<int> F(string s, TextKind k, bool i) => ByteSearch.Parse(s, k, i)!.All(D, 100);
        Assert.Equal([6, 34], F("linux", TextKind.Text, false));
        Assert.Equal([0, 6, 12, 34], F("lInUx", TextKind.Text, true));
        Assert.Equal([19], F("linux", TextKind.Utf16, true));
        Assert.Empty(F("linux", TextKind.Utf16, false));
        Assert.Equal([18], F("2E 4C 00", TextKind.Hex, true));
        Assert.Equal([0, 6], ByteSearch.Parse("linux", TextKind.Text, true)!.All(D, 2));
        Assert.Null(ByteSearch.Parse("1", TextKind.Hex, false)); Assert.Null(ByteSearch.Parse("", TextKind.Text, false)); Assert.Null(ByteSearch.Parse("中", TextKind.Text, false));
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public void NextAndPreviousAgreeWithAPlainSearch(bool ignore)
    {
        var rnd = new Random(1);
        for (int t = 0; t < 300; t++)
        {
            var d = new byte[rnd.Next(0, 60)];
            for (int i = 0; i < d.Length; i++) d[i] = (byte)"aAbB"[rnd.Next(4)];
            var w = string.Concat(Enumerable.Range(0, rnd.Next(1, 4)).Select(_ => "aAbB"[rnd.Next(4)]));
            var s = ByteSearch.Parse(w, TextKind.Text, ignore)!;
            var str = Encoding.Latin1.GetString(d);
            var hits = Enumerable.Range(0, d.Length).Where(i => string.Compare(str, i, w, 0, w.Length, ignore ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) == 0 && i + w.Length <= d.Length).ToList();
            Assert.Equal(hits, s.All(d, 1000));
            for (int from = 0; from <= d.Length; from++)
            {
                Assert.Equal(hits.Count == 0 ? -1 : hits.FirstOrDefault(h => h >= from, hits[0]), s.Next(d, from));
                Assert.Equal(hits.Count == 0 ? -1 : hits.LastOrDefault(h => h < from, hits[^1]), s.Previous(d, from));
            }
        }
    }
}

public class BootLoaderTests
{
    static byte[] Esp(byte chip, byte flash, bool hash, int at)
    {
        var body = new List<byte> { 0xE9, 2, 2, flash, 1, 2, 3, 4, 0xEE, 0, 0, 0, chip, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(hash ? 1 : 0) };
        byte sum = 0xEF;
        foreach (int n in new[] { 100, 37 })
        {
            body.AddRange([0, 0, 0, 0x40]); body.AddRange(BitConverter.GetBytes(n));
            for (int i = 0; i < n; i++) { body.Add((byte)(i * 7)); sum ^= (byte)(i * 7); }
        }
        while (body.Count % 16 != 15) body.Add(0);
        body.Add(sum);
        if (hash) body.AddRange(System.Security.Cryptography.SHA256.HashData(body.ToArray()));
        var d = new byte[0x8000];
        d.AsSpan().Fill(0xFF);
        body.CopyTo(d, at);
        return d;
    }

    [Theory]
    [InlineData(0, 0x1000, true), InlineData(9, 0, true), InlineData(5, 0, false), InlineData(18, 0x2000, true)]
    public void EspSettings(byte chip, int at, bool hash)
    {
        var d = Esp(chip, 0x2F, hash, at);
        var e = EspBoot.Find(d)!;
        Assert.Equal((at, 2, 2, 15, true), (e.Start, e.Mode, e.SizeCode, e.FreqCode, e.Editable));
        Assert.Equal(d[at..(at + e.Length)], e.Build(d));
        (e with { SizeCode = 4, FreqCode = 0 }).Build(d).CopyTo(d, at);
        Assert.Equal(Esp(chip, 0x40, hash, at), d);
        d[at + 60] ^= 1;
        Assert.Null(EspBoot.Find(d));           // damaged: nothing to edit
    }

    [Fact]
    public void SignedEspIsNotEdited()
    {
        var d = Esp(9, 0x2F, true, 0);
        d[0x1000] = 0xE7;
        Assert.False(EspBoot.Find(d)!.Editable);
    }

    /// <summary>The header of a real camera image (AX3291A), with made-up contents.</summary>
    static byte[] Bldr(int size)
    {
        var d = new byte[size];
        Array.Fill(d, (byte)0xFF);
        d.AsSpan(0, 0xB9000).Fill(0x11);
        void W(int a, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(a), v);
        "BLDR"u8.CopyTo(d.AsSpan(4));
        W(0x18, 0x35E); W(0x1C, 0x25E); W(0x20, 0x2000000); W(0x24, 0x16); W(0x28, 0x309);
        d[0x1FE] = 0x55; d[0x1FF] = 0xAA;
        return d;
    }

    [Fact]
    public void OneProgramPerBoard()
    {
        if (!OperatingSystem.IsWindows()) return;
        string a = "test-" + Guid.NewGuid().ToString("N"), b = a + "b";
        try
        {
            using (BoardLock.Take(a))
            {
                Assert.Equal("ErrUsbBusy", Assert.Throws<ProgrammerException>(() => BoardLock.Take(a, 50)).Key);
                Assert.True(BoardLock.IsTaken(a) && !BoardLock.IsTaken(b));
                BoardLock.Take(b, 0).Dispose();                                 // another board
            }
            var first = BoardLock.Take(a, 0);                                   // free again
            new Thread(() => { Thread.Sleep(100); first.Dispose(); }).Start();      // not Task.Run: the other tests may keep the whole pool busy
            BoardLock.Take(a, 5000).Dispose();                                  // waits for one that lets go soon
        }
        finally
        {
            BoardLock.Forget(a); BoardLock.Forget(b);
        }
    }

    [Fact]
    public void BoyaBh25d16a()
    {
        var db = ChipDatabase.Load();
        var c = Assert.Single(db.Search("H25S16"));
        Assert.Contains(c, db.FindById([0x68, 0x40, 0x15]));
        var f = new SimFlash([0x68, 0x40, 0x15], 2 << 20);
        var data = new byte[2 << 20];
        new Random(4).NextBytes(data);
        using var dev = new SimulatedDevice { Flash = f };
        dev.SetVoltage(3300);
        var p = new Programmer(dev, new Host());
        Assert.True(p.Auto(c, 0, data, AutoOptions.Default));
        Assert.Equal(data, p.Read(c, 0, c.Size));
        Assert.Empty(f.Violations);
    }

    [Fact]
    public void WhichBoard()
    {
        Board a = new(Board.Ch347, "t-a", "1"), b = new(Board.Ch347, "t-b", "2"), c = new(Board.Ch341, "t-c", "3");
        Assert.Equal([a, b, c], DeviceFinder.Candidates([a, b, c], "", []));
        Assert.Equal([c], DeviceFinder.Candidates([a, b, c], c.Id, []));
        Assert.Empty(DeviceFinder.Candidates([a, b], c.Id, []));                    // never another kind
        Assert.Equal([b], DeviceFinder.Candidates([b, c], a.Id, []));               // the only one of its kind: it was moved
        Assert.Empty(DeviceFinder.Candidates([b, c], a.Id, [a.Id, b.Id, c.Id]));    // no: that one was there next to it
        Assert.Empty(DeviceFinder.Candidates([b, a with { Path = "t-d" }], a.Id, []));  // two: which one?

        var (list, opener) = (DeviceFinder.List, DeviceFinder.Opener);
        try
        {
            IReadOnlyList<Board> there = [a, c];
            DeviceFinder.List = () => there;
            DeviceFinder.Opener = _ => new SimulatedDevice();
            using (DeviceFinder.Open()!.Value.Device)
            {
                Assert.True(BoardLock.IsTaken(a.Id) && !BoardLock.IsTaken(c.Id));
                Assert.Equal("ErrUsbBusy", Assert.Throws<ProgrammerException>(() => DeviceFinder.Open()).Key);    // not the CH341A instead
                var second = DeviceFinder.Open(c.Id)!.Value;                                                     // unless it is asked for
                Assert.Equal(c, second.Board);
                second.Device.Dispose();
            }
            Assert.False(BoardLock.IsTaken(a.Id) || BoardLock.IsTaken(c.Id));
            DeviceFinder.Opener = x => x == a ? throw new ProgrammerException("ErrNoDll", "x") : new SimulatedDevice();
            var o = DeviceFinder.Open()!.Value;                                                                  // no driver for the first
            Assert.Equal(c, o.Board); o.Device.Dispose();
            Assert.False(BoardLock.IsTaken(a.Id));
            Assert.Equal("ErrBoardAway", Assert.Throws<ProgrammerException>(() => DeviceFinder.Open("CH347 t-x", [a.Id])).Key);
            there = [];
            Assert.Null(DeviceFinder.Open(a.Id));
        }
        finally { (DeviceFinder.List, DeviceFinder.Opener) = (list, opener); foreach (var x in new[] { a, b, c }) BoardLock.Forget(x.Id); }
    }

    [Fact]
    public void BldrCameraImage()
    {
        (string, int, int)[] Parts(byte[] d) => [.. ImageInfo.Analyze(d).Partitions.Select(p => (p.Name, p.Start, p.End))];
        (string, int, int)[] basic = [("boot loader", 0, 0x2C00), ("program", 0x2C00, 0x63E00), ("program data", 0x63E00, 0x6BC00), ("resources", 0x6BC00, 0xB7800), ("settings", 0xB8000, 0xB9000)];
        var d = Bldr(0xB9000);
        Assert.Equal("BLDR header", ImageInfo.Analyze(d).Table);
        Assert.Equal(basic, Parts(d));
        var l = Assert.Single(BootInfo.Analyze(d).Loaders);
        Assert.Equal(("AppoTech / BuildWin AX32xx", 0, 0x2C00), (l.Name, l.Start, l.Length));
        Assert.Equal(basic, Parts(Bldr(16 << 20)));                       // a whole chip, blank behind it
        d = Bldr(16 << 20); d[0x145678] = 1;
        Assert.Equal([.. basic, ("other data", 0xB9000, 0x146000)], Parts(d));
        Assert.Equal(basic[..4], Parts(Bldr(0xB9000)[..0xB7800]));
        d = Bldr(0xB9000)[..0x80000];                                       // cut off: the loader is there, the partitions don't fit
        Assert.Null(ImageInfo.Analyze(d).Table);
        Assert.Single(BootInfo.Analyze(d).Loaders);
        foreach (int at in new[] { 0x1FE, 0x1B, 0x1F, 0x27, 0x2B })         // damaged
        {
            d = Bldr(0xB9000); d[at] = 0xFF;
            Assert.Null(ImageInfo.Analyze(d).Table);
            Assert.Empty(BootInfo.Analyze(d).Loaders);
        }
    }

    [Fact]
    public void Names()
    {
        var d = new byte[0x20000];
        void Put(int a, string s) => Encoding.ASCII.GetBytes(s).CopyTo(d, a);
        Put(0x100, "U-Boot SPL 2013.07 (Nov 03 2024 - 18:02:13)"); Put(0x4000, "U-Boot 2013.07 (Nov 03 2024)"); Put(0x5000, "U-Boot 2013.07 (Nov 03 2024)"); Put(0x6000, "U-Boot at: %08lx");
        Put(0x7000, "CFE version 1.0.38"); Put(0x8000, "coreboot-4.19");
        Assert.Equal(["U-Boot SPL", "U-Boot", "Broadcom CFE", "coreboot"], BootInfo.Analyze(d).Loaders.Select(l => l.Name));
        Assert.Empty(BootInfo.Analyze([]).Loaders);
        var rnd = new Random(3);
        for (int i = 0; i < 300; i++)           // rubbish never breaks it
        {
            var x = new byte[rnd.Next(0, 9000)]; rnd.NextBytes(x);
            if (x.Length > 100) { x[0] = 0xE9; x[1] = (byte)rnd.Next(4); x[23] = 0; Encoding.ASCII.GetBytes("bootcmd=").CopyTo(x, rnd.Next(x.Length - 8)); "eGON.BT0"u8.CopyTo(x.AsSpan(4)); }
            BootInfo.Analyze(x);
        }
    }
}
