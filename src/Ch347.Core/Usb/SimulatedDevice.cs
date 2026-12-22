namespace Ch347.Core.Usb;

/// <summary>A board with made-up chips, for the tests and for trying the program without hardware ("Demo mode").</summary>
public sealed class SimulatedDevice : ICh347Device
{
    public SimFlash? Flash;
    /// <summary>A chip in the 25xx slot that isn't NOR flash; used instead of <see cref="Flash"/>.</summary>
    public ISimSpi? Spi;
    /// <summary>Called with every SPI answer: lets a test disturb it like a bad contact.</summary>
    public Action<byte[], byte[]>? Disturb;
    public SimEeprom? Eeprom;
    public bool Unplugged;
    /// <summary>When it reaches 0 the "cable" is pulled.</summary>
    public int TransfersUntilUnplug = int.MaxValue;
    private byte _dir = 0x50, _level = 0x50;

    public DeviceInfo Info { get; } = new("Demo", "SIMULATED", "0.00", "-");
    public int? VoltageSet { get; set; } = 1800;
    /// <summary>For a board without a voltage switch, like the CH341A.</summary>
    public int? FixedMv { get; init; }
    public bool SpeedFixed => FixedMv != null;
    /// <summary>Like the real V2.13 board: the voltage pin reads high whatever it was set to.</summary>
    public bool VoltagePinReadsHigh;
    public int MaxSpiRead => 4096;
    public byte GpioLevel => _level;

    public static SimulatedDevice Demo() => new()
    {
        Flash = new SimFlash([0xEF, 0x40, 0x16], 4 << 20) { HasSfdp = true, BusyPolls = 2 },
        Eeprom = new SimEeprom(32768, 64),
    };

    private void Tick()
    {
        if (Unplugged || --TransfersUntilUnplug < 0) { Unplugged = true; throw new ProgrammerException("ErrUsbGone"); }
    }

    public void SpiConfigure(int clockIndex) => Tick();

    public void SpiTransfer(ReadOnlySpan<byte> write, Span<byte> read)
    {
        Tick();
        if (Spi != null) Spi.Transfer(write, read);
        else if (Flash == null) read.Fill(0xFF);
        else Flash.Transfer(write, read);
        if (Disturb == null) return;
        var copy = read.ToArray();
        Disturb(write.ToArray(), copy);
        copy.CopyTo(read);
    }

    public void I2cConfigure(int speedIndex) => Tick();
    public bool? I2cTransfer(ReadOnlySpan<byte> write, Span<byte> read) { Tick(); return Eeprom != null && Eeprom.Transfer(write, read); }
    public (byte Dir, byte Level) GpioGet() { Tick(); return (_dir, VoltagePinReadsHigh ? (byte)(_level | 0x40) : _level); }
    public void GpioSet(byte mask, byte dir, byte level)
    {
        Tick();
        _dir = (byte)(_dir & ~mask | dir & mask);
        _level = (byte)(_level & ~mask | level & mask);
    }
    public bool IsAlive() => !Unplugged;
    public void Dispose() { }
}

/// <summary>Behaves like a real SPI flash: only clears bits when programming, wraps inside a page, honours protection and address mode.</summary>
public sealed class SimFlash
{
    public readonly byte[] Mem;
    public readonly byte[] Id;
    public int PageSize = 256;
    public byte Sr1, Sr2, Sr3;
    /// <summary>What 20h and D8h erase; 0 = the command doesn't exist.</summary>
    public int SmallErase = 4096, LargeErase = 65536;
    public byte ProtectMask = 0x1C;
    public bool HasSfdp, VolatileSr, NoChipErase, C7Only, Removed, WpPin, StuckBusy, NoSectorErase, FourByteMode, Sst;
    public int BusyPolls = 1;
    /// <summary>The three security registers.</summary>
    public byte[][] Security = [.. Enumerable.Range(0, 3).Select(_ => Enumerable.Repeat((byte)0xFF, 256).ToArray())];
    public int DieSize;
    public int Erases, Programs, SectorErases;
    public readonly List<string> Violations = [];
    private bool _wel, _ewsr, _aai;
    private int _busy, _die, _aaiAddr;

