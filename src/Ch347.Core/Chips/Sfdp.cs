using System.Buffers.Binary;

namespace Ch347.Core;

/// <summary>The self-description table (JEDEC JESD216) most SPI flash chips made since about 2012 carry.</summary>
public sealed record Sfdp(int Size, int PageSize, IReadOnlyList<(int Size, byte Opcode)> EraseTypes, bool FourByteOnly)
{
    /// <param name="read">Reads SFDP bytes at an address (command 0x5A).</param>
    public static Sfdp? Read(Func<int, int, byte[]> read)
    {
        var h = read(0, 16);
        if (h[0] != 'S' || h[1] != 'F' || h[2] != 'D' || h[3] != 'P') return null;
        int words = h[11], ptr = h[12] | h[13] << 8 | h[14] << 16;
        if (words < 9 || h[8] != 0) return null;
        var t = read(ptr, Math.Min(words, 20) * 4);
        uint D(int i) => BinaryPrimitives.ReadUInt32LittleEndian(t.AsSpan((i - 1) * 4));
        uint d2 = D(2);
        long bits = (d2 & 0x80000000) != 0 ? ((d2 & 0x7FFFFFFF) is >= 10 and < 34 and var p ? 1L << (int)p : 0) : (long)d2 + 1;
        if (bits < 8 * 4096 || bits > 8L << 30 || bits % (8 * 4096) != 0 || bits / 8 > 1 << 30) return null;
        var erase = new List<(int, byte)>();
        for (int i = 0; i < 4; i++)
        {
            uint w = D(8 + i / 2) >> (i % 2 * 16);
            int exp = (int)(w & 0xFF);
            // Only commands that are known to erase: a misread table could otherwise name one that writes the status register.
            if (exp is >= 8 and <= 24 && 1L << exp <= bits / 8 && (byte)(w >> 8) is 0x20 or 0x21 or 0x52 or 0x5C or 0xD7 or 0xD8 or 0xDC or 0x81) erase.Add((1 << exp, (byte)(w >> 8)));
        }
        int page = words >= 11 && t.Length >= 44 ? 1 << (int)(D(11) >> 4 & 15) : 256;
        if (page is < 16 or > 2048) page = 256;      // more than one transfer of the board holds: misread
        return new Sfdp((int)(bits / 8), page, erase.Distinct().OrderBy(e => e.Item1).ToList(), (D(1) >> 17 & 3) == 2);
    }
}
