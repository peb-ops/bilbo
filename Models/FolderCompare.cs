namespace Bilbo.Models;

/// <summary>
/// Compare folders (Shift+F2): which names to select on each side so F5 copies exactly the differences.
/// Missing on the other side or newer than the counterpart is selected; same date (±2 s, FAT) but different size selects both.
/// Folders are only compared by presence.
/// </summary>
public static class FolderCompare
{
    public const double ToleranceSeconds = 2;

    public static (List<string> Left, List<string> Right) Compare(IEnumerable<FileItem> leftItems, IEnumerable<FileItem> rightItems)
    {
        var left = leftItems.Where(i => !i.IsParent).ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
        var right = rightItems.Where(i => !i.IsParent).ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
        var markLeft = new List<string>();
        var markRight = new List<string>();

        foreach (var (name, l) in left)
        {
            if (!right.TryGetValue(name, out var r)) { markLeft.Add(name); continue; }
            if (l.IsDirectory || r.IsDirectory) continue;
            double diff = (l.Modified - r.Modified).TotalSeconds;
            if (diff > ToleranceSeconds) markLeft.Add(name);
            else if (diff < -ToleranceSeconds) markRight.Add(name);
            else if (l.Size != r.Size) { markLeft.Add(name); markRight.Add(name); }
        }
        markRight.AddRange(right.Keys.Where(n => !left.ContainsKey(n)));
        return (markLeft, markRight);
    }
}
