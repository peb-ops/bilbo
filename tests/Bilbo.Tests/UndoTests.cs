using System.IO;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Tests;

/// <summary>Moves with the real shell, tracked and undone, on temp folders only.</summary>
[Collection("ShellOps")]
public class UndoMoveTests
{
    public UndoMoveTests() => ShellOps.Silent = true;

    static async Task<UndoHistory> Move(string[] sources, string dest, ConflictMode mode = ConflictMode.Ask)
    {
        var history = new UndoHistory();
        await ShellOps.MoveAsync(sources, dest, IntPtr.Zero, mode, history);
        return history;
    }

    static async Task AssertUndone(UndoEntry entry)
    {
        Assert.Empty(Undo.Check(entry));
        var result = await Undo.RunAsync(entry, IntPtr.Zero);
        Assert.True(result.Complete, result.Error ?? $"remaining {result.Remaining.Count}, elsewhere {result.Elsewhere.Count}");
        Assert.Equal(entry.Items.Count, result.PutBack.Count);
    }

    [Fact]
    public async Task Files_and_folders_from_different_places_go_back()
    {
        using var t = new TempDir();
        var a = t.File(@"one\a.txt", "A");
        var inner = t.File(@"two\sub\inner.txt", "I");
        var dest = t.Sub("dest");
        var entry = (await Move([a, Path.GetDirectoryName(inner)!], dest)).Last!;

        Assert.Null(entry.Blocked);
        Assert.Equal([Path.Combine(dest, "a.txt"), Path.Combine(dest, "sub")], entry.Items.Select(i => i.To)); // not inner.txt
        await AssertUndone(entry);
        Assert.Equal("A", File.ReadAllText(a));
        Assert.Equal("I", File.ReadAllText(inner));
        Assert.Empty(Directory.GetFileSystemEntries(dest));
    }

    [Fact]
    public async Task Move_under_a_new_name_goes_back_to_the_old_name()
    {
        using var t = new TempDir();
        var a = t.File(@"src\a.txt", "A");
        var entry = (await Move([a], Path.Combine(t.Sub("dest"), "b.txt"))).Last!;
        Assert.Equal("b.txt", Path.GetFileName(entry.Items.Single().To));
        await AssertUndone(entry);
        Assert.Equal("A", File.ReadAllText(a));
    }

    [Fact]
    public async Task Keep_both_records_the_name_windows_chose()
    {
        using var t = new TempDir();
        var a = t.File(@"src\a.txt", "new");
        var existing = t.File(@"dest\a.txt", "old");
        var entry = (await Move([a], Path.GetDirectoryName(existing)!, ConflictMode.KeepBoth)).Last!;

        Assert.Null(entry.Blocked);
        Assert.NotEqual("a.txt", Path.GetFileName(entry.Items.Single().To));
        await AssertUndone(entry);
        Assert.Equal("new", File.ReadAllText(a));
        Assert.Equal("old", File.ReadAllText(existing));
    }

    [Fact]
    public async Task Replacing_a_file_or_merging_a_folder_cannot_be_undone()
    {
        using var t = new TempDir();
        var a = t.File(@"src\a.txt", "new");
        t.File(@"dest\a.txt", "old");
        var replaced = (await Move([a], Path.Combine(t.Path, "dest"), ConflictMode.Replace)).Last!;
        Assert.NotNull(replaced.Blocked);
        Assert.Empty(replaced.Items);

        var sub = Path.GetDirectoryName(t.File(@"src\sub\new.txt"))!;
        t.File(@"dest\sub\old.txt");
        var merged = (await Move([sub], Path.Combine(t.Path, "dest"), ConflictMode.Replace)).Last!;
        Assert.NotNull(merged.Blocked);
        Assert.Empty(merged.Items);
    }

    [Fact]
    public async Task Sources_with_the_same_name_replacing_each_other_cannot_be_undone()
    {
        using var t = new TempDir();
        var entry = (await Move([t.File(@"one\x.txt", "1"), t.File(@"two\x.txt", "2")], t.Sub("dest"), ConflictMode.Replace)).Last!;
        Assert.NotNull(entry.Blocked);
    }

    [Fact]
    public async Task Skipped_items_are_not_recorded()
    {
        using var t = new TempDir();
        var a = t.File(@"src\a.txt");
        var b = t.File(@"src\b.txt");
        t.File(@"dest\a.txt");
        var dest = Path.Combine(t.Path, "dest");
        Assert.Equal([b], (await Move([a, b], dest, ConflictMode.Skip)).Last!.Items.Select(i => i.From));
        Assert.Equal(0, (await Move([a], dest, ConflictMode.Skip)).Count);
    }

