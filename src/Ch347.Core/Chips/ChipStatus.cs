using Ch347.Core.Usb;

namespace Ch347.Core;

/// <summary>One line of the status window: a text key with its arguments. <paramref name="Warn"/>: something the user should notice.</summary>
public sealed record StatusLine(string Key, object[] Args, bool Warn = false);

/// <summary>Shows what the status registers of a chip say. Only sends commands that read.</summary>
public static class ChipStatus
{
    public static List<StatusLine> Read(ICh347Device dev, ChipDef chip)
    {
        var l = new List<StatusLine>();
        void Add(string key, params object[] a) => l.Add(new(key, a));
        void Warn(string key, params object[] a) => l.Add(new(key, a, true));
        byte Get(params ReadOnlySpan<byte> cmd) { Span<byte> b = stackalloc byte[1]; dev.SpiTransfer(cmd, b); return b[0]; }
        void Raw(string name, byte v) => Add("StReg", name, $"{v:X2}", Convert.ToString(v, 2).PadLeft(8, '0'));

        switch (chip.Kind)
        {
            case ChipKind.I2cEeprom24: Add("StNone"); break;

            case ChipKind.SpiEeprom95:
            {
                byte s = Get(0x05);
                Raw("SR", s);
                int bp = s >> 2 & 3;
                if (bp == 0) Add("StFree");
                else { int n = bp == 3 ? chip.Size : bp == 2 ? chip.Size / 2 : chip.Size / 4; Warn("StLocked", $"{chip.Size - n:X}", $"{chip.Size - 1:X}", ChipDef.FormatSize(n)); }
                if (chip.Size > 512 && (s & 0x80) != 0) Warn("StWpPin");
                break;
            }

            case ChipKind.DataFlash45:
            {
                byte s = Get(0xD7);
                Raw("SR", s);
                if ((s & 2) != 0) Warn("StSomeLocked"); else Add("StFree");
                Add("StPage", chip.PageSize);
                break;
            }

            case ChipKind.SpiNand:
            {
                byte p = Get(0x0F, 0xA0), c = Get(0x0F, 0xB0);
                Raw("A0h", p); Raw("B0h", c); Raw("C0h", Get(0x0F, 0xC0));
                Add((p & 0x38) == 0 ? "StFree" : "StNandLocked");
                Add((c & 0x10) != 0 ? "StEccOn" : "StEccOff");
                if (chip.Id.StartsWith("EF") && (c & 0x80) != 0) Warn("StOtpLocked", "OTP");
                break;
            }

            default: Nor(); break;
        }
        return l;

        void Nor()
        {
            byte s1 = Get(0x05);
            Raw("SR1", s1);
            // Only where it is known to be harmless: with Macronix, ISSI and Micron 35h switches the chip to 4-bit commands.
            // XMC shares its first ID byte with Micron, but has the registers of Winbond.
            if (!SpiNorEngine.HasStatus2(chip.Id) && !chip.Id.StartsWith("01") && !chip.Id.StartsWith("2040")) { Bits(); return; }
            byte s2 = Get(0x35);
            if (chip.Id.StartsWith("01")) { Raw("CR", s2); Bits(); Quad(s2); return; }
            if (s2 == 0xFF) { Bits(); return; }         // an older type without a second register
            Raw("SR2", s2);
            if (chip.Id.StartsWith("EF"))
            {
                byte s3 = Get(0x15);
                Raw("SR3", s3);
                if (chip.Size >= 16 << 20 && (s3 & 4) != 0) Warn("StBlockLocks");
            }
            bool srp0 = (s1 & 0x80) != 0, srp1 = (s2 & 1) != 0;
            if (chip.Size is >= 1 << 20 and <= 16 << 20)
            {
                var (a, n) = ProtectedRange(chip.Size, s1, s2);
                if (n == 0) Add("StFree"); else Warn("StLocked", $"{a:X}", $"{a + n - 1:X}", ChipDef.FormatSize(n));
            }
            else Bits();
            if (srp1) Warn(srp0 ? "StForEver" : "StUntilPower");
            else if (srp0) Warn("StWpPin");
            else Add("StRegFree");
            Quad(s2);
            for (int i = 0; i < 3; i++) if ((s2 >> 3 + i & 1) != 0) Add("StOtpLocked", i + 1);
        }

        void Quad(byte s2) => Add((s2 & 2) != 0 ? "StQuadOn" : "StQuadOff");
        void Bits()
        {
            byte s = Get(0x05), mask = SpiNorEngine.ProtectBits(chip.Id);
            if ((s & mask) == 0) Add("StFree"); else Warn("StSomeLocked");
        }
    }

    /// <summary>The write-protected part, by the table that Winbond, GigaDevice, XMC and similar makers use for 1 to 16 MB.</summary>
    public static (int Start, int Length) ProtectedRange(int size, byte s1, byte s2)
    {
        int bp = s1 >> 2 & 7;
        bool bottom = (s1 & 0x20) != 0, sector = (s1 & 0x40) != 0, inverted = (s2 & 0x40) != 0;
        int n = bp == 0 ? 0 : bp == 7 ? size
            : sector ? Math.Min(4096 << (bp - 1), 32 << 10)
            : (int)Math.Min(size, (long)Math.Max(64 << 10, size / 64) << (bp - 1));
        if (inverted) { n = size - n; bottom = !bottom; }
        return (n == 0 || bottom ? 0 : size - n, n);
    }
}
