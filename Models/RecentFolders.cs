using Bilbo.Services;

namespace Bilbo.Models;

/// <summary>
/// Folders opened in either panel and any tab, most recent first (at most <see cref="Max"/>). The list is the one in
/// the settings, so saving them saves this.
/// </summary>
public sealed class RecentFolders(List<string> list)
{
    public const int Max = 50;

    public IReadOnlyList<string> All => list;

    public void Add(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        list.RemoveAll(p => PathUtil.Same(p, path));
        list.Insert(0, path);
        if (list.Count > Max) list.RemoveRange(Max, list.Count - Max);
    }

    /// <summary>Recent folders whose path contains every word of <paramref name="query"/>, most recent first.</summary>
    public List<string> Matching(string query, int limit)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return list.Where(p => words.All(w => p.Contains(w, StringComparison.OrdinalIgnoreCase))).Take(limit).ToList();
    }
}
