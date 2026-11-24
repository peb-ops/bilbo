using System.IO;
using Bilbo.Services;

namespace Bilbo.Tests;

/// <summary>
/// Real IFileOperation runs on temp folders. Only non-interactive cases: "Ask" with an actual conflict
/// would open the shell's conflict dialog, and deletes are left out so tests don't fill the Recycle Bin.
/// </summary>
[Collection("ShellOps")]
public class ShellOpsTests
{
    public ShellOpsTests() => ShellOps.Silent = true;

    static string Read(string path) => File.ReadAllText(path);

    [Fact]
    public async Task Copy_into_folder_without_conflicts()
    {
        using var t = new TempDir();
        var a = t.File(@"src\a.txt", "A");
        var d = t.Sub(@"src\sub");
        File.WriteAllText(Path.Combine(d, "inner.txt"), "I");
        var dest = t.Sub("dest");

        Assert.True(await ShellOps.CopyAsync([a, d], dest, IntPtr.Zero, ConflictMode.Ask));
        Assert.Equal("A", Read(Path.Combine(dest, "a.txt")));
        Assert.Equal("I", Read(Path.Combine(dest, "sub", "inner.txt")));
        Assert.True(File.Exists(a)); // copy keeps the source
    }

    [Fact]
    public async Task Replace_overwrites()
    {
        using var t = new TempDir();
        var a = t.File(@"src\a.txt", "new");
        t.File(@"dest\a.txt", "old");
        Assert.True(await ShellOps.CopyAsync([a], Path.Combine(t.Path, "dest"), IntPtr.Zero, ConflictMode.Replace));
        Assert.Equal("new", Read(Path.Combine(t.Path, "dest", "a.txt")));
    }

    [Fact]
    public async Task Skip_leaves_existing_and_copies_the_rest()
    {
        using var t = new TempDir();
        var a = t.File(@"src\a.txt", "new");
        var b = t.File(@"src\b.txt", "B");
        t.File(@"dest\a.txt", "old");
        Assert.True(await ShellOps.CopyAsync([a, b], Path.Combine(t.Path, "dest"), IntPtr.Zero, ConflictMode.Skip));
        Assert.Equal("old", Read(Path.Combine(t.Path, "dest", "a.txt")));
        Assert.Equal("B", Read(Path.Combine(t.Path, "dest", "b.txt")));
    }

    [Fact]
    public async Task Keep_both_renames_the_copy()
    {
        using var t = new TempDir();
        var a = t.File(@"src\a.txt", "new");
        t.File(@"dest\a.txt", "old");
        Assert.True(await ShellOps.CopyAsync([a], Path.Combine(t.Path, "dest"), IntPtr.Zero, ConflictMode.KeepBoth));
        var files = Directory.GetFiles(Path.Combine(t.Path, "dest")).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(2, files.Count);
        Assert.Equal("old", Read(Path.Combine(t.Path, "dest", "a.txt")));
        Assert.Contains(files, f => f != "a.txt" && f!.StartsWith("a") && f.EndsWith(".txt"));
    }

    [Fact]
    public async Task Copy_into_its_own_folder_makes_a_copy()
    {
        using var t = new TempDir();
        var a = t.File("a.txt", "A");
        Assert.True(await ShellOps.CopyAsync([a], t.Path, IntPtr.Zero, ConflictMode.Ask));
        Assert.Equal(2, Directory.GetFiles(t.Path).Length);
    }

    [Fact]
    public async Task Single_source_to_new_name_copies_under_that_name()
    {
        using var t = new TempDir();
        var a = t.File("a.txt", "A");
        var target = Path.Combine(t.Path, "newdir", "renamed.txt");
        Assert.True(await ShellOps.CopyAsync([a], target, IntPtr.Zero, ConflictMode.Ask));
        Assert.Equal("A", Read(target));
    }

    [Fact]
    public async Task Move_removes_source()
    {
        using var t = new TempDir();
        var a = t.File(@"src\a.txt", "A");
        var dest = t.Sub("dest");
        Assert.True(await ShellOps.MoveAsync([a], dest, IntPtr.Zero, ConflictMode.Ask));
        Assert.False(File.Exists(a));
        Assert.Equal("A", Read(Path.Combine(dest, "a.txt")));
    }

    /// <summary>
    /// Known limitation: the shell copy engine (Explorer's too) fails on paths over 260 chars even with LongPathsEnabled.
    /// If Bilbo gets a managed fallback for this, flip the assertions.
    /// </summary>
    [Fact]
    public async Task Trees_deeper_than_MAX_PATH_are_reported_as_failure()
    {
        using var t = new TempDir();
        var segment = new string('d', 60);
        var deep = Path.Combine(t.Path, "src", segment, segment, segment, segment, segment);
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(deep, "deep.txt"), "D");
        var dest = t.Sub("dest");

        var copied = Path.Combine(dest, "src", segment, segment, segment, segment, segment, "deep.txt");
        Assert.True(copied.Length > 260, $"test path should exceed MAX_PATH (was {copied.Length})");
        Assert.False(await ShellOps.CopyAsync([Path.Combine(t.Path, "src")], dest, IntPtr.Zero, ConflictMode.Ask));
        Assert.False(File.Exists(copied));
    }

    [Fact]
    public async Task Missing_source_fails_with_io_exception()
    {
        using var t = new TempDir();
        await Assert.ThrowsAsync<IOException>(() =>
            ShellOps.CopyAsync([Path.Combine(t.Path, "nope.txt")], t.Sub("dest"), IntPtr.Zero, ConflictMode.Replace));
    }
}
