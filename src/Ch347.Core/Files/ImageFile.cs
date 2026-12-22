using System.Globalization;
using System.IO.Hashing;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Ch347.Core;

public sealed record LoadedImage(byte[] Data, string? NoteKey, object[] NoteArgs);

/// <summary>Opening and saving .bin / .rom / .hex / .cap.</summary>
public static class ImageFile
{
    public const int MaxSize = 256 << 20;

    /// <summary>Saves and reads the file again: a backup must be right before anything is erased.</summary>
    public static void SaveChecked(string path, byte[] data)
    {
        Save(path, data);
        var back = IsHex(path) ? Load(path).Data : File.ReadAllBytes(path);
        if (!back.AsSpan().SequenceEqual(data)) throw new ProgrammerException("ErrBackupFile", path);
    }

    private static bool IsHex(string path) => Path.GetExtension(path).ToLowerInvariant() is ".hex" or ".ihx" or ".ihex";

    public static LoadedImage Load(string path)
    {
        var fi = new FileInfo(path);
        bool hex = IsHex(path);
        if (fi.Length > (hex ? 3L * MaxSize : MaxSize + (1L << 20))) throw new ProgrammerException("ErrFileTooBig");
        var raw = File.ReadAllBytes(path);
        if (raw.Length == 0) throw new ProgrammerException("ErrFileEmpty");
        if (hex) return FromHex(Encoding.ASCII.GetString(raw.AsSpan(raw.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0)));
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cap" => FromCapsule(raw),
            _ when raw.Length > MaxSize => throw new ProgrammerException("ErrFileTooBig"),
            _ => new LoadedImage(raw, TextFormat(raw), []),
        };
    }

    /// <summary>Set when the first line is a complete HEX or S-record line: written like that, the text would end up in the chip.</summary>
    private static string? TextFormat(byte[] raw)
    {
        var s = Encoding.ASCII.GetString(raw, 0, Math.Min(raw.Length, 600)).TrimStart('?', '\r', '\n', ' ').Split('\n')[0].Trim();
        bool hex = s.StartsWith(':'), srec = s.Length > 1 && s[0] == 'S' && char.IsAsciiDigit(s[1]);
        if (!hex && !srec) return null;
        byte[] b;
        try { b = Convert.FromHexString(s.AsSpan(hex ? 1 : 2)); } catch (FormatException) { return null; }
        if (hex) return b.Length >= 5 && b.Length == b[0] + 5 && (byte)b.Sum(x => x) == 0 ? "LogLooksHex" : null;
        return b.Length >= 4 && b.Length == b[0] + 1 && (byte)b.Sum(x => x) == 0xFF ? "LogLooksSrec" : null;
    }

    public static bool IsText(LoadedImage i) => i.NoteKey is "LogLooksHex" or "LogLooksSrec";

    /// <summary>Throws when a file can't be saved under this name. To ask before the work whose result goes there.</summary>
    public static void CheckCanSave(string path)
    {
        var full = Path.GetFullPath(path);
        if (Directory.Exists(full) || Path.GetFileName(full).Length == 0 || full.StartsWith(@"\\.\")) throw new ProgrammerException("ErrCantSave", path);
        if (File.Exists(full)) using (new FileStream(full, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        var tmp = full + ".tmp~";
        using (new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
    }

    /// <summary>True when both names lead to one file, also through a mapped drive and its network name.</summary>
    public static bool SameFile(string a, string b)
    {
        if (!File.Exists(a) || !File.Exists(b)) return false;
        if (Path.GetFullPath(a).Equals(Path.GetFullPath(b), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            using var held = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.None);
            try { using var other = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return false; }
            catch (IOException) { return true; }        // only we hold it
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Saves data that must not get lost in the first folder where that works. Returns the path.</summary>
    public static string SaveSomewhere(string name, byte[] data, params string[] folders)
    {
        Exception? problem = null;
        foreach (var folder in folders)
            try
            {
                Directory.CreateDirectory(folder);
                var f = Path.Combine(folder, name);
                for (int i = 2; File.Exists(f); i++) f = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)}_{i}{Path.GetExtension(name)}");
                SaveChecked(f, data);
                return f;
            }
            catch (Exception e) { problem ??= e; }
        throw new IOException(problem?.Message, problem);
    }

    /// <summary>Intel HEX. Every line's checksum is verified; gaps are filled with FF.</summary>
    public static LoadedImage FromHex(string text)
    {
        var parts = new List<(long Addr, byte[] Data)>();
        long upper = 0;
        int n = 0;
        bool eof = false;
        foreach (var rawLine in text.Split('\n'))
        {
            n++;
            var l = rawLine.Trim();
            if (l.Length == 0 || eof) continue;
            if (l[0] != ':' || l.Length < 11 || l.Length % 2 == 0) throw new ProgrammerException("ErrHexLine", n);
            byte[] b;
            try { b = Convert.FromHexString(l.AsSpan(1)); } catch (FormatException) { throw new ProgrammerException("ErrHexLine", n); }
            if (b.Length != b[0] + 5) throw new ProgrammerException("ErrHexLine", n);
            if ((byte)b.Sum(x => x) != 0) throw new ProgrammerException("ErrHexSum", n);
            int addr = b[1] << 8 | b[2];
            switch (b[3])
            {
                case 0: if (b[0] > 0) parts.Add((upper + addr, b[4..^1])); break;
                case 1: eof = true; break;
                case 2 when b[0] == 2: upper = (long)(b[4] << 8 | b[5]) << 4; break;
                case 4 when b[0] == 2: upper = (long)(b[4] << 8 | b[5]) << 16; break;
                case 3 or 5: break;
                default: throw new ProgrammerException("ErrHexLine", n);
            }
        }
        if (parts.Count == 0) throw new ProgrammerException("ErrFileEmpty");
        if (!eof) throw new ProgrammerException("ErrHexEnd");
        long min = parts.Min(p => p.Addr), max = parts.Max(p => p.Addr + p.Data.Length);
        // Files for a processor start at its flash address (e.g. 0x08000000); in the chip that is address 0.
        long origin = min >= MaxSize / 4 ? min & ~0xFFFFL : 0;
        if (max - origin > MaxSize) throw new ProgrammerException("ErrFileTooBig");
        var data = new byte[max - origin];
        data.AsSpan().Fill(0xFF);
        foreach (var (a, d) in parts) d.CopyTo(data, a - origin);
        return origin != 0 ? new LoadedImage(data, "LogHexOrigin", [$"{origin:X}"]) : new LoadedImage(data, null, []);
    }

    /// <summary>UEFI capsule: removes the header. The original always cut 0x800 bytes; here the size in the header is used if it makes sense.</summary>
    public static LoadedImage FromCapsule(byte[] raw)
    {
        int cut = 0;
        if (raw.Length >= 0x1C)
        {
            uint field = BitConverter.ToUInt32(raw, 16);
            foreach (uint h in new[] { field, 0x800u })
                if (h >= 0x1C && h < raw.Length && (raw.Length - h) % 0x1000 == 0) { cut = (int)h; break; }
        }
        if (cut == 0) return new LoadedImage(raw, "LogCapNoHeader", []);
        if (raw.Length - cut > MaxSize) throw new ProgrammerException("ErrFileTooBig");
        return new LoadedImage(raw[cut..], "LogCapHeader", [$"{cut:X}"]);
    }

    public static void Save(string path, ReadOnlySpan<byte> data)
    {
        // Written next to the target first, so a full disk can't destroy the old file.
        var tmp = path + ".tmp~";
        try
        {
            if (IsHex(path)) { using var w = new StreamWriter(tmp, false, Encoding.ASCII); WriteHex(w, data); }
            else using (var f = File.Create(tmp)) f.Write(data);
            File.Move(tmp, path, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    public static string ToHex(ReadOnlySpan<byte> data)
    {
        var sw = new StringWriter(CultureInfo.InvariantCulture);
        WriteHex(sw, data);
        return sw.ToString();
    }

    private static void WriteHex(TextWriter to, ReadOnlySpan<byte> data)
    {
        void Line(int type, int addr, ReadOnlySpan<byte> d)
        {
            int sum = d.Length + (addr >> 8 & 255) + (addr & 255) + type;
            to.Write($":{d.Length:X2}{addr & 0xFFFF:X4}{type:X2}{Convert.ToHexString(d)}");
            foreach (var b in d) sum += b;
            to.Write($"{(byte)-sum:X2}\r\n");
        }
        for (int a = 0; a < data.Length; a += 16)
        {
            if ((a & 0xFFFF) == 0 && a > 0) Line(4, 0, [(byte)(a >> 24), (byte)(a >> 16)]);
            Line(0, a & 0xFFFF, data.Slice(a, Math.Min(16, data.Length - a)));
        }
        Line(1, 0, []);
    }

    public sealed record MergePart(string Path, int Address);

    /// <summary>Joins files at their start addresses. Overlapping parts are refused.</summary>
    public static byte[] Merge(IReadOnlyList<MergePart> parts, byte fill)
    {
        if (parts.Count < 2) throw new ProgrammerException("ErrMergeCount");
        var l = parts.Select(p => (p.Path, p.Address, Load(p.Path).Data)).OrderBy(p => p.Address).ToList();
        for (int i = 1; i < l.Count; i++)
            if ((long)l[i - 1].Address + l[i - 1].Data.Length > l[i].Address)
                throw new ProgrammerException("ErrMergeOverlap", Path.GetFileName(l[i - 1].Path), Path.GetFileName(l[i].Path));
        long size = (long)l[^1].Address + l[^1].Data.Length;
        if (size > MaxSize) throw new ProgrammerException("ErrFileTooBig");
        var res = new byte[size];
        res.AsSpan().Fill(fill);
        foreach (var p in l) p.Data.CopyTo(res, p.Address);
        return res;
    }
}

public static class Checksums
{
    /// <summary>The original's checksum: all bytes added up, 32 bits.</summary>
    public static uint Sum(ReadOnlySpan<byte> d)
    {
        // Many bytes at once: this runs after every edit, also of a 256 MB image.
        uint s = 0;
        while (d.Length >= Vector<byte>.Count * 128)
        {
            var sum = Vector<ushort>.Zero;               // 128 x 2 x 255 still fits in 16 bits
            for (int i = 0; i < 128; i++)
            {
                Vector.Widen(new Vector<byte>(d[(i * Vector<byte>.Count)..]), out var lo, out var hi);
                sum += lo + hi;
            }
            for (int i = 0; i < Vector<ushort>.Count; i++) s += sum[i];
            d = d[(Vector<byte>.Count * 128)..];
        }
        foreach (var b in d) s += b;
        return s;
    }

    public static string Crc32(ReadOnlySpan<byte> d) => System.IO.Hashing.Crc32.HashToUInt32(d).ToString("X8");
    public static string Md5(ReadOnlySpan<byte> d) => Convert.ToHexString(MD5.HashData(d));
    public static string Sha256(ReadOnlySpan<byte> d) => Convert.ToHexString(SHA256.HashData(d));
}
