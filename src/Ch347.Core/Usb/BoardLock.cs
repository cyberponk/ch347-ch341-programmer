using System.Security.Cryptography;
using System.Text;

namespace Ch347.Core.Usb;

/// <summary>One program per board. WCH's Windows driver lets several programs open the same board, and then the commands of one end a write of
/// the other. (On Linux a claimed USB interface belongs to one program anyway; there the lock only tells which boards are free.)
/// The lock is an open file, so the system removes it whatever way the program ends.</summary>
public sealed class BoardLock : IDisposable
{
    private FileStream? _file;
    private BoardLock(FileStream? file) => _file = file;

    // Not the settings folder: that one can be moved with CH347_CONFIG, the board is still the same.
    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CH347Programmer");
    private static string FileFor(string board) => Path.Combine(Folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(board)))[..16] + ".lock");

    /// <summary>For the tests: removes the empty file of a board that doesn't exist.</summary>
    public static void Forget(string board) => File.Delete(FileFor(board));

    /// <summary>True when another program, or this one, has the board. Doesn't touch the board.</summary>
    public static bool IsTaken(string board)
    {
        try { Take(board, 0).Dispose(); return false; }
        catch (ProgrammerException) { return true; }
    }

    /// <summary>Another program that only looks whether there is a board has the lock for a moment, hence the wait.</summary>
    public static BoardLock Take(string board, int waitMs = 500)
    {
        for (long end = Environment.TickCount64 + waitMs; ;)
            try
            {
                Directory.CreateDirectory(Folder);
                return new(new FileStream(FileFor(board), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            catch (IOException e) when (OperatingSystem.IsWindows() ? (e.HResult & 0xFFFF) is 32 or 33 : e.HResult is 11 or 35)       // sharing or lock violation; EWOULDBLOCK
            {
                if (Environment.TickCount64 >= end) throw new ProgrammerException("ErrUsbBusy");
                Thread.Sleep(20);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                DebugLog.Write("The board can't be locked: " + e.Message);      // no reason to refuse to work
                return new(null);
            }
    }

    public void Dispose() { _file?.Dispose(); _file = null; }
}
