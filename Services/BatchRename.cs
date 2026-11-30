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

/// <summary>One rename and where its item is at the moment.</summary>
internal sealed class RenameStep(string from, string to, bool isDirectory)
{
    public string From { get; } = from;
    public string To { get; } = to;
    public string Current { get; private set; } = from;
    public bool Done { get; set; }

    public void MoveTo(string path, Action<string, string, bool> move)
    {
        move(Current, path, isDirectory);
        Current = path;
    }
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

    /// <summary>The new names. Each item stays in its own folder (in flat view they come from several).</summary>
    /// <param name="otherPaths">Existing items in those folders that are not being renamed (see <see cref="OtherPaths"/>).</param>
    /// <param name="error">Set for a bad regex or a regex timeout; rows are still returned.</param>
    public static List<RenameRow> Compute(IReadOnlyList<FileItem> items, RenameOptions o,
        ISet<string> otherPaths, out string? error)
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
                'P' => Path.GetFileName(item.Folder.TrimEnd('\\')),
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

        var targets = names.Select((n, i) => PathUtil.WithSeparator(items[i].Folder) + n).ToList();
        var counts = targets.GroupBy(p => p, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var result = new List<RenameRow>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            string n = names[i];
            string problem =
                n.Length == 0 ? "Empty name" :
                n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? "Invalid character" :
                counts[targets[i]] > 1 ? "Duplicate name" :
                otherPaths.Contains(targets[i]) ? "Already exists" : "";
            result.Add(new RenameRow(items[i], n, problem));
        }
        return result;
    }

    /// <summary>Full paths of everything in the items' folders except the items themselves. Slow for many folders.</summary>
    public static HashSet<string> OtherPaths(IReadOnlyCollection<FileItem> renaming)
    {
        var skip = new HashSet<string>(renaming.Select(i => i.FullPath), StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in renaming.Select(i => i.Folder).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(folder))
                    if (!skip.Contains(path)) paths.Add(path);
            }
            catch { /* best effort: renaming never overwrites anyway */ }
        }
        return paths;
    }

    /// <summary>
    /// Renames the changed rows, each in its own folder (see <see cref="Run"/>). Whatever was renamed, even if it fails partway,
    /// is recorded in <paramref name="undo"/>.
    /// </summary>
    public static void Apply(IReadOnlyList<RenameRow> rows, UndoHistory? undo = null)
    {
        var steps = rows.Where(r => r.Changed)
                        .Select(r => new RenameStep(r.Item.FullPath, Path.Combine(r.Item.Folder, r.NewName), r.Item.IsDirectory)).ToList();
        try { Run(steps); }
        finally { undo?.Add(UndoEntry.Create(UndoKind.BatchRename, steps.Where(s => s.Done).Select(s => (s.From, s.To)))); }
    }

    /// <summary>
    /// Renames in two passes via temporary names, so swaps (a→b, b→a) and case-only renames work. Never overwrites.
    /// On failure, anything still under a temporary name is moved back and the exception is rethrown;
    /// <see cref="RenameStep.Current"/> says where each item is.
    /// </summary>
    internal static void Run(IReadOnlyList<RenameStep> steps)
    {
        try
        {
            foreach (var s in steps)
                s.MoveTo(Path.Combine(Path.GetDirectoryName(s.From)!, $".bilbo-rename-{Guid.NewGuid():N}"), Move);
            foreach (var s in steps)
            {
                s.MoveTo(s.To, Move);
                s.Done = true;
            }
        }
        catch
        {
            foreach (var s in steps)
            {
                if (s.Done || s.Current == s.From) continue;
                try { s.MoveTo(s.From, Move); } catch { /* stays under its temporary name: see Current */ }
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
