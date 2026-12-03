using System.Globalization;

namespace Bilbo.Services;

/// <summary>One commit in the History list. <see cref="First"/> and <see cref="Last"/> trim the graph line at the ends.</summary>
public sealed record GitCommit(string Hash, string Short, string Author, string When, string[] Refs, string Subject, string Body)
{
    public bool First { get; init; }
    public bool Last { get; init; }
    public bool HasBody => Body.Length > 0;
    public string Initial => Author.Length > 0 ? char.ToUpperInvariant(Author[0]).ToString() : "?";
}

/// <summary>Lines added and deleted in one file; null counts mean a binary file.</summary>
public sealed record GitFileStat(string Path, int? Added, int? Deleted)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string Dir => System.IO.Path.GetDirectoryName(Path)?.Replace('\\', '/') ?? "";
    public string AddText => Added > 0 ? $"+{Added}" : "";
    public string DelText => Deleted > 0 ? $"\u2212{Deleted}" : "";
    public string Note => Added == null ? "binary" : "";
    /// <summary>Bar widths, set by the view against the biggest file.</summary>
    public double AddWidth { get; init; }
    public double DelWidth { get; init; }
}

/// <summary>One line of <c>git status</c>: <see cref="Index"/> and <see cref="Work"/> are git's two status letters.</summary>
public sealed record GitStatusEntry(string Path, char Index, char Work)
{
    public bool Untracked => Index == '?';
    public bool Conflict => Index == 'U' || Work == 'U' || (Index == 'A' && Work == 'A') || (Index == 'D' && Work == 'D');
    /// <summary>The file is in HEAD as this path, so "undo changes" can bring it back from there without deleting anything new.</summary>
    public bool CanUndo => !Untracked && !Conflict && Index is ' ' or 'M' or 'D' && Work is ' ' or 'M' or 'D';
    public string Badge => Untracked ? "U" : Conflict ? "!" : Index == 'A' ? "A" : Index == 'R' ? "R" : Index == 'D' || Work == 'D' ? "D" : "M";
    public string Name => System.IO.Path.GetFileName(Path);
    public string Dir => System.IO.Path.GetDirectoryName(Path)?.Replace('\\', '/') ?? "";
    /// <summary>Set by the view from <c>git diff --numstat</c>; null when unknown or binary.</summary>
    public GitFileStat? Stat { get; init; }
    public string AddText => Stat?.AddText ?? "";
    public string DelText => Stat?.DelText ?? "";
    public string Note => Untracked ? "new" : Stat?.Note ?? "";
}

public sealed record GitStatus(string Branch, string? Upstream, int Ahead, int Behind, bool NoCommits, bool Detached, IReadOnlyList<GitStatusEntry> Entries);

public sealed record GitBranch(string RefName, string Name, string Hash, string Subject, string When, bool IsHead, bool IsRemote, int? Ahead, int? Behind)
{
    /// <summary>Remote-tracking branches have their remote's name first: "origin/main" → "main".</summary>
    /// <summary>Commits this branch has that the current one hasn't: "↓ 3".</summary>
    public string AheadText => Ahead > 0 ? $"\u2193 {Ahead}" : "";
    /// <summary>Commits the current branch has that this one hasn't: "↑ 2".</summary>
    public string BehindText => Behind > 0 ? $"\u2191 {Behind}" : "";
    public bool Same => !IsHead && Ahead == 0 && Behind == 0;
    public string Sub => $"{Hash} \u00b7 {Subject}";
    /// <summary>
    /// What Switch runs. A remote branch gets a new local branch that follows it, named explicitly so git refuses
    /// (instead of quietly switching elsewhere) when a local branch of that name exists; the full ref avoids ambiguity.
    /// </summary>
    public string SwitchArguments => IsRemote
        ? $"switch -c {Git.Quote(LocalName)} --track {Git.Quote(RefName)}"
        : "switch " + Git.Quote(Name);
    public string LocalName => IsRemote && Name.IndexOf('/') is var i and > 0 ? Name[(i + 1)..] : Name;
}

