using System.IO;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Tests;

public class BatchRenameComputeTests
{
    static List<RenameRow> Run(RenameOptions o, params FileItem[] items) =>
        BatchRename.Compute(items, o, new HashSet<string>(StringComparer.OrdinalIgnoreCase), out _);

    [Fact]
    public void Default_template_keeps_names()
    {
        var rows = Run(new RenameOptions(), Items.File("a.txt"), Items.Dir("folder.v2"));
        Assert.Equal(["a.txt", "folder.v2"], rows.Select(r => r.NewName));
        Assert.All(rows, r => Assert.False(r.Changed));
    }

    [Fact]
    public void Counter_with_start_step_and_padding()
    {
        var rows = Run(new RenameOptions { Pattern = "img_[C:3].[E]", Start = 5, Step = 10 },
            Items.File("x.jpg"), Items.File("y.jpg"));
        Assert.Equal(["img_005.jpg", "img_015.jpg"], rows.Select(r => r.NewName));
    }

    [Fact]
    public void Date_time_and_folder_tokens()
    {
        var item = Items.File("a.txt", modified: new DateTime(2026, 3, 4, 5, 6, 7), folder: @"C:\Photos");
        var row = Run(new RenameOptions { Pattern = "[P]-[D]-[T]-[N].[E]" }, item).Single();
        Assert.Equal("Photos-2026-03-04-050607-a.txt", row.NewName);
    }

    [Fact]
    public void Plain_find_replace_ignores_case_unless_asked()
    {
        var o = new RenameOptions { Find = "IMG", Replace = "pic" };
        Assert.Equal("pic_1.jpg", Run(o, Items.File("img_1.jpg")).Single().NewName);
        Assert.Equal("img_1.jpg", Run(o with { MatchCase = true }, Items.File("img_1.jpg")).Single().NewName);
    }

    [Fact]
    public void Regex_replace_and_bad_regex_reports_error()
    {
        var rows = Run(new RenameOptions { Find = @"(\d+)", Replace = "#$1", UseRegex = true }, Items.File("a12.txt"));
        Assert.Equal("a#12.txt", rows.Single().NewName);

        BatchRename.Compute([Items.File("a.txt")], new RenameOptions { Find = "(", UseRegex = true },
            new HashSet<string>(), out var error);
        Assert.StartsWith("Regular expression", error);
    }

    [Fact]
    public void Case_conversion()
    {
        Assert.Equal("HELLO WORLD.TXT", Run(new RenameOptions { Case = RenameCase.Upper }, Items.File("Hello world.txt")).Single().NewName);
        Assert.Equal("Hello World.Txt", Run(new RenameOptions { Case = RenameCase.Title }, Items.File("hELLO wORLD.txt")).Single().NewName);
    }

    [Fact]
    public void Trailing_dot_is_dropped_for_files_without_extension() =>
        Assert.Equal("README", Run(new RenameOptions(), Items.File("README")).Single().NewName);

    [Fact]
    public void Flat_view_names_are_checked_per_folder_and_P_is_each_items_folder()
    {
        FileItem one = Items.File("a.jpg", folder: @"C:\top\one"), two = Items.File("b.jpg", folder: @"C:\top\two");
        Assert.All(Run(new RenameOptions { Pattern = "cover.jpg" }, one, two), r => Assert.Equal("", r.Problem)); // same name, different folders
        Assert.Equal(["one.jpg", "two.jpg"], Run(new RenameOptions { Pattern = "[P].[E]" }, one, two).Select(r => r.NewName));

        var others = new HashSet<string>([@"C:\top\two\cover.jpg", @"C:\top\cover.jpg"], StringComparer.OrdinalIgnoreCase);
        var rows = BatchRename.Compute([one, two], new RenameOptions { Pattern = "cover.jpg" }, others, out _);
        Assert.Equal(["", "Already exists"], rows.Select(r => r.Problem));
    }

    [Fact]
    public void Other_paths_cover_every_folder_but_not_the_renamed_items()
    {
        using var t = new TempDir();
        string a = t.File(@"one\a.txt"), other = t.File(@"one\b.txt"), b = t.File(@"two\b.txt");
        t.File("top.txt"); // not a folder any item is in
        var items = new[] { a, b }.Select(p => Items.File(Path.GetFileName(p), folder: Path.GetDirectoryName(p)!)).ToList();
        Assert.Equal([other], BatchRename.OtherPaths(items)); // two\b.txt is being renamed, one\b.txt is not
    }

