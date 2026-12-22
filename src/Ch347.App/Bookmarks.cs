using System.Text.Json;
using Avalonia.Media;

namespace Ch347.App;

/// <param name="Color">Place in <see cref="MarkColors"/>. Bookmarks saved before there were colours are yellow.</param>
public sealed record Bookmark(string Name, int Start, int Length, int Color = 0);

/// <summary>The colours to choose from. Blue and red are left out: they mean selected and different.</summary>
public static class MarkColors
{
    public static readonly IReadOnlyList<uint> Strong = [0xFFFFD23F, 0xFFFF8C1A, 0xFF43B649, 0xFF14B8B8, 0xFF9B59D0, 0xFFF062A8, 0xFFA9713C, 0xFFA8D51F];
    public static readonly IReadOnlyList<IBrush> Swatch = [.. Strong.Select(c => new SolidColorBrush(c).ToImmutable())];
    /// <summary>Behind the bytes in the hex view: light enough to read them.</summary>
    public static readonly IReadOnlyList<IBrush> Back = [.. Strong.Select(c => new SolidColorBrush(Overview.Mix(0xFFFFFFFF, c, 42)).ToImmutable())];

    /// <summary>The first one not in use yet; after that they take turns.</summary>
    public static int Next(IReadOnlyList<Bookmark> marks)
    {
        for (int i = 0; i < Strong.Count; i++) if (marks.All(m => m.Color != i)) return i;
        return marks.Count % Strong.Count;
    }
}

/// <summary>Bookmarks per file, kept in the settings folder.</summary>
public static class BookmarkStore
{
    private const int MaxFiles = 300;
    private static string FilePath => Path.Combine(Settings.Folder, "bookmarks.json");
    private static readonly StringComparison Same = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private sealed record Entry(string File, List<Bookmark> Marks);

    private static List<Entry> All()
    {
        try { return (JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(FilePath)) ?? []).Where(e => e is { File: not null, Marks: not null }).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    /// <summary>Only those that lie inside the data.</summary>
    public static List<Bookmark> Load(string path, int size) =>
        All().FirstOrDefault(e => e.File.Equals(path, Same))?.Marks.Where(m => m is { Name: not null, Start: >= 0, Length: > 0 } && (long)m.Start + m.Length <= size)
            .Select(m => m.Color >= 0 && m.Color < MarkColors.Strong.Count ? m : m with { Color = 0 }).ToList() ?? [];

    /// <summary>The most recently used file goes last; the oldest are dropped.</summary>
    public static void Save(string path, IReadOnlyList<Bookmark> marks)
    {
        var l = All();
        if (l.RemoveAll(e => e.File.Equals(path, Same)) == 0 && marks.Count == 0) return;
        if (marks.Count > 0) l.Add(new(path, [.. marks]));
        if (l.Count > MaxFiles) l.RemoveRange(0, l.Count - MaxFiles);
        try
        {
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(l));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