public enum DiffKind { Context, Add, Delete, Hunk, Note }

public sealed record DiffLine(DiffKind Kind, string Number, string Text);

/// <summary>Parses the machine-readable output of the git commands the Git pane's views run.</summary>
public static class GitData
{
    public const char Sep = '\x1f';

    /// <summary>The format for <see cref="ParseLog"/>: one record per commit (with <c>-z</c>), fields split by 0x1F.</summary>
    public const string LogFormat = "--format=%H%x1f%h%x1f%an%x1f%ar%x1f%D%x1f%s%x1f%b";

    public static List<GitCommit> ParseLog(string output)
    {
        var list = new List<GitCommit>();
        foreach (var record in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = record.Trim('\n', '\r').Split(Sep);
            if (f.Length < 6) continue;
            list.Add(new GitCommit(f[0], f[1], f[2], f[3], ParseRefs(f[4]), f[5], f.Length > 6 ? f[6].Trim() : ""));
        }
        for (int i = 0; i < list.Count; i++) list[i] = list[i] with { First = i == 0, Last = i == list.Count - 1 };
        return list;
    }

    /// <summary>"HEAD -> master, tag: v1, origin/master" → ["master", "v1", "origin/master"]; a detached HEAD stays "HEAD".</summary>
    public static string[] ParseRefs(string decoration) =>
        [.. decoration.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(r => r.StartsWith("HEAD -> ") ? r[8..] : r.StartsWith("tag: ") ? r[5..] : r)];

