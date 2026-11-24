using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Bilbo.Services;

/// <summary>Small shell icons and type names via SHGetFileInfo, cached per extension. Safe from background threads.</summary>
public static class ShellIcons
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    const uint SHGFI_ICON = 0x100, SHGFI_SMALLICON = 0x1, SHGFI_USEFILEATTRIBUTES = 0x10, SHGFI_TYPENAME = 0x400;
    const uint FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_NORMAL = 0x80;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("ole32.dll")]
    static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [ThreadStatic] static bool comInitialized;

    static readonly ConcurrentDictionary<string, ImageSource?> Icons = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, string> TypeNames = new(StringComparer.OrdinalIgnoreCase);

    // These carry their own icon, so they need a per-file lookup.
    static readonly HashSet<string> PerFileExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".exe", ".lnk", ".ico", ".url", ".cur", ".ani", ".msc", ".scr", ".appref-ms" };

    // Cloud placeholders (OneDrive etc.): reading them for an icon would trigger a download.
    const FileAttributes CloudMask = FileAttributes.Offline | (FileAttributes)0x400000 | (FileAttributes)0x40000;

    /// <summary>The generic folder icon.</summary>
    public static ImageSource? FolderIcon => GetOrLoad("<dir>", () => Load("folder", FILE_ATTRIBUTE_DIRECTORY, true));

    public static ImageSource? Get(string path, bool isDirectory, FileAttributes attributes)
    {
        if (isDirectory) return FolderIcon;

        var ext = Path.GetExtension(path);
        if (PerFileExtensions.Contains(ext) && (attributes & CloudMask) == 0)
            return Load(path, 0, false) ?? GetByExtension(ext);

        return GetByExtension(ext);
    }

    /// <summary>A folder's own icon (Desktop, Downloads, … have special ones).</summary>
    public static ImageSource? GetFolder(string path) =>
        GetOrLoad("place:" + path, () => Load(path, 0, false)) ?? FolderIcon;

    /// <summary>32 px icon (preview pane header). Per-file for executables/shortcuts, else per extension.</summary>
    public static ImageSource? GetLarge(string path, bool isDirectory, FileAttributes attributes)
    {
        if (isDirectory) return GetOrLoad("L:" + path, () => Load(path, 0, false, large: true));
        var ext = Path.GetExtension(path);
        if (PerFileExtensions.Contains(ext) && (attributes & CloudMask) == 0)
            return Load(path, 0, false, large: true);
        return GetOrLoad("L:" + (ext.Length == 0 ? "<none>" : ext), () => Load("file" + ext, FILE_ATTRIBUTE_NORMAL, true, large: true));
    }

    public static ImageSource? GetDrive(string root) =>
        GetOrLoad("drive:" + root, () => Load(root, 0, false));

    public static string GetTypeName(string path, bool isDirectory)
    {
        var ext = isDirectory ? "<dir>" : Path.GetExtension(path);
        if (TypeNames.TryGetValue(ext, out var cached)) return cached;

        EnsureCom();
        var info = new SHFILEINFO();
        string name = "";
        if (SHGetFileInfo(isDirectory ? "folder" : "file" + ext, isDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL,
                ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES) != IntPtr.Zero)
            name = info.szTypeName ?? "";
        if (name.Length == 0)
            name = isDirectory ? "File folder" : ext.Length > 0 ? ext.TrimStart('.').ToUpperInvariant() + " File" : "File";
        TypeNames[ext] = name;
        return name;
    }

    static ImageSource? GetByExtension(string ext) =>
        GetOrLoad(ext.Length == 0 ? "<none>" : ext, () => Load("file" + ext, FILE_ATTRIBUTE_NORMAL, true));

    // Like GetOrAdd, but failed lookups are not cached so they can be retried.
    static ImageSource? GetOrLoad(string key, Func<ImageSource?> load)
    {
        if (Icons.TryGetValue(key, out var cached)) return cached;
        var icon = load();
        if (icon != null) Icons[key] = icon;
        return icon;
    }

    // SHGetFileInfo requires COM on the calling thread; thread-pool threads don't always have it.
    static void EnsureCom()
    {
        if (comInitialized) return;
        CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
        comInitialized = true;
    }

    static ImageSource? Load(string path, uint attributes, bool useAttributes, bool large = false)
    {
        EnsureCom();
        var info = new SHFILEINFO();
        uint flags = SHGFI_ICON | (large ? 0 : SHGFI_SMALLICON) | (useAttributes ? SHGFI_USEFILEATTRIBUTES : 0);
        if (SHGetFileInfo(path, attributes, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags) == IntPtr.Zero
            || info.hIcon == IntPtr.Zero)
            return null;
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch { return null; }
        finally { DestroyIcon(info.hIcon); }
    }
}
