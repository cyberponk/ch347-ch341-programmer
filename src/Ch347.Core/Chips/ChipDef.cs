using System.Globalization;
using System.Text;

namespace Ch347.Core;

public enum ChipKind { SpiFlash25, I2cEeprom24, SpiEeprom95, SpiNand, DataFlash45 }

/// <summary>Flag bits as used by the vendor database ("ChipPara").</summary>
[Flags]
public enum ChipFlags
{
    None = 0,
    /// <summary>SST: byte-by-byte auto-increment programming (0xAF).</summary>
    AaiByte = 1,
    /// <summary>SST: word auto-increment programming (0xAD).</summary>
    AaiWord = 2,
    /// <summary>Needs 4-byte address mode (0xB7) above 16 MB.</summary>
    Enter4Byte = 4,
    /// <summary>Has separate 4-byte address opcodes (0x13 / 0x12 / 0xDC).</summary>
    Opcodes4Byte = 8,
    /// <summary>All sectors are write-protected after power-up; must be unlocked first.</summary>
    ProtectedAtPowerUp = 16,
    /// <summary>Chip erase is 0xC7 (the others use 0x60).</summary>
    ChipEraseC7 = 32,
    /// <summary>25/95 EEPROM made for 4.5 to 5.5 V. The 25xx socket gives 3.3 V at most, so it may not answer.</summary>
    Needs5V = 64,
    /// <summary>24xx EEPROM rated for 3.6 V. The 24xx socket always gives 5 V.</summary>
    Max3V6 = 128,
}

