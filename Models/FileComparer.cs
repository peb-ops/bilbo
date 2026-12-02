using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Bilbo.Models;

/// <summary>
/// Sorts ".." first, then folders, then files (unless <paramref name="foldersFirst"/> is false, as in the space map).
/// Names use Explorer's natural ("logical") ordering.
/// </summary>
public sealed class FileComparer(string member, ListSortDirection direction, bool foldersFirst = true) : IComparer
{
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    internal static extern int StrCmpLogicalW(string a, string b);

    bool useRanks = true;

    public bool Sorts(string m, ListSortDirection d, bool f) => member == m && direction == d && foldersFirst == f;

    /// <summary>
    /// Sorts <paramref name="items"/> (off the UI thread) and stamps each with its position, so the view's own sort
    /// of the same items only compares numbers. Ranks hold until <see cref="ForgetRanks"/>.
    /// </summary>
    public void Rank(List<FileItem> items)
    {
        items.Sort(Compare);
        for (int i = 0; i < items.Count; i++) { items[i].SortRank = i; items[i].RankedBy = this; }
    }

    /// <summary>Sizes and dates can change after loading: from now on compare the fields themselves.</summary>
    public void ForgetRanks() => useRanks = false;

    public int Compare(object? x, object? y)
    {
        var a = (FileItem)x!;
        var b = (FileItem)y!;
        if (useRanks && a.RankedBy == this && b.RankedBy == this) return a.SortRank.CompareTo(b.SortRank);

        if (a.IsParent) return b.IsParent ? 0 : -1;
        if (b.IsParent) return 1;
        if (foldersFirst && a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;

        int r = member switch
        {
            "Extension" => string.Compare(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase),
            "TypeName" => string.Compare(a.TypeName, b.TypeName, StringComparison.CurrentCultureIgnoreCase),
            "Size" => a.Size.CompareTo(b.Size),
            "Modified" => a.Modified.CompareTo(b.Modified),
            "RelativeFolder" => StrCmpLogicalW(a.RelativeFolder, b.RelativeFolder),
            _ => 0,
        };
        if (r == 0) r = StrCmpLogicalW(a.Name, b.Name);
        return direction == ListSortDirection.Descending ? -r : r;
    }
}