    /// <summary>Parses <c>git diff/show --numstat -z</c>: "add\tdel\tpath\0", or for a rename "add\tdel\t\0old\0new\0".</summary>
    public static List<GitFileStat> ParseNumstat(string output)
    {
        var list = new List<GitFileStat>();
        var parts = output.TrimStart('\n', '\r').Split('\0');
        for (int i = 0; i < parts.Length; i++)
        {
            var f = parts[i].TrimStart('\n', '\r').Split('\t');
            if (f.Length < 3) continue;
            var path = f[2];
            if (path.Length == 0 && i + 2 < parts.Length) { path = parts[i + 2]; i += 2; } // rename: keep the new path
            int? added = int.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out var a) ? a : null;
            int? deleted = int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var d) ? d : null;
            list.Add(new GitFileStat(path, added, deleted));
        }
        return list;
    }

    /// <summary>Parses <c>git status --porcelain=v1 -z --branch</c>.</summary>
    public static GitStatus ParseStatus(string output)
    {
        string branch = "", upstream = "";
        int ahead = 0, behind = 0;
        bool noCommits = false, detached = false;
        var entries = new List<GitStatusEntry>();
        var parts = output.Split('\0');
        for (int i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p.StartsWith("## "))
            {
                var head = p[3..];
                // "master...origin/master [ahead 1, behind 2]", "No commits yet on master", "HEAD (no branch)"
                int bracket = head.IndexOf(" [", StringComparison.Ordinal);
                if (bracket >= 0)
                {
                    foreach (var item in head[(bracket + 2)..].TrimEnd(']').Split(", "))
                    {
                        var kv = item.Split(' ');
                        if (kv.Length == 2 && int.TryParse(kv[1], out var n))
                        {
                            if (kv[0] == "ahead") ahead = n;
                            else if (kv[0] == "behind") behind = n;
                        }
                    }
                    head = head[..bracket];
                }
                if (head.StartsWith("No commits yet on ")) { noCommits = true; head = head[18..]; }
                else if (head.StartsWith("Initial commit on ")) { noCommits = true; head = head[18..]; }
                if (head.StartsWith("HEAD (no branch)")) { detached = true; head = "HEAD"; }
                int dots = head.IndexOf("...", StringComparison.Ordinal);
                if (dots >= 0) { upstream = head[(dots + 3)..]; head = head[..dots]; }
                branch = head;
                continue;
            }
            if (p.Length < 4) continue;
            entries.Add(new GitStatusEntry(p[3..], p[0], p[1]));
            if (p[0] is 'R' or 'C') i++; // the next part is the old path
        }
        return new GitStatus(branch, upstream.Length > 0 ? upstream : null, ahead, behind, noCommits, detached, entries);
    }

    /// <summary>The format for <see cref="ParseBranches"/>; with <paramref name="counts"/> each ref also gets its distance from HEAD (git 2.41+).</summary>
    public static string BranchFormat(bool counts) =>
        "--format=%(refname)%1f%(refname:short)%1f%(objectname:short)%1f%(subject)%1f%(committerdate:relative)%1f%(HEAD)"
        + (counts ? "%1f%(ahead-behind:HEAD)" : "");

    /// <summary>Parses <c>git for-each-ref</c> with <see cref="BranchFormat"/>. Remote HEAD aliases (origin/HEAD) are left out.</summary>
    public static List<GitBranch> ParseBranches(string output)
    {
        var list = new List<GitBranch>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.TrimEnd('\r').Split(Sep);
            if (f.Length < 6 || f[0].EndsWith("/HEAD")) continue;
            bool remote = f[0].StartsWith("refs/remotes/");
            int? ahead = null, behind = null;
            if (f.Length > 6 && f[6].Split(' ') is [var a, var b] && int.TryParse(a, out var an) && int.TryParse(b, out var bn))
                (ahead, behind) = (an, bn);
            // Short names can be ambiguous (refs/x/main and refs/remotes/x/main); the remote prefix is cut from the full name.
            var name = remote ? f[0]["refs/remotes/".Length..] : f[0].StartsWith("refs/heads/") ? f[0]["refs/heads/".Length..] : f[1];
            list.Add(new GitBranch(f[0], name, f[2], f[3], f[4], f[5] == "*", remote, ahead, behind));
        }
        return list;
    }

    /// <summary>Parses a unified diff into display lines, numbered by the new file (deleted lines by the old). Headers before the first hunk are dropped.</summary>
    public static List<DiffLine> ParseDiff(string output, int maxLines)
    {
        var list = new List<DiffLine>();
        int oldLine = 0, newLine = 0;
        bool inHunk = false;
        foreach (var raw in output.Split('\n'))
        {
            if (list.Count >= maxLines)
            {
                list.Add(new DiffLine(DiffKind.Note, "", "\u2026 the rest of this diff is not shown"));
                break;
            }
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("@@"))
            {
                // "@@ -12,7 +12,9 @@ context"
                var m = System.Text.RegularExpressions.Regex.Match(line, @"^@@+ -(\d+)(?:,\d+)? (?:-\d+(?:,\d+)? )*\+(\d+)(?:,\d+)? @@+ ?(.*)$");
                if (m.Success)
                {
                    oldLine = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                    newLine = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                    var context = m.Groups[3].Value.Trim();
                    list.Add(new DiffLine(DiffKind.Hunk, "", "Line " + newLine + (context.Length > 0 ? " \u00b7 " + context : "")));
                    inHunk = true;
                }
                continue;
            }
            if (line.StartsWith("diff --git")) { inHunk = false; continue; }
            if (!inHunk)
            {
                if (line.StartsWith("Binary files")) list.Add(new DiffLine(DiffKind.Note, "", "Binary file, no text to show"));
                continue;
            }
            if (line.StartsWith('+')) list.Add(new DiffLine(DiffKind.Add, (newLine++).ToString(CultureInfo.InvariantCulture), line[1..]));
            else if (line.StartsWith('-')) list.Add(new DiffLine(DiffKind.Delete, (oldLine++).ToString(CultureInfo.InvariantCulture), line[1..]));
            else if (line.StartsWith('\\')) list.Add(new DiffLine(DiffKind.Note, "", line.TrimStart('\\', ' ')));
            else if (line.StartsWith(' ')) { list.Add(new DiffLine(DiffKind.Context, newLine.ToString(CultureInfo.InvariantCulture), line[1..])); oldLine++; newLine++; }
        }
        return list;
    }
}
