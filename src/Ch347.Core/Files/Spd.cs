using System.Text;

namespace Ch347.Core;

/// <summary>What the user can change in an SPD. Null: this kind or this part of an SPD doesn't have it.</summary>
/// <param name="Manufacturer">Two bytes as stored since DDR3: the bank with its parity bit, then the code, e.g. 80CE = Samsung.</param>
/// <param name="Date">YYWW, year and week.</param>
/// <param name="Timings">In ps.</param>
public sealed record SpdValues(string? Manufacturer, string? PartNumber, string? Serial, string? Date, IReadOnlyList<(string Name, int Ps)> Timings);

/// <summary>The description a memory module carries (Serial Presence Detect, JEDEC 21-C and JESD400-5), at the start of the data.</summary>
public sealed class Spd
{
    private readonly byte[] _d;
    private readonly Layout _l;
    private sealed record Layout(string Type, int Manufacturer, int Date, int Serial, int Part, int PartLength);

    public string Type => _l.Type;
    public SpdValues Values { get; }
    /// <summary>Size of the module; 0 when it can't be told.</summary>
    public long Capacity { get; }
    /// <summary>In million transfers per second; 0 when unknown.</summary>
    public int Speed { get; }
    /// <summary>Bytes from which the checksums are made, where each is, and whether it is right.</summary>
    public IReadOnlyList<(int Start, int Length, int At, bool Ok)> Sums { get; }
    public bool SumsOk => Sums.All(s => s.Ok);

    /// <summary>Null when the data doesn't begin with the SPD of a module from SDR to DDR5.</summary>
    public static Spd? Find(byte[] d)
    {
        if (d.Length < 128) return null;
        Layout? l = d[2] switch
        {
            4 or 7 or 8 when d[1] is >= 7 and <= 13 => new(d[2] == 4 ? "SDR" : d[2] == 7 ? "DDR" : "DDR2", 64, 93, 95, 73, 18),
            0x0B when d[1] is >= 0x10 and < 0x20 => new("DDR3", 117, 120, 122, 128, 18),
            0x0C when d[1] is >= 0x10 and < 0x20 => new("DDR4", 320, 323, 325, 329, 20),
            0x12 when d[1] is >= 0x08 and < 0x20 => new("DDR5", 512, 515, 517, 521, 30),
            _ => null,
        };
        return l == null ? null : new Spd(d, l);
    }

    private Spd(byte[] d, Layout l)
    {
        (_d, _l) = (d, l);
        Sums = [.. Blocks().Select(b => (b.Start, b.Length, b.At, Ok: b.At + (Old ? 1 : 2) <= d.Length && Sum(d, b.Start, b.Length).AsSpan().SequenceEqual(d.AsSpan(b.At, Old ? 1 : 2))))];
        bool id = d.Length >= l.Part + l.PartLength && d.Length >= l.Serial + 4;
        Values = new(id ? ReadManufacturer() : null, id ? Encoding.ASCII.GetString(d, l.Part, l.PartLength).TrimEnd(' ', '\0', '\u007F', '?') : null,
            id ? Convert.ToHexString(d, l.Serial, 4) : null, id ? Convert.ToHexString(d, l.Date, 2) : null, [.. Slots().Select(s => (s.Name, Read(s)))]);
        Capacity = Size();
        int tck = Values.Timings.FirstOrDefault(t => t.Name == "tCK").Ps;
        // The usual names: 625 ps is called 3200, 833 ps 2400, 1071 ps 1866.
        if (tck > 0) Speed = Standard.MinBy(s => Math.Abs(s - 2_000_000.0 / tck)) is var near && Math.Abs(near - 2_000_000.0 / tck) < near * 0.012 ? near : (int)Math.Round(2_000_000.0 / tck);
    }

    private static readonly int[] Standard = [800, 1066, 1333, 1600, 1866, 2133, 2400, 2666, 2933, 3200, 3600, 4000, 4400, 4800, 5200, 5600, 6000, 6400, 6800, 7200, 7600, 8000, 8400, 8800];

    private bool Old => Type is "SDR" or "DDR" or "DDR2";

    // ---- checksums ----