public sealed record ChipDef(ChipKind Kind, string Manufacturer, string Name, string Id, int Size, int PageSize,
    int VoltageMv, ChipFlags Flags, int OtpSize, int EraseTimeMs)
{
    public bool IsCustom { get; init; }
    /// <summary>Sector-erase commands from SFDP (size, opcode), smallest first; empty = use the usual 4K/64K ones.</summary>
    public IReadOnlyList<(int Size, byte Opcode)> EraseTypes { get; init; } = [];
    /// <summary>Winbond W25M parts are two dies in one package, selected with command 0xC2.</summary>
    public int DieSize => Id is "EF7119" or "EF6119" && Name.StartsWith("W25M") ? 32 << 20 : Size;
    public string KindName => ChipDatabase.TypeName(Kind);
    /// <summary>What the board has to give: 1800 or 3300 in the 25xx socket; the 24xx socket is always 5000.</summary>
    public int SocketMv => Kind == ChipKind.I2cEeprom24 ? 5000 : VoltageMv == 1800 ? 1800 : 3300;
    /// <summary>Smallest block that can be erased; 1 when bytes can be overwritten.</summary>
    public int EraseUnit => Kind switch
    {
        ChipKind.SpiFlash25 => EraseTypes.Count > 0 ? EraseTypes[0].Size : 4096,
        ChipKind.SpiNand => PageSize * SpiNandEngine.PagesPerBlock,
        _ => 1,
    };
    public string VoltageText => (VoltageMv / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "V";
    public string SizeText => FormatSize(Size);
    public override string ToString() => $"{Manufacturer} {Name}";

    public static string FormatSize(long n) =>
        n >= 1 << 20 && n % (1 << 20) == 0 ? $"{n >> 20} MB" : n >= 1024 && n % 1024 == 0 ? $"{n >> 10} KB" : $"{n} B";
}

public sealed class ChipDatabase
{
    public const string Type25 = "25 FLASH", Type24 = "24 EEPROM", Type95 = "25/95 EEPROM", TypeNand = "SPI NAND", Type45 = "45 FLASH";
    /// <summary>In the order of <see cref="ChipKind"/>.</summary>
    public static readonly string[] Types = [Type25, Type24, Type95, TypeNand, Type45];
    public static string TypeName(ChipKind k) => Types[(int)k];

    private static ChipKind ParseKind(string s) =>
        s.StartsWith("24") ? ChipKind.I2cEeprom24
        : s.StartsWith("25/95") || s.StartsWith("95") ? ChipKind.SpiEeprom95
        : s.Contains("NAND", StringComparison.OrdinalIgnoreCase) ? ChipKind.SpiNand
        : s.StartsWith("45") ? ChipKind.DataFlash45 : ChipKind.SpiFlash25;

    /// <summary>Settings, own chips and logs. CH347_CONFIG lets the tests use their own folder.</summary>
    public static string UserFolder { get; } = Environment.GetEnvironmentVariable("CH347_CONFIG") is { Length: > 0 } f ? f
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CH347Programmer");
    public static string UserFile { get; } = Path.Combine(UserFolder, "chips.csv");

    public IReadOnlyList<ChipDef> Chips { get; }

    public ChipDatabase(IEnumerable<ChipDef> chips) => Chips = chips.ToList();

    /// <summary>Built-in list plus, if present, the user's own chips (same CSV columns).</summary>
    public static ChipDatabase Load(string? userCsv = null)
    {
        using var s = typeof(ChipDatabase).Assembly.GetManifestResourceStream("chips.csv")!;
        using var r = new StreamReader(s, Encoding.UTF8);
        var list = Parse(r.ReadToEnd(), false);
        if (userCsv != null && File.Exists(userCsv)) list.AddRange(Parse(File.ReadAllText(userCsv), true));
        return new ChipDatabase(list);
    }

    public static List<ChipDef> Parse(string csv, bool custom)
    {
        var res = new List<ChipDef>();
        int n = 0;
        foreach (var raw in csv.Split('\n'))
        {
            n++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || line.StartsWith("type,")) continue;
            var f = line.Split(',').Select(x => x.Trim().Trim('"')).ToArray();
            try
            {
                var kind = ParseKind(f[0]);
                var d = new ChipDef(kind, f[1], f[2], f[3].ToUpperInvariant(), int.Parse(f[4]), int.Parse(f[5]),
                    int.Parse(f[6]), (ChipFlags)int.Parse(f[7]), f.Length > 8 ? int.Parse(f[8]) : 0, f.Length > 9 ? int.Parse(f[9]) : 0)
                    { IsCustom = custom };
                // The voltage decides whether 3.3 V is allowed, so nothing is guessed from another number.
                if (d.VoltageMv is not (1800 or 3300 or 5000)) throw new ProgrammerException("ErrChipVoltage", n, f[6]);
                if (d.Size <= 0 || d.Size > ImageFile.MaxSize || d.PageSize > (kind == ChipKind.SpiFlash25 ? 2048 : 4096) || d.PageSize <= 0 || (d.PageSize & (d.PageSize - 1)) != 0 && kind != ChipKind.DataFlash45 || d.Size % d.PageSize != 0 && kind != ChipKind.SpiFlash25 || d.Name.Length == 0) throw new FormatException();
                res.Add(d);
            }
            catch (Exception e) when (e is FormatException or OverflowException or IndexOutOfRangeException)
            {
                throw new ProgrammerException("ErrChipList", n);
            }
        }
        return res;
    }

    public static string ToCsvLine(ChipDef c) =>
        string.Join(',', c.KindName, c.Manufacturer.Replace(',', ' '), c.Name.Replace(',', ' '), c.Id, c.Size, c.PageSize, c.VoltageMv, (int)c.Flags, c.OtpSize, c.EraseTimeMs);

    /// <summary>Chips whose ID matches the bytes read with 0x9F. Longest ID wins, so 2-byte IDs only match when no 3-byte ID does.</summary>
    public IReadOnlyList<ChipDef> FindById(ReadOnlySpan<byte> id, ChipKind? only = null)
    {
        var hex = Convert.ToHexString(id);
        for (int len = Math.Min(6, hex.Length); len >= 4; len -= 2)
        {
            var key = hex[..len];
            var hits = Chips.Where(c => (only == null ? c.Kind != ChipKind.SpiNand : c.Kind == only) && c.Id == key).ToList();
            if (hits.Count > 0) return hits;
        }
        return [];
    }

    public IEnumerable<ChipDef> Search(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return Chips.Where(c => words.All(w => c.Name.Contains(w, StringComparison.OrdinalIgnoreCase)
            || c.Manufacturer.Contains(w, StringComparison.OrdinalIgnoreCase) || c.Id.Contains(w, StringComparison.OrdinalIgnoreCase)));
    }
}
