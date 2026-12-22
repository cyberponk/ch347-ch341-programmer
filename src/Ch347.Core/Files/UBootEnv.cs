using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;

namespace Ch347.Core;

/// <summary>The settings block of U-Boot: CRC32, one byte with a flag when there are two copies, then "name=value" texts.</summary>
public sealed class UBootEnv
{
    private const int MaxSize = 256 << 10;

    public int Start { get; private init; }
    /// <summary>Whole block, checksum included.</summary>
    public int Size { get; private init; }
    /// <summary>Set when the block has a flag byte, so there are two copies.</summary>
    public byte? Flag { get; private init; }
    /// <summary>False: another copy is newer, so U-Boot doesn't use this one.</summary>
    public bool Active { get; private set; } = true;
    public IReadOnlyList<(string Name, string Value)> Vars { get; private init; } = [];
    private bool _bigEndian;
    private byte[] _raw = [];
    /// <summary>Part of the U-Boot program: used when nothing is saved. Has no checksum, and can't grow.</summary>
    public bool BuiltIn { get; private init; }
    private int Header => BuiltIn ? 0 : Flag == null ? 4 : 5;
    /// <summary>False when the data was changed after it was analyzed.</summary>
    public bool IsStillIn(byte[] d) => Start + Size <= d.Length && d.AsSpan(Start, Size).SequenceEqual(_raw);
    /// <summary>Bytes available for the texts, with the zero that ends the list.</summary>
    public int Room => Size - Header;

    /// <summary>About as many steps as fit in two seconds. A real image needs a small part of it; one made of false settings could take minutes.</summary>
    private const long Effort = 1_000_000_000;

    public static List<UBootEnv> Find(byte[] d, CancellationToken stop = default)
    {
        long left = Effort;
        var l = new List<UBootEnv>();
        for (int a = 0; a + 16 <= d.Length && left > 0; a += 0x100)
        {
            stop.ThrowIfCancellationRequested();
            if ((At(d, a, false, ref left) ?? At(d, a, true, ref left)) is not { } e) continue;
            l.Add(e);
            a = (e.Start + e.Size - 1) / 0x100 * 0x100;
        }
        // Two copies with the same size belong together.
        for (int i = 0; i + 1 < l.Count; i++)
            if (l[i].Flag is { } x && l[i + 1].Flag is { } y && l[i].Size == l[i + 1].Size)
            {
                bool second = x == 255 && y == 0 || !(x == 0 && y == 255) && y > x;
                l[i].Active = !second; l[i + 1].Active = second;
                i++;
            }
        return l;
    }

    /// <summary>The saved settings first, then the ones built into U-Boot.</summary>
    public static List<UBootEnv> FindAll(byte[] d, CancellationToken stop = default)
    {
        var l = Find(d, stop);
        l.AddRange(FindBuiltIn(d, l));
        return l;
    }

    /// <summary>The default settings inside the U-Boot program: a list without a checksum of its own.</summary>
    private static List<UBootEnv> FindBuiltIn(byte[] d, List<UBootEnv> saved)
    {
        static bool Text(byte b) => b is >= 32 and < 127;
        var l = new List<UBootEnv>();
        long left = Effort;
        foreach (var mark in new[] { "bootcmd=", "bootargs=", "bootdelay=" })
        {
            var m = Encoding.ASCII.GetBytes(mark);
            for (int o = 0; left > 0 && d.AsSpan(o).IndexOf(m) is >= 0 and var i;)
            {
                int hit = o + i, s = hit, end;
                o = hit + m.Length;
                if (hit > 0 && Text(d[hit - 1])) continue;
                if (l.Concat(saved).Any(x => hit >= x.Start && hit < x.Start + x.Size)) continue;
                while (s > 0 && hit - s < MaxSize && (Text(d[s - 1]) || d[s - 1] == 0 && s > 1 && Text(d[s - 2]))) s--;
                left -= 100 + (hit - s) * 2;
                var vars = new List<(string, string)>();
                for (end = s; ;)
                {
                    int n = d.AsSpan(end, Math.Min(MaxSize, d.Length - end)).IndexOf((byte)0);
                    if (n < 0) { vars.Clear(); break; }
                    if (n == 0) break;
                    left -= 100 + n;
                    var t = Encoding.Latin1.GetString(d, end, n);
                    int eq = t.IndexOf('=');
                    bool ok = eq > 0 && !t.AsSpan(0, eq).ContainsAnyExceptInRange('!', '~');
                    end += n + 1;
                    if (ok) vars.Add((t[..eq], t[(eq + 1)..]));
                    else if (end <= hit) { vars.Clear(); s = end; }     // other texts of the program in front of the list
                    else { vars.Clear(); break; }
                    if (end >= d.Length) { vars.Clear(); break; }
                }
                if (vars.Count < 2) continue;
                end++;
                l.Add(new UBootEnv { Start = s, Size = end - s, BuiltIn = true, Vars = vars, _raw = d[s..end] });
            }
        }
        return l.OrderBy(x => x.Start).Take(8).ToList();
    }

