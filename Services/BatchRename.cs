using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Bilbo.Models;

namespace Bilbo.Services;

public enum RenameCase { Unchanged, Lower, Upper, Title }

/// <summary>Inputs of the batch rename dialog (Ctrl+M).</summary>
public sealed record RenameOptions
{
    public string Pattern { get; init; } = "[N].[E]";
    public int Start { get; init; } = 1;
    public int Step { get; init; } = 1;
    public int Digits { get; init; } = 1;
    public string Find { get; init; } = "";
    public string Replace { get; init; } = "";
    public bool UseRegex { get; init; }
    public bool MatchCase { get; init; }
    public RenameCase Case { get; init; }
}

public sealed record RenameRow(FileItem Item, string NewName, string Problem)
{
    public string OldName => Item.Name;
    public bool Changed => NewName != Item.Name;
    public bool HasProblem => Problem.Length > 0;
}

/// <summary>
/// Batch rename: template ([N] name, [E] extension, [C]/[C:3] counter, [D] date, [T] time, [P] folder),
/// then find/replace (plain or regex), then case; plus conflict checks and a two-phase apply with rollback.
/// </summary>
public static class BatchRename
{
    static readonly Regex TokenRegex = new(@"\[(N|E|C|D|T|P)(?::(\d{1,2}))?\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <param name="otherNames">Names in the folder that are not being renamed (targets must not collide with them).</param>
    /// <param name="error">Set for a bad regex or a regex timeout; rows are still returned.</param>
    public static List<RenameRow> Compute(IReadOnlyList<FileItem> items, string folder, RenameOptions o,
        ISet<string> otherNames, out string? error)
    {
        error = null;
        int digits = Math.Clamp(o.Digits, 1, 12);
        Regex? regex = null;
        if (o.UseRegex && o.Find.Length > 0)
        {
            try { regex = new Regex(o.Find, o.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)); }
            catch (ArgumentException ex) { error = "Regular expression: " + ex.Message; }
        }

        var names = new List<string>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            string baseName = item.IsDirectory ? item.Name : Path.GetFileNameWithoutExtension(item.Name);
            string ext = item.IsDirectory ? "" : Path.GetExtension(item.Name).TrimStart('.');
            int counter = o.Start + i * o.Step;

            string name = TokenRegex.Replace(o.Pattern, m => char.ToUpperInvariant(m.Groups[1].Value[0]) switch
            {
                'N' => baseName,
                'E' => ext,
                'C' => counter.ToString(CultureInfo.InvariantCulture)
                        .PadLeft(m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : digits, '0'),
                'D' => item.Modified.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                'T' => item.Modified.ToString("HHmmss", CultureInfo.InvariantCulture),
                'P' => Path.GetFileName(folder.TrimEnd('\\')),
                _ => m.Value,
            });

            if (o.Find.Length > 0)
            {
                try
                {
                    name = regex != null ? regex.Replace(name, o.Replace)
                         : error == null ? name.Replace(o.Find, o.Replace, o.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                         : name;
                }
                catch (RegexMatchTimeoutException) { error = "Regular expression took too long"; }
            }

            var culture = CultureInfo.CurrentCulture;
            name = (o.Case switch
            {
                RenameCase.Lower => name.ToLower(culture),
                RenameCase.Upper => name.ToUpper(culture),
                RenameCase.Title => culture.TextInfo.ToTitleCase(name.ToLower(culture)),
                _ => name,
            }).Trim();

            // "[N].[E]" on a file without extension leaves a trailing dot; Windows drops those anyway.
            name = name.TrimEnd('.', ' ');
            names.Add(name);
        }

        var counts = names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var result = new List<RenameRow>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            string n = names[i];
            string problem =
                n.Length == 0 ? "Empty name" :
                n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? "Invalid character" :
                counts[n] > 1 ? "Duplicate name" :
                otherNames.Contains(n) ? "Already exists" : "";
            result.Add(new RenameRow(items[i], n, problem));
        }
        return result;
    }

    /// <summary>Names in <paramref name="folder"/> other than the items being renamed.</summary>
    public static HashSet<string> OtherNames(string folder, IEnumerable<FileItem> renaming)
    {
        var skip = new HashSet<string>(renaming.Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var name = Path.GetFileName(path);
                if (!skip.Contains(name)) names.Add(name);
            }
        }
        catch { /* best effort */ }
        return names;
    }

    /// <summary>
    /// Renames in two passes via temporary names, so swaps (a→b, b→a) and case-only renames work.
    /// On failure, anything still under a temporary name is moved back and the exception is rethrown.
    /// </summary>
    public static void Apply(string folder, IReadOnlyList<RenameRow> rows)
    {
        var changes = rows.Where(r => r.Changed).ToList();
        var moved = new List<(string Temp, string Original, string Final, bool Dir)>();
        try
        {
            foreach (var r in changes)
            {
                var temp = Path.Combine(folder, $".bilbo-rename-{Guid.NewGuid():N}");
                Move(r.Item.FullPath, temp, r.Item.IsDirectory);
                moved.Add((temp, r.Item.FullPath, Path.Combine(folder, r.NewName), r.Item.IsDirectory));
            }
            for (int i = 0; i < moved.Count; i++)
            {
                Move(moved[i].Temp, moved[i].Final, moved[i].Dir);
                moved[i] = moved[i] with { Temp = moved[i].Final }; // done: nothing to roll back
            }
        }
        catch
        {
            foreach (var m in moved)
            {
                if (m.Temp == m.Final) continue;
                try { Move(m.Temp, m.Original, m.Dir); } catch { /* reported by the caller */ }
            }
            throw;
        }
    }

    /// <summary>Test hook: replaces the actual move (to simulate failures).</summary>
    internal static Action<string, string, bool>? MoveOverride;

    static void Move(string from, string to, bool isDirectory)
    {
        if (MoveOverride != null) { MoveOverride(from, to, isDirectory); return; }
        if (isDirectory) Directory.Move(from, to);
        else File.Move(from, to);
    }
}