    [Fact]
    public async Task A_name_taken_after_the_check_is_never_overwritten()
    {
        using var t = new TempDir();
        var a = t.File(@"src\a.txt", "mine");
        var sub = Path.GetDirectoryName(t.File(@"src\sub\mine.txt"))!;
        var entry = (await Move([a, sub], t.Sub("dest"))).Last!;
        t.File(@"src\a.txt", "other");
        t.File(@"src\sub\other.txt");
        Assert.Equal(2, Undo.Check(entry).Count);

        var result = await Undo.RunAsync(entry, IntPtr.Zero); // as if they appeared right after the check

        Assert.Equal("other", File.ReadAllText(a));
        Assert.Equal(["other.txt"], Directory.GetFiles(sub).Select(Path.GetFileName));
        Assert.False(result.Complete);
        Assert.Empty(result.PutBack);
        Assert.Empty(result.Remaining);
        Assert.Equal(2, result.Elsewhere.Count);
        Assert.Equal("mine", File.ReadAllText(result.Elsewhere[0].Where!));
        Assert.True(File.Exists(Path.Combine(result.Elsewhere[1].Where!, "mine.txt")));
    }

    /// <summary>Needs the temp folder and the test folder on different drives; otherwise there is nothing to test.</summary>
    [Fact]
    public async Task Moves_to_another_drive_go_back()
    {
        using var t = new TempDir();
        if (PathUtil.Same(Path.GetPathRoot(t.Path), Path.GetPathRoot(AppContext.BaseDirectory))) return;
        var dest = Path.Combine(AppContext.BaseDirectory, "undo-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dest);
        try
        {
            var a = t.File(@"src\a.txt", "A");
            var inner = t.File(@"src\sub\deep\inner.txt", "I");
            var sub = Path.Combine(t.Path, "src", "sub");
            var history = new UndoHistory();
            history.Add(UndoEntry.Create(UndoKind.Rename, [(Path.Combine(t.Path, "src", "before.txt"), a)]));
            await ShellOps.MoveAsync([a, sub], dest, IntPtr.Zero, ConflictMode.Ask, history);

            var entry = history.Last!;
            Assert.Null(entry.Blocked);
            Assert.Equal([a, sub], entry.Items.Select(i => i.From));
            await AssertUndone(entry);
            Assert.Equal("A", File.ReadAllText(a));
            Assert.Equal("I", File.ReadAllText(inner));
            Assert.Empty(Directory.GetFileSystemEntries(dest));

            // The file has a new ID after the round trip; the older rename can still be undone.
            history.Complete(entry, []);
            Assert.Empty(Undo.Check(history.Last!));
        }
        finally { Directory.Delete(dest, recursive: true); }
    }

    [Fact]
    public async Task A_move_that_cannot_start_records_nothing()
    {
        using var t = new TempDir();
        var history = new UndoHistory();
        // The first source is fine, but the operation never starts.
        var a = t.File("a.txt");
        await Assert.ThrowsAsync<IOException>(() => ShellOps.MoveAsync([a, Path.Combine(t.Path, "nope.txt")], t.Sub("dest"), IntPtr.Zero,
            ConflictMode.Ask, history));
        Assert.True(File.Exists(a));
        Assert.Equal(0, history.Count); // in particular no "can't be undone" entry in front of older changes
    }
}

/// <summary>Undoing renames, the checks before any undo, and the history.</summary>
[Collection("BatchRename.Apply")] // MoveOverride is static
public class UndoRenameTests
{
    static FileItem Real(string path) => new() { Name = Path.GetFileName(path), FullPath = path, IsDirectory = Directory.Exists(path) };

    static UndoEntry Rename(string from, string newName)
    {
        var to = Path.Combine(Path.GetDirectoryName(from)!, newName);
        if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
        return UndoEntry.Create(UndoKind.Rename, [(from, to)])!;
    }

    static string[] Names(string folder) => Directory.GetFileSystemEntries(folder).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Renames_go_back_including_case_only_and_folders()
    {
        using var t = new TempDir();
        foreach (var entry in new[] { Rename(t.File("a.txt"), "b.txt"), Rename(t.File("case.txt"), "CASE.txt"), Rename(t.Sub("dir"), "folder") })
        {
            Assert.Empty(Undo.Check(entry));
            Assert.True((await Undo.RunAsync(entry, IntPtr.Zero)).Complete);
        }
        Assert.Equal(["a.txt", "case.txt", "dir"], Names(t.Path));
    }