    private List<(int Start, int Length, int At)> Blocks()
    {
        if (Old) return [(0, 63, 63)];
        if (Type == "DDR3") return [(0, (_d[0] & 0x80) != 0 ? 117 : 126, 126)];
        if (Type == "DDR5") return _d.Length >= 512 ? [(0, 510, 510)] : [];
        return _d.Length >= 256 ? [(0, 126, 126), (128, 126, 254)] : [(0, 126, 126)];
    }

    private byte[] Sum(byte[] d, int start, int length)
    {
        if (Old) { int s = 0; for (int i = 0; i < length; i++) s += d[start + i]; return [(byte)s]; }
        int crc = 0;
        for (int i = 0; i < length; i++)
        {
            crc ^= d[start + i] << 8;
            for (int b = 0; b < 8; b++) crc = (crc & 0x8000) != 0 ? crc << 1 ^ 0x1021 : crc << 1;
        }
        return [(byte)crc, (byte)(crc >> 8)];
    }

    // ---- timings ----

    /// <param name="High">Byte with 4 more bits, or -1. <paramref name="Shift"/>: where they are in it.</param>
    /// <param name="Fine">Byte with the signed correction, or -1.</param>
    private sealed record Slot(string Name, int At, int High = -1, int Shift = 0, int Fine = -1);

    private List<Slot> Slots() => Type switch
    {
        // Only with the usual units: 125 ps, and 1 ps for the correction.
        "DDR3" when _d[10] == 1 && _d[11] == 8 && _d[9] >> 4 == (_d[9] & 15) && _d[9] != 0 =>
            [new("tCK", 12, Fine: 34), new("tAA", 16, Fine: 35), new("tRCD", 18, Fine: 36), new("tRP", 20, Fine: 37), new("tRAS", 22, 21, 0), new("tRC", 23, 21, 4, 38)],
        "DDR4" when _d[17] == 0 =>
            [new("tCK", 18, Fine: 125), new("tAA", 24, Fine: 123), new("tRCD", 25, Fine: 122), new("tRP", 26, Fine: 121), new("tRAS", 28, 27, 0), new("tRC", 29, 27, 4, 120)],
        "DDR5" => [new("tCK", 20), new("tAA", 30), new("tRCD", 32), new("tRP", 34), new("tRAS", 36), new("tRC", 38)],
        _ => [],
    };

    private int Read(Slot s) => Type == "DDR5" ? _d[s.At] | _d[s.At + 1] << 8
        : (_d[s.At] | (s.High < 0 ? 0 : (_d[s.High] >> s.Shift & 15) << 8)) * 125 + (s.Fine < 0 ? 0 : (sbyte)_d[s.Fine]);

    private void Write(byte[] d, Slot s, int ps)
    {
        if (ps is < 1 or > 1_000_000 || Type == "DDR5" && ps > 65535) throw new ProgrammerException("SpdTimingBad", s.Name);
        if (Type == "DDR5")
        {
            (d[s.At], d[s.At + 1]) = ((byte)ps, (byte)(ps >> 8));
            return;
        }
        // Rounded up and then corrected downwards, as in every module: without the correction it is slower, never too fast.
        int n = (ps + 124) / 125, fine = ps - n * 125;
        if (n > (s.High < 0 ? 255 : 4095) || fine != 0 && s.Fine < 0) throw new ProgrammerException("SpdTimingBad", s.Name);
        d[s.At] = (byte)n;
        if (s.High >= 0) d[s.High] = (byte)(d[s.High] & ~(15 << s.Shift) | n >> 8 << s.Shift);
        if (s.Fine >= 0) d[s.Fine] = (byte)(sbyte)fine;
    }

    // ---- identity ----

    private static byte WithParity(int n) => (byte)(System.Numerics.BitOperations.PopCount((uint)n) % 2 == 0 ? n | 0x80 : n);

    /// <summary>Up to DDR2 the bank is written as a row of 7F bytes.</summary>
    private string ReadManufacturer()
    {
        if (!Old) return Convert.ToHexString(_d, _l.Manufacturer, 2);
        int n = 0;
        while (n < 7 && _d[64 + n] == 0x7F) n++;
        return $"{WithParity(n):X2}{_d[64 + n]:X2}";
    }

