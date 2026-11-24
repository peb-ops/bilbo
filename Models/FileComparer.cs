using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Bilbo.Models;

/// <summary>
/// Sorts ".." first, then folders, then files. Names use Explorer's natural ("logical") ordering.
/// </summary>
public sealed class FileComparer(string member, ListSortDirection direction) : IComparer
{
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int StrCmpLogicalW(string a, string b);

    public int Compare(object? x, object? y)
    {
        var a = (FileItem)x!;
        var b = (FileItem)y!;

        if (a.IsParent) return b.IsParent ? 0 : -1;
        if (b.IsParent) return 1;
        if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;

        int r = member switch
        {
            "Extension" => string.Compare(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase),
            "TypeName" => string.Compare(a.TypeName, b.TypeName, StringComparison.CurrentCultureIgnoreCase),
            "Size" => a.Size.CompareTo(b.Size),
            "Modified" => a.Modified.CompareTo(b.Modified),
            _ => 0,
        };
        if (r == 0) r = StrCmpLogicalW(a.Name, b.Name);
        return direction == ListSortDirection.Descending ? -r : r;
    }
}