    [Fact]
    public async Task A_batch_that_swapped_names_goes_back()
    {
        using var t = new TempDir();
        var a = Real(t.File("a.txt", "A"));
        var b = Real(t.File("b.txt", "B"));
        var history = new UndoHistory();
        BatchRename.Apply([new(a, "b.txt", ""), new(b, "a.txt", "")], history);

        Assert.Empty(Undo.Check(history.Last!));
        Assert.True((await Undo.RunAsync(history.Last!, IntPtr.Zero)).Complete);
        Assert.Equal("A", File.ReadAllText(a.FullPath));
        Assert.Equal("B", File.ReadAllText(b.FullPath));
        Assert.Equal(["a.txt", "b.txt"], Names(t.Path));
    }

    [Fact]
    public void A_batch_that_fails_partway_records_only_what_was_renamed()
    {
        using var t = new TempDir();
        var a = Real(t.File("a.txt"));
        var b = Real(t.File("b.txt"));
        var history = new UndoHistory();
        int calls = 0;
        BatchRename.MoveOverride = (from, to, dir) =>
        {
            if (++calls == 4) throw new IOException("simulated lock");
            File.Move(from, to);
        };
        try { Assert.Throws<IOException>(() => BatchRename.Apply([new(a, "x.txt", ""), new(b, "y.txt", "")], history)); }
        finally { BatchRename.MoveOverride = null; }
        Assert.Equal([a.FullPath], history.Last!.Items.Select(i => i.From));
    }

    [Fact]
    public async Task An_undo_that_fails_partway_says_what_is_left_and_can_be_repeated()
    {
        using var t = new TempDir();
        var history = new UndoHistory();
        BatchRename.Apply([new(Real(t.File("a.txt", "A")), "x.txt", ""), new(Real(t.File("b.txt", "B")), "y.txt", "")], history);
        var entry = history.Last!;

        int calls = 0;
        BatchRename.MoveOverride = (from, to, dir) =>
        {
            // 2 temp moves and the 1st final are fine; the 2nd final and its rollback fail: it keeps its temporary name.
            if (++calls >= 4) throw new IOException("simulated lock");
            File.Move(from, to);
        };
        UndoResult result;
        try { result = await Undo.RunAsync(entry, IntPtr.Zero); }
        finally { BatchRename.MoveOverride = null; }

        Assert.Equal("simulated lock", result.Error);
        Assert.Single(result.PutBack);
        Assert.Equal("B", File.ReadAllText(Assert.Single(result.Remaining).To));

        history.Complete(entry, result.Remaining);
        Assert.Empty(Undo.Check(history.Last!));
        Assert.True((await Undo.RunAsync(history.Last!, IntPtr.Zero)).Complete);
        Assert.Equal(["a.txt", "b.txt"], Names(t.Path));
        Assert.Equal("B", File.ReadAllText(Path.Combine(t.Path, "b.txt")));
    }