    public SimFlash(byte[] id, int size) { Id = id; Mem = new byte[size]; Mem.AsSpan().Fill(0xFF); DieSize = size; }

    public void Transfer(ReadOnlySpan<byte> w, Span<byte> r)
    {
        if (Removed) { r.Fill(0xFF); return; }
        r.Fill(0xFF);
        byte op = w[0];
        if (_busy > 0 && op != 0x05) { Violations.Add($"command {op:X2} while busy"); return; }
        bool ewsr = _ewsr; _ewsr = false;
        int alen = FourByteMode || op is 0x13 or 0x12 or 0x21 or 0xDC or 0x5C ? 4 : 3;
        int Addr(ReadOnlySpan<byte> s) { int a = 0; for (int i = 1; i <= alen; i++) a = a << 8 | s[i]; return a % DieSize + _die * DieSize; }
        // CMP (bit 6 of register 2) turns it round. A part of the chip counts as all of it here.
        bool Prot() => ProtectMask == 0x1C && (Sr2 & 0x40) != 0 ? (Sr1 & ProtectMask) != ProtectMask : (Sr1 & ProtectMask) != 0;
        switch (op)
        {
            case 0x9F: if (Id.Length == 3) Id.CopyTo(r); break;
            case 0x90: if (Id.Length == 2) Id.CopyTo(r); break;
            case 0x05:
                r.Fill((byte)(Sr1 & ~3 | (_busy > 0 ? 1 : 0) | (_wel ? 2 : 0)));
                if (_busy > 0 && !StuckBusy && --_busy == 0 && !_aai) _wel = false;
                break;
            case 0x35: r.Fill(Sr2); break;
            case 0x15: if (Id.Length == 3) r.Fill(Sr3); break;
            case 0x06: _wel = true; break;
            case 0x04: _wel = false; _aai = false; break;
            case 0x50: _ewsr = true; break;
            case 0x01:
                if (!(_wel || ewsr && (VolatileSr || Sst)) || WpPin) { _wel = false; break; }
                Sr1 = (byte)(w[1] & 0xFC); Sr2 = (byte)((w.Length > 2 ? w[2] : 0) | Sr2 & 0x38);     // bits 3 to 5 are one-time
                _wel = false; _busy = 1;
                break;
            case 0xB7: FourByteMode = true; break;
            case 0xE9: FourByteMode = false; break;
            case 0xC2: _die = w[1]; break;
            case 0x5A: if (HasSfdp) ReadSfdp(w[1] << 16 | w[2] << 8 | w[3], r); break;
            case 0x4B: for (int i = 0; i < r.Length; i++) r[i] = (byte)(0xD0 + i); break;
            case 0x03 or 0x13:
                int a = Addr(w), b0 = _die * DieSize;
                for (int i = 0; i < r.Length; i++) r[i] = Mem[b0 + (a - b0 + i) % DieSize];
                break;
            case 0x02 or 0x12:
                if (!_wel) { Violations.Add("program without WREN"); break; }
                _wel = false;
                if (Prot()) break;
                Programs++;
                int p = Addr(w), page = p / PageSize * PageSize, n = w.Length - 1 - alen;
                if (Sst && n > 1) { Violations.Add("page program on SST"); n = 1; }
                if (p % PageSize + n > PageSize) Violations.Add($"page wrap at {p:X}");
                for (int i = 0; i < n; i++) Mem[page + (p - page + i) % PageSize] &= w[1 + alen + i];
                _busy = BusyPolls;
                break;
            case 0x48 or 0x42 or 0x44:
                int sa = Addr(w), sn = (sa >> 12) - 1;
                if (sn is < 0 or > 2) break;
                var sec = Security[sn];
                if (op == 0x48) { for (int i = 0; i < r.Length; i++) r[i] = (sa & 0xFFF) >= sec.Length ? (byte)0 : sec[((sa & 0xFFF) + i) % sec.Length]; break; }
                if (!_wel) { Violations.Add("security register without WREN"); break; }
                _wel = false;
                if ((Sr2 >> 3 + sn & 1) != 0) break;
                if (op == 0x44) sec.AsSpan().Fill(0xFF);
                else for (int i = 0; i < w.Length - 1 - alen; i++) sec[((sa & 0xF00) | (sa + i & 0xFF)) % sec.Length] &= w[1 + alen + i];
                _busy = BusyPolls;
                break;
            case 0xAD:
                if (!_wel) { Violations.Add("AAI without WREN"); break; }
                if (!_aai) { _aai = true; _aaiAddr = Addr(w); if ((_aaiAddr & 1) != 0) Violations.Add("AAI at odd address"); w = w[3..]; }
                if (!Prot()) { Mem[_aaiAddr] &= w[1]; Mem[_aaiAddr + 1] &= w[2]; }
                _aaiAddr += 2; _busy = BusyPolls; Programs++;
                break;
            case 0x20 or 0x21 or 0xD8 or 0xDC:
                if (!_wel) { Violations.Add("erase without WREN"); break; }
                int size = op is 0x20 or 0x21 ? SmallErase : LargeErase;
                if (NoSectorErase || size == 0) break;
                _wel = false;
                if (Prot()) break;
                { int from = Addr(w) / size * size; Mem.AsSpan(from, Math.Min(size, Mem.Length - from)).Fill(0xFF); }
                SectorErases++; _busy = BusyPolls;
                break;
            case 0x60 or 0xC7:
                if (!_wel || NoChipErase || C7Only && op != 0xC7) break;
                if (Prot()) { _wel = false; break; }
                Mem.AsSpan(_die * DieSize, DieSize).Fill(0xFF);
                Erases++; _busy = BusyPolls * 3;
                break;
        }
    }

