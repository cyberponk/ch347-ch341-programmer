using System.Text;
using Ch347.Core;
using Ch347.Core.Usb;
using Xunit;

namespace Ch347.Tests;

sealed class Host : IOpHost
{
    public readonly List<string> Keys = [];
    public readonly CancellationTokenSource Cts = new();
    public bool Strict = true;
    public Action<long, long>? OnProgress;
    public CancellationToken Token => Cts.Token;
    public bool StrictId => Strict;
    public void Log(LogLevel level, string key, params object[] args) { Keys.Add(key); L.En(key, args); }
    public readonly List<(int Address, byte[] Data)> Rescued = [];
    public void Rescue(int address, byte[] oldData) => Rescued.Add((address, oldData));
    public void Progress(long done, long total) { Assert.InRange(done, 0, total); OnProgress?.Invoke(done, total); }
}

public class FlashTests
{
    static readonly ChipDatabase Db = ChipDatabase.Load();
    static ChipDef Chip(string name) => Db.Chips.First(c => c.Name == name);
    static byte[] Rnd(int n, int seed = 1) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }

    static (SimulatedDevice, SimFlash, Host, Programmer, ChipDef) Rig(string name, Action<SimFlash>? setup = null)
    {
        var c = Chip(name);
        var f = new SimFlash(Convert.FromHexString(c.Id), c.Size) { PageSize = c.PageSize, DieSize = c.DieSize };
        setup?.Invoke(f);
        var d = new SimulatedDevice { Flash = f };
        var h = new Host();
        return (d, f, h, new Programmer(d, h), c);
    }

    [Theory]
    [InlineData("W25Q32")]            // ordinary
    [InlineData("M25P05")]            // 128-byte pages
    [InlineData("MX25V5126F")]        // 32-byte pages: the original wrote 256 and wrapped
    [InlineData("MX25L25635F")]       // 4-byte mode
    [InlineData("S25FL256S")]         // 4-byte opcodes
    [InlineData("SST25VF016B")]       // word AAI
    [InlineData("SST25VF512")]        // byte programming, 2-byte ID
    [InlineData("AT25DF081A")]        // protected at power-up
    public void AutoWritesEveryKindOfChip(string name)
    {
        var (_, f, h, p, c) = Rig(name, x =>
        {
            x.Sst = name.StartsWith("SST");
            if (c0(name).Flags.HasFlag(ChipFlags.ProtectedAtPowerUp)) { x.Sr1 = 0x0C; x.ProtectMask = 0x0C; }
        });
        f.Mem.AsSpan().Fill(0x5A);
        var data = Rnd(Math.Min(c.Size, name.StartsWith("SST") ? 20001 : c.Size));
        if (c.Size > 32 << 20) data = data[..(33 << 20)];
        Assert.True(p.Auto(c, 0, data, AutoOptions.Default));
        Assert.True(f.Mem.AsSpan(0, data.Length).SequenceEqual(data));
        Assert.Empty(f.Violations);
        Assert.False(f.FourByteMode);
        static ChipDef c0(string n) => Chip(n);
    }

    [Fact]
    public void OddStartAndLength()
    {
        foreach (var name in new[] { "W25Q32", "SST25VF016B", "M25P05" })
        {
            var (_, f, _, p, c) = Rig(name, x => x.Sst = name.StartsWith("SST"));
            var data = Rnd(1003);
            p.Write(c, 77, data);
            Assert.Equal(data, f.Mem[77..1080]);
            Assert.True(f.Mem[..77].All(b => b == 0xFF) && f.Mem[1080..5000].All(b => b == 0xFF));
            Assert.Empty(f.Violations);
            Assert.Equal(data, p.Read(c, 77, 1003));
            Assert.Equal(0, p.Verify(c, 77, data).Count);
        }
    }

    [Fact]
    public void SkipsBlankPages()
    {
        var (_, f, _, p, c) = Rig("W25Q32");
        var d = new byte[1 << 20];
        d.AsSpan().Fill(0xFF);
        d[70000] = 1;
        p.Write(c, 0, d);
        Assert.Equal(1, f.Programs);
    }

    [Fact]
    public void FourByteModeIsLeftEvenAfterAnError()
    {
        var (_, f, h, p, c) = Rig("MX25L25635F");
        h.OnProgress = (d, t) => { if (d > t / 2) h.Cts.Cancel(); };
        Assert.Throws<OperationCanceledException>(() => p.Read(c, 0, 1 << 20));
        Assert.False(f.FourByteMode);
    }

    [Fact]
    public void TwoDiePackage()
    {
        var (_, f, _, p, c) = Rig("W25M512JV");
        f.Mem.AsSpan().Fill(0);
        p.Erase(c);
        Assert.Equal(2, f.Erases);
        var d = Rnd(10000);
        p.Write(c, (32 << 20) - 5000, d);
        Assert.Equal(d, f.Mem.AsSpan((32 << 20) - 5000, 10000).ToArray());
        Assert.Equal(d, p.Read(c, (32 << 20) - 5000, 10000));
    }

    [Fact]
    public void WrongOrMissingChip()
    {
        var (dev, f, h, p, c) = Rig("W25Q32");
        Assert.Equal("ErrWrongChip", Assert.Throws<ProgrammerException>(() => p.Erase(Chip("W25Q64"))).Key);
        Assert.Equal(0, f.Erases);
        h.Strict = false;
        p.Read(Chip("W25Q32BV") with { Id = "123456" }, 0, 16);
        Assert.Contains("LogIdDiffers", h.Keys);
        h.Strict = true;
        dev.Flash = null;
        Assert.Equal("ErrNoChip", Assert.Throws<ProgrammerException>(() => p.Read(c, 0, 16)).Key);
        Assert.Null(p.Detect(Db));
    }

    [Fact]
    public void ChipRemovedWhileReadingIsAnError()
    {
        // The original returned FF for the rest and reported success.
        var (_, f, h, p, c) = Rig("W25Q32");
        h.OnProgress = (d, t) => { if (d > t / 2) f.Removed = true; };
        Assert.Equal("ErrChipLost", Assert.Throws<ProgrammerException>(() => p.Read(c, 0, 1 << 20)).Key);
        f.Removed = false;
        Assert.Equal("ErrChipLost", Assert.Throws<ProgrammerException>(() => p.BlankCheck(c)).Key);
    }

    [Fact]
    public void ChipRemovedWhileWriting()
    {
        var (_, f, h, p, c) = Rig("W25Q32");
        h.OnProgress = (d, t) => { if (d > t / 2) f.Removed = true; };
        Assert.Equal("ErrChipLost", Assert.Throws<ProgrammerException>(() => p.Write(c, 0, Rnd(100000))).Key);
    }

    [Fact]
    public void UnpluggedAnywhere()
    {
        for (int n = 0; n < 400; n += 7)
        {
            var (dev, _, _, p, c) = Rig("M25P05");
            dev.TransfersUntilUnplug = n;
            Assert.Equal("ErrUsbGone", Assert.Throws<ProgrammerException>(() => p.Auto(c, 0, Rnd(65536), AutoOptions.Default)).Key);
        }
    }

    [Theory]
    [InlineData(true, false, "LogUnlockedTemp")]
    [InlineData(false, false, "LogUnlocked")]
    [InlineData(false, true, null)]
    public void WriteProtection(bool isVolatile, bool wpPin, string? log)
    {
        var (_, f, h, p, c) = Rig("W25Q32", x => { x.Sr1 = 0x1C; x.Sr2 = 0x02; x.VolatileSr = isVolatile; x.WpPin = wpPin; });
        f.Mem[5] = 0;
        if (log == null)
        {
            Assert.Equal("ErrProtected", Assert.Throws<ProgrammerException>(() => p.Erase(c)).Key);
            return;
        }
        p.Erase(c);
        Assert.Contains(log, h.Keys);
        Assert.Equal(0xFF, f.Mem[5]);
        Assert.Equal(2, f.Sr2);           // quad-enable bit kept
    }

    [Fact]
    public void ReadingNeverUnlocks()
    {
        var (_, f, _, p, c) = Rig("W25Q32", x => x.Sr1 = 0x1C);
        p.Read(c, 0, 5000); p.Verify(c, 0, new byte[10]); p.BlankCheck(c);
        Assert.Equal(0x1C, f.Sr1);
    }

    [Fact]
    public void BlockEraseWhenChipEraseIsUnknown()
    {
        var (_, f, h, p, c) = Rig("W25Q32", x => x.NoChipErase = true);
        f.Mem.AsSpan().Fill(0);
        p.Erase(c);
        Assert.Contains("LogBlockErase", h.Keys);
        Assert.Equal(64, f.SectorErases);
        Assert.True(f.Mem.AsSpan().IndexOfAnyExcept((byte)0xFF) < 0);
    }

    [Fact]
    public void ChipEraseOpcodeFollowsTheList()
    {
        var (_, f, _, p, c) = Rig("N25Q256A13", x => x.C7Only = true);
        f.Mem[0] = 0;
        p.Erase(c);
        Assert.Equal(1, f.Erases);
    }

    [Fact]
    public void EraseRangeKeepsNeighbours()
    {
        var (_, f, _, p, c) = Rig("W25Q32");
        f.Mem.AsSpan().Fill(0x11);
        p.EraseRange(c, 0x1100, 0x20000);
        Assert.Equal(0x11, f.Mem[0xFFF]);
        Assert.True(f.Mem.AsSpan(0x1000, 0x21000).IndexOfAnyExcept((byte)0xFF) < 0);
        Assert.Equal(0x11, f.Mem[0x22000]);
        f.NoSectorErase = true;
        Assert.Throws<ProgrammerException>(() => p.EraseRange(c, 0x100000, 0x1000));
    }

    [Fact]
    public void SmartWriteTouchesOnlyWhatDiffers()
    {
        var (_, f, _, p, c) = Rig("W25Q32");
        var img = Rnd(c.Size);
        img.CopyTo(f.Mem, 0);
        var part = f.Mem[0x3010..0x3020].Select(b => (byte)~b).ToArray();
        Assert.Equal((1, 1), p.SmartWrite(c, 0x3010, part));
        part.CopyTo(img, 0x3010);
        Assert.True(f.Mem.AsSpan().SequenceEqual(img));
        Assert.Equal(1, f.SectorErases);
        Assert.Equal((0, 1024), p.SmartWrite(c, 0, img));
        Assert.Equal(1, f.SectorErases);
        Assert.Empty(f.Violations);
    }

    [Fact]
    public void SmartWriteDoesNotEraseWhenOnlyBitsAreCleared()
    {
        var (_, f, _, p, c) = Rig("W25Q32");
        p.SmartWrite(c, 100, [1, 2, 3]);
        Assert.Equal(0, f.SectorErases);
        Assert.Equal(new byte[] { 1, 2, 3 }, f.Mem[100..103]);
    }

    [Fact]
    public void VerifyReportsDifferences()
    {
        var (_, f, h, p, c) = Rig("W25Q32");
        var d = Rnd(100000);
        d.CopyTo(f.Mem, 0);
        f.Mem.AsSpan(10, 70000).Fill(0);       // more than 65535: the original's counter was 16 bits wide
        var r = p.Verify(c, 0, d);
        Assert.Equal(d.AsSpan(10, 70000).ToArray().Count(b => b != 0), r.Count);
        Assert.False(p.ReportVerify(r));
    }

    [Fact]
    public void AutoRules()
    {
        var (_, f, h, p, c) = Rig("W25Q32");
        f.Mem[0] = 0x12;
        Assert.Equal("ErrNoData", Assert.Throws<ProgrammerException>(() => p.Auto(c, 0, null, AutoOptions.Default)).Key);
        Assert.Equal(0x12, f.Mem[0]);          // nothing erased
        Assert.Equal("ErrRange", Assert.Throws<ProgrammerException>(() => p.Auto(c, 0, new byte[c.Size + 1], AutoOptions.Default)).Key);
        Assert.Equal(0x12, f.Mem[0]);
        byte[]? saved = null;
        Assert.True(p.Auto(c, 0, Rnd(5000), AutoOptions.Default, b => saved = b));
        Assert.Equal(0x12, saved![0]);
        Assert.Equal(c.Size, saved.Length);
    }

    [Fact]
    public void EveryListedFlashChipStarts()
    {
        foreach (var c in Db.Chips.Where(c => c.Kind == ChipKind.SpiFlash25 && c.Size <= 2 << 20 && c.Id.Length is 4 or 6))
        {
            if (c.Id.Length == 4 && c.Size > 2 << 20) continue;
            var f = new SimFlash(Convert.FromHexString(c.Id), c.Size) { PageSize = c.PageSize, Sst = c.Id.StartsWith("BF") };
            var p = new Programmer(new SimulatedDevice { Flash = f }, new Host());
            var d = Rnd(700);
            Assert.True(p.Auto(c, 0, d, AutoOptions.Default), c.Name);
            Assert.True(f.Violations.Count == 0, c + ": " + string.Join(", ", f.Violations.Distinct()));
        }
    }

    [Fact]
    public void DetectAndSfdp()
    {
        var (dev, f, _, p, c) = Rig("W25Q32", x => x.HasSfdp = true);
        var r = p.Detect(Db)!;
        Assert.Contains(r.Matches, m => m.Name == "W25Q32");
        Assert.All(r.Matches, m => Assert.Equal(3, m.EraseTypes.Count));
        dev.Flash = new SimFlash([0x77, 0x77, 0x77], 32 << 20) { HasSfdp = true };
        r = p.Detect(Db)!;
        Assert.Empty(r.Matches);
        var made = Programmer.FromSfdp(r.Id, r.Sfdp, 3300)!;
        Assert.Equal(32 << 20, made.Size);
        var d = Rnd(3000);
        Assert.True(p.Auto(made, (32 << 20) - 3000, d, AutoOptions.Default));
        Assert.Equal(d, dev.Flash.Mem[^3000..]);
        dev.Flash = new SimFlash([0xBF, 0x48], 65536);
        Assert.Contains(p.Detect(Db)!.Matches, m => m.Name == "SST25VF512");
    }

    [Fact]
    public void Voltage()
    {
        var d = new SimulatedDevice();
        Assert.Equal(1800, d.GetVoltage());
        d.SetVoltage(3300);
        Assert.Equal(3300, d.GetVoltage());
        Assert.Equal(0, d.GpioLevel & 0x40);
        d.SetLed(true); d.SetLed(false);
        Assert.Equal(3300, d.GetVoltage());
    }

    [Fact]
    public void VoltageWhenPinAlwaysReadsHigh()
    {
        // As logged on a real V2.13 board: set 40/40/00, read back dir 50, level FF.
        var d = new SimulatedDevice { VoltagePinReadsHigh = true, VoltageSet = null };
        Assert.Null(d.GetVoltage());                      // high is no proof of 1.8 V
        d.SetVoltage(3300);
        Assert.Equal(0, d.GpioLevel & 0x40);
        Assert.Equal(3300, d.GetVoltage());
        d.SetLed(true); d.SetLed(false);
        Assert.Equal(3300, d.GetVoltage());
        d.SetVoltage(1800);
        Assert.Equal(0x40, d.GpioLevel & 0x40);
        Assert.Equal(1800, d.GetVoltage());
    }
}

