using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Bilbo.Services;

public static class Format
{
    static readonly string[] Units = ["KB", "MB", "GB", "TB", "PB"];

    public static string Size(long bytes)
    {
        if (bytes < 0) return "";
        if (bytes < 1024) return $"{bytes} B";
        double v = bytes;
        int i = -1;
        do { v /= 1024; i++; } while (v >= 1024 && i < Units.Length - 1);
        string fmt = v < 10 ? "0.00" : v < 100 ? "0.0" : "0";
        return v.ToString(fmt, CultureInfo.CurrentCulture) + " " + Units[i];
    }
}

public static class DriveText
{
    /// <summary>("Local Disk (C:)", "243 GB free of 930 GB", 0.74 used).</summary>
    public static (string Label, string Free, double Used) Describe(DriveInfo d)
    {
        string letter = d.Name.TrimEnd('\\');
        string label = letter, free = "Not ready";
        double used = 0;
        try
        {
            if (d.IsReady)
            {
                var volume = d.VolumeLabel;
                if (string.IsNullOrEmpty(volume))
                    volume = d.DriveType switch
                    {
                        DriveType.Fixed => "Local Disk",
                        DriveType.Removable => "USB Drive",
                        DriveType.Network => "Network",
                        DriveType.CDRom => "DVD",
                        _ => "Drive",
                    };
                label = $"{volume} ({letter})";
                free = $"{Format.Size(d.AvailableFreeSpace)} free of {Format.Size(d.TotalSize)}";
                used = d.TotalSize > 0 ? 1 - (double)d.TotalFreeSpace / d.TotalSize : 0;
            }
        }
        catch { /* vanished or unreadable */ }
        return (label, free, used);
    }
}

public static class PathUtil
{
    /// <summary>Expands env vars, fixes "C:" to "C:\", resolves to a full path, trims trailing separators (except roots).</summary>
    public static string Normalize(string path)
    {
        var p = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        if (p.Length == 2 && p[1] == ':') p += "\\";
        p = Path.GetFullPath(p);
        var root = Path.GetPathRoot(p) ?? "";
        if (p.Length > root.Length) p = p.TrimEnd('\\', '/');
        return p;
    }

    public static bool Same(string? a, string? b) =>
        string.Equals(a?.TrimEnd('\\', '/'), b?.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    public static string WithSeparator(string p) => p.EndsWith('\\') ? p : p + "\\";

    /// <summary>The path itself if it exists, else its nearest existing ancestor, else null.</summary>
    public static string? ExistingAncestor(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var d = new DirectoryInfo(path);
            while (d != null && !d.Exists) d = d.Parent;
            return d?.FullName;
        }
        catch { return null; }
    }

    /// <summary>
    /// Total size of all files below <paramref name="path"/>. Reports the running total about every 200 ms.
    /// Throws <see cref="OperationCanceledException"/> when cancelled; unreadable parts are skipped.
    /// </summary>
    public static long DirectorySize(string path, CancellationToken token = default, IProgress<long>? progress = null)
    {
        long total = 0;
        long nextReport = Environment.TickCount64 + 200;
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0, // include hidden/system and cloud placeholders; .NET doesn't recurse into junctions
            };
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", options))
            {
                total += f.Length;
                if (Environment.TickCount64 >= nextReport)
                {
                    token.ThrowIfCancellationRequested();
                    progress?.Report(total);
                    nextReport = Environment.TickCount64 + 200;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* partial result is fine */ }
        token.ThrowIfCancellationRequested();
        return total;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WIN32_FIND_DATA
    {
        public uint dwFileAttributes;
        // FILETIME is two DWORDs (4-byte aligned); a long here would add padding and shift cFileName.
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
        public uint nFileSizeHigh, nFileSizeLow, dwReserved0, dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr FindFirstFileW(string lpFileName, out WIN32_FIND_DATA lpFindFileData);

    [DllImport("kernel32.dll")]
    static extern bool FindClose(IntPtr hFindFile);

    /// <summary>The name of an existing entry with its real casing on disk, or null if it doesn't exist.</summary>
    public static string? ActualName(string path)
    {
        var query = path.Length >= 260 && !path.StartsWith(@"\\") ? @"\\?\" + path : path;
        var handle = FindFirstFileW(query, out var data);
        if (handle == new IntPtr(-1)) return null;
        FindClose(handle);
        return data.cFileName;
    }
}
