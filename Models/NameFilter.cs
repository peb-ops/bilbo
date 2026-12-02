using System.IO.Enumeration;

namespace Bilbo.Models;

/// <summary>Quick-filter matching: plain text matches substrings; wildcards (* ?) match whole names; ';' separates alternatives.</summary>
public sealed class NameFilter
{
    readonly string[] parts;

    public NameFilter(string? text)
    {
        Text = text ?? "";
        parts = Text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public string Text { get; }
    public bool IsEmpty => parts.Length == 0;

    public bool Matches(string name)
    {
        if (parts.Length == 0) return true;
        foreach (var part in parts)
        {
            bool wildcard = part.Contains('*') || part.Contains('?');
            if (wildcard ? FileSystemName.MatchesWin32Expression(part, name, ignoreCase: true)
                         : name.Contains(part, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Items picked by a selection mask (Num+ / Num-): files matching it, like the filter; alternatives ending in
    /// a backslash pick folders instead (<c>2024*\</c>). ".." is never picked.
    /// </summary>
    public static List<FileItem> Pick(IEnumerable<FileItem> items, string mask)
    {
        var parts = mask.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var files = new NameFilter(string.Join(';', parts.Where(p => !p.EndsWith('\\'))));
        var folders = new NameFilter(string.Join(';', parts.Where(p => p.EndsWith('\\')).Select(p => p.TrimEnd('\\')).Where(p => p.Length > 0)));
        return items.Where(i => !i.IsParent && (i.IsDirectory
            ? !folders.IsEmpty && folders.Matches(i.Name)
            : !files.IsEmpty && files.Matches(i.Name))).ToList();
    }
}