public class EepromTests
{
    [Fact]
    public void EverySize()
    {
        foreach (var c in ChipDatabase.Load().Chips.Where(c => c.Kind == ChipKind.I2cEeprom24).DistinctBy(c => (c.Size, c.PageSize)))
        {
            var e = new SimEeprom(c.Size, c.PageSize);
            var p = new Programmer(new SimulatedDevice { Eeprom = e }, new Host());
            var d = new byte[c.Size];
            new Random(3).NextBytes(d);
            Assert.True(p.Auto(c, 0, d, AutoOptions.Default), c.Name);
            Assert.True(e.Mem.AsSpan().SequenceEqual(d), c.Name);
            Assert.Equal(d, p.Read(c, 0, c.Size));
            p.EraseRange(c, 3, 20);
            Assert.Equal(d[2], e.Mem[2]); Assert.Equal(0xFF, e.Mem[3]); Assert.Equal(0xFF, e.Mem[22]); Assert.Equal(d[23], e.Mem[23]);
            Assert.Equal(1, p.SmartWrite(c, 0, d).Changed > 0 ? 1 : 0);
            Assert.True(e.Mem.AsSpan().SequenceEqual(d));
            p.Erase(c);
            Assert.Null(p.BlankCheck(c));
        }
    }

    [Fact]
    public void Missing()
    {
        var c = ChipDatabase.Load().Chips.First(c => c.Name == "24C02");
        var p = new Programmer(new SimulatedDevice(), new Host());
        Assert.Equal("ErrNoEeprom", Assert.Throws<ProgrammerException>(() => p.Read(c, 0, 10)).Key);
    }

