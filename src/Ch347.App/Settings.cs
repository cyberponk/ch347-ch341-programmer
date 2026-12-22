using System.Text.Json;
using Ch347.Core;

namespace Ch347.App;

public sealed class Settings
{
    public string Language { get; set; } = "en";
    public string LastFolder { get; set; } = "";
    public string ChipType { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string ChipName { get; set; } = "";
    /// <summary>The board chosen in the Programmer menu (<see cref="Core.Usb.Board.Id"/>); empty: never chosen, a CH347 goes first.</summary>
    public string Board { get; set; } = "";
    public int SpiClock { get; set; } = 2;
    public bool AutoId { get; set; } = true;
    public bool AutoErase { get; set; } = true;
    public bool AutoBlank { get; set; }
    public bool AutoWrite { get; set; } = true;
    public bool AutoVerify { get; set; } = true;
    public bool AutoBackup { get; set; }
    /// <summary>The switches of the Write question.</summary>
    public bool WriteErase { get; set; } = true;
    public bool WriteVerify { get; set; } = true;
    /// <summary>Back to 1.8 V when the board isn't used for a while.</summary>
    public bool IdleVoltage { get; set; } = true;
    /// <summary>False until the user has chosen the Auto steps once; until then Auto asks.</summary>
    public bool AutoConfigured { get; set; }
    /// <summary>Off by default: the log holds parts of what the chips contain.</summary>
    public bool DebugLog { get; set; }
    /// <summary>Whether to offer a report after a chip worked or failed. Nothing is ever sent without the user doing it in the browser.</summary>
    public bool AskReports { get; set; } = true;
    public double Width { get; set; } = 1140;
    public double Height { get; set; } = 800;
    /// <summary>Size and place are those of the window when it isn't maximized; no place: the system chooses.</summary>
    public int? X { get; set; }
    public int? Y { get; set; }
    public bool Maximized { get; set; } = true;
    /// <summary>Splitters: how much of the space the lower part has, and in it the log.</summary>
    public double LowerShare { get; set; } = 0.4;
    public double LogShare { get; set; } = 0.5;

    /// <summary>CH347_CONFIG lets the tests use their own folder.</summary>
    public static string Folder { get; } = ChipDatabase.UserFolder;
    public static string UserChips => ChipDatabase.UserFile;
    public static string DebugLogFile { get; } = Path.Combine(Folder, "debug.log");
    public static string CrashLogFile { get; } = Path.Combine(Folder, "crash.log");
    private static string FilePath => Path.Combine(Folder, "settings.json");
    public static string BackupFolder
    {
        get
        {
            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return Path.Combine(docs.Length > 0 ? docs : Folder, "CH347 backups");
        }
    }

    public AutoOptions Auto => new(AutoId, AutoErase, AutoBlank, AutoWrite, AutoVerify);

    public static Settings Load()
    {
        try
        {
            var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new();
            // "null" in the file gets past the types.
            s.Language ??= "en"; s.LastFolder ??= ""; s.ChipType ??= ""; s.Manufacturer ??= ""; s.ChipName ??= ""; s.Board ??= "";
            return s;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static void WriteCrashLog(object e)
    {
        try { Directory.CreateDirectory(Folder); File.AppendAllText(CrashLogFile, $"{DateTime.Now:s}\n{e}\n\n"); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }
}
