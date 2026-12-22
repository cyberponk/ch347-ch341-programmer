using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Ch347.Core;

public enum TestLevel { None, Read, Write }

/// <summary>Which chips are known to work, from the list that comes with the program.</summary>
public static class TestedChips
{
    public sealed record Entry(string Kind, string Manufacturer, string Name, string Board, TestLevel Level, string Source);

    private static readonly Lazy<List<Entry>> Lines = new(() =>
    {
        using var s = typeof(TestedChips).Assembly.GetManifestResourceStream("tested.csv")!;
        using var r = new StreamReader(s, Encoding.UTF8);
        return Parse(r.ReadToEnd());
    });
    public static IReadOnlyList<Entry> All => Lines.Value;

    public static List<Entry> Parse(string csv) => [.. csv.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#' && !l.StartsWith("type,"))
        .Select(l => l.Split(',')).Select(f => new Entry(f[0], f[1], f[2], f[3], Enum.Parse<TestLevel>(f[4], true), f[5]))];

    public static IEnumerable<Entry> Of(ChipDef c) => All.Where(e => e.Kind == c.KindName && e.Name.Equals(c.Name, StringComparison.OrdinalIgnoreCase) && e.Manufacturer.Equals(c.Manufacturer, StringComparison.OrdinalIgnoreCase));
    public static TestLevel Level(ChipDef c) => Of(c).Select(e => e.Level).DefaultIfEmpty(TestLevel.None).Max();
}

/// <summary>What happened with real chips on this computer. Kept in a file here; it goes nowhere by itself.</summary>
public sealed class ChipResults(string file)
{
    public sealed record Result(string Chip, string Board, string Work, bool Ok, string Error, DateTime Day);
    public sealed class Data
    {
        public List<Result> Results { get; set; } = [];
        /// <summary>Chips the user agreed to write although nobody has tested them.</summary>
        public List<string> Accepted { get; set; } = [];
        /// <summary>Chip and outcome for which a report was already offered.</summary>
        public List<string> Asked { get; set; } = [];
    }

    private readonly Data _d = Load(file);

    private static Data Load(string file)
    {
        try
        {
            var d = JsonSerializer.Deserialize<Data>(File.ReadAllText(file)) ?? new();
            d.Results = [.. (d.Results ?? []).Where(r => r is { Chip: not null, Board: not null, Work: not null, Error: not null })];
            d.Accepted ??= []; d.Asked ??= [];
            return d;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    private void Save()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, JsonSerializer.Serialize(_d, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static string Key(ChipDef c) => $"{c.KindName} {c}";

    /// <summary>Works that change the chip and compare afterwards.</summary>
    public const string Written = "write";

    public IEnumerable<Result> Of(ChipDef c) => _d.Results.Where(r => r.Chip == Key(c));
    public bool WorkedHere(ChipDef c) => Of(c).Any(r => r.Ok && r.Work == Written);

    /// <summary>One line for each board, work and outcome, with the day of the last time.</summary>
    public void Add(ChipDef c, string board, string work, bool ok, string error = "")
    {
        _d.Results.RemoveAll(r => r.Chip == Key(c) && r.Board == board && r.Work == work && r.Ok == ok && r.Error == error);
        _d.Results.Add(new(Key(c), board, work, ok, error, DateTime.Today));
        Save();
    }

    public bool IsAccepted(ChipDef c) => _d.Accepted.Contains(Key(c));
    public void Accept(ChipDef c) { if (!IsAccepted(c)) { _d.Accepted.Add(Key(c)); Save(); } }

    /// <summary>True only the first time for this chip, board and outcome.</summary>
    public bool FirstAsk(ChipDef c, string board, bool ok)
    {
        var k = $"{Key(c)} | {board} | {(ok ? "ok" : "failed")}";
        if (_d.Asked.Contains(k)) return false;
        _d.Asked.Add(k);
        Save();
        return true;
    }
}

/// <summary>The text of a report and the address that opens it as a new issue on GitHub. The user reads it, and sends it there or doesn't.</summary>
public static class ChipReport
{
    /// <summary>From RepositoryUrl in Directory.Build.props, or set by the build on GitHub. Empty: reports can only be copied.</summary>
    public static string Repository { get; } =
        typeof(ChipReport).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "Repository")?.Value?.TrimEnd('/') is { } u && u.StartsWith("https://github.com/") ? u : "";

    /// <summary>Failures that say something about the chip or its entry in the list, not about the cable, the contacts or a file.</summary>
    public static bool IsChipProblem(string? key) => key is "ErrEraseFailed" or "ErrProtected" or "ErrWriteEnable" or "ErrTimeout" or "ErrVerifyAt" or "ErrEepromWrite" or "ErrNandEcc" or "SecVerify" or "SecOther" or "DATA";

    public static string Text(ChipDef c, string board, string driver, string version, IEnumerable<ChipResults.Result> results, IEnumerable<string> facts)
    {
        var s = new StringBuilder();
        s.AppendLine($"Chip: {c} ({c.KindName})");
        s.AppendLine($"List entry: {ChipDatabase.ToCsvLine(c)}{(c.IsCustom ? " (not from the built-in list)" : "")}");
        s.AppendLine($"Board: {board}, {driver}");
        s.AppendLine($"Program: {version}, {(OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : "other system")} {(Environment.Is64BitProcess ? 64 : 32)} bit");
        s.AppendLine("Results:");
        var l = results.ToList();
        foreach (var r in l) s.AppendLine($"- {r.Work}: {(r.Ok ? "worked" : "FAILED " + r.Error)} ({r.Board})");
        if (l.Count == 0) s.AppendLine("- none yet");
        foreach (var f in facts) s.AppendLine(f);
        return s.ToString().ReplaceLineEndings("\n").TrimEnd();
    }

    /// <summary>GitHub refuses very long addresses, so a long text is cut.</summary>
    public static Uri Issue(string repository, ChipDef c, bool? ok, string text)
    {
        var title = $"[Chip] {c}: {(ok switch { true => "works", false => "fails", _ => "report" })}";
        string Url(string t) => $"{repository}/issues/new?template=chip_report.yml&title={Uri.EscapeDataString(title)}&report={Uri.EscapeDataString(t)}";
        while (Url(text).Length > 6000) text = text[..(text.Length * 9 / 10)].TrimEnd() + "\n(cut)";
        return new Uri(Url(text));
    }
}

/// <summary>Which CH347 board it is. The chip itself is the same on all; only the V2.13 is known to switch the voltage with GPIO6.</summary>
public static class BoardModel
{
    public const string V213 = "v2.13", Other = "other";
    private static string FilePath => Path.Combine(ChipDatabase.UserFolder, "ch347board.txt");

    /// <summary>What the user answered, empty when never asked. Shared by the window and the command line.</summary>
    public static string Answer
    {
        get
        {
            try { return File.ReadAllText(FilePath).Trim() is (V213 or Other) and var a ? a : ""; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
        }
        set
        {
            try { Directory.CreateDirectory(ChipDatabase.UserFolder); File.WriteAllText(FilePath, value); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