    [Fact]
    public void DetectAndDiagnosticsWithoutChip()
    {
        var d = new SimulatedDevice();
        Assert.Null(new Programmer(d, new Host()).Detect(ChipDatabase.Load()));
        Assert.Empty(I2cEepromEngine.Scan(d)!);
        Assert.Equal(0, Diagnostics.Run(d, 2, _ => { }));
    }

    [Fact]
    public void ReadingWithTooBigTypeChangesNothing()
    {
        var e = new SimEeprom(256, 8);
        var d = new SimulatedDevice { Eeprom = e };
        new Programmer(d, new Host()).Read(ChipDatabase.Load().Chips.First(c => c.Name == "24C256"), 0, 0x80);
        Assert.Equal(0, Diagnostics.Run(d, 2, _ => { }));
        Assert.All(e.Mem, b => Assert.Equal(0xFF, b));
    }

    [Fact]
    public void DebugLogWritesCallsAndCountsRepeats()
    {
        var w = new StringWriter();
        DebugLog.ToWriter(w);
        try
        {
            using var d = new LoggingDevice(new SimulatedDevice());
            Assert.False(d.I2cTransfer([0xA0], []));
            Assert.False(d.I2cTransfer([0xA0], []));
            d.GpioGet();
        }
        finally { DebugLog.Stop(); }
        Assert.Contains("I2C > A0 NO ACK", w.ToString());
        Assert.Contains("(the line above 1 more times)", w.ToString());
        Assert.Contains("GpioGet dir=50 level=50", w.ToString());
    }
}

