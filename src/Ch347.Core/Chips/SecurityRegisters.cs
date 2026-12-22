namespace Ch347.Core;

/// <summary>One of the three small extra memories many 25xx chips have. Locked: its one-time lock bit is set, it can never change again.</summary>
/// <param name="Max">Most bytes that may fit: more than was shown when a blank register doesn't tell its size.</param>
public sealed record SecurityRegister(int Number, byte[] Data, bool Locked, int Max);

/// <summary>Commands 48h (read), 42h (program) and 44h (erase), as Winbond, GigaDevice, BYTe, XTX, Puya and Zbit use them, at 1000h, 2000h and 3000h.
/// Macronix and others do it differently, and there it can often be written only once. Nothing here ever sets a lock bit.</summary>
public static class SecurityRegisters
{
    public const int Count = 3, MaxSize = 1024;

    public static bool Possible(ChipDef c) => c.Kind == ChipKind.SpiFlash25 && c.Id.Length == 6 && SpiNorEngine.HasStatus2(c.Id) && c.Size >= 1 << 20 && c.DieSize == c.Size;

    /// <summary>0 when it has to be found out. Winbond: 256 in every data sheet, and in Linux.</summary>
    public static int KnownSize(ChipDef c) => c.Id.StartsWith("EF") ? 256 : 0;

    /// <summary>They have 256, 512 or 1024 bytes, depending on the maker and the version. Reading on past the end begins again at the start,
    /// so a repetition shows the size. All the same bytes: unknown, 256 is what every one of them has.</summary>
    public static int SizeOf(ReadOnlySpan<byte> read)
    {
        for (int n = 256; n < read.Length; n *= 2)
            if (read[..^n].SequenceEqual(read[n..])) return n;
        return read.Length;
    }
}
