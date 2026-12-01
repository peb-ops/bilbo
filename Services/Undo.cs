using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32.SafeHandles;

namespace Bilbo.Services;

/// <summary>
/// Tells whether the item at a path is still the same one. Either the file ID or the creation time must match:
/// editors that save by replacing the file change its ID but keep its creation time. Strong, but not proof.
/// </summary>
public readonly record struct ItemIdentity(bool IsDirectory, uint Volume, ulong FileId, long Created)
{
    public bool SameItem(ItemIdentity other) =>
        IsDirectory == other.IsDirectory &&
        ((FileId != 0 && FileId == other.FileId && Volume == other.Volume) || Created == other.Created);

    /// <summary>The item's identity, or null if it doesn't exist or can't be read.</summary>
    public static ItemIdentity? Read(string path)
    {
        try
        {
            using (var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open,
                       FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero))
            {
                if (!handle.IsInvalid && GetFileInformationByHandle(handle, out var info))
                    return new(((FileAttributes)info.Attributes).HasFlag(FileAttributes.Directory), info.Volume,
                        ((ulong)info.IndexHigh << 32) | info.IndexLow,
                        ((long)info.Created.dwHighDateTime << 32) | (uint)info.Created.dwLowDateTime);
            }
            FileSystemInfo fsi = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return fsi.Exists ? new(fsi is DirectoryInfo, 0, 0, fsi.CreationTimeUtc.ToFileTimeUtc()) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000, FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

    [StructLayout(LayoutKind.Sequential)]
    struct FileInformation
    {
        public uint Attributes;
        public FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
}

public enum UndoKind { Rename, BatchRename, Move, Link }

/// <summary>One item that went from <paramref name="From"/> to <paramref name="To"/>, and what it was when it got there.
/// For <see cref="UndoKind.Link"/>: the link created at <paramref name="To"/> pointing to <paramref name="From"/>.</summary>
public sealed record UndoItem(string From, string To, ItemIdentity Identity);

/// <summary>One rename, batch rename or move. If <paramref name="Blocked"/> is set, it can't be undone and says why.</summary>
public sealed record UndoEntry(UndoKind Kind, IReadOnlyList<UndoItem> Items, string? Blocked = null)
{
    /// <summary>Records finished changes; null if there are none.</summary>
    public static UndoEntry? Create(UndoKind kind, IEnumerable<(string From, string To)> changes)
    {
        var items = new List<UndoItem>();
        foreach (var (from, to) in changes)
        {
            if (ItemIdentity.Read(to) is not { } identity)
                return new(kind, [], $"Bilbo couldn't keep track of \"{to}\".");
            items.Add(new(from, to, identity));
        }
        return items.Count == 0 ? null : new(kind, items);
    }

    /// <summary>What to ask before undoing. <see cref="UndoHistory.Question"/> says whether to ask.</summary>
    public string Question
    {
        get
        {
            if (Kind == UndoKind.Rename)
                return $"Rename \"{Path.GetFileName(Items[0].To)}\" back to \"{Path.GetFileName(Items[0].From)}\"?\n\n{Path.GetDirectoryName(Items[0].From)}";
            string what = Items.Count == 1 ? $"\"{Path.GetFileName(Items[0].To)}\"" : $"{Items.Count} items";
            if (Kind == UndoKind.Link)
                return $"Remove the {(Items.Count == 1 ? "link" : "links")} {what}?\n\nOnly the links are removed; what they point to isn't touched.";
            if (Kind == UndoKind.BatchRename) return $"Undo the batch rename of {what}?";
            var folders = Items.Select(i => Path.GetDirectoryName(i.From) ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return folders.Count == 1 ? $"Move {what} back to this folder?\n\n{folders[0]}" : $"Move {what} back to their original folders?";
        }
    }
}

/// <summary>The latest changes, newest last. In memory only.</summary>
public sealed class UndoHistory(int capacity = 20)
{
    // Later: the latest action after this entry that undo doesn't cover. Kept per entry, so it still counts
    // for older entries once newer ones are undone.
    readonly List<(UndoEntry Entry, string? Later)> entries = new();

    public int Count => entries.Count;
    public UndoEntry? Last => entries.Count > 0 ? entries[^1].Entry : null;

    /// <summary>
    /// What to ask before undoing <see cref="Last"/>; null = undo right away. That is only for single renames, and
    /// only if nothing undo doesn't cover happened since: Ctrl+Z may be meant for that.
    /// </summary>
    public string? Question
    {
        get
        {
            if (entries.Count == 0) return null;
            var (entry, later) = entries[^1];
            if (later != null) return $"Ctrl+Z can't undo {later}. Undo this earlier change instead?\n\n{entry.Question}";
            return entry.Kind == UndoKind.Rename ? null : entry.Question;
        }
    }

    /// <summary>Something undo doesn't cover happened, e.g. "your last deletion".</summary>
    public void NoteUncovered(string action)
    {
        for (int i = 0; i < entries.Count; i++) entries[i] = (entries[i].Entry, action);
    }

    public void Add(UndoEntry? entry)
    {
        if (entry == null) return;
        entries.Add((entry, null));
        if (entries.Count > capacity) entries.RemoveAt(0);
    }

    /// <summary>An entry was undone: drop it, or keep only what is still to be put back.</summary>
    public void Complete(UndoEntry entry, IReadOnlyList<UndoItem> remaining)
    {
        int i = entries.FindIndex(e => ReferenceEquals(e.Entry, entry)); // not necessarily last: a move may have finished meanwhile
        if (i < 0) return;
        if (remaining.Count == 0) entries.RemoveAt(i);
        else entries[i] = (entry with { Items = remaining }, entries[i].Later);
    }
}

/// <summary>What an undo did.</summary>
public sealed class UndoResult
{
    public List<UndoItem> PutBack { get; } = new();
    /// <summary>Not put back; can be tried again. <see cref="UndoItem.To"/> is where the item is now.</summary>
    public List<UndoItem> Remaining { get; } = new();
    /// <summary>Moved, but not to its old name, with where it is now (null: unknown).</summary>
    public List<(UndoItem Item, string? Where)> Elsewhere { get; } = new();
    public string? Error { get; set; }

    public bool Complete => Remaining.Count == 0 && Elsewhere.Count == 0 && Error == null;
}

/// <summary>Puts renamed and moved items back. Checks all of them first and never overwrites anything.</summary>
public static class Undo
{
    internal static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>Why the entry can't be undone right now, one line per item; empty if it can.</summary>
    public static List<string> Check(UndoEntry entry)
    {
        // A batch rename may swap names: those names become free while it is undone.
        var leaving = new HashSet<string>(entry.Kind == UndoKind.Move ? [] : entry.Items.Select(i => i.To), StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        foreach (var item in entry.Items)
        {
            if (entry.Kind == UndoKind.Link)
            {
                if (ItemIdentity.Read(item.To) is not { } link) problems.Add($"Missing or not accessible: {item.To}");
                else if (!link.SameItem(item.Identity) || !Links.IsLink(item.To)) problems.Add($"No longer the link Bilbo made: {item.To}");
                continue;
            }
            var parent = Path.GetDirectoryName(item.From);
            if (ItemIdentity.Read(item.To) is not { } now) problems.Add($"Missing or not accessible: {item.To}");
            else if (!now.SameItem(item.Identity)) problems.Add($"Now a different item: {item.To}");
            else if (!Directory.Exists(parent)) problems.Add($"The original folder is missing: {parent}");
            else if (!PathUtil.Same(item.From, item.To) && !leaving.Contains(item.From) && Exists(item.From))
                problems.Add($"The old name is taken: {item.From}");
        }
        return problems;
    }

    /// <summary>Puts the items back. Call <see cref="Check"/> right before.</summary>
    public static Task<UndoResult> RunAsync(UndoEntry entry, IntPtr hwnd) => entry.Kind switch
    {
        UndoKind.Move => MoveBackAsync(entry, hwnd),
        UndoKind.Link => Task.Run(() => RemoveLinks(entry)),
        _ => Task.Run(() => RenameBack(entry)),
    };

    static UndoResult RemoveLinks(UndoEntry entry)
    {
        var result = new UndoResult();
        foreach (var item in entry.Items)
        {
            try { Links.Remove(item.To); result.PutBack.Add(item); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.Error ??= ex.Message;
                result.Remaining.Add(item);
            }
        }
        return result;
    }

    static UndoResult RenameBack(UndoEntry entry)
    {
        var result = new UndoResult();
        var steps = entry.Items.Select(i => new RenameStep(i.To, i.From, i.Identity.IsDirectory)).ToList();
        try { BatchRename.Run(steps); }
        catch (Exception ex) { result.Error = ex.Message; }

        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].Done) result.PutBack.Add(entry.Items[i]);
            else result.Remaining.Add(entry.Items[i] with { To = steps[i].Current });
        }
        return result;
    }

    static async Task<UndoResult> MoveBackAsync(UndoEntry entry, IntPtr hwnd)
    {
        var result = new UndoResult();
        var tracker = new MoveTracker();
        try { await ShellOps.MoveBackAsync(entry.Items, hwnd, tracker); }
        catch (Exception ex) { result.Error = ex.Message; }

        await Task.Run(() =>
        {
            foreach (var item in entry.Items)
            {
                var landed = tracker.LandedAt(item.To);
                if (Exists(item.To)) result.Remaining.Add(item);
                else if (landed != null && PathUtil.Same(landed, item.From) && Exists(landed)) result.PutBack.Add(item);
                else result.Elsewhere.Add((item, landed != null && Exists(landed) ? landed : null));
            }
        });
        return result;
    }
}

/// <summary>
/// Follows a shell move: what was there before, where Windows says each item landed, and what is on disk
/// afterwards. Anything unclear makes the move one that can't be undone.
/// </summary>
public sealed class MoveTracker
{
    sealed record Planned(string From, string Target, bool IsDirectory, bool Collides);

    readonly List<Planned> plan = new();
    readonly Dictionary<string, string> landed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Before the move: notes which targets already exist (moving there replaces or merges).</summary>
    public void Plan(IEnumerable<(string From, string Target)> moves)
    {
        foreach (var (from, target) in moves)
            if (Undo.Exists(from)) // a source that is already missing can't be moved (the shell reports it)
                plan.Add(new(from, target, Directory.Exists(from), !PathUtil.Same(from, target) && Undo.Exists(target)));
    }

    /// <summary>During the move (on the shell's thread): Windows reports where a source ended up.</summary>
    internal void Landed(string from, string to) => landed[from] = to;

    internal string? LandedAt(string from) => landed.GetValueOrDefault(from);

    /// <summary>After the move: the entry to record, or null if nothing moved.</summary>
    public UndoEntry? Finish()
    {
        var moved = new List<(string From, string To)>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? blocked = null;
        foreach (var p in plan)
        {
            var to = LandedAt(p.From);
            bool gone = !Undo.Exists(p.From);
            if (to != null && (gone || PathUtil.Same(p.From, to)))
            {
                // Two sources in one place: the second replaced the first (same names from different folders).
                if ((p.Collides && PathUtil.Same(to, p.Target)) || !targets.Add(to))
                    blocked ??= "It replaced or merged existing items, so moving them back wouldn't restore what was there.";
                moved.Add((p.From, to));
            }
            else if (gone)
            {
                blocked ??= $"Bilbo couldn't tell where \"{Path.GetFileName(p.From)}\" ended up.";
            }
            else if (to != null || (p.IsDirectory && !PathUtil.Same(p.From, p.Target) && Directory.Exists(p.Target)))
            {
                blocked ??= $"\"{Path.GetFileName(p.From)}\" may have been only partly moved.";
            }
            // else: skipped or cancelled, still where it was
        }
        return blocked != null ? new(UndoKind.Move, [], blocked) : UndoEntry.Create(UndoKind.Move, moved);
    }
}