public class FileTests
{
    static string Tmp(string ext, byte[] d) { var p = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ext); File.WriteAllBytes(p, d); return p; }

    [Fact]
    public void HexRoundTrip()
    {
        var d = new byte[200001];
        new Random(5).NextBytes(d);
        Assert.Equal(d, ImageFile.FromHex(ImageFile.ToHex(d)).Data);
    }

    [Fact]
    public void HexDetails()
    {
        var r = ImageFile.FromHex(":020000040800F2\n:0400100001020304E2\r\n:00000001FF\n");
        Assert.Equal(20, r.Data.Length);
        Assert.Equal(new byte[] { 0xFF, 1, 2, 3, 4 }, r.Data[15..]);
        Assert.Equal("LogHexOrigin", r.NoteKey);
        void Bad(string key, string t) => Assert.Equal(key, Assert.Throws<ProgrammerException>(() => ImageFile.FromHex(t)).Key);
        Bad("ErrHexSum", ":0400100001020305E2\n:00000001FF\n");
        Bad("ErrHexLine", ":04001000010203\n");
        Bad("ErrHexLine", "hello");
        Bad("ErrHexEnd", ":0400100001020304E2\n");
        Bad("ErrFileEmpty", ":00000001FF\n");
    }

    [Fact]
    public void Capsule()
    {
        var raw = new byte[0x800 + 0x10000];
        raw[0x800] = 0x42;
        Assert.Equal((0x10000, 0x42), (ImageFile.FromCapsule(raw).Data.Length, ImageFile.FromCapsule(raw).Data[0]));
        var big = new byte[0x1000 + 0x10000];
        BitConverter.TryWriteBytes(big.AsSpan(16), 0x1000);
        Assert.Equal(0x10000, ImageFile.FromCapsule(big).Data.Length);
        Assert.Equal("LogCapNoHeader", ImageFile.FromCapsule(new byte[1234]).NoteKey);
    }

    [Fact]
    public void Merge()
    {
        string a = Tmp(".bin", [1, 2, 3]), b = Tmp(".bin", [9]);
        Assert.Equal(new byte[] { 1, 2, 3, 0xAA, 0xAA, 9 }, ImageFile.Merge([new(b, 5), new(a, 0)], 0xAA));
        Assert.Equal("ErrMergeOverlap", Assert.Throws<ProgrammerException>(() => ImageFile.Merge([new(a, 0), new(b, 2)], 0)).Key);
        Assert.Equal("ErrMergeCount", Assert.Throws<ProgrammerException>(() => ImageFile.Merge([new(a, 0)], 0)).Key);
        File.Delete(a); File.Delete(b);
    }

    [Fact]
    public void SaveReplacesSafely()
    {
        var p = Tmp(".bin", [1]);
        ImageFile.Save(p, [4, 5]);
        Assert.Equal(new byte[] { 4, 5 }, File.ReadAllBytes(p));
        Assert.False(File.Exists(p + ".tmp~"));
        File.Delete(p);
    }

    [Fact]
    public void Buffer()
    {
        var b = new ByteBuffer();
        b.Load([1, 2, 3, 1, 2, 9], false);
        b.Set(1, [7, 7]); b.Fill(3, 3, 0);
        b.Undo(); b.Undo();
        Assert.Equal(new byte[] { 1, 2, 3, 1, 2, 9 }, b.Data);
        b.Redo();
        Assert.Equal(new byte[] { 1, 7, 7, 1, 2, 9 }, b.Data);
        Assert.Throws<ProgrammerException>(() => b.Fill(4, 3, 0));
        Assert.Equal(0x1A2B, ByteBuffer.ParseAddress("0x1A2B"));
        Assert.Equal(0x10, ByteBuffer.ParseAddress(" 10h "));
        Assert.Null(ByteBuffer.ParseAddress("xyz"));
        Assert.Null(ByteBuffer.ParseAddress("FFFFFFFF"));
        Assert.Null(ByteBuffer.ParseHex("123"));
        Assert.Equal(new byte[] { 0x55, 0xAA }, ByteBuffer.ParseHex("55 aa"));
    }

    [Fact]
    public void ChecksumLikeTheOriginal() => Assert.Equal(0x2FDu, Checksums.Sum([0xFF, 0xFF, 0xFF]));

    [Fact]
    public void FastChecksumIsTheSame()
    {
        var b = new byte[70_001];
        new Random(4).NextBytes(b);
        foreach (int n in new[] { 0, 1, 2047, 2048, 4095, 4096, 4097, 8192, 70_001 })
            Assert.Equal((uint)b.Take(n).Sum(x => x), Checksums.Sum(b.AsSpan(0, n)));
        b.AsSpan().Fill(0xFF);
        Assert.Equal(70_001u * 255, Checksums.Sum(b));
    }

    [Fact]
    public void DamagedFilesGiveAnErrorNotACrash()
    {
        var r = new Random(6);
        var good = ImageFile.ToHex(new byte[300]).ToCharArray();
        for (int i = 0; i < 3000; i++)
        {
            var t = (char[])good.Clone();
            for (int k = r.Next(1, 6); k > 0; k--) t[r.Next(t.Length)] = (char)r.Next(1, 200);
            try { ImageFile.FromHex(new string(t)); } catch (ProgrammerException) { }
            var raw = new byte[r.Next(1, 9000)];
            r.NextBytes(raw);
            try { ImageFile.FromCapsule(raw); } catch (ProgrammerException) { }
            try { ChipDatabase.Parse(new string(t) + "\n25 FLASH,A,B," + (char)r.Next(32, 200) + ",1,1,1,1", true); } catch (ProgrammerException) { }
        }
    }

    [Fact]
    public void EveryHexExtensionIsSavedAsHex()
    {
        foreach (var ext in new[] { ".hex", ".ihx", ".IHEX" })
        {
            var f = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ext);
            try { ImageFile.Save(f, [1, 2, 3]); Assert.StartsWith(":", File.ReadAllText(f)); Assert.Equal([1, 2, 3], ImageFile.Load(f).Data); }
            finally { File.Delete(f); }
        }
    }

    [Fact]
    public void ListAndTexts()
    {
        var db = ChipDatabase.Load();
        Assert.True(db.Chips.Count > 1000);
        Assert.All(db.Chips.Where(c => c.Kind != ChipKind.DataFlash45), c => Assert.True((c.Size & (c.Size - 1)) == 0, c.ToString()));
        Assert.Equal("ErrChipList", Assert.Throws<ProgrammerException>(() => ChipDatabase.Parse("25 FLASH,A,B,EF4016,x,256,3300,0", true)).Key);
        var line = ChipDatabase.ToCsvLine(db.Chips[0]);
        Assert.Equal(db.Chips[0].Name, ChipDatabase.Parse(line, true)[0].Name);
        var en = L.Table("en");
        foreach (var (code, _) in L.Languages) Assert.Equal(en.Keys.Order(), L.Table(code).Keys.Order());
    }
}

