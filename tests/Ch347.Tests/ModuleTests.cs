using System.Text;
using Ch347.Core;
using Ch347.Core.Usb;
using Xunit;

namespace Ch347.Tests;

/// <summary>Memory modules, security registers, tested chips and reports, board type.</summary>
public class ModuleTests
{
    static readonly ChipDatabase Db = ChipDatabase.Load();
    static ChipDef Chip(string name) => Db.Chips.First(c => c.Name == name);
    static string Key(Action a) => Assert.Throws<ProgrammerException>(a).Key;

    // ---- SPD ----

    static byte[] Ddr3()
    {
        var d = new byte[256];
        new byte[] { 0x92, 0x11, 0x0B, 0x02, 0x04, 0x21, 0x00, 0x09, 0x03, 0x11, 1, 8, 10, 0, 0xFE, 0, 0x69, 0x78, 0x69, 0x30, 0x69, 0x11, 0x18, 0x81 }.CopyTo(d, 0);   // 1600, 11-11-11
        new byte[] { 0x80, 0xCE, 1, 0x13, 0x25, 0x12, 0x34, 0x56, 0x78 }.CopyTo(d, 117);
        Encoding.ASCII.GetBytes("M471B1G73DB0-YK0  ").CopyTo(d, 128);
        return d;
    }

    static byte[] Ddr4()
    {
        var d = new byte[512];
        new byte[] { 0x23, 0x11, 0x0C, 0x02, 0x85, 0x21 }.CopyTo(d, 0);        // 8 Gbit
        d[12] = 0x01; d[13] = 0x03;                                             // one rank, x8, 64 bit: 8 GB
        d[18] = 5; d[24] = d[25] = d[26] = 0x6E; d[27] = 0x11; d[28] = 0; d[29] = 0x6E;      // 3200
        Encoding.ASCII.GetBytes("KF432C16BB/8        ").CopyTo(d, 329);
        (d[320], d[321]) = (0x01, 0x98);
        return d;
    }

    static byte[] Ddr5()
    {
        var d = new byte[1024];
        new byte[] { 0x30, 0x10, 0x12, 0x02, 0x04, 0, 0x20 }.CopyTo(d, 0);     // 16 Gbit, x8
        d[235] = 0x22;                                                          // two channels of 32 bit: 16 GB
        BitConverter.GetBytes((ushort)416).CopyTo(d, 20); BitConverter.GetBytes((ushort)16640).CopyTo(d, 30);
        return d;
    }

    [Fact]
    public void SpdIsUnderstood()
    {
        var a = Spd.Find(Ddr3())!;
        Assert.Equal(("DDR3", 1600, 8L << 30), (a.Type, a.Speed, a.Capacity));
        Assert.Equal(("80CE", "M471B1G73DB0-YK0", "12345678", "1325"), (a.Values.Manufacturer, a.Values.PartNumber, a.Values.Serial, a.Values.Date));
        Assert.Equal("Samsung", Spd.MakerName(a.Values.Manufacturer));
        Assert.Equal([("tCK", 1250), ("tAA", 13125), ("tRCD", 13125), ("tRP", 13125), ("tRAS", 35000), ("tRC", 48125)], a.Values.Timings);
        Assert.False(a.SumsOk);
        var b = Spd.Find(Ddr4())!;
        Assert.Equal(("DDR4", 3200, 8L << 30), (b.Type, b.Speed, b.Capacity));
        Assert.Equal("Kingston", Spd.MakerName(b.Values.Manufacturer));
        var c = Spd.Find(Ddr5())!;
        Assert.Equal(("DDR5", 4800, 16L << 30), (c.Type, c.Speed, c.Capacity));
        foreach (var bad in new[] { [], new byte[127], new byte[512], Enumerable.Repeat((byte)0xFF, 512).ToArray() }) Assert.Null(Spd.Find(bad));
    }

