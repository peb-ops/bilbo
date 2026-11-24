using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace Bilbo.Services;

/// <summary>What to do when a copied/moved item already exists at the destination.</summary>
public enum ConflictMode { Ask, Replace, Skip, KeepBoth }

/// <summary>File operations through the Windows shell: native progress/conflict dialogs, Recycle Bin, Ctrl+Z undo in Explorer.</summary>
public static class ShellOps
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern bool SHObjectProperties(IntPtr hwnd, uint shopObjectType, string pszObjectName, string? pszPropertyPage);

    const uint FO_MOVE = 1, FO_COPY = 2, FO_DELETE = 3;
    const ushort FOF_RENAMEONCOLLISION = 0x8, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40,
                 FOF_NOCONFIRMMKDIR = 0x200, FOF_WANTNUKEWARNING = 0x4000;

    public static Task<bool> CopyAsync(IReadOnlyList<string> sources, string destination, IntPtr hwnd,
        ConflictMode mode = ConflictMode.Ask)
    {
        sources = WithoutExisting(sources, destination, mode);
        if (sources.Count == 0) return Task.FromResult(true);
        // Copying into the source folder itself -> "name - Copy" like Explorer.
        bool sameFolder = sources.Any(s => PathUtil.Same(Path.GetDirectoryName(s), destination));
        ushort flags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR | ConflictFlags(mode) | (sameFolder ? FOF_RENAMEONCOLLISION : 0));
        return RunAsync(FO_COPY, sources, destination, flags, hwnd);
    }

    public static Task<bool> MoveAsync(IReadOnlyList<string> sources, string destination, IntPtr hwnd,
        ConflictMode mode = ConflictMode.Ask)
    {
        sources = WithoutExisting(sources, destination, mode);
        if (sources.Count == 0) return Task.FromResult(true);
        return RunAsync(FO_MOVE, sources, destination, (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR | ConflictFlags(mode)), hwnd);
    }

    static ushort ConflictFlags(ConflictMode mode) => mode switch
    {
        ConflictMode.Replace => FOF_NOCONFIRMATION,
        ConflictMode.KeepBoth => FOF_RENAMEONCOLLISION,
        _ => 0,
    };

    /// <summary>"Skip": drop items whose name already exists in the destination folder.</summary>
    static IReadOnlyList<string> WithoutExisting(IReadOnlyList<string> sources, string destination, ConflictMode mode)
    {
        if (mode != ConflictMode.Skip || !Directory.Exists(destination)) return sources;
        return sources.Where(s =>
        {
            var target = Path.Combine(destination, Path.GetFileName(s));
            return !File.Exists(target) && !Directory.Exists(target);
        }).ToList();
    }

    /// <param name="recycle">True: Recycle Bin (caller already confirmed). False: permanent, the shell asks for confirmation.</param>
    public static Task<bool> DeleteAsync(IReadOnlyList<string> paths, bool recycle, IntPtr hwnd) =>
        RunAsync(FO_DELETE, paths, null,
            recycle ? (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_WANTNUKEWARNING) : (ushort)0, hwnd);

    static Task<bool> RunAsync(uint func, IReadOnlyList<string> sources, string? destination, ushort flags, IntPtr hwnd)
    {
        // SHFileOperation blocks until done; run it on its own STA thread so the UI stays responsive.
        var tcs = new TaskCompletionSource<bool>();
        var thread = new Thread(() =>
        {
            try
            {
                var op = new SHFILEOPSTRUCT
                {
                    hwnd = hwnd,
                    wFunc = func,
                    pFrom = string.Join('\0', sources) + '\0', // marshaller adds the final \0 -> double-null list
                    pTo = destination == null ? null : destination + '\0',
                    fFlags = flags,
                };
                int result = SHFileOperation(ref op);
                tcs.SetResult(result == 0 && !op.fAnyOperationsAborted);
            }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    public static void ShowProperties(IntPtr hwnd, string path) => SHObjectProperties(hwnd, 0x2 /* SHOP_FILEPATH */, path, null);

    /// <summary>Opens a file with its associated app; falls back to the "Open with" dialog.</summary>
    public static void Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(path) ?? "",
            });
        }
        catch (Win32Exception)
        {
            Process.Start(new ProcessStartInfo("rundll32.exe", "shell32.dll,OpenAs_RunDLL " + path));
        }
    }
}

/// <summary>Explorer-compatible file clipboard (Ctrl+C / Ctrl+X / Ctrl+V work across Bilbo and Explorer).</summary>
public static class ClipboardFiles
{
    const string DropEffectFormat = "Preferred DropEffect";
    const int DROPEFFECT_COPY = 1, DROPEFFECT_MOVE = 2, DROPEFFECT_LINK = 4;

    public static void Set(IEnumerable<string> paths, bool cut)
    {
        var list = new StringCollection();
        list.AddRange(paths.ToArray());
        var data = new DataObject();
        data.SetFileDropList(list);
        int effect = cut ? DROPEFFECT_MOVE : DROPEFFECT_COPY | DROPEFFECT_LINK;
        data.SetData(DropEffectFormat, new MemoryStream(BitConverter.GetBytes(effect)));
        Clipboard.SetDataObject(data, true);
    }

    public static (string[] Files, bool Cut) Get()
    {
        var data = Clipboard.GetDataObject();
        if (data == null || !data.GetDataPresent(DataFormats.FileDrop)) return ([], false);
        var files = data.GetData(DataFormats.FileDrop) as string[] ?? [];
        bool cut = false;
        if (data.GetData(DropEffectFormat) is MemoryStream ms && ms.Length >= 4)
        {
            var buf = new byte[4];
            ms.ReadExactly(buf);
            cut = (BitConverter.ToInt32(buf) & DROPEFFECT_MOVE) != 0;
        }
        return (files, cut);
    }
}
