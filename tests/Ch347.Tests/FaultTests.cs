using System.Diagnostics;
using System.Text;
using Ch347.Core;
using Ch347.Core.Usb;
using Xunit;

namespace Ch347.Tests;

/// <summary>One test for every fault found in the review of version 1.9.1.</summary>
public class FaultTests
{
    static readonly ChipDatabase Db = ChipDatabase.Load();
    static ChipDef Chip(string name) => Db.Chips.First(c => c.Name == name);
    static byte[] Rnd(int n) { var b = new byte[n]; new Random(3).NextBytes(b); return b; }
    static string Key(Action a) => Assert.Throws<ProgrammerException>(a).Key;

    static (SimulatedDevice Dev, SimFlash Flash, Host Host, Programmer Prog, ChipDef Chip) Rig(Action<SimFlash>? setup = null, string name = "W25Q32")
    {
        var c = Chip(name);
        var f = new SimFlash(Convert.FromHexString(c.Id), c.Size) { PageSize = c.PageSize };
        setup?.Invoke(f);
        var d = new SimulatedDevice { Flash = f };
        var h = new Host();
        return (d, f, h, new Programmer(d, h), c);
    }

    static string Temp(string name = "")
    {
        var d = Path.Combine(Path.GetTempPath(), "ch347-fault-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return Path.Combine(d, name);
    }

    // ---- status registers ----

    [Fact]
    public void MisreadStatusNeverSetsLockBits()
    {
        for (int bad = 0; bad < 256; bad++)
            foreach (int reg in new[] { 0x05, 0x35 })
                for (int nth = 0; nth < 10; nth += 3)
                {
                    var (dev, f, _, p, c) = Rig(x => { x.Sr1 = 0x1C; x.Sr2 = 0x02; x.VolatileSr = false; });
                    int seen = 0;
                    dev.Disturb = (w, r) => { if (w[0] == reg && r.Length > 0 && seen++ == nth) r[0] = (byte)bad; };
                    try { p.EraseRange(c, 0, 4096); } catch (ProgrammerException) { }
                    Assert.Equal(0, f.Sr2 & 0x39);
                }
    }

    /// <summary>A line stuck in one position gives the same wrong value every time. The lock bits still must not be written.</summary>
    [Theory, InlineData(0x3B), InlineData(0x01), InlineData(0x08), InlineData(0x7F)]
    public void SteadilyWrongStatusNeverSetsLockBits(byte value)
    {
        var (dev, f, _, p, c) = Rig(x => x.Sr1 = 0x1C);
        dev.Disturb = (w, r) => { if (w[0] == 0x35 && r.Length > 0) r[0] = value; };
        try { p.EraseRange(c, 0, 4096); } catch (ProgrammerException) { }
        Assert.Equal(0, f.Sr2 & 0x39);
    }

    [Theory, InlineData(0x00), InlineData(0x04), InlineData(0x18)]
    public void ComplementProtectIsSeenAndCleared(byte bits)
    {
        var (_, f, h, p, c) = Rig(x => { x.Sr1 = bits; x.Sr2 = 0x42; x.VolatileSr = true; });
        f.Mem.AsSpan(0, 8192).Clear();
        p.EraseRange(c, 0, 4096);
        Assert.True(f.Mem.AsSpan(0, 4096).IndexOfAnyExcept((byte)0xFF) < 0);
        Assert.Contains("LogUnlockedTemp", h.Keys);
        Assert.Equal(2, f.Sr2);
    }

    [Fact]
    public void ComplementProtectHeldByThePinIsReported()
    {
        var (_, _, _, p, c) = Rig(x => { x.Sr2 = 0x40; x.WpPin = true; });
        Assert.Equal("ErrProtected", Key(() => p.EraseRange(c, 0, 4096)));
    }

    /// <summary>An older chip doesn't know the second register and leaves the line floating.</summary>
    [Fact]
    public void FloatingSecondRegisterDoesNotStopAnUnprotectedChip()
    {
        var (dev, f, _, p, c) = Rig();
        int n = 0;
        dev.Disturb = (w, r) => { if (w[0] == 0x35 && r.Length > 0) r[0] = (byte)(++n * 37); };
        f.Mem.AsSpan(0, 4096).Clear();
        p.EraseRange(c, 0, 4096);
        Assert.Equal(0xFF, f.Mem[0]);
        Assert.Equal(0, f.Sr2);
    }

    // ---- voltage ----

    static string? Raise(string id, string? chip, out int? end, int? fixedMv = null)
    {
        var dev = new SimulatedDevice { Flash = id == "" ? null : new SimFlash(Convert.FromHexString(id), 1 << 20), FixedMv = fixedMv };
        string? key = null;
        try { new Programmer(dev, new Host()).RaiseVoltage(Db, chip == null ? null : Chip(chip)); } catch (ProgrammerException e) { key = e.Key; }
        end = dev.GetVoltage();
        return key;
    }

    [Fact]
    public void VoltageIsNotRaisedForALowVoltageChip()
    {
        bool Only(string id, int mv) => Db.FindById(Convert.FromHexString(id)) is { Count: > 0 } l && l.All(c => c.SocketMv == mv);
        var flash = Db.Chips.Where(c => c.Kind == ChipKind.SpiFlash25 && c.Id.Length == 6).ToList();
        var low = flash.First(c => Only(c.Id, 1800));
        var high = flash.First(c => Only(c.Id, 3300));

        Assert.Equal("VoltageRaiseStop", Raise(low.Id, null, out var v)); Assert.Equal(1800, v);
        Assert.Equal("VoltageRaiseStop", Raise(low.Id, high.Name, out v)); Assert.Equal(1800, v);     // the wrong name doesn't help
        Assert.Equal("VoltageRaiseStop", Raise("", low.Name, out v)); Assert.Equal(1800, v);
        Assert.Null(Raise(high.Id, null, out v)); Assert.Equal(3300, v);
        Assert.Null(Raise("", null, out v)); Assert.Equal(3300, v);             // many 3.3 V chips are silent at 1.8 V
        Assert.Null(Raise("777777", null, out v)); Assert.Equal(3300, v);

        var shared = flash.FirstOrDefault(c => c.SocketMv == 3300 && Db.FindById(Convert.FromHexString(c.Id)).Any(o => o.SocketMv == 1800));
        Assert.NotNull(shared);
        Assert.Equal("VoltageRaiseShared", Raise(shared.Id, null, out v)); Assert.Equal(1800, v);
        Assert.Null(Raise(shared.Id, shared.Name, out v)); Assert.Equal(3300, v);
    }

    // ---- chip list and self-description ----

    [Theory, InlineData("330", "ErrChipVoltage"), InlineData("33000", "ErrChipVoltage"), InlineData("0", "ErrChipVoltage"), InlineData("-1800", "ErrChipVoltage"), InlineData("x", "ErrChipList")]
    public void ImpossibleVoltageInTheChipList(string mv, string key) =>
        Assert.Equal(key, Key(() => ChipDatabase.Parse($"25 FLASH,A,B,EF4016,4194304,256,{mv},0", true)));

    [Fact]
    public void ImpossibleSizesInTheChipList()
    {
        Assert.Equal("ErrChipList", Key(() => ChipDatabase.Parse("25 FLASH,A,B,EF4016,4194304,65536,3300,0", true)));
        Assert.Equal("ErrChipList", Key(() => ChipDatabase.Parse("25 FLASH,A,B,EF4016,2147483392,256,3300,0", true)));
        Assert.Single(ChipDatabase.Parse("25 FLASH,A,B,EF4016,4194304,256,1800,0", true));
    }

    [Fact]
    public void SelfDescriptionOnlyGivesEraseCommands()
    {
        Sfdp? Make(uint size, uint erase1, uint erase2, uint page) => Sfdp.Read((a, n) =>
        {
            var b = new byte[0x100];
            Encoding.ASCII.GetBytes("SFDP").CopyTo(b, 0);
            b[11] = 16; b[12] = 0x30;
            void W(int i, uint v) => BitConverter.GetBytes(v).CopyTo(b, 0x30 + (i - 1) * 4);
            W(2, size); W(8, erase1); W(9, erase2); W(11, page << 4);
            return b[a..(a + n)];
        });
        var good = Make((4 << 23) - 1, 0x520F200C, 0x0000D810, 8)!;
        Assert.Equal([(4096, (byte)0x20), (32768, (byte)0x52), (65536, (byte)0xD8)], good.EraseTypes);
        Assert.Equal(256, good.PageSize);
        var bad = Make((4 << 23) - 1, 0x010C200C, 0xD818C70C, 15)!;     // write status, chip erase, and a sector larger than the chip
        Assert.Equal([(4096, (byte)0x20)], bad.EraseTypes);
        Assert.Equal(256, bad.PageSize);
        Assert.Null(Make((4 << 23) - 1 + 8 * 256, 0x200C, 0, 8));
    }

    // ---- files ----

    [Fact]
    public void SameFileIsRecognized()
    {
        string a = Temp("a.bin"), b = Path.Combine(Path.GetDirectoryName(a)!, "b.bin");
        File.WriteAllBytes(a, [1]); File.WriteAllBytes(b, [1]);
        Assert.True(ImageFile.SameFile(a, a));
        Assert.True(ImageFile.SameFile(a, Path.Combine(Path.GetDirectoryName(a)!, ".", "a.bin")));
        Assert.False(ImageFile.SameFile(a, b));
        Assert.False(ImageFile.SameFile(a, a + "x"));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(ImageFile.SameFile(a, a.ToUpperInvariant()));
            Assert.True(ImageFile.SameFile(a, @"\\?\" + a));            // another name for the same file, like a mapped drive
        }
        File.WriteAllBytes(a, [2]);                                     // nothing stays locked
    }

    [Fact]
    public void SavingIsCheckedBeforehand()
    {
        var a = Temp("a.bin"); var dir = Path.GetDirectoryName(a)!;
        ImageFile.CheckCanSave(a);
        Assert.Empty(Directory.GetFileSystemEntries(dir));              // leaves nothing behind
        File.WriteAllBytes(a, [1, 2, 3]);
        ImageFile.CheckCanSave(a);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(a));
        Assert.Equal([a], Directory.GetFileSystemEntries(dir));
        Assert.Equal("ErrCantSave", Key(() => ImageFile.CheckCanSave(dir)));
        Assert.ThrowsAny<IOException>(() => ImageFile.CheckCanSave(Path.Combine(dir, "none", "x.bin")));
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal("ErrCantSave", Key(() => ImageFile.CheckCanSave("NUL")));
        using (new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.ThrowsAny<IOException>(() => ImageFile.CheckCanSave(a));
        File.SetAttributes(a, FileAttributes.ReadOnly);
        Assert.Throws<UnauthorizedAccessException>(() => ImageFile.CheckCanSave(a));
        File.SetAttributes(a, FileAttributes.Normal);
    }

    [Fact]
    public void RescueGoesToTheFirstFolderThatWorks()
    {
        var a = Temp("file"); File.WriteAllBytes(a, []);
        var good = Path.Combine(Path.GetDirectoryName(a)!, "new");
        var f = ImageFile.SaveSomewhere("r.bin", [1, 2], Path.Combine(a, "under a file"), "", good);
        Assert.Equal(Path.Combine(good, "r.bin"), f);
        Assert.Equal([1, 2], File.ReadAllBytes(f));
        Assert.NotEqual(f, ImageFile.SaveSomewhere("r.bin", [3], good));
        Assert.Equal([1, 2], File.ReadAllBytes(f));
        Assert.Throws<IOException>(() => ImageFile.SaveSomewhere("r.bin", [1], Path.Combine(a, "x")));
    }

    [Fact]
    public void HexTextUnderAnotherNameIsNoticed()
    {
        string? Note(byte[] d, string name = "a.bin") { var f = Temp(name); File.WriteAllBytes(f, d); var i = ImageFile.Load(f); if (!name.EndsWith("hex")) Assert.Equal(d, i.Data); return i.NoteKey; }
        var hex = Encoding.ASCII.GetBytes(ImageFile.ToHex(Rnd(100)));
        Assert.Equal("LogLooksHex", Note(hex));
        Assert.Equal("LogLooksHex", Note([0xEF, 0xBB, 0xBF, .. hex]));
        Assert.Equal("LogLooksSrec", Note(Encoding.ASCII.GetBytes("S00600004844521B\r\nS1130000285F245F2212226A000424290008237C2A\r\n")));
        Assert.Null(Note(Encoding.ASCII.GetBytes(":10000000 this is only text")));
        Assert.Null(Note(Encoding.ASCII.GetBytes("S1 text")));
        Assert.Null(Note(Rnd(1000)));
        Assert.Null(Note([(byte)':']));
        var marked = Temp("a.hex"); File.WriteAllBytes(marked, [0xEF, 0xBB, 0xBF, .. hex]);
        Assert.Equal(Rnd(100), ImageFile.Load(marked).Data);
    }

    // ---- made-up images ----

    [Fact]
    public void PartitionsStayInsideTheData()
    {
        var d = Rnd(0x20000);
        Encoding.ASCII.GetBytes("mtdparts=x:9223372036854775807k(a),17179869184g(b),99999999999999999999m(c),-(d)\0").CopyTo(d, 0x100);
        foreach (var p in ImageInfo.Analyze(d).Partitions) Assert.InRange((long)p.Start + p.Length, 0, d.Length);

        d = Enumerable.Repeat((byte)0xFF, 0x8040).ToArray();            // ends inside the ESP32 table
        d[0] = 0xE9;
        new byte[] { 0xAA, 0x50, 1, 2, 0, 0x10, 0, 0, 0, 0x10, 0, 0, (byte)'n', 0 }.CopyTo(d, 0x8000);
        var l = ImageInfo.Analyze(d).Partitions;
        Assert.Contains(l, p => p.Name == "partition table");
        foreach (var p in l) Assert.InRange((long)p.Start + p.Length, 0, d.Length);
    }

    [Fact]
    public void FalseBootSettingsDontTakeMinutes()
    {
        static byte[] Fill(int n, string s) { var t = Encoding.ASCII.GetBytes(s); var d = new byte[n]; for (int i = 0; i < n; i++) d[i] = t[i % t.Length]; return d; }
        foreach (var d in new[] { Fill(16 << 20, "a=b\0"), Fill(16 << 20, "bootcmd="), Fill(16 << 20, "bootcmd=x\0"), Fill(16 << 20, "mtdparts=") })
        {
            var sw = Stopwatch.StartNew();
            UBootEnv.FindAll(d); ImageInfo.Analyze(d);
            Assert.True(sw.ElapsedMilliseconds < 15_000, $"{sw.ElapsedMilliseconds} ms");
            Console.WriteLine($"false settings: {sw.ElapsedMilliseconds} ms");
        }
    }
}