    /// <summary>JEDEC's checksum is the CRC-16 also known as XMODEM, whose check value for "123456789" is 31C3h.</summary>
    [Fact]
    public void SpdChecksumIsTheKnownOne()
    {
        int crc = 0;
        var d = Spd.Find(Ddr4())!.Build(Spd.Find(Ddr4())!.Values);
        foreach (var x in d[..126]) { crc ^= x << 8; for (int i = 0; i < 8; i++) crc = ((crc & 0x8000) != 0 ? crc << 1 ^ 0x1021 : crc << 1) & 0xFFFF; }
        Assert.Equal(crc, d[126] | d[127] << 8);
        var ddr2 = new byte[256]; (ddr2[0], ddr2[1], ddr2[2]) = (0x80, 8, 8); ddr2[10] = 200; ddr2[20] = 100;
        Assert.Equal(unchecked((byte)(0x80 + 16 + 300)), Spd.Find(ddr2)!.Build(Spd.Find(ddr2)!.Values)[63]);
    }

    [Fact]
    public void SpdChangesOnlyWhatWasChanged()
    {
        foreach (var d in new[] { Ddr3(), Ddr4(), Ddr5() })
        {
            var s = Spd.Find(d)!;
            var ok = s.Build(s.Values);
            Assert.True(Spd.Find(ok)!.SumsOk);
            Assert.Equal(ok, Spd.Find(ok)!.Build(Spd.Find(ok)!.Values));
            var sums = s.Sums.SelectMany(x => new[] { x.At, x.At + 1 }).ToList();
            Assert.All(Enumerable.Range(0, d.Length).Where(i => ok[i] != d[i]), i => Assert.Contains(i, sums));

            var want = new SpdValues("029E", "NEW-PART 1", "DEADBEEF", "2453", [.. s.Values.Timings.Select(t => (t.Name, t.Ps == 0 ? 0 : t.Ps - 3))]);
            if (s.Type != "DDR5") want = want with { Timings = [.. want.Timings.Select((t, i) => t.Name == "tRAS" ? s.Values.Timings[i] : t)] };
            var n = Spd.Find(s.Build(want))!;
            Assert.True(n.SumsOk);
            Assert.Equal((want.Manufacturer, want.PartNumber, want.Serial, want.Date), (n.Values.Manufacturer, n.Values.PartNumber, n.Values.Serial, n.Values.Date));
            Assert.Equal(want.Timings, n.Values.Timings);
        }
    }

    [Fact]
    public void SpdOfOldModules()
    {
        var d = new byte[128];
        (d[0], d[1], d[2]) = (0x80, 8, 8);
        new byte[] { 0x7F, 0x7F, 0x9E }.CopyTo(d, 64);
        var s = Spd.Find(d)!;
        Assert.Equal(("DDR2", "029E"), (s.Type, s.Values.Manufacturer));
        var n = s.Build(s.Values with { Manufacturer = "80CE" });
        Assert.Equal([0xCE, 0, 0, 0, 0, 0, 0, 0], n[64..72]);
        Assert.Equal("80CE", Spd.Find(n)!.Values.Manufacturer);
    }

    [Fact]
    public void SpdRefusesNonsense()
    {
        var s = Spd.Find(Ddr4())!; var v = s.Values;
        Assert.Equal("SpdMakerBad", Key(() => s.Build(v with { Manufacturer = "8" })));
        Assert.Equal("SpdPartBad", Key(() => s.Build(v with { PartNumber = new string('x', 21) })));
        Assert.Equal("SpdPartBad", Key(() => s.Build(v with { PartNumber = "é" })));
        Assert.Equal("SpdSerialBad", Key(() => s.Build(v with { Serial = "1234567G" })));
        foreach (var date in new[] { "2400", "2454", "24", "24A1" }) Assert.Equal("SpdDateBad", Key(() => s.Build(v with { Date = date })));
        foreach (int ps in new[] { 0, -5, 40000, int.MaxValue - 10 }) Assert.Equal("SpdTimingBad", Key(() => s.Build(v with { Timings = [("tAA", ps)] })));
        Assert.Null(Spd.Find(Ddr4()[..256])!.Values.PartNumber);        // only the first half was read
    }