    private static readonly Dictionary<string, string> Makers = new()
    {
        ["80CE"] = "Samsung", ["802C"] = "Micron", ["80AD"] = "SK hynix", ["0198"] = "Kingston", ["029E"] = "Corsair", ["04CD"] = "G.Skill", ["859B"] = "Crucial",
        ["830B"] = "Nanya", ["04CB"] = "ADATA", ["014F"] = "Transcend", ["02FE"] = "Elpida", ["04EF"] = "Team Group", ["0443"] = "Ramaxel", ["017A"] = "Apacer", ["0194"] = "SMART", ["01BA"] = "PNY",
    };
    public static string MakerName(string? code) => code != null && Makers.TryGetValue(code.ToUpperInvariant(), out var n) ? n : "";

    private long Size()
    {
        static long Checked(double bytes) => bytes is >= 1 << 20 and <= 1L << 42 ? (long)bytes : 0;
        int Ranks(int b) => (b >> 3 & 7) + 1;
        switch (Type)
        {
            case "DDR3": return Checked((256L << 20 << (_d[4] & 15)) / 8.0 * (8 << (_d[8] & 7)) / (4 << (_d[7] & 7)) * Ranks(_d[7]));
            case "DDR4":
                long bits = (_d[4] & 15) switch { 8 => 12L << 30, 9 => 24L << 30, var n => 256L << 20 << n };
                int stacked = (_d[6] & 3) == 2 ? (_d[6] >> 4 & 7) + 1 : 1;
                return Checked(bits / 8.0 * (8 << (_d[13] & 7)) / (4 << (_d[12] & 7)) * Ranks(_d[12]) * stacked);
            case "DDR5" when _d.Length >= 240 && (_d[4] & 31) is >= 1 and <= 8 and var g:
                return Checked(new long[] { 4, 8, 12, 16, 24, 32, 48, 64 }[g - 1] * (1L << 30) / 8.0 * (8 << (_d[235] & 7)) * ((_d[235] >> 5 & 3) + 1) / (4 << (_d[6] >> 5)) * Ranks(_d[234]));
            default: return 0;
        }
    }

    /// <summary>The same data with other values and right checksums. What isn't changed keeps its bytes, also when they are unusual.</summary>
    public byte[] Build(SpdValues v)
    {
        var d = (byte[])_d.Clone();
        byte[] Hex(string? s, int n, string key)
        {
            s = (s ?? "").Trim();
            if (s.Length != n * 2 || !s.All(char.IsAsciiHexDigit)) throw new ProgrammerException(key);
            return Convert.FromHexString(s);
        }
        if (Values.Manufacturer != null && v.Manufacturer?.Trim().ToUpperInvariant() != Values.Manufacturer)
        {
            var m = Hex(v.Manufacturer, 2, "SpdMakerBad");
            if (!Old) m.CopyTo(d, _l.Manufacturer);
            else
            {
                int bank = m[0] & 0x7F;
                if (bank > 7) throw new ProgrammerException("SpdMakerBad");
                d.AsSpan(64, 8).Clear();
                d.AsSpan(64, bank).Fill(0x7F);
                d[64 + bank] = m[1];
            }
        }
        if (Values.PartNumber != null && v.PartNumber != Values.PartNumber)
        {
            var p = (v.PartNumber ?? "").TrimEnd();
            if (p.Length > _l.PartLength || p.Any(c => c is < ' ' or > '~')) throw new ProgrammerException("SpdPartBad", _l.PartLength);
            Encoding.ASCII.GetBytes(p.PadRight(_l.PartLength)).CopyTo(d, _l.Part);
        }
        if (Values.Serial != null && v.Serial?.Trim().ToUpperInvariant() != Values.Serial) Hex(v.Serial, 4, "SpdSerialBad").CopyTo(d, _l.Serial);
        if (Values.Date != null && v.Date?.Trim().ToUpperInvariant() != Values.Date)
        {
            var s = (v.Date ?? "").Trim();
            if (s.Length != 4 || !s.All(char.IsAsciiDigit) || s != "0000" && int.Parse(s[2..]) is < 1 or > 53) throw new ProgrammerException("SpdDateBad");
            Convert.FromHexString(s).CopyTo(d, _l.Date);
        }
        foreach (var s in Slots())
        {
            int now = Read(s), want = v.Timings.Where(t => t.Name == s.Name).Select(t => t.Ps).DefaultIfEmpty(now).First();
            if (want != now) Write(d, s, want);
        }
        foreach (var (start, length, at) in Blocks()) Sum(d, start, length).CopyTo(d, at);
        return d;
    }
}
