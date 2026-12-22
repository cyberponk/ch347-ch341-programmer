using System.Buffers.Binary;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;

namespace Ch347.Core;

/// <summary>A boot loader recognized in the data.</summary>
public sealed record BootLoader(string Name, string Version, int Start, int Length);

/// <summary>Everything the boot loader card shows.</summary>
public sealed record BootInfo(IReadOnlyList<BootLoader> Loaders, IReadOnlyList<UBootEnv> Envs, EspBoot? Esp)
{
    public static readonly BootInfo None = new([], [], null);

    public static BootInfo Analyze(byte[] d, CancellationToken stop = default)
    {
        var esp = EspBoot.Find(d);
        var l = FindLoaders(d, stop);
        if (esp != null) l.Insert(0, new("ESP-IDF bootloader", esp.ChipName, esp.Start, esp.Length));
        return new(l, UBootEnv.FindAll(d, stop), esp);
    }

    /// <summary>Text that a loader prints or carries, and what has to follow it: 'd' = a digit, '*' = anything.</summary>
    private static readonly (string Name, string Mark, char Next)[] Texts =
    [
        ("U-Boot", "U-Boot 20", 'd'), ("U-Boot", "U-Boot 1.", 'd'), ("U-Boot SPL", "U-Boot SPL 20", 'd'),
        ("barebox", "barebox 20", 'd'), ("Broadcom CFE", "CFE version ", 'd'), ("RedBoot", "RedBoot(tm)", '*'), ("coreboot", "coreboot-", 'd'),
        ("RouterBOOT", "RouterBOOT booter", '*'), ("GRUB", "GNU GRUB", '*'), ("Breed", "Boot and Recovery Environment for Embedded Devices", '*'),
    ];

    private static List<BootLoader> FindLoaders(byte[] d, CancellationToken stop)
    {
        var l = new List<BootLoader>();
        foreach (var (name, mark, next) in Texts)
        {
            stop.ThrowIfCancellationRequested();
            var m = Encoding.ASCII.GetBytes(mark);
            for (int o = 0, n = 0; n < 200 && d.AsSpan(o).IndexOf(m) is >= 0 and var i; n++)
            {
                int a = o + i, e = a + m.Length;
                o = e;
                if (next == 'd' && (e >= d.Length || !char.IsAsciiDigit((char)d[e]))) continue;
                while (e < d.Length && e - a < 100 && d[e] is >= 32 and < 127) e++;
                var text = Encoding.ASCII.GetString(d, a, e - a).Trim();
                if (l.Count(x => x.Name == name) < 4 && !l.Any(x => x.Version == text)) l.Add(new(name, text, a, e - a));
            }
        }
        if (d.AsSpan().IndexOf("_FVH"u8) >= 0)
            foreach (var (mark, name) in new[] { ("Insyde", "Insyde"), ("American Megatrends", "AMI (American Megatrends)"), ("Phoenix", "Phoenix") })
                if (d.AsSpan().IndexOf(Encoding.ASCII.GetBytes(mark)) is >= 0 and var a) { l.Add(new("UEFI / BIOS", name, a, mark.Length)); break; }
        ReadOnlySpan<byte> ingenic = [6, 5, 4, 3, 2, 0x55, 0xAA, 0x55, 0xAA];
        if (d.Length > 0x800 && d.AsSpan(0, 9).SequenceEqual(ingenic)) l.Insert(0, new("Ingenic SPL", "", 0, 16));
        if (ImageInfo.BldrHeader(d) is { } bldr) l.Insert(0, new("AppoTech / BuildWin AX32xx", $"BLDR, program at {bldr.App:X}h", 0, Math.Min(bldr.App, d.Length)));
        // Allwinner: the first loader carries its length and a sum over all its words.
        foreach (int a in new[] { 0, 0x2000, 0x20000 })
        {
            if (a + 0x40 > d.Length || !d.AsSpan(a + 4, 8).SequenceEqual("eGON.BT0"u8)) continue;
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(a + 16));
            if (n is < 0x40 or > 1 << 20 || n % 4 != 0 || a + (long)n > d.Length) continue;
            uint sum = 0x5F0A6C39, own = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(a + 12));
            for (int i = 0; i < n; i += 4) sum += i == 12 ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(a + i));
            if (sum == own) l.Insert(0, new("Allwinner BOOT0", "", a, (int)n));
        }
        return l.OrderBy(x => x.Start).ToList();
    }

    /// <summary>U-Boot images have a checksum over their contents and one over the header. After a change inside such an image both are
    /// made right again. Returns the bytes to put in the buffer, from the first to the last that changes.</summary>
    public static (int Start, byte[] Data) WithImageChecksums(byte[] d, int start, byte[] changed)
    {
        var around = new List<(int Start, int Length)>();
        for (int o = 0; o < start && d.AsSpan(o, start - o).IndexOf([(byte)0x27, (byte)0x05, (byte)0x19, (byte)0x56]) is >= 0 and var i; o += i + 4)
        {
            int a = o + i;
            if (a + 64 > start) break;
            uint size = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(a + 12));
            if (a + 64L + size > d.Length || a + 64L + size < start + (long)changed.Length) continue;
            if (HeaderCrc(d.AsSpan(a, 64)) == BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(a + 4))
                && Crc32.HashToUInt32(d.AsSpan(a + 64, (int)size)) == BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(a + 24))) around.Add((a, (int)size));
        }
        if (around.Count == 0) return (start, changed);
        int first = around[0].Start, last = around.Max(x => x.Start + 64 + x.Length);
        var b = d[first..last];
        changed.CopyTo(b, start - first);
        around.Reverse();                       // the inner image first: the outer one covers it
        foreach (var (a, size) in around)
        {
            var h = b.AsSpan(a - first, 64);
            BinaryPrimitives.WriteUInt32BigEndian(h[24..], Crc32.HashToUInt32(b.AsSpan(a - first + 64, size)));
            BinaryPrimitives.WriteUInt32BigEndian(h[4..], HeaderCrc(h));
        }
        return (first, b[..(start + changed.Length - first)]);

        static uint HeaderCrc(ReadOnlySpan<byte> h) { var c = h.ToArray(); c.AsSpan(4, 4).Clear(); return Crc32.HashToUInt32(c); }
    }
}

