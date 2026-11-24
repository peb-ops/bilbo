using System.Globalization;
using System.IO;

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

    public static long DirectorySize(string path)
    {
        long total = 0;
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
            };
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", options))
                total += f.Length;
        }
        catch { /* partial result is fine */ }
        return total;
    }
}