    private void ReadSfdp(int addr, Span<byte> r)
    {
        var t = new byte[0x80 + 64];
        t.AsSpan().Fill(0xFF);
        new byte[] { 0x53, 0x46, 0x44, 0x50, 6, 1, 0, 0xFF, 0, 6, 1, 16, 0x80, 0, 0, 0xFF }.CopyTo(t, 0);
        void D(int i, uint v) => BitConverter.TryWriteBytes(t.AsSpan(0x80 + (i - 1) * 4), v);
        D(1, 0xFFF920E5); D(2, (uint)((long)Mem.Length * 8 - 1)); D(8, 0x520F200C); D(9, 0xFF00D810); D(11, 0x80);
        for (int i = 0; i < r.Length; i++) r[i] = addr + i < t.Length ? t[addr + i] : (byte)0xFF;
    }
}

/// <summary>24xx EEPROM: page wrap, no answer while storing.</summary>
public sealed class SimEeprom(int size, int page)
{
    public readonly byte[] Mem = Enumerable.Repeat((byte)0xFF, size).ToArray();
    public int BusyPolls = 2;
    private int _busy, _ptr;

    public bool Transfer(ReadOnlySpan<byte> w, Span<byte> r)
    {
        if ((w[0] & 0xF0) != 0xA0) return false;
        if (_busy > 0) { _busy--; return false; }
        int hdr = size > 2048 ? 3 : 2, block = size > 2048 ? 65536 : 256;
        int hi = (w[0] >> 1 & 7) * block;
        if (hi >= size && size > block) return false;
        if (w.Length >= hdr)
        {
            _ptr = (hi + (hdr == 3 ? w[1] << 8 | w[2] : w[1])) % size;
            // Data is only stored when STOP follows it; a repeated START (a read) cancels the write.
            var d = r.Length > 0 ? default : w[hdr..];
            int pg = _ptr / page * page;
            for (int i = 0; i < d.Length; i++) Mem[pg + (_ptr - pg + i) % page] = d[i];
            if (d.Length > 0) _busy = BusyPolls;
        }
        for (int i = 0; i < r.Length; i++) { r[i] = Mem[_ptr]; _ptr = (_ptr + 1) % size; }
        return true;
    }
}