/// <summary>The second-stage boot loader of an ESP32: its header says how the flash chip is used.
/// See https://docs.espressif.com/projects/esptool/en/latest/esp32/advanced-topics/firmware-image-format.html</summary>
public sealed record EspBoot(int Start, int Length, int ChipId, int Mode, int SizeCode, int FreqCode, bool Hashed, bool Signed)
{
    public static readonly string[] Modes = ["QIO", "QOUT", "DIO", "DOUT"];
    public static readonly string[] Sizes = ["1 MB", "2 MB", "4 MB", "8 MB", "16 MB", "32 MB", "64 MB", "128 MB"];
    /// <summary>The same for ESP32, S2, S3 and C3; other types use the codes differently, so there it isn't offered.</summary>
    public static readonly (int Code, string Text)[] Freqs = [(15, "80 MHz"), (0, "40 MHz"), (1, "26 MHz"), (2, "20 MHz")];
    public bool FreqKnown => ChipId is 0 or 2 or 5 or 9 && Freqs.Any(f => f.Code == FreqCode);
    public bool Editable => !Signed && Mode < Modes.Length && SizeCode < Sizes.Length;

    public string ChipName => ChipId switch
    {
        0 => "ESP32", 2 => "ESP32-S2", 5 => "ESP32-C3", 9 => "ESP32-S3", 12 => "ESP32-C2", 13 => "ESP32-C6", 16 => "ESP32-H2", 18 => "ESP32-P4", _ => "",
    };

    public static EspBoot? Find(byte[] d)
    {
        foreach (int a in new[] { 0, 0x1000, 0x2000 }) if (At(d, a) is { } e) return e;
        return null;
    }

    private static EspBoot? At(byte[] d, int a)
    {
        if (a + 24 > d.Length || d[a] != 0xE9 || d[a + 1] is 0 or > 16 || d[a + 23] > 1) return null;
        long p = a + 24;
        byte sum = 0xEF;
        for (int s = 0; s < d[a + 1]; s++)
        {
            if (p + 8 > d.Length) return null;
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)p + 4));
            if (n > 1 << 20 || p + 8 + n > d.Length) return null;
            foreach (byte b in d.AsSpan((int)p + 8, (int)n)) sum ^= b;
            p += 8 + n;
        }
        p = a + ((p - a) | 15);                 // the last byte of a group of 16 holds the checksum
        if (p >= d.Length || d[p] != sum) return null;
        p++;
        bool hashed = d[a + 23] == 1;
        if (hashed)
        {
            if (p + 32 > d.Length || !SHA256.HashData(d.AsSpan(a, (int)p - a)).AsSpan().SequenceEqual(d.AsSpan((int)p, 32))) return null;
            p += 32;
        }
        long sector = (p - a + 4095) / 4096 * 4096 + a;
        bool signed = sector < d.Length && d[sector] == 0xE7;           // secure boot: a changed header would no longer start
        var e = new EspBoot(a, (int)(p - a), d[a + 12] | d[a + 13] << 8, d[a + 2], d[a + 3] >> 4, d[a + 3] & 15, hashed, signed);
        return e.ChipName.Length > 0 ? e : null;
    }

    /// <summary>The whole loader with these settings and the right hash.</summary>
    public byte[] Build(byte[] d)
    {
        var b = d[Start..(Start + Length)];
        b[2] = (byte)Mode;
        b[3] = (byte)(SizeCode << 4 | FreqCode);
        if (Hashed) SHA256.HashData(b.AsSpan(0, Length - 32)).CopyTo(b, Length - 32);
        return b;
    }
}
