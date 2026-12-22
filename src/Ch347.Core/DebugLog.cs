using System.Globalization;
using System.Text;

namespace Ch347.Core;

/// <summary>A plain text log of everything sent to and received from the board, for finding faults. It holds parts of what the chip contains.
/// Never throws, so it can't break an operation on a chip.</summary>
public static class DebugLog
{
    private const long MaxBytes = 4 << 20;
    private static readonly object Gate = new();
    private static TextWriter? _out;
    private static FileStream? _file;
    private static string _last = "";
    private static int _repeats;

    public static bool Enabled { get; private set; }

    /// <summary>Appends to a file. When it has grown over 4 MB it becomes "….old" and a new one starts.</summary>
    public static void ToFile(string path)
    {
        lock (Gate)
        {
            Stop();
            try { Open(path); Enabled = true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        Write($"==== log started, version {typeof(DebugLog).Assembly.GetName().Version}, {Environment.OSVersion}, {(Environment.Is64BitProcess ? 64 : 32)}-bit ====");
    }

    public static void ToWriter(TextWriter w)
    {
        lock (Gate) { Stop(); _out = w; Enabled = true; }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            if (Enabled) try { FlushRepeats(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            Enabled = false;
            if (_file != null) try { _out?.Dispose(); } catch (IOException) { }
            _out = null; _file = null; _last = ""; _repeats = 0;
        }
    }

    private static void Open(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path) && new FileInfo(path).Length > MaxBytes) File.Move(path, path + ".old", true);
        _file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _out = new StreamWriter(_file, new UTF8Encoding(false)) { AutoFlush = true };
    }

    /// <summary><paramref name="extra"/> (timing) is ignored when looking for repeated lines, which are counted instead of written.</summary>
    public static void Write(string text, string extra = "")
    {
        if (!Enabled) return;
        lock (Gate)
        {
            if (_out == null) return;
            try
            {
                if (text == _last) { _repeats++; return; }
                FlushRepeats();
                _last = text;
                if (_file is { } f && f.Position > MaxBytes)
                {
                    var path = f.Name;
                    _out.Dispose();
                    Open(path);
                }
                Line(text + extra);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException) { Enabled = false; }
        }
    }

    private static void FlushRepeats()
    {
        if (_repeats > 0) Line($"    (the line above {_repeats} more times)");
        _repeats = 0;
    }

    private static void Line(string s) =>
        _out!.WriteLine($"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)} [{Environment.CurrentManagedThreadId,2}] {s}");

    public static string Hex(ReadOnlySpan<byte> b, int max = 32) => b.Length == 0 ? "-"
        : BitConverter.ToString(b[..Math.Min(max, b.Length)].ToArray()).Replace('-', ' ') + (b.Length > max ? $" ... ({b.Length} bytes)" : "");
}
