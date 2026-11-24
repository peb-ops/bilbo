using System.IO;
using Bilbo.Services;

namespace Bilbo.Models;

/// <summary>
/// Synchronized browsing: two base folders are paired when sync is switched on; moving below (or above) one
/// base maps to the same relative move from the other base.
/// </summary>
public sealed class PanelSync(string leftBase, string rightBase)
{
    public string LeftBase { get; } = leftBase;
    public string RightBase { get; } = rightBase;

    /// <summary>Where the other panel should go when one side moved to <paramref name="path"/>; null if it can't be mapped.</summary>
    public string? Target(bool fromLeft, string path) =>
        fromLeft ? Map(LeftBase, RightBase, path) : Map(RightBase, LeftBase, path);

    /// <summary>
    /// <paramref name="path"/> relative to <paramref name="fromBase"/>, applied to <paramref name="toBase"/>.
    /// Null for another drive, or when it climbs above the root of <paramref name="toBase"/>.
    /// </summary>
    public static string? Map(string fromBase, string toBase, string path)
    {
        if (!string.Equals(Path.GetPathRoot(fromBase), Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase)) return null;
        var relative = Path.GetRelativePath(fromBase, path);
        if (relative == ".") return PathUtil.Normalize(toBase);

        var parts = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        int up = parts.TakeWhile(p => p == "..").Count();
        var root = Path.GetPathRoot(toBase) ?? "";
        int depth = toBase.Length > root.Length ? toBase[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Length : 0;
        if (up > depth) return null;
        return PathUtil.Normalize(Path.Combine(toBase, relative));
    }
}