    [Fact]
    public void Problems_are_reported()
    {
        var others = new HashSet<string>([@"C:\x\taken.txt"], StringComparer.OrdinalIgnoreCase);
        var o = new RenameOptions { Pattern = "[N]" };
        Assert.Equal("Duplicate name", BatchRename.Compute([Items.File("a.txt"), Items.File("a.jpg")], o, others, out _)[0].Problem);
        Assert.Equal("Already exists", BatchRename.Compute([Items.File("TAKEN.txt.old")], new RenameOptions { Pattern = "taken.txt" }, others, out _)[0].Problem);
        Assert.Equal("Invalid character", BatchRename.Compute([Items.File("a.txt")], new RenameOptions { Pattern = "a:b" }, others, out _)[0].Problem);
        Assert.Equal("Empty name", BatchRename.Compute([Items.File("a.txt")], new RenameOptions { Pattern = "" }, others, out _)[0].Problem);
    }
}

[Collection("BatchRename.Apply")] // MoveOverride is static
public class BatchRenameApplyTests
{
    static FileItem Real(string path) => new() { Name = Path.GetFileName(path), FullPath = path, IsDirectory = Directory.Exists(path) };

    [Fact]
    public void Swaps_names_and_handles_case_only_and_folders()
    {
        using var t = new TempDir();
        var a = Real(t.File("a.txt", "A"));
        var b = Real(t.File("b.txt", "B"));
        var c = Real(t.File("c.txt", "C"));
        var d = Real(t.Sub("dir"));
        BatchRename.Apply([new(a, "b.txt", ""), new(b, "a.txt", ""), new(c, "C.txt", ""), new(d, "Folder", "")]);

        Assert.Equal("B", File.ReadAllText(Path.Combine(t.Path, "a.txt")));
        Assert.Equal("A", File.ReadAllText(Path.Combine(t.Path, "b.txt")));
        Assert.Equal("C.txt", Path.GetFileName(Directory.GetFiles(t.Path, "c.txt").Single()));
        Assert.True(Directory.Exists(Path.Combine(t.Path, "Folder")));
        Assert.Empty(Directory.GetFileSystemEntries(t.Path, ".bilbo-rename-*"));
    }

    [Fact]
    public void Flat_view_files_stay_in_their_own_folders()
    {
        using var t = new TempDir();
        var a = Real(t.File(@"one\a.txt", "A"));
        BatchRename.Apply([new(a, "new.txt", "")]);
        Assert.Equal([@"one\new.txt"], Directory.GetFiles(t.Path, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(t.Path, p)));
    }

    [Fact]
    public void Failure_in_first_pass_rolls_everything_back()
    {
        using var t = new TempDir();
        var a = Real(t.File("a.txt"));
        var b = Real(t.File("b.txt"));
        int calls = 0;
        BatchRename.MoveOverride = (from, to, dir) =>
        {
            if (++calls == 2) throw new IOException("simulated lock");
            File.Move(from, to);
        };
        try
        {
            var ex = Assert.Throws<IOException>(() => BatchRename.Apply([new(a, "x.txt", ""), new(b, "y.txt", "")]));
            Assert.Equal("simulated lock", ex.Message);
        }
        finally { BatchRename.MoveOverride = null; }

        Assert.Equal(["a.txt", "b.txt"], Directory.GetFiles(t.Path).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void Failure_in_second_pass_keeps_finished_renames_and_restores_the_rest()
    {
        using var t = new TempDir();
        var a = Real(t.File("a.txt"));
        var b = Real(t.File("b.txt"));
        int calls = 0;
        BatchRename.MoveOverride = (from, to, dir) =>
        {
            if (++calls == 4) throw new IOException("simulated lock"); // 2 temp moves, 1st final ok, 2nd final fails
            File.Move(from, to);
        };
        try { Assert.Throws<IOException>(() => BatchRename.Apply([new(a, "x.txt", ""), new(b, "y.txt", "")])); }
        finally { BatchRename.MoveOverride = null; }

        Assert.Equal(["b.txt", "x.txt"], Directory.GetFiles(t.Path).Select(Path.GetFileName).Order());
    }
}
