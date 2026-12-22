using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using System.Text.RegularExpressions;

namespace Ch347.Core;

/// <summary>A part of an image. <paramref name="Contents"/> says what was recognized at its start, or is empty.</summary>
public sealed record Partition(string Name, int Start, int Length, string Contents)
{
    public int End => Start + Length;
}

/// <summary>What can be learned from a dump without knowing where it comes from.</summary>
/// <param name="Table">Where the partitions come from, e.g. "mtdparts"; null when there is no table and they were found by their contents.</param>
/// <param name="Facts">Label key or plain label, and value.</param>
public sealed record ImageInfo(int Size, uint Sum, string Crc32, string Md5, string Sha256, double UsedPercent, double Entropy,
    string? Table, IReadOnlyList<Partition> Partitions, IReadOnlyList<(string Label, string Value)> Facts)
{
    public static ImageInfo Analyze(byte[] d, CancellationToken stop = default)
    {
        var count = new long[256];
        uint sum = 0;
        for (int o = 0; o < d.Length; o += 1 << 20)
        {
            stop.ThrowIfCancellationRequested();
            foreach (var b in d.AsSpan(o, Math.Min(1 << 20, d.Length - o))) { count[b]++; sum += b; }
        }
        double entropy = 0;
        foreach (var c in count) if (c > 0) { double p = (double)c / d.Length; entropy -= p * Math.Log2(p); }
        var found = Signatures(d, stop);
        var (table, parts) = Table_(d, found, stop);
        stop.ThrowIfCancellationRequested();
        var md5 = Checksums.Md5(d);
        stop.ThrowIfCancellationRequested();
        return new ImageInfo(d.Length, sum, Checksums.Crc32(d), md5, Checksums.Sha256(d),
            d.Length == 0 ? 0 : 100.0 * (d.Length - count[0xFF]) / d.Length, entropy, table, parts, FactsOf(d));
    }

    private static uint Le(byte[] d, long a) => a >= 0 && a + 4 <= d.Length ? BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)a)) : 0;
    private static uint Be(byte[] d, long a) => a >= 0 && a + 4 <= d.Length ? BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan((int)a)) : 0;

    private static string Ascii(byte[] d, long a, int max)
    {
        int n = 0;
        while (n < max && a + n < d.Length && d[a + n] is >= 32 and < 127) n++;
        return Encoding.ASCII.GetString(d, (int)a, n).Trim();
    }

    /// <summary>Every place where the bytes occur.</summary>
    private static IEnumerable<int> All(byte[] d, byte[] what)
    {
        for (int o = 0; o + what.Length <= d.Length;)
        {
            int i = d.AsSpan(o).IndexOf(what);
            if (i < 0) yield break;
            yield return o + i;
            o += i + 1;
        }
    }

    // ---------- partition tables ----------

    private static (string? Table, IReadOnlyList<Partition>) Table_(byte[] d, List<Partition> found, CancellationToken stop)
    {
        foreach (var (name, read) in new (string, Func<byte[], List<Partition>?>)[]
            { ("Intel flash descriptor", IntelDescriptor), ("FMAP (coreboot)", Fmap), ("ESP32 partition table", Esp32), ("BLDR header", Bldr), ("mtdparts", MtdParts) })
        {
            stop.ThrowIfCancellationRequested();
            if (read(d) is not { Count: > 0 } l) continue;
            return (name, l.Select(p => p.Contents.Length > 0 ? p : p with { Contents = What(d, p, found) }).ToList());
        }
        return (null, found);
    }

    private static string What(byte[] d, Partition p, List<Partition> found)
    {
        if (p.Start < d.Length && d.AsSpan(p.Start, Math.Min(p.Length, d.Length - p.Start)).IndexOfAnyExcept((byte)0xFF) < 0) return "FF";
        return found.FirstOrDefault(f => f.Start == p.Start)?.Contents ?? "";
    }

    private static List<Partition>? IntelDescriptor(byte[] d)
    {
        int at = Le(d, 0x10) == 0x0FF0A55A ? 0x10 : Le(d, 0) == 0x0FF0A55A ? 0 : -1;
        if (at < 0) return null;
        int frba = (int)(Le(d, at + 4) >> 16 & 0xFF) << 4;
        string[] names = ["Descriptor", "BIOS", "ME", "GbE", "PDR", "Region 5", "BIOS 2", "Region 7", "EC"];
        var l = new List<Partition>();
        for (int i = 0; i < names.Length; i++)
        {
            uint r = Le(d, frba + i * 4);
            long a = (r & 0x7FFF) << 12, end = ((r >> 16 & 0x7FFF) << 12) + 0x1000;
            if (r is 0 && i > 0 || r == 0xFFFFFFFF || end <= a || end > d.Length) continue;
            // Older chipsets have five regions; what follows their table isn't one.
            if (l.Any(p => a < p.End && end > p.Start)) continue;
            string mac = i == 3 && a + 6 <= d.Length ? "MAC " + BitConverter.ToString(d, (int)a, 6).Replace('-', ':') : "";
            l.Add(new Partition(names[i], (int)a, (int)(end - a), mac));
        }
        return l.Count > 1 ? l.OrderBy(p => p.Start).ToList() : null;
    }

    private static List<Partition>? Fmap(byte[] d)
    {
        foreach (int a in All(d, "__FMAP__"u8.ToArray()))
        {
            if (a + 56 > d.Length || d[a + 8] != 1) continue;
            uint size = Le(d, a + 18);
            int n = d[a + 54] | d[a + 55] << 8;
            if (size != d.Length || n is 0 or > 200 || a + 56 + n * 42 > d.Length) continue;
            var l = new List<Partition>();
            for (int i = 0; i < n; i++)
            {
                int e = a + 56 + i * 42;
                uint off = Le(d, e), len = Le(d, e + 4);
                if (len > 0 && (long)off + len <= d.Length) l.Add(new Partition(Ascii(d, e + 8, 32), (int)off, (int)len, ""));
            }
            // Areas can contain others; those that only group others are left out.
            return l.Where(p => !l.Any(q => q != p && q.Start >= p.Start && q.End <= p.End && q.Length < p.Length)).OrderBy(p => p.Start).ToList();
        }
        return null;
    }

    private static List<Partition>? Esp32(byte[] d)
    {
        foreach (int t in new[] { 0x8000, 0x9000, 0x10000 })
        {
            var l = new List<Partition>();
            for (int e = t; e + 32 <= d.Length && d[e] == 0xAA && d[e + 1] == 0x50; e += 32)
            {
                uint off = Le(d, e + 4), len = Le(d, e + 8);
                if (len == 0 || (long)off + len > d.Length) break;
                l.Add(new Partition(Ascii(d, e + 12, 16), (int)off, (int)len, d[e + 2] switch { 0 => "app", 1 => "data", _ => "" }));
            }
            if (l.Count == 0) continue;
            int boot = d[0] == 0xE9 ? 0 : 0x1000;
            if (d[boot] == 0xE9) l.Insert(0, new Partition("bootloader", boot, t - boot, "ESP32"));
            l.Insert(l.Count(p => p.Start < t), new Partition("partition table", t, Math.Min(0x1000, d.Length - t), ""));
            return l;
        }
        return null;
    }

    /// <summary>AppoTech / BuildWin AX32xx (cameras). The boot loader's first sector says where things are, in sectors of 512 bytes:
    /// 18h, 1Ch: resources, start and length; 20h: where the program runs; 24h, 28h: program, start and length.</summary>
    internal static (int App, int AppLength, int Resources, int ResourcesLength, uint RunsAt)? BldrHeader(byte[] d)
    {
        if (d.Length < 0x200 || !d.AsSpan(4, 4).SequenceEqual("BLDR"u8) || d[0x1FE] != 0x55 || d[0x1FF] != 0xAA) return null;
        long res = Le(d, 0x18) * 512L, resLen = Le(d, 0x1C) * 512L, app = Le(d, 0x24) * 512L, appLen = Le(d, 0x28) * 512L;
        if (app < 0x200 || appLen == 0 || resLen == 0 || app + appLen > res || res + resLen > 1 << 28) return null;
        return ((int)app, (int)appLen, (int)res, (int)resLen, Le(d, 0x20));
    }

    private static List<Partition>? Bldr(byte[] d)
    {
        if (BldrHeader(d) is not { } h || h.Resources + h.ResourcesLength > d.Length) return null;
        int appEnd = h.App + h.AppLength, resEnd = h.Resources + h.ResourcesLength;
        var l = new List<Partition> { new("boot loader", 0, h.App, "BLDR"), new("program", h.App, h.AppLength, $"runs at {h.RunsAt:X}h") };
        if (h.Resources > appEnd) l.Add(new("program data", appEnd, h.Resources - appEnd, ""));
        l.Add(new("resources", h.Resources, h.ResourcesLength, ""));
        // The program keeps its settings in the first whole 4 KB after the resources. What follows isn't in the header.
        int set = (resEnd + 0xFFF) & ~0xFFF, rest = set + 0x1000;
        if (rest <= d.Length) l.Add(new("settings", set, 0x1000, ""));
        if (rest < d.Length && d.AsSpan(rest).LastIndexOfAnyExcept((byte)0xFF) is >= 0 and var last)
            l.Add(new("other data", rest, Math.Min((last + 0x1000) & ~0xFFF, d.Length - rest), ""));
        return l;
    }

    private static readonly Regex MtdPart = new(@"^(-|0x[0-9a-fA-F]+[kKmM]?|\d+[kKmMgG]?)(?:@(0x[0-9a-fA-F]+[kKmM]?|\d+[kKmM]?))?(?:\(([^)]{0,64})\))?(?:ro)?(?:lk)?$", RegexOptions.CultureInvariant);

    private static long MtdSize(string s)
    {
        long mul = char.ToLowerInvariant(s[^1]) switch { 'k' => 1 << 10, 'm' => 1 << 20, 'g' => 1 << 30, _ => 1 };
        if (mul > 1) s = s[..^1];
        bool ok = s.StartsWith("0x") ? long.TryParse(s.AsSpan(2), NumberStyles.AllowHexSpecifier, null, out long v) : long.TryParse(s, NumberStyles.None, null, out v);
        return ok && v <= (1L << 40) / mul ? v * mul : -1;
    }

    /// <summary>The Linux command line, from the U-Boot environment or the boot loader: mtdparts=name:256k(boot),1536k(kernel),-(rootfs)</summary>
    private static List<Partition>? MtdParts(byte[] d)
    {
        List<Partition>? best = null;
        long bestCover = 0;
        foreach (int a in All(d, "mtdparts="u8.ToArray()).Take(2000))
        {
            var text = Ascii(d, a + 9, 2000).Split(' ', '"', '\'')[0];
            if (text.StartsWith("mtdparts=")) text = text[9..];
            if (Parse(text) is not { } l) continue;
            // An old environment may still lie around next to the valid one: prefer the one that describes most of the chip.
            long cover = l.Sum(p => (long)p.Length);
            if (cover > bestCover) (best, bestCover) = (l, cover);
        }
        return best;

        List<Partition>? Parse(string text)
        {
            var dev = text.Split(';')[0];
            int colon = dev.IndexOf(':');
            if (colon < 1) return null;
            var l = new List<Partition>();
            long pos = 0;
            foreach (var item in dev[(colon + 1)..].Split(','))
            {
                var m = MtdPart.Match(item);
                if (!m.Success) return null;
                if (m.Groups[2].Success) pos = MtdSize(m.Groups[2].Value);
                long len = m.Groups[1].Value == "-" ? d.Length - pos : MtdSize(m.Groups[1].Value);
                if (pos < 0 || len <= 0 || pos + len > d.Length) return null;
                l.Add(new Partition(m.Groups[3].Length > 0 ? m.Groups[3].Value : $"mtd{l.Count}", (int)pos, (int)len, ""));
                pos += len;
            }
            return l;
        }
    }

    // ---------- contents that say themselves what they are ----------

    private static List<Partition> Signatures(byte[] d, CancellationToken stop)
    {
        var l = new List<Partition>();
        void Add(string name, long start, long len, string what)
        {
            if (start < 0 || len <= 0 || start >= d.Length) return;
            l.Add(new Partition(name, (int)start, (int)Math.Min(len, d.Length - start), what));
        }

        foreach (int a in All(d, [0x27, 0x05, 0x19, 0x56]))          // U-Boot image: the header has its own CRC
        {
            if (a + 64 > d.Length) break;
            var h = d.AsSpan(a, 64).ToArray();
            h.AsSpan(4, 4).Clear();
            if (System.IO.Hashing.Crc32.HashToUInt32(h) != Be(d, a + 4)) continue;
            string kind = d[a + 30] switch { 1 => "program", 2 => "kernel", 3 => "ramdisk", 4 => "multi", 5 => "firmware", 6 => "script", 7 => "filesystem", 8 => "devicetree", _ => "image" };
            Add(kind, a, 64L + Be(d, a + 12), $"uImage “{Ascii(d, a + 32, 32)}”");
        }
        stop.ThrowIfCancellationRequested();
        foreach (int a in All(d, "hsqs"u8.ToArray()))
            if (a + 96 <= d.Length && Le(d, a + 28) == 4 && BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(a + 40)) is > 96 and < 1L << 32 and var n && (long)n <= d.Length - a)
            {
                string comp = d[a + 20] switch { 1 => "gzip", 2 => "lzma", 3 => "lzo", 4 => "xz", 5 => "lz4", 6 => "zstd", _ => "?" };
                Add("squashfs", a, ((long)n + 4095) / 4096 * 4096, $"SquashFS {comp}, {DateTimeOffset.FromUnixTimeSeconds(Le(d, a + 8)):yyyy-MM-dd}");
            }
        foreach (int a in All(d, [0x45, 0x3D, 0xCD, 0x28]))
            if (a + 32 <= d.Length && Ascii(d, a + 16, 16) == "Compressed ROMFS") Add("cramfs", a, Le(d, a + 4), "CramFS");
        stop.ThrowIfCancellationRequested();
        foreach (int a in All(d, [0xD0, 0x0D, 0xFE, 0xED]))
            if (Be(d, a + 20) is 16 or 17 && Be(d, a + 4) is > 40 and < 1 << 22 and var n) Add("devicetree", a, n, "Device tree");
        foreach (int a in All(d, "_FVH"u8.ToArray()))
        {
            long s = a - 0x28;
            if (s < 0 || s + 0x40 > d.Length || BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan((int)s + 0x20)) is not (> 0x48 and < 1 << 28 and var n) || s + (long)n > d.Length) continue;
            int hl = d[s + 0x30] | d[s + 0x31] << 8;
            if (hl is < 0x48 or > 0x1000 || (hl & 1) != 0 || s + hl > d.Length) continue;
            ushort sum = 0;
            for (int i = 0; i < hl; i += 2) sum += (ushort)(d[s + i] | d[s + i + 1] << 8);
            if (sum == 0) Add("UEFI volume", s, (long)n, "UEFI");
        }
        stop.ThrowIfCancellationRequested();
        // Blocks that belong together, back to back: JFFS2 nodes and UBI blocks.
        const int step = 0x1000;
        int jffs = -1, ubi = -1, ubiBlock = 0, blanks = 0;
        for (int a = 0; a <= d.Length; a += step)
        {
            bool end = a + 12 > d.Length;
            bool isJ = !end && (d[a] == 0x85 && d[a + 1] == 0x19 && Jffs2Crc(d, a) || d[a] == 0x19 && d[a + 1] == 0x85 && Jffs2Crc(d, a));
            if (isJ) { if (jffs < 0) jffs = a; blanks = 0; }
            else if (jffs >= 0 && (end || (a & 0xFFFF) == 0 && d.AsSpan(a, 4).IndexOfAnyExcept((byte)0xFF) >= 0)) { Add("jffs2", jffs, a - jffs, "JFFS2"); jffs = -1; }
            bool isU = !end && d.AsSpan(a, 4).SequenceEqual("UBI#"u8);
            if (isU) { if (ubi < 0) ubi = a; else if (ubiBlock == 0) ubiBlock = a - ubi; blanks = a; }
            else if (ubi >= 0 && (end || a - blanks > 0x40000)) { Add("ubi", ubi, blanks - ubi + Math.Max(ubiBlock, step), "UBI"); ubi = -1; ubiBlock = 0; }
        }
        // Drop what lies inside something bigger (a device tree in a kernel, a volume in a volume).
        l = l.OrderBy(p => p.Start).ThenByDescending(p => p.Length).ToList();
        var res = new List<Partition>();
        foreach (var p in l) if (res.Count == 0 || p.Start >= res[^1].End) res.Add(p);
        if (res.Count > 0 && res[0].Start >= 0x4000 && d.AsSpan(0, res[0].Start).IndexOf("U-Boot"u8) >= 0) res.Insert(0, new Partition("boot loader", 0, res[0].Start, "U-Boot"));
        return res.Count <= 100 ? res : res[..100];
    }

    /// <summary>JFFS2 uses the usual CRC-32, but starting at 0 and without the final inversion.</summary>
    private static bool Jffs2Crc(byte[] d, int a)
    {
        uint c = 0;
        for (int i = 0; i < 8; i++)
        {
            c ^= d[a + i];
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? c >> 1 ^ 0xEDB88320 : c >> 1;
        }
        return c == (d[a] == 0x85 ? Le(d, a + 8) : Be(d, a + 8));
    }

    private static List<(string, string)> FactsOf(byte[] d)
    {
        var l = new List<(string, string)>();
        void Text(string label, byte[] mark, int max, Func<string, bool> ok)
        {
            foreach (int a in All(d, mark).Take(50))
                if (Ascii(d, a, max) is { } s && ok(s)) { l.Add((label, s)); return; }
        }
        Text("Linux", "Linux version "u8.ToArray(), 70, s => s.Length > 16 && char.IsDigit(s[14]));
        if (!l.Any(x => x.Item1 == "Linux")) Text("Linux", "Linux-"u8.ToArray(), 32, s => s.Length > 8 && char.IsDigit(s[6]) && s[7] == '.');
        return l;
    }
}