public class OtherChipTests
{
    static readonly ChipDatabase Db = ChipDatabase.Load();
    static byte[] Rnd(int n, int seed = 1) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }
    static (Host, Programmer) Rig(ISimSpi chip) { var h = new Host(); return (h, new Programmer(new SimulatedDevice { Spi = chip }, h)); }

    [Fact]
    public void EverySpiEepromSize()
    {
        foreach (var c in Db.Chips.Where(c => c.Kind == ChipKind.SpiEeprom95).DistinctBy(c => (c.Size, c.PageSize)))
        {
            var s = new SimSpiEeprom(c.Size, c.PageSize) { Protect = 0x0C };
            var (h, p) = Rig(s);
            var data = Rnd(c.Size);
            Assert.True(p.Auto(c, 0, data, new AutoOptions(true, true, true, true, true)), c.ToString());
            Assert.Equal(data, s.Mem);
            Assert.Contains("LogUnlocked", h.Keys);
            p.Write(c, 5, [1, 2, 3, 4, 5, 6, 7, 8, 9]);
            Assert.Equal(new byte[] { data[4], 1, 2, 3, 4, 5, 6, 7, 8, 9, data[14] }, s.Mem[4..15]);
            Assert.Equal((1, 1), p.SmartWrite(c, 3, [0x77]) is var r ? (r.Changed, r.Total) : default);
        }
    }

    [Fact]
    public void SpiEepromIsRecognizedButNothingElseIs()
    {
        var (_, p) = Rig(new SimSpiEeprom(8192, 32));
        Assert.Null(p.Detect(Db));
        Assert.True(p.SpiEepromAnswers);
        foreach (var d in new[] { new SimulatedDevice(), new SimulatedDevice { Disturb = (_, r) => r.AsSpan().Clear() } })
        {
            var q = new Programmer(d, new Host());
            Assert.Null(q.Detect(Db));
            Assert.False(q.SpiEepromAnswers);
            Assert.Equal("ErrNoSpiEeprom", Assert.Throws<ProgrammerException>(() => q.Read(Db.Chips.First(c => c.Kind == ChipKind.SpiEeprom95), 0, 16)).Key);
        }
    }

    [Fact]
    public void FramIsFoundByItsId()
    {
        var (_, p) = Rig(new SimSpiEeprom(32768, 256) { Id = [0x04, 0x7F, 0x25] });
        Assert.All(p.Detect(Db)!.Matches, c => Assert.Equal(ChipKind.SpiEeprom95, c.Kind));
    }

    [Theory]
    [InlineData("W25N01GV", false)]
    [InlineData("GD5F1GQ5UExxG", false)]
    [InlineData("GD5F1GQ4UFxxG", true)]
    public void Nand(string name, bool idAtOnce)
    {
        var c = Db.Chips.Single(x => x.Name == name) with { Size = 1 << 20 };
        var id = Convert.FromHexString(c.Id);
        var s = new SimNand(id, c.Size) { IdAtOnce = idAtOnce };
        s.BadBlocks.Add(2);
        s.Mem.AsSpan().Fill(0x5A);
        var (h, p) = Rig(s);
        Assert.Contains(p.Detect(Db)!.Matches, m => m.Name == name);
        var data = Rnd(c.Size);
        Assert.True(p.Auto(c, 0, data, new AutoOptions(true, true, true, true, true)));
        Assert.Contains("LogBadBlock", h.Keys);
        const int b = 131072;
        Assert.True(s.Mem.AsSpan(0, 2 * b).SequenceEqual(data.AsSpan(0, 2 * b)) && s.Mem.AsSpan(3 * b).SequenceEqual(data.AsSpan(3 * b)));
        Assert.All(s.Mem[(2 * b)..(3 * b)], x => Assert.Equal(0x5A, x));
        Assert.Equal(data[1000..9000], p.Read(c, 1000, 8000));

        // a small change: only its block, erased first, neighbours kept
        Assert.Equal((1, 1), p.SmartWrite(c, 5000, [1, 2, 3]));
        data[5000] = 1; data[5001] = 2; data[5002] = 3;
        Assert.True(s.Mem.AsSpan(0, 2 * b).SequenceEqual(data.AsSpan(0, 2 * b)));
        p.EraseRange(c, 3 * b, 10);
        Assert.All(s.Mem[(3 * b)..(4 * b)], x => Assert.Equal(0xFF, x));
        Assert.Empty(s.Violations);
        Assert.Equal(0x01, s.Config);                     // put back as it was
    }

    [Fact]
    public void NandReportsLostPages()
    {
        var c = Db.Chips.Single(x => x.Name == "W25N01GV") with { Size = 1 << 20 };
        var s = new SimNand([0xEF, 0xAA, 0x21], c.Size);
        s.BadEccPages.Add(7);
        var (h, p) = Rig(s);
        p.Read(c, 0, c.Size);
        Assert.Equal(1, h.Keys.Count(k => k == "LogNandEcc"));
        Assert.Contains("LogNandEccSum", h.Keys);
        Assert.Equal("ErrWrongChip", Assert.Throws<ProgrammerException>(() => Rig(new SimNand([0xC8, 0x51], c.Size)).Item2.Erase(c)).Key);
    }

    [Theory]
    [InlineData("AT45DB161")]
    [InlineData("AT45DB161 (512-byte pages)")]
    [InlineData("AT45DB041")]
    public void DataFlash(string name)
    {
        var c = Db.Chips.Single(x => x.Name == name);
        var s = new SimDataFlash(Convert.FromHexString(c.Id), c.Size, c.PageSize);
        var (_, p) = Rig(s);
        Assert.Equal(name, Assert.Single(p.Detect(Db)!.Matches).Name);
        var data = Rnd(c.Size);
        Assert.True(p.Auto(c, 0, data, AutoOptions.Default));
        Assert.Equal(data, s.Mem);
        p.Write(c, c.PageSize + 3, [9, 8, 7]);              // the rest of the page stays
        new byte[] { 9, 8, 7 }.CopyTo(data, c.PageSize + 3);
        Assert.Equal(data, s.Mem);
        var other = Db.Chips.First(x => x.Id == c.Id && x.PageSize != c.PageSize);
        Assert.Equal("ErrDataFlashPage", Assert.Throws<ProgrammerException>(() => p.Read(other, 0, 16)).Key);
    }

    [Fact]
    public void ReadUntilSameSurvivesABadContact()
    {
        var c = Db.Chips.First(x => x.Name == "W25X10AV");
        var f = new SimFlash(Convert.FromHexString(c.Id), c.Size);
        Rnd(c.Size).CopyTo(f.Mem, 0);
        int reads = 0, ids = 0;
        var d = new SimulatedDevice { Flash = f };
        d.Disturb = (w, r) =>
        {
            if (w[0] == 0x9F && ++ids == 1) r.AsSpan().Fill(0xFF);                       // first try: no contact at all
            if (w[0] == 0x03 && ++reads is 5 or 40) r[7] ^= 0x10;                        // two different wrong bits
        };
        var h = new Host();
        Assert.Equal(f.Mem, new Programmer(d, h).ReadUntilSame(c));
        Assert.Single(h.Keys, "LogReadRetry");
        Assert.Contains("LogReadDiffers", h.Keys);
        Assert.Equal(3 + 1 + 2, h.Keys.Count(k => k == "LogReadTry"));

        d.Disturb = (w, r) => { if (w[0] == 0x9F) r.AsSpan().Fill(0xFF); };                   // never works: only Stop ends it
        h.Cts.CancelAfter(300);
        Assert.ThrowsAny<OperationCanceledException>(() => new Programmer(d, h).ReadUntilSame(c));
        h = new Host();
        d.Unplugged = true;
        Assert.Equal("ErrUsbGone", Assert.Throws<ProgrammerException>(() => new Programmer(d, h).ReadUntilSame(c)).Key);
    }

    [Fact]
    public void ListIsConsistent()
    {
        Assert.Equal(1800, Db.Chips.Single(c => c.Name == "N25Q256A11").VoltageMv);
        // One ID prefix, one voltage family: nothing with Winbond's or Micron's 1.8 V codes may be listed at 3.3 V.
        Assert.DoesNotContain(Db.Chips, c => c.SocketMv == 3300 && (c.Id.StartsWith("EF60") || c.Id.StartsWith("EF50") || c.Id.StartsWith("EF80") || c.Id.StartsWith("20BB")));
        Assert.All(Db.Chips, c => Assert.Contains(c.SocketMv, c.Kind == ChipKind.I2cEeprom24 ? [5000] : new[] { 1800, 3300 }));
        foreach (var t in ChipDatabase.Types) Assert.Contains(Db.Chips, c => c.KindName == t);
        var back = ChipDatabase.Parse(string.Join('\n', Db.Chips.Select(ChipDatabase.ToCsvLine)), false);
        Assert.Equal(Db.Chips.Select(c => (c.Kind, c.Name, c.Size)), back.Select(c => (c.Kind, c.Name, c.Size)));
    }
}

