using System.ComponentModel;
using Bilbo.Services;

namespace Bilbo.Models;

/// <summary>A folder's own sort, as saved in the settings.</summary>
public sealed record FolderSort(string Path, string Member, bool Descending);

/// <summary>
/// The sort each folder was last given by a column click. Folders never sorted show by name, A to Z. Keeps the most
/// recently sorted <see cref="Max"/> folders; the list is the one in the settings, so saving them saves this.
/// </summary>
public sealed class FolderSorts(List<FolderSort> list)
{
    public const int Max = 500;
    public static readonly (string Member, ListSortDirection Direction) Default = ("Name", ListSortDirection.Ascending);

    public (string Member, ListSortDirection Direction) For(string path)
    {
        var entry = list.FindLast(e => PathUtil.Same(e.Path, path));
        return entry == null ? Default : (entry.Member, entry.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending);
    }

    public void Remember(string path, string member, ListSortDirection direction)
    {
        list.RemoveAll(e => PathUtil.Same(e.Path, path));
        if ((member, direction) == Default) return; // the default needs no entry
        list.Add(new FolderSort(path, member, direction == ListSortDirection.Descending));
        if (list.Count > Max) list.RemoveRange(0, list.Count - Max);
    }
}