    [Fact]
    public void SpdOfAnyBytesIsNoCrash()
    {
        var r = new Random(5);
        for (int i = 0; i < 60_000; i++)
        {
            var d = new byte[new[] { 128, 200, 256, 384, 512, 1024 }[i % 6]]; r.NextBytes(d);
            d[2] = new byte[] { 4, 7, 8, 0x0B, 0x0C, 0x12 }[r.Next(6)]; d[1] = (byte)(d[2] < 9 ? 8 : 0x10 + r.Next(16)); if (r.Next(2) == 0) (d[9], d[10], d[11], d[17]) = (0x11, 1, 8, 0);
            var s = Spd.Find(d)!;
            Assert.True(Spd.Find(s.Build(s.Values))!.SumsOk);
        }
    }

    // ---- security registers ----

    static (SimFlash F, Programmer P, ChipDef C) Rig(string name = "W25Q128JV-IM", int size = 256)
    {
        var c = Chip(name);
        var f = new SimFlash(Convert.FromHexString(c.Id), c.Size) { Security = [.. Enumerable.Range(0, 3).Select(_ => Enumerable.Repeat((byte)0xFF, size).ToArray())] };
        return (f, new Programmer(new SimulatedDevice { Flash = f }, new Host()), c);
    }

    [Theory, InlineData(256), InlineData(512), InlineData(1024)]
    public void SecurityRegisterRoundTrip(int size)
    {
        var (f, p, c) = Rig(size == 256 ? "W25Q128JV-IM" : Db.Chips.First(x => x.Id == "C84018").Name, size);
        var data = new byte[size]; new Random(1).NextBytes(data);
        byte[]? kept = null;
        p.WriteSecurity(c, 2, data, b => kept = b);
        Assert.Null(kept);                              // it was blank: nothing to keep
        Assert.Equal(data, f.Security[1]);
        var l = p.ReadSecurity(c);
        Assert.Equal([1, 2, 3], l.Select(r => r.Number));
        Assert.Equal(data, l[1].Data);
        Assert.All(f.Security[0].Concat(f.Security[2]), b => Assert.Equal(0xFF, b));
        // A few bytes: the rest stays.
        p.WriteSecurity(c, 2, [1, 2, 3], b => kept = b);
        Assert.Equal(data, kept);
        Assert.Equal([1, 2, 3, .. data[3..]], f.Security[1]);
        Assert.Equal(0, f.Sr2);
        Assert.Empty(f.Violations);
    }

    [Fact]
    public void SecurityRegisterRefusals()
    {
        var (f, p, c) = Rig();
        f.Sr2 = 0x10; f.Security[1][0] = 0x55;
        Assert.True(p.ReadSecurity(c)[1].Locked);
        Assert.Equal("SecLocked", Key(() => p.WriteSecurity(c, 2, [1], null)));
        f.Security[0][0] = 0x55;
        Assert.Equal("SecTooBig", Key(() => p.WriteSecurity(c, 1, new byte[257], null)));
        Assert.Equal("SecTooBig", Key(() => p.WriteSecurity(c, 3, new byte[257], null)));       // blank, but Winbond is known
        Assert.Throws<IOException>(() => p.WriteSecurity(c, 1, [1], _ => throw new IOException()));      // no backup, no change
        Assert.Equal(0x55, f.Security[0][0]);
        Assert.Equal("SecNone", Key(() => p.ReadSecurity(Db.Chips.First(x => x.Id.StartsWith("C2") && x.Kind == ChipKind.SpiFlash25))));
        Assert.Equal("SecNone", Key(() => p.ReadSecurity(Chip("AT24C256"))));
    }

    [Fact]
    public void SecurityRegisterSizeIsSeen()
    {
        var b = new byte[256]; new Random(2).NextBytes(b);
        Assert.Equal(256, SecurityRegisters.SizeOf([.. b, .. b, .. b, .. b]));
        Assert.Equal(512, SecurityRegisters.SizeOf([.. b, .. new byte[256], .. b, .. new byte[256]]));
        Assert.Equal(1024, SecurityRegisters.SizeOf([.. b, .. new byte[768]]));
        Assert.Equal(256, SecurityRegisters.SizeOf(new byte[1024]));
    }

    // ---- tested chips and reports ----

    [Fact]
    public void EveryTestedChipIsInTheList()
    {
        Assert.NotEmpty(TestedChips.All);
        foreach (var e in TestedChips.All) Assert.Contains(Db.Chips, c => TestedChips.Of(c).Contains(e));
        Assert.Equal(TestLevel.Write, TestedChips.Level(Chip("W25Q128JV-IM")));
        Assert.Equal(TestLevel.Read, TestedChips.Level(Chip("XM25QH64CH")));
        Assert.Equal(TestLevel.None, TestedChips.Level(Chip("W25Q32")));
    }

