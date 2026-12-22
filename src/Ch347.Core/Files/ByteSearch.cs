using System.Text;

namespace Ch347.Core;

public enum TextKind { Hex, Text, Utf16 }

/// <summary>Something to look for in the buffer.</summary>
public sealed class ByteSearch
{
    public byte[] Bytes { get; }
    private readonly bool _ignoreCase;

    private ByteSearch(byte[] b, bool ignoreCase) { Bytes = b; _ignoreCase = ignoreCase && b.Any(x => Swap(x) != x); }

    /// <summary>Null when the input isn't valid.</summary>
    public static ByteSearch? Parse(string s, TextKind kind, bool ignoreCase)
    {
        if (kind == TextKind.Hex) return ByteBuffer.ParseHex(s) is { } h ? new(h, false) : null;
        if (s.Length == 0) return null;
        if (kind == TextKind.Utf16) return new(Encoding.Unicode.GetBytes(s), ignoreCase);
        return s.Any(c => c > 255) ? null : new(Encoding.Latin1.GetBytes(s), ignoreCase);
    }

    private static byte Swap(byte b) => (byte)(b | 0x20) is >= (byte)'a' and <= (byte)'z' ? (byte)(b ^ 0x20) : b;

    private bool Matches(ReadOnlySpan<byte> d)
    {
        for (int i = 0; i < Bytes.Length; i++) if (d[i] != Bytes[i] && d[i] != Swap(Bytes[i])) return false;
        return true;
    }

    /// <summary>True when exactly this range is a match.</summary>
    public bool IsAt(byte[] d, int start, int length) => length == Bytes.Length && start + length <= d.Length && First(d, start, start + 1) == start;

    /// <summary>First match that starts in [from, to); -1 when there is none.</summary>
    private int First(byte[] d, int from, int to)
    {
        to = Math.Min(to, d.Length - Bytes.Length + 1);
        while (from < to)
        {
            var s = d.AsSpan(from, to - from + Bytes.Length - 1);
            if (!_ignoreCase) return s.IndexOf(Bytes) is >= 0 and var x ? from + x : -1;
            int i = s[..(to - from)].IndexOfAny(Bytes[0], Swap(Bytes[0]));
            if (i < 0) return -1;
            if (Matches(s[i..])) return from + i;
            from += i + 1;
        }
        return -1;
    }

    private int Last(byte[] d, int from, int to)
    {
        for (int i = Math.Min(to, d.Length - Bytes.Length + 1) - 1; i >= from; i--)
        {
            var s = d.AsSpan(from, i - from + 1);
            i = _ignoreCase ? s.LastIndexOfAny(Bytes[0], Swap(Bytes[0])) : s.LastIndexOf(Bytes[0]);
            if (i < 0) return -1;
            i += from;
            if (_ignoreCase ? Matches(d.AsSpan(i)) : d.AsSpan(i, Bytes.Length).SequenceEqual(Bytes)) return i;
        }
        return -1;
    }

    /// <summary>Next match at or after <paramref name="from"/>, going round once.</summary>
    public int Next(byte[] d, int from)
    {
        from = Math.Clamp(from, 0, d.Length);
        return First(d, from, d.Length) is >= 0 and var i ? i : First(d, 0, from);
    }

    /// <summary>Nearest match before <paramref name="from"/>, going round once.</summary>
    public int Previous(byte[] d, int from)
    {
        from = Math.Clamp(from, 0, d.Length);
        return Last(d, 0, from) is >= 0 and var i ? i : Last(d, from, d.Length);
    }

    public List<int> All(byte[] d, int limit)
    {
        var l = new List<int>();
        for (int i = 0; l.Count < limit && (i = First(d, i, d.Length)) >= 0; i++) l.Add(i);
        return l;
    }
}
