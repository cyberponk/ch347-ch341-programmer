using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

namespace Ch347.App;

/// <summary>The Windows file dialogs, each in a process of its own (this program again, started with --pick).
/// The dialog looks for other computers for its "Network" entry. Where that search is slow it goes on after the dialog is closed, for a minute or
/// more, and holds a lock that the next dialog in the same process needs to show a mapped network drive: that one then stays invisible while the
/// window waits for it. With one process per dialog there is nothing to wait for.</summary>
public static class FilePicker
{
    public const string Arg = "--pick";

    /// <param name="Save">A name to save under; otherwise files to open.</param>
    /// <param name="Owner">Window handle: that window is blocked meanwhile, as with a dialog of its own.</param>
    public sealed record Request(bool Save, bool Many, long Owner, string Folder, string Name, string Extension, string[][] Types);

    /// <summary>The program to start; null when this isn't Windows or runs inside something else, such as a test.</summary>
    public static string? Exe = OperatingSystem.IsWindows() && Assembly.GetEntryAssembly() == typeof(FilePicker).Assembly
        && Environment.ProcessPath is { } p && !Path.GetFileNameWithoutExtension(p).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? p : null;

    /// <summary>The chosen files, none after Cancel; null when the dialog could not be shown.</summary>
    public static async Task<string[]?> Show(Request r)
    {
        if (Exe == null) return null;
        bool enabled = IsWindowEnabled((nint)r.Owner);
        try
        {
            var start = new ProcessStartInfo(Exe, Arg) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false) };
            using var p = await Task.Run(() => Process.Start(start));
            if (p == null) return null;
            try
            {
                AllowSetForegroundWindow(p.Id);
                await p.StandardInput.WriteLineAsync(JsonSerializer.Serialize(r));
                await p.StandardInput.FlushAsync();                 // stays open: when it closes, the helper knows that this program is gone
                return await p.StandardOutput.ReadLineAsync() is { } s ? JsonSerializer.Deserialize<string[]>(s) : null;
            }
            finally
            {
                // It has nothing left to do, and must not wait for its search of the network.
                try { p.Kill(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or JsonException or InvalidOperationException)
        {
            Core.DebugLog.Write("File dialog: " + e);
            return null;
        }
        finally { if (enabled) EnableWindow((nint)r.Owner, true); }     // in case the helper ended while it blocked the window
    }

    // ---------- in the helper ----------

    /// <summary>Must run on an STA thread. Reads the request, shows the dialog, writes the answer.</summary>
    [SupportedOSPlatform("windows")]
    public static void Run()
    {
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        if (input.ReadLine() is not { } line || JsonSerializer.Deserialize<Request>(line) is not { } r) return;
        new Thread(() => { try { input.ReadLine(); } catch (IOException) { } Process.GetCurrentProcess().Kill(); }) { IsBackground = true }.Start();
        SetProcessDpiAwarenessContext(-4);
        var files = Dialog(r);
        using var output = Console.OpenStandardOutput();
        output.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(files) + "\n"));
        output.Flush();
    }

    [SupportedOSPlatform("windows")]
    private static string[] Dialog(Request r)
    {
        const uint OverwritePrompt = 2, NoChangeDir = 8, ForceFileSystem = 0x40, Many = 0x200, PathMustExist = 0x800, FileMustExist = 0x1000, FileSysPath = 0x80058000;
        var d = (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(new(r.Save ? "C0B4E2F3-BA21-4773-8DBA-335EC946EB8B" : "DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7"))!)!;
        d.GetOptions(out uint o);
        d.SetOptions(o | NoChangeDir | ForceFileSystem | PathMustExist | (r.Save ? OverwritePrompt : FileMustExist) | (r.Many ? Many : 0));
        d.SetFileTypes((uint)r.Types.Length, [.. r.Types.Select(t => new FilterSpec { Name = t[0], Spec = t[1] })]);
        if (r.Extension.Length > 0) d.SetDefaultExtension(r.Extension);
        if (r.Name.Length > 0) d.SetFileName(r.Name);
        // A folder that is gone: the dialog chooses one itself.
        if (r.Folder.Length > 0 && SHCreateItemFromParsingName(r.Folder, 0, typeof(IShellItem).GUID, out var folder) == 0) d.SetFolder(folder!);
        int hr = d.Show((nint)r.Owner);
        if (hr == unchecked((int)0x800704C7)) return [];                // Cancel
        Marshal.ThrowExceptionForHR(hr);
        if (r.Save) { d.GetResult(out var one); one.GetDisplayName(FileSysPath, out var name); return [name]; }
        ((IFileOpenDialog)d).GetResults(out var all);
        all.GetCount(out uint n);
        var l = new string[n];
        for (uint i = 0; i < n; i++) { all.GetItemAt(i, out var item); item.GetDisplayName(FileSysPath, out l[i]); }
        return l;
    }

    [DllImport("user32")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32")] private static extern bool EnableWindow(nint window, bool on);
    [DllImport("user32")] private static extern bool AllowSetForegroundWindow(int process);
    [DllImport("user32")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string path, nint bind, in Guid id, out IShellItem? item);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FilterSpec { [MarshalAs(UnmanagedType.LPWStr)] public string Name, Spec; }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { void BindToHandler(); void GetParent(); void GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name); }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray { void BindToHandler(); void GetPropertyStore(); void GetPropertyDescriptionList(); void GetAttributes(); void GetCount(out uint n); void GetItemAt(uint i, out IShellItem item); }

    // The order of the methods is the interface; the ones without parameters here are not used.
    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(nint owner);
        void SetFileTypes(uint n, [MarshalAs(UnmanagedType.LPArray)] FilterSpec[] types);
        void SetFileTypeIndex(); void GetFileTypeIndex(); void Advise(); void Unadvise();
        void SetOptions(uint o); void GetOptions(out uint o);
        void SetDefaultFolder(); void SetFolder(IShellItem folder); void GetFolder(); void GetCurrentSelection();
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName(); void SetTitle(); void SetOkButtonLabel(); void SetFileNameLabel();
        void GetResult(out IShellItem item); void AddPlace();
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
    }

    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        void Show(); void SetFileTypes(); void SetFileTypeIndex(); void GetFileTypeIndex(); void Advise(); void Unadvise(); void SetOptions(); void GetOptions();
        void SetDefaultFolder(); void SetFolder(); void GetFolder(); void GetCurrentSelection(); void SetFileName(); void GetFileName(); void SetTitle();
        void SetOkButtonLabel(); void SetFileNameLabel(); void GetResult(); void AddPlace(); void SetDefaultExtension(); void Close(); void SetClientGuid();
        void ClearClientData(); void SetFilter();
        void GetResults(out IShellItemArray items);
    }
}