    [Fact]
    public void ResultsAreKept()
    {
        var f = Path.Combine(Path.GetTempPath(), "ch347-res-" + Guid.NewGuid().ToString("N"), "r.json");
        var c = Chip("W25Q32");
        var r = new ChipResults(f);
        r.Add(c, "CH341A", "read", true); r.Add(c, "CH341A", "read", true);
        Assert.False(r.WorkedHere(c));
        r.Add(c, "CH341A", ChipResults.Written, false, "ErrEraseFailed");
        Assert.False(r.WorkedHere(c));
        r.Add(c, "CH341A", ChipResults.Written, true);
        Assert.True(r.FirstAsk(c, "CH341A", true)); Assert.False(r.FirstAsk(c, "CH341A", true)); Assert.True(r.FirstAsk(c, "CH341A", false));
        r.Accept(c);
        r = new ChipResults(f);
        Assert.True(r.WorkedHere(c) && r.IsAccepted(c) && !r.FirstAsk(c, "CH341A", true));
        Assert.Equal(3, r.Of(c).Count());
        Assert.Empty(r.Of(Chip("W25Q128JV-IM")));
        foreach (var bad in new[] { "", "null", "{\"Results\":null,\"Asked\":null}", "{\"Results\":[null,{}]}", "x" }) { File.WriteAllText(f, bad); Assert.False(new ChipResults(f).WorkedHere(c)); }
        Directory.Delete(Path.GetDirectoryName(f)!, true);
    }

    [Fact]
    public void ReportHoldsNothingPrivate()
    {
        var (f, p, c) = Rig();
        f.HasSfdp = true;
        Encoding.ASCII.GetBytes("SECRET").CopyTo(f.Mem, 0);
        var facts = p.Facts(c);
        var text = ChipReport.Text(c, "CH341A", "driver", "1.0", [new("x", "CH341A", "write", true, "", default), new("x", "CH341A", "erase", false, "ErrEraseFailed", default)], facts);
        Assert.Contains("ID read: EF7018", text); Assert.Contains("SFDP: 53464450", text); Assert.Contains("- erase: FAILED ErrEraseFailed", text);
        Assert.DoesNotContain("D0D1D2D3", text);                                  // the unique number
        Assert.DoesNotContain(Convert.ToHexString("SECRET"u8), text);
        Assert.DoesNotContain(Environment.UserName, text, StringComparison.OrdinalIgnoreCase);
        var u = ChipReport.Issue("https://github.com/a/b", c, true, text);
        Assert.StartsWith("https://github.com/a/b/issues/new?template=chip_report.yml&title=", u.AbsoluteUri);
        Assert.Contains(Uri.EscapeDataString(text), u.AbsoluteUri);
        Assert.True(ChipReport.Issue("https://github.com/a/b", c, false, new string('\n', 50_000) + "x").AbsoluteUri.Length <= 6100);
        Assert.False(ChipReport.IsChipProblem("ErrUsbGone") || ChipReport.IsChipProblem("ErrNoChip") || ChipReport.IsChipProblem("") || ChipReport.IsChipProblem(null));
    }

    // ---- another CH347 board ----

    [Fact]
    public void AnotherBoardKeepsItsPins()
    {
        var sim = new SimulatedDevice { Flash = new SimFlash([0xEF, 0x40, 0x16], 4 << 20) };
        using var d = new LoggingDevice(sim);
        d.SetVoltage(1800);
        d.LeavePinsAlone();
        Assert.Equal(0, sim.GpioGet().Dir & 0x50);
        Assert.Equal((3300, 3300), (d.FixedMv, d.GetVoltage()));
        Assert.False(d.SpeedFixed);
        Assert.Equal("ErrVoltageFixed", Key(() => d.SetVoltage(1800)));
        var before = sim.GpioGet();
        d.SetLed(true); d.SetVoltage(3300);
        Assert.Equal(before, sim.GpioGet());
        Assert.NotNull(new Programmer(d, new Host()).Detect(Db));
    }
}