    [Fact]
    public void Missing_different_or_blocked_items_stop_the_undo()
    {
        using var t = new TempDir();

        var missing = Rename(t.File("a.txt"), "a2.txt");
        File.Delete(missing.Items[0].To);
        Assert.StartsWith("Missing", Assert.Single(Undo.Check(missing)));

        var different = Rename(t.File("b.txt"), "b2.txt");
        File.Move(different.Items[0].To, Path.Combine(t.Path, "kept-elsewhere.txt")); // so its ID isn't reused
        File.SetCreationTimeUtc(t.File("b2.txt"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.StartsWith("Now a different item", Assert.Single(Undo.Check(different)));

        var taken = Rename(t.File("c.txt"), "c2.txt");
        t.File("c.txt", "someone else's");
        Assert.StartsWith("The old name is taken", Assert.Single(Undo.Check(taken)));

        var from = t.File(@"gone\d.txt");
        var to = Path.Combine(t.Path, "d.txt");
        File.Move(from, to);
        Directory.Delete(Path.GetDirectoryName(from)!);
        Assert.StartsWith("The original folder is missing", Assert.Single(Undo.Check(UndoEntry.Create(UndoKind.Move, [(from, to)])!)));
    }

    [Fact]
    public async Task A_rename_never_overwrites_a_name_taken_after_the_check()
    {
        using var t = new TempDir();
        var entry = Rename(t.File("a.txt", "mine"), "b.txt");
        t.File("a.txt", "other");
        var result = await Undo.RunAsync(entry, IntPtr.Zero);
        Assert.NotNull(result.Error);
        Assert.Single(result.Remaining);
        Assert.Equal("other", File.ReadAllText(Path.Combine(t.Path, "a.txt")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(t.Path, "b.txt")));
    }

    [Fact]
    public void Editing_a_file_does_not_stop_the_undo()
    {
        using var t = new TempDir();
        var entry = Rename(t.File("a.txt"), "b.txt");
        File.AppendAllText(entry.Items[0].To, "more");
        Assert.Empty(Undo.Check(entry));

        // Editors that write a new file and put it in place of the old one.
        File.Replace(t.File("b.tmp", "new text"), entry.Items[0].To, null);
        Assert.Empty(Undo.Check(entry));
    }

    static UndoEntry Entry(UndoKind kind, string name) =>
        new(kind, [new UndoItem(@"C:\x\" + name, @"C:\x\new-" + name, default)]);

    [Fact]
    public void Single_renames_ask_only_if_something_uncovered_happened_since()
    {
        var history = new UndoHistory();
        history.NoteUncovered("your last copy"); // nothing recorded yet
        Assert.Null(history.Question);

        history.Add(Entry(UndoKind.Rename, "a"));
        Assert.Null(history.Question);
        history.NoteUncovered("your last deletion");
        Assert.StartsWith("Ctrl+Z can't undo your last deletion.", history.Question);
        Assert.Contains("Rename \"new-a\" back to \"a\"?", history.Question);

        history.Add(Entry(UndoKind.Move, "m"));
        Assert.StartsWith("Move \"new-m\" back", history.Question); // the deletion came before this move
    }

    [Fact]
    public void An_older_rename_still_asks_after_a_newer_one_was_undone()
    {
        var history = new UndoHistory();
        var newer = Entry(UndoKind.Rename, "b");
        history.Add(Entry(UndoKind.Rename, "a"));
        history.NoteUncovered("your last deletion");
        history.Add(newer);
        Assert.Null(history.Question);

        history.Complete(newer, []);
        Assert.Contains("your last deletion", history.Question);
    }

    [Fact]
    public async Task A_flat_view_batch_rename_goes_back_in_every_folder()
    {
        using var t = new TempDir();
        var history = new UndoHistory();
        BatchRename.Apply([new(Real(t.File(@"one\a.txt", "A")), "x.txt", ""), new(Real(t.File(@"two\b.txt", "B")), "x.txt", "")], history);
        Assert.Equal("A", File.ReadAllText(Path.Combine(t.Path, "one", "x.txt")));
        Assert.Equal("B", File.ReadAllText(Path.Combine(t.Path, "two", "x.txt")));

        Assert.Empty(Undo.Check(history.Last!));
        Assert.True((await Undo.RunAsync(history.Last!, IntPtr.Zero)).Complete);
        Assert.Equal("A", File.ReadAllText(Path.Combine(t.Path, "one", "a.txt")));
        Assert.Equal("B", File.ReadAllText(Path.Combine(t.Path, "two", "b.txt")));
    }

    [Fact]
    public void History_keeps_the_latest_and_drops_what_was_undone()
    {
        var items = new[] { "1", "2", "3" }.Select(n => new UndoItem(@"C:\old\" + n, @"C:\new\" + n, default)).ToList();
        var history = new UndoHistory(capacity: 2);
        history.Add(null);
        Assert.Null(history.Last);

        var first = new UndoEntry(UndoKind.Rename, [items[0]]);
        var second = new UndoEntry(UndoKind.BatchRename, items);
        var third = new UndoEntry(UndoKind.Move, items);
        history.Add(first);
        history.Add(second);
        history.Add(third);
        Assert.Equal(2, history.Count);

        history.Complete(second, [items[2]]); // not the last one: a move finished meanwhile
        Assert.Same(third, history.Last);
        history.Complete(third, []);
        Assert.Equal([items[2]], history.Last!.Items);

        Assert.Equal("Undo the batch rename of 3 items?", second.Question);
        Assert.Contains("Move 3 items back to this folder?", third.Question);
        Assert.Contains(@"C:\old", third.Question);
    }
}
