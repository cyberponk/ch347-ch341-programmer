namespace Ch347.Core.Usb;

/// <summary>A made-up chip in the 25xx slot that isn't NOR flash.</summary>
public interface ISimSpi { void Transfer(ReadOnlySpan<byte> w, Span<byte> r); }

/// <summary>25/95 EEPROM: page wrap, one to three address bytes, ninth address bit in the command.</summary>
public sealed class SimSpiEeprom(int size, int page) : ISimSpi
{
    public readonly byte[] Mem = Enumerable.Repeat((byte)0xFF, size).ToArray();
    public byte Protect;
    public byte[]? Id;
    private bool _wel;
    private int _busy;

    public void Transfer(ReadOnlySpan<byte> w, Span<byte> r)
    {
        r.Fill(0xFF);
        byte op = w[0];
        if (op == 0x05) { r.Fill((byte)((size <= 512 ? 0xF0 : 0) | Protect | (_wel ? 2 : 0) | (_busy > 0 ? 1 : 0))); if (_busy > 0 && --_busy == 0) _wel = false; return; }
        if (_busy > 0) return;
        int hi = 0;
        if (size == 512 && op is 0x0A or 0x0B) { hi = 256; op -= 8; }
        int n = size <= 512 ? 1 : size <= 65536 ? 2 : 3;
        switch (op)
        {
            case 0x06: _wel = true; break;
            case 0x04: _wel = false; break;
            case 0x9F: Id?.AsSpan(0, Math.Min(Id.Length, r.Length)).CopyTo(r); break;
            case 0x01: if (_wel) { Protect = (byte)(w[1] & 0x0C); _busy = 2; } break;
            case 0x03 or 0x02:
                int a = hi;
                for (int i = 1, v = 0; i <= n; i++) { v = v << 8 | w[i]; if (i == n) a += v; }
                if (op == 3) { for (int i = 0; i < r.Length; i++) r[i] = Mem[(a + i) % size]; break; }
                if (!_wel) break;
                _busy = 2;
                if (Protect == 0) for (int i = 0; i < w.Length - 1 - n; i++) Mem[a / page * page + (a + i) % page] = w[1 + n + i];
                break;
        }
    }
}

/// <summary>SPI NAND: page cache, locked at power-up, only clears bits, bad-block marks, a second program without erase breaks the page.</summary>
public sealed class SimNand : ISimSpi
{
    public readonly byte[] Id;
    public readonly byte[] Mem;
    public readonly HashSet<int> BadBlocks = [], BadEccPages = [];
    public readonly List<string> Violations = [];
    public byte Config = 0x01, Lock = 0x38;
    public bool IdAtOnce;
    private const int Page = 2048, Block = 64 * Page;
    private readonly byte[] _cache = new byte[Page + 64];
    private readonly HashSet<int> _programmed = [];
    private byte _status;
    private bool _wel;
    private int _busy;

    public SimNand(byte[] id, int size) { Id = id; Mem = new byte[size]; Mem.AsSpan().Fill(0xFF); }

    public void Transfer(ReadOnlySpan<byte> w, Span<byte> r)
    {
        r.Fill(0xFF);
        int Row(ReadOnlySpan<byte> s) => s[1] << 16 | s[2] << 8 | s[3];
        int row;
        switch (w[0])
        {
            case 0x9F:
                int skip = IdAtOnce ? w.Length - 1 : w.Length == 1 ? -1 : 0;
                for (int i = 0; i < r.Length; i++) if (i + skip >= 0) r[i] = Id[(i + skip) % Id.Length];
                break;
            case 0x0F:
                r.Fill(w[1] switch { 0xA0 => Lock, 0xB0 => Config, _ => (byte)(_status | (_busy > 0 ? 1 : 0)) });
                if (w[1] == 0xC0 && _busy > 0) _busy--;
                break;
            case 0x1F:
                if (w[1] == 0xA0) Lock = w[2];
                if (w[1] == 0xB0) { Config = w[2]; if ((w[2] & 0xE0) != 0) Violations.Add("one-time bits set"); }
                break;
            case 0x06: _wel = true; break;
            case 0x04: _wel = false; break;
            case 0x13:
                row = Row(w); _busy = 1;
                _cache.AsSpan().Fill(0xFF);
                Mem.AsSpan(row * Page, Page).CopyTo(_cache);
                if (BadBlocks.Contains(row / 64) && row % 64 == 0) _cache[Page] = 0;
                _status = BadEccPages.Contains(row) ? (byte)0x20 : (byte)0;
                break;
            case 0x03:
                int c = w[1] << 8 | w[2];
                for (int i = 0; i < r.Length; i++) r[i] = _cache[c + i];
                break;
            case 0x02:
                if (!_wel) Violations.Add("load without WREN");
                _cache.AsSpan().Fill(0xFF);
                w[3..].CopyTo(_cache.AsSpan(w[1] << 8 | w[2]));
                break;
            case 0x10:
                row = Row(w); _busy = 2; _status = 0;
                if (!_wel || Lock != 0) { _status = 8; break; }
                _wel = false;
                if (BadBlocks.Contains(row / 64)) Violations.Add("programmed a bad block");
                if (!_programmed.Add(row)) Violations.Add($"page {row} programmed twice");
                for (int i = 0; i < Page; i++) Mem[row * Page + i] &= _cache[i];
                break;
            case 0xD8:
                row = Row(w); _busy = 2; _status = 0;
                if (!_wel || Lock != 0) { _status = 4; break; }
                _wel = false;
                if (BadBlocks.Contains(row / 64)) Violations.Add("erased a bad block");
                Mem.AsSpan(row / 64 * Block, Block).Fill(0xFF);
                _programmed.RemoveWhere(p => p / 64 == row / 64);
                break;
        }
    }
}

/// <summary>AT45DB: page buffer with built-in erase.</summary>
public sealed class SimDataFlash(byte[] id, int size, int page) : ISimSpi
{
    public readonly byte[] Mem = Enumerable.Repeat((byte)0xFF, size).ToArray();
    private readonly byte[] _buf = new byte[page];
    private int _busy;

    public void Transfer(ReadOnlySpan<byte> w, Span<byte> r)
    {
        r.Fill(0xFF);
        if (w[0] == 0xD7) { r.Fill((byte)((_busy > 0 ? 0 : 0x80) | 0x2C | (page % 256 == 0 ? 1 : 0))); if (_busy > 0) _busy--; return; }
        if (w[0] == 0x9F) { id.AsSpan(0, Math.Min(r.Length, id.Length)).CopyTo(r); return; }
        if (_busy > 0 || w.Length < 4 || w[0] == 0x3D) return;
        int bits = page switch { 256 => 8, 264 or 512 => 9, _ => 10 };
        int a = w[1] << 16 | w[2] << 8 | w[3], p = (a >> bits) * page, o = a & (1 << bits) - 1;
        switch (w[0])
        {
            case 0xE8: for (int i = 0; i < r.Length; i++) r[i] = Mem[(p + o + i) % size]; break;
            case 0x53: Mem.AsSpan(p, page).CopyTo(_buf); _busy = 1; break;
            case 0x82: for (int i = 4; i < w.Length; i++) _buf[(o + i - 4) % page] = w[i]; _buf.CopyTo(Mem, p); _busy = 2; break;
            case 0x81: Mem.AsSpan(p, page).Fill(0xFF); _busy = 1; break;
        }
    }
}