public class ImageInfoTests
{
    static byte[] Image(int size) { var b = new byte[size]; new Random(5).NextBytes(b); return b; }
    static void Put(byte[] d, int at, string s) => Encoding.ASCII.GetBytes(s).CopyTo(d, at);
    static void Put32(byte[] d, int at, uint v) => BitConverter.TryWriteBytes(d.AsSpan(at), v);
    static IEnumerable<(string, int, int)> Parts(ImageInfo i) => i.Partitions.Select(p => (p.Name, p.Start, p.Length));

    [Fact]
    public void MtdParts()
    {
        var d = Image(1 << 20);
        Put(d, 0x1000, "console=ttyS1 mtdparts=jz_sfc:256k(boot),0x40000(kernel)ro,-(root) quiet\0");
        Put(d, 0x3000, "mtdparts=x:64k(old)\0");
        Put(d, 0x4000, "mtdparts=x:9M(too big)\0");
        Put(d, 0x5000, "usage: mtdparts=mtdparts=<mtd-def>[;<mtd-def>...]\0");
        var i = ImageInfo.Analyze(d);
        Assert.Equal("mtdparts", i.Table);
        Assert.Equal([("boot", 0, 0x40000), ("kernel", 0x40000, 0x40000), ("root", 0x80000, 0x80000)], Parts(i));
        Assert.Equal((Checksums.Sum(d), Checksums.Crc32(d)), (i.Sum, i.Crc32));
    }