    private static UBootEnv? At(byte[] d, int a, bool flag, ref long left)
    {
        int text = a + (flag ? 5 : 4), end = text;
        int limit = Math.Min(d.Length, a + MaxSize);
        if (text >= limit || !(char.IsAsciiLetterOrDigit((char)d[text]) || d[text] == '_')) return null;
        var vars = new List<(string, string)>();
        while (true)
        {
            int n = d.AsSpan(end, limit - end).IndexOf((byte)0);
            left -= 100 + (n < 0 ? (limit - end) / 16 : n);
            if (n < 0 || left <= 0) return null;
            if (n == 0) break;
            var s = Encoding.Latin1.GetString(d, end, n);
            int eq = s.IndexOf('=');
            if (eq <= 0 || s.AsSpan(0, eq).ContainsAnyExceptInRange('!', '~')) return null;
            vars.Add((s[..eq], s[(eq + 1)..]));
            end += n + 1;
            if (end >= limit) return null;
        }
        end++;                                              // the empty text that closes the list
        // The size is written nowhere: try each one until the checksum is right.
        uint le = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(a)), be = BinaryPrimitives.ReverseEndianness(le);
        var crc = new Crc32();
        int first = Math.Max(a + 16, (end - a + 3) / 4 * 4 + a);
        if (first > limit) return null;
        crc.Append(d.AsSpan(text, first - text));
        for (int stop = first; ; stop += 4)
        {
            uint c = crc.GetCurrentHashAsUInt32();
            if (c == le || c == be)
                return new UBootEnv { Start = a, Size = stop - a, Flag = flag ? d[a + 4] : null, Vars = vars, _bigEndian = c != le, _raw = d[a..stop] };
            left -= 8;
            if (stop + 4 > limit || left <= 0) return null;
            crc.Append(d.AsSpan(stop, 4));
        }
    }

    // ---- as text: one line per setting ----

    /// <summary>A line break inside a value becomes "\" + line break, as U-Boot itself exports it; other control characters get their symbol.</summary>
    public string ToText() => string.Join('\n', Vars.Select(v => v.Name + "=" + string.Concat(v.Value.Select(c => c == '\n' ? "\\\n" : c < 32 ? ((char)(0x2400 + c)).ToString() : c.ToString()))));

    /// <summary>One value on one line: control characters, also line breaks, get their symbol.</summary>
    public static string OneLine(string value) => string.Concat(value.Select(c => c < 32 ? (char)(0x2400 + c) : c));

    /// <summary>The reverse of <see cref="OneLine"/>.</summary>
    public static string ParseValue(string text, int line)
    {
        var b = new StringBuilder();
        foreach (char c in text)
        {
            char x = c is > '\u2400' and < '\u2420' ? (char)(c - 0x2400) : c;
            if (x is '\0' or > '\u00FF') throw new ProgrammerException("EnvBadChar", line, x);
            b.Append(x);
        }
        return b.ToString();
    }

    /// <summary>Reads the edited text. Throws <see cref="ProgrammerException"/> with the line that is wrong.</summary>
    public static List<(string Name, string Value)> ParseText(string text)
    {
        var l = new List<(string, string)>();
        var names = new HashSet<string>();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            int no = i + 1;
            var s = lines[i];
            if (s.Length == 0) continue;
            while (s.EndsWith('\\') && i + 1 < lines.Length) s = s[..^1] + "\n" + lines[++i];
            int eq = s.IndexOf('=');
            if (eq <= 0 || s.AsSpan(0, eq).ContainsAnyExceptInRange('!', '~')) throw new ProgrammerException("EnvBadLine", no);
            var value = ParseValue(s[(eq + 1)..], no);
            if (!names.Add(s[..eq])) throw new ProgrammerException("EnvTwice", no, s[..eq]);
            l.Add((s[..eq], value));
        }
        return l;
    }

    /// <summary>Bytes the settings take, with the zero that ends the list.</summary>
    public static int BytesFor(IEnumerable<(string Name, string Value)> vars) => vars.Sum(v => v.Name.Length + v.Value.Length + 2) + 1;

    /// <summary>The whole block with new settings and the right checksum. Unchanged settings give exactly the old bytes.</summary>
    public byte[] Build(IReadOnlyList<(string Name, string Value)> vars)
    {
        var b = (byte[])_raw.Clone();
        if (vars.SequenceEqual(Vars)) return b;
        int need = Math.Max(2, BytesFor(vars));             // an empty list is two zeros
        if (need > Room) throw new ProgrammerException("EnvTooLong", need - Room);
        byte pad = b[^1];
        int o = Header;
        foreach (var (n, v) in vars) { Encoding.Latin1.GetBytes(n + "=" + v, b.AsSpan(o)); o += n.Length + v.Length + 1; b[o++] = 0; }
        b[o++] = 0;
        if (vars.Count == 0) b[o++] = 0;
        b.AsSpan(o).Fill(pad == 0xFF ? pad : (byte)0);
        if (BuiltIn) return b;
        uint crc = Crc32.HashToUInt32(b.AsSpan(Header));
        BinaryPrimitives.WriteUInt32LittleEndian(b, _bigEndian ? BinaryPrimitives.ReverseEndianness(crc) : crc);
        return b;
    }
}
