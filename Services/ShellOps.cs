using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace Bilbo.Services;

/// <summary>What to do when a copied/moved item already exists at the destination.</summary>
public enum ConflictMode { Ask, Replace, Skip, KeepBoth }

/// <summary>
/// File operations through the Windows shell's IFileOperation (the engine Explorer uses):
/// Windows 10/11 progress and conflict dialogs, Recycle Bin, Ctrl+Z undo in Explorer, UAC elevation prompts.
/// Limitation (verified by a test): like Explorer, it cannot copy entries whose paths exceed MAX_PATH (260),
/// even with LongPathsEnabled; the shell reports an error for those.
/// </summary>
public static class ShellOps
{
    #region COM interop

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        // Only passed to IFileOperation, never called; methods declared for a correct vtable.
        // (GetDisplayName is called to follow moves.)
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation
    {
        uint Advise(IFileOperationProgressSink pfops);
        void Unadvise(uint dwCookie);
        void SetOperationFlags(uint dwOperationFlags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        void SetProgressDialog(IntPtr popd);
        void SetProperties(IntPtr pproparray);
        void SetOwnerWindow(IntPtr hwndOwner);
        void ApplyPropertiesToItem(IShellItem psiItem);
        void ApplyPropertiesToItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        void RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
        void RenameItems([MarshalAs(UnmanagedType.IUnknown)] object pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        void MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, IntPtr pfopsItem);
        void MoveItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        void CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszCopyName, IntPtr pfopsItem);
        void CopyItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        void DeleteItem(IShellItem psiItem, IntPtr pfopsItem);
        void DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        void NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName,
            [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, IntPtr pfopsItem);
        [PreserveSig] int PerformOperations();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetAnyOperationsAborted();
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hrResult);
        [PreserveSig] int PreRenameItem(uint flags, IShellItem item, IntPtr newName);
        [PreserveSig] int PostRenameItem(uint flags, IShellItem item, IntPtr newName, int hr, IShellItem? created);
        [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem folder, IntPtr newName);
        [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem folder, IntPtr newName, int hr, IShellItem? created);
        [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem folder, IntPtr newName);
        [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem folder, IntPtr newName, int hr, IShellItem? created);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int hr, IShellItem? created);
        [PreserveSig] int PreNewItem(uint flags, IShellItem folder, IntPtr newName);
        [PreserveSig] int PostNewItem(uint flags, IShellItem folder, IntPtr newName, IntPtr templateName, uint attributes, int hr, IShellItem? created);
        [PreserveSig] int UpdateProgress(uint total, uint soFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    /// <summary>Tells a <see cref="MoveTracker"/> where the moved sources (not the files inside moved folders) landed.</summary>
    [ComVisible(true)]
    sealed class MoveSink(MoveTracker tracker) : IFileOperationProgressSink
    {
        // The shell's own spelling of each source path (it may expand short names) -> the path we passed in.
        readonly Dictionary<string, string> sources = new(StringComparer.OrdinalIgnoreCase);

        public void Register(IShellItem item, string source) => sources[PathOf(item) ?? source] = source;

        public int PostMoveItem(uint flags, IShellItem item, IShellItem folder, IntPtr newName, int hr, IShellItem? created)
        {
            try
            {
                if (hr >= 0 && created != null && PathOf(item) is { } from && sources.TryGetValue(from, out var source)
                    && PathOf(created) is { } to)
                    tracker.Landed(source, to);
            }
            catch { /* not reported: the move then can't be undone, but must not fail */ }
            return 0;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int hrResult) => 0;
        public int PreRenameItem(uint flags, IShellItem item, IntPtr newName) => 0;
        public int PostRenameItem(uint flags, IShellItem item, IntPtr newName, int hr, IShellItem? created) => 0;
        public int PreMoveItem(uint flags, IShellItem item, IShellItem folder, IntPtr newName) => 0;
        public int PreCopyItem(uint flags, IShellItem item, IShellItem folder, IntPtr newName) => 0;
        public int PostCopyItem(uint flags, IShellItem item, IShellItem folder, IntPtr newName, int hr, IShellItem? created) => 0;
        public int PreDeleteItem(uint flags, IShellItem item) => 0;
        public int PostDeleteItem(uint flags, IShellItem item, int hr, IShellItem? created) => 0;
        public int PreNewItem(uint flags, IShellItem folder, IntPtr newName) => 0;
        public int PostNewItem(uint flags, IShellItem folder, IntPtr newName, IntPtr templateName, uint attributes, int hr, IShellItem? created) => 0;
        public int UpdateProgress(uint total, uint soFar) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    static string? PathOf(IShellItem item)
    {
        const uint SIGDN_FILESYSPATH = 0x80058000;
        IntPtr name = IntPtr.Zero;
        try
        {
            item.GetDisplayName(SIGDN_FILESYSPATH, out name);
            return Marshal.PtrToStringUni(name);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException) { return null; } // not a file system item
        finally { Marshal.FreeCoTaskMem(name); }
    }

    [ComImport, Guid("3AD05575-8857-4850-9277-11B85BDB8E09")]
    class FileOperationCoClass { }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string pszPath, IntPtr pbc, [In] ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern bool SHObjectProperties(IntPtr hwnd, uint shopObjectType, string pszObjectName, string? pszPropertyPage);

    const uint FOF_SILENT = 0x4, FOF_RENAMEONCOLLISION = 0x8, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40,
               FOF_NOCONFIRMMKDIR = 0x200, FOF_NOERRORUI = 0x400, FOF_WANTNUKEWARNING = 0x4000,
               FOFX_SHOWELEVATIONPROMPT = 0x00040000, FOFX_RECYCLEONDELETE = 0x00080000, FOFX_ADDUNDORECORD = 0x20000000;

    #endregion

    /// <summary>No progress or error UI (tests): failures come back as false instead of waiting on a dialog.</summary>
    public static bool Silent { get; set; }

    enum Op { Copy, Move, Delete }

    /// <summary>One source and, for copy and move, where it goes (a null name keeps its own).</summary>
    readonly record struct Work(string Source, string? Folder = null, string? NewName = null);

    static List<Work> WorkFor(IEnumerable<string> sources, string? folder = null, string? newName = null) =>
        sources.Select(s => new Work(s, folder, newName)).ToList();

    /// <summary>Copies and moves wait here for the ones started before them.</summary>
    public static TransferQueue Transfers { get; } = new();

    static string Describe(string verb, IReadOnlyList<string> sources, string destination) =>
        $"{verb} {(sources.Count == 1 ? Path.GetFileName(sources[0].TrimEnd('\\', '/')) : $"{sources.Count} items")} to {destination}";

    /// <summary>Queued behind earlier copies and moves (see <see cref="Transfers"/>).</summary>
    public static Task<bool> CopyAsync(IReadOnlyList<string> sources, string destination, IntPtr hwnd,
        ConflictMode mode = ConflictMode.Ask) =>
        sources.Count == 0 ? Task.FromResult(true)
            : Transfers.RunAsync(Describe("Copy", sources, destination), () => CopyNowAsync(sources, destination, hwnd, mode));

    static Task<bool> CopyNowAsync(IReadOnlyList<string> sources, string destination, IntPtr hwnd, ConflictMode mode)
    {
        var (folder, newName) = SplitDestination(sources, destination);
        sources = WithoutExisting(sources, folder, newName, mode);
        if (sources.Count == 0) return Task.FromResult(true);
        // Copying into the source folder itself -> "name - Copy" like Explorer.
        bool sameFolder = newName == null && sources.Any(s => PathUtil.Same(Path.GetDirectoryName(s), folder));
        uint flags = FOF_ALLOWUNDO | FOFX_ADDUNDORECORD | FOF_NOCONFIRMMKDIR | FOFX_SHOWELEVATIONPROMPT
                   | ConflictFlags(mode) | (sameFolder ? FOF_RENAMEONCOLLISION : 0);
        return RunAsync(Op.Copy, WorkFor(sources, folder, newName), flags, hwnd);
    }

    /// <summary>Queued behind earlier copies and moves (see <see cref="Transfers"/>).</summary>
    /// <param name="undo">Where to record what was moved, even if the move fails or is cancelled partway.</param>
    public static Task<bool> MoveAsync(IReadOnlyList<string> sources, string destination, IntPtr hwnd,
        ConflictMode mode = ConflictMode.Ask, UndoHistory? undo = null) =>
        sources.Count == 0 ? Task.FromResult(true)
            : Transfers.RunAsync(Describe("Move", sources, destination), () => MoveNowAsync(sources, destination, hwnd, mode, undo));

    static async Task<bool> MoveNowAsync(IReadOnlyList<string> sources, string destination, IntPtr hwnd,
        ConflictMode mode, UndoHistory? undo)
    {
        var (folder, newName) = SplitDestination(sources, destination);
        sources = WithoutExisting(sources, folder, newName, mode);
        if (sources.Count == 0) return true;
        uint flags = FOF_ALLOWUNDO | FOFX_ADDUNDORECORD | FOF_NOCONFIRMMKDIR | FOFX_SHOWELEVATIONPROMPT | ConflictFlags(mode);
        var work = WorkFor(sources, folder, newName);
        if (undo == null) return await RunAsync(Op.Move, work, flags, hwnd);

        var tracker = new MoveTracker();
        await Task.Run(() => tracker.Plan(sources.Select(s =>
            (s, Path.Combine(folder, newName ?? Path.GetFileName(s.TrimEnd('\\', '/')))))));
        try { return await RunAsync(Op.Move, work, flags, hwnd, tracker); }
        finally { undo.Add(await Task.Run(tracker.Finish)); }
    }

    /// <summary>Undo: moves items back to their old folders and names. A name taken meanwhile is never overwritten
    /// (the item gets a free name instead).</summary>
    internal static Task<bool> MoveBackAsync(IReadOnlyList<UndoItem> items, IntPtr hwnd, MoveTracker tracker) =>
        RunAsync(Op.Move, items.Select(i => new Work(i.To, Path.GetDirectoryName(i.From), Path.GetFileName(i.From))).ToList(),
            FOF_ALLOWUNDO | FOFX_ADDUNDORECORD | FOFX_SHOWELEVATIONPROMPT | FOF_RENAMEONCOLLISION, hwnd, tracker);

    /// <param name="recycle">True: Recycle Bin (caller already confirmed). False: permanent, the shell asks for confirmation.</param>
    public static Task<bool> DeleteAsync(IReadOnlyList<string> paths, bool recycle, IntPtr hwnd) =>
        RunAsync(Op.Delete, WorkFor(paths),
            recycle ? FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE | FOFX_ADDUNDORECORD | FOF_NOCONFIRMATION | FOF_WANTNUKEWARNING
                    : FOFX_SHOWELEVATIONPROMPT,
            hwnd);

    static uint ConflictFlags(ConflictMode mode) => mode switch
    {
        ConflictMode.Replace => FOF_NOCONFIRMATION,
        ConflictMode.KeepBoth => FOF_RENAMEONCOLLISION,
        _ => 0,
    };

    /// <summary>
    /// An existing folder is the target folder. Anything else with a single source is "copy under this new name"
    /// (its parent is created if needed), matching what SHFileOperation did with a file name as pTo.
    /// </summary>
    static (string Folder, string? NewName) SplitDestination(IReadOnlyList<string> sources, string destination)
    {
        if (Directory.Exists(destination) || sources.Count != 1) return (destination, null);
        var parent = Path.GetDirectoryName(destination);
        if (string.IsNullOrEmpty(parent)) return (destination, null);
        Directory.CreateDirectory(parent);
        return (parent, Path.GetFileName(destination));
    }

    /// <summary>"Skip": drop items whose name already exists in the destination folder.</summary>
    static IReadOnlyList<string> WithoutExisting(IReadOnlyList<string> sources, string folder, string? newName, ConflictMode mode)
    {
        if (mode != ConflictMode.Skip || !Directory.Exists(folder)) return sources;
        return sources.Where(s =>
        {
            var target = Path.Combine(folder, newName ?? Path.GetFileName(s));
            return !File.Exists(target) && !Directory.Exists(target);
        }).ToList();
    }

    static Task<bool> RunAsync(Op op, IReadOnlyList<Work> work, uint flags, IntPtr hwnd, MoveTracker? tracker = null)
    {
        if (Silent) flags |= FOF_SILENT | FOF_NOERRORUI;
        // PerformOperations blocks until done (and shows its own UI); run it on its own STA thread so Bilbo stays responsive.
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            IFileOperation? fo = null;
            var items = new List<IShellItem>();
            var folders = new Dictionary<string, IShellItem>(StringComparer.OrdinalIgnoreCase);
            var sink = tracker == null ? null : new MoveSink(tracker);
            uint? cookie = null;
            try
            {
                fo = (IFileOperation)new FileOperationCoClass();
                fo.SetOperationFlags(flags);
                if (hwnd != IntPtr.Zero) fo.SetOwnerWindow(hwnd);

                if (sink != null) cookie = fo.Advise(sink);

                foreach (var (source, folder, newName) in work)
                {
                    IShellItem? target = null;
                    if (folder != null && !folders.TryGetValue(folder, out target))
                    {
                        folders[folder] = target = CreateItem(folder);
                        items.Add(target);
                    }
                    var item = CreateItem(source);
                    items.Add(item);
                    sink?.Register(item, source);
                    switch (op)
                    {
                        case Op.Copy: fo.CopyItem(item, target!, newName, IntPtr.Zero); break;
                        case Op.Move: fo.MoveItem(item, target!, newName, IntPtr.Zero); break;
                        case Op.Delete: fo.DeleteItem(item, IntPtr.Zero); break;
                    }
                }

                int hr = fo.PerformOperations();
                // Cancelled by the user (ERROR_CANCELLED / COPYENGINE_E_USER_CANCELLED) or failed: the shell already showed why.
                tcs.SetResult(hr == 0 && !fo.GetAnyOperationsAborted());
            }
            catch (Exception ex) { tcs.SetException(ex); }
            finally
            {
                if (cookie is { } c) try { fo!.Unadvise(c); } catch (COMException) { /* released below anyway */ }
                foreach (var i in items) Marshal.ReleaseComObject(i);
                if (fo != null) Marshal.ReleaseComObject(fo);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    static IShellItem CreateItem(string path)
    {
        var iid = typeof(IShellItem).GUID;
        try
        {
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var item);
            return item;
        }
        catch (Exception ex) when (ex is COMException or FileNotFoundException or ArgumentException)
        {
            throw new IOException($"Cannot access \"{path}\": {ex.Message}", ex);
        }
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