    [Fact]
    public void IntelDescriptor()
    {
        var d = Image(1 << 20);
        Put32(d, 0x10, 0x0FF0A55A); Put32(d, 0x14, 0x00040000);
        uint[] reg = [0x00000000, 0x00FF0080, 0x007F0003, 0x00020001, 0x00007FFF];
        for (int i = 0; i < 5; i++) Put32(d, 0x40 + i * 4, reg[i]);
        Assert.Equal([("Descriptor", 0, 0x1000), ("GbE", 0x1000, 0x2000), ("ME", 0x3000, 0x7D000), ("BIOS", 0x80000, 0x80000)], Parts(ImageInfo.Analyze(d)));
    }

    [Fact]
    public void Esp32()
    {
        var d = Image(1 << 20);
        d[0x1000] = 0xE9;
        d.AsSpan(0x8000, 0x1000).Fill(0xFF);
        void E(int n, byte type, uint off, uint len, string name) { int a = 0x8000 + n * 32; d.AsSpan(a, 32).Clear(); d[a] = 0xAA; d[a + 1] = 0x50; d[a + 2] = type; Put32(d, a + 4, off); Put32(d, a + 8, len); Put(d, a + 12, name); }
        E(0, 1, 0x9000, 0x6000, "nvs"); E(1, 0, 0x10000, 0xF0000, "factory");
        Assert.Equal([("bootloader", 0x1000, 0x7000), ("partition table", 0x8000, 0x1000), ("nvs", 0x9000, 0x6000), ("factory", 0x10000, 0xF0000)], Parts(ImageInfo.Analyze(d)));
    }

    [Fact]
    public void Fmap()
    {
        var d = Image(1 << 20);
        d.AsSpan(0x2000, 56 + 3 * 42).Clear();
        Put(d, 0x2000, "__FMAP__"); d[0x2008] = 1; Put32(d, 0x2000 + 18, 1 << 20); d[0x2000 + 54] = 3;
        void A(int n, uint off, uint len, string name) { int a = 0x2038 + n * 42; Put32(d, a, off); Put32(d, a + 4, len); Put(d, a + 8, name); }
        A(0, 0, 1 << 20, "FLASH"); A(1, 0, 0x80000, "RO"); A(2, 0x80000, 0x80000, "RW");
        Assert.Equal([("RO", 0, 0x80000), ("RW", 0x80000, 0x80000)], Parts(ImageInfo.Analyze(d)));
    }

    [Fact]
    public void ContentsWithoutTable()
    {
        var d = Image(1 << 20);
        d.AsSpan(0x20000, 96).Clear();
        Put(d, 0x20000, "hsqs"); d[0x20000 + 20] = 4; d[0x20000 + 28] = 4; Put32(d, 0x20000 + 40, 0x12345);
        Put(d, 0x60000, "hsqs");                                // by chance: not a real one
        var i = ImageInfo.Analyze(d);
        Assert.Null(i.Table);
        Assert.Equal([("squashfs", 0x20000, 0x13000)], Parts(i));
    }

    [Fact]
    public void NeverFails()
    {
        // Cut-off and random data with every signature at every kind of bad place.
        var marks = new[] { "__FMAP__\u0001", "hsqs", "_FVH", "mtdparts=", "mtdparts=a:", "mtdparts=a:-", "UBI#", "U-Boot ", "Linux version ", "'\u0005\u0019V" };
        var r = new Random(3);
        for (int n = 0; n < 400; n++)
        {
            var d = new byte[r.Next(0, 70000)];
            if (n % 2 == 0) r.NextBytes(d);
            foreach (var m in marks) if (d.Length >= m.Length) Put(d, n % 3 == 0 ? d.Length - m.Length : r.Next(d.Length - m.Length + 1), m);
            if (d.Length > 0x20) Put32(d, 0x10, 0x0FF0A55A);
            if (d.Length > 0x8010) { d[0x8000] = 0xAA; d[0x8001] = 0x50; }
            foreach (var x in new uint[] { 0xEDFE0DD0, 0x56190527, 0x28CD3D45 }) if (d.Length > 4) Put32(d, r.Next(d.Length - 4), x);
            Assert.All(ImageInfo.Analyze(d).Partitions, p => Assert.True(p.Start >= 0 && p.Length > 0 && p.End <= d.Length));
        }
    }
}
