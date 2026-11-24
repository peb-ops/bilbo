using System.ComponentModel;
using System.IO;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Tests;

/// <summary>The instant-search index (the MFT reader itself needs admin and is exercised manually).</summary>
public class FileIndexTests
{
    const ulong Root = 5;
    const uint Dir = (uint)FileAttributes.Directory, Hidden = (uint)FileAttributes.Hidden;

    /// <summary>C:\Projects\Bilbo\readme.md, C:\Projects\notes.txt, C:\Readme.txt, C:\Projects\Bilbo\src\Main.cs</summary>
    static FileIndex Sample()
    {
        var x = new FileIndex(@"C:\", Root);
        x.Set(10, Root, "Projects", Dir);
        x.Set(11, 10, "Bilbo", Dir);
        x.Set(12, 11, "readme.md", 0);
        x.Set(13, 10, "notes.txt", 0);
        x.Set(14, Root, "Readme.txt", 0);
        x.Set(15, 11, "src", Dir);
        x.Set(16, 15, "Main.cs", 0);
        return x;
    }

    static List<string> Find(FileIndex x, string q, bool hidden = true, int max = 50) =>
        x.Search(new IndexQuery(q, hidden), max).Hits.Select(h => h.Path).ToList();

    [Fact]
    public void Builds_full_paths()
    {
        Assert.Equal(@"C:\Projects\Bilbo\src\Main.cs", Sample().PathOf(16));
        Assert.Equal(7, Sample().Count);
    }

    [Fact]
    public void Substring_is_case_insensitive_and_ranks_exact_then_prefix()
    {
        var hits = Find(Sample(), "readme");
        Assert.Equal([@"C:\Projects\Bilbo\readme.md", @"C:\Readme.txt"], hits.Order().ToList());
        Assert.Equal(@"C:\Projects\Bilbo\readme.md", Find(Sample(), "readme.md")[0]); // exact name first

        var x = Sample();
        x.Set(20, Root, "old-readme.txt", 0);
        Assert.Equal(@"C:\old-readme.txt", Find(x, "readme").Last()); // substring after prefix matches
    }

    [Fact]
    public void All_terms_must_match_and_wildcards_match_whole_names()
    {
        Assert.Equal([@"C:\Readme.txt"], Find(Sample(), "read txt"));
        Assert.Equal([@"C:\Projects\notes.txt", @"C:\Readme.txt"], Find(Sample(), "*.txt").Order().ToList());
        Assert.Empty(Find(Sample(), "*.tx"));
    }

    [Fact]
    public void Rename_move_and_delete_follow_the_journal()
    {
        var x = Sample();
        x.Set(13, 11, "todo.txt", 0); // renamed and moved into Bilbo
        Assert.Equal([@"C:\Projects\Bilbo\todo.txt"], Find(x, "todo"));
        Assert.Empty(Find(x, "notes"));

        x.Remove(11); // folder gone: its children can't be placed any more
        Assert.Empty(Find(x, "Main.cs"));
        Assert.Equal(6, x.Count);
    }

    [Fact]
    public void Hidden_entries_can_be_left_out()
    {
        var x = Sample();
        x.Set(30, Root, "secret.txt", Hidden);
        Assert.Single(Find(x, "secret"));
        Assert.Empty(Find(x, "secret", hidden: false));
    }

    [Fact]
    public void Total_counts_beyond_max()
    {
        var x = new FileIndex(@"D:\", Root);
        for (ulong i = 0; i < 500; i++) x.Set(100 + i, Root, $"file{i}.log", 0);
        var (hits, total) = x.Search(new IndexQuery("file"), 20);
        Assert.Equal(20, hits.Count);
        Assert.Equal(500, total);
        Assert.Equal(@"D:\file0.log", hits[0].Path); // shortest names first among equal ranks
    }

    [Fact]
    public void Empty_query_finds_nothing() => Assert.Empty(Find(Sample(), "   "));
}

public class PanelSyncTests
{
    [Theory]
    [InlineData(@"C:\a", @"D:\b", @"C:\a\x\y", @"D:\b\x\y")]
    [InlineData(@"C:\a", @"D:\b", @"C:\a", @"D:\b")]
    [InlineData(@"C:\a\b", @"D:\x\y", @"C:\a", @"D:\x")]
    [InlineData(@"C:\", @"D:\b", @"C:\src", @"D:\b\src")]
    public void Maps_relative_moves(string from, string to, string moved, string expected) =>
        Assert.Equal(expected, PanelSync.Map(from, to, moved));

    [Theory]
    [InlineData(@"C:\a", @"D:\b", @"E:\elsewhere")] // another drive
    [InlineData(@"C:\a\b", @"D:\x", @"C:\")]       // climbs above D:\
    public void Unmappable_moves_return_null(string from, string to, string moved) =>
        Assert.Null(PanelSync.Map(from, to, moved));

    [Fact]
    public void Target_works_both_ways()
    {
        var s = new PanelSync(@"C:\left", @"C:\right");
        Assert.Equal(@"C:\right\sub", s.Target(fromLeft: true, @"C:\left\sub"));
        Assert.Equal(@"C:\left\sub", s.Target(fromLeft: false, @"C:\right\sub"));
    }
}

public class FlatViewAndSpaceMapTests
{
    static List<FileItem> Rows(PanelTab tab) => tab.View.Cast<FileItem>().Where(i => !i.IsParent).ToList();

    [Fact]
    public void Flat_scan_lists_files_below_with_relative_folders()
    {
        using var t = new TempDir();
        t.File("top.txt");
        t.File(@"a\one.txt");
        t.File(@"a\b\two.txt");
        var hiddenDir = t.Sub("h");
        File.SetAttributes(hiddenDir, FileAttributes.Hidden | FileAttributes.Directory);
        t.File(@"h\inside.txt");

        var (items, note) = PanelTab.EnumerateFlat(t.Path, showHidden: false, null, default);
        var files = items.Where(i => !i.IsParent).ToDictionary(i => i.Name, i => i.RelativeFolder);
        Assert.Null(note);
        Assert.Equal(3, files.Count); // no folder rows, hidden folder not entered
        Assert.Equal("", files["top.txt"]);
        Assert.Equal("a", files["one.txt"]);
        Assert.Equal(@"a\b", files["two.txt"]);

        var (all, _) = PanelTab.EnumerateFlat(t.Path, showHidden: true, null, default);
        Assert.Contains(all, i => i.Name == "inside.txt" && i.RelativeFolder == "h");
    }

    [Fact]
    public void Stopped_flat_scan_keeps_what_it_found()
    {
        using var t = new TempDir();
        for (int i = 0; i < 5; i++) t.File($"f{i}.txt");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var (items, note) = PanelTab.EnumerateFlat(t.Path, false, null, stop.Token);
        Assert.DoesNotContain(items, i => !i.IsParent);
        Assert.StartsWith("Stopped after 0 files", note);
    }

    [Fact]
    public void Flat_view_load_and_leaving_it() => Ui.Run(async () =>
    {
        using var t = new TempDir();
        t.File(@"x\deep.txt");
        var tab = new PanelTab(t.Path) { FlatView = true };
        Assert.Null(await tab.LoadAsync(t.Path));
        Assert.Equal(["deep.txt"], Rows(tab).Select(i => i.Name));
        Assert.Equal("x", Rows(tab)[0].RelativeFolder);

        tab.FlatView = false;
        await tab.LoadAsync(t.Path);
        Assert.Equal(["x"], Rows(tab).Select(i => i.Name));
    });

    [Fact]
    public void Space_map_sorts_biggest_first_mixing_folders_and_files() => Ui.Run(async () =>
    {
        using var t = new TempDir();
        t.File("small.bin", new string('x', 10));
        t.File("big.bin", new string('x', 1000));
        t.Sub("folder");
        var tab = new PanelTab(t.Path);
        await tab.LoadAsync(t.Path);
        Rows(tab).Single(i => i.Name == "folder").Size = 500;

        tab.SpaceMap = true;
        Assert.Equal(["big.bin", "folder", "small.bin"], Rows(tab).Select(i => i.Name));
        Assert.Equal(("Name", ListSortDirection.Ascending), tab.NormalSort); // what gets saved

        tab.SpaceMap = false;
        Assert.Equal("Name", tab.SortMember);
        Assert.Equal("folder", Rows(tab)[0].Name); // folders first again
    });

    [Theory]
    [InlineData(500, 0.5, "50%")]
    [InlineData(5, 0.05, "5.0%")]
    [InlineData(1, 0.0004, "<0.1%")]
    [InlineData(0, 0, "")]
    public void Share_text(long size, double share, string expected)
    {
        var item = Items.File("a", size);
        item.Share = share;
        Assert.Equal(expected, item.ShareText);
    }
}

public class ShortcutGuideTests
{
    [Fact]
    public void Empty_filter_shows_everything() =>
        Assert.Equal(ShortcutGuide.Groups.Sum(g => g.Items.Count), ShortcutGuide.Filter("  ").Sum(g => g.Items.Count));

    [Fact]
    public void Filter_matches_label_keys_and_description_with_all_words()
    {
        Assert.Contains(ShortcutGuide.Filter("space map").SelectMany(g => g.Items), s => s.Keys == "Ctrl+Shift+S");
        Assert.Contains(ShortcutGuide.Filter("F5").SelectMany(g => g.Items), s => s.Label == "Copy / Move");
        Assert.Contains(ShortcutGuide.Filter("recycle").SelectMany(g => g.Items), s => s.Keys == "F8 / Del");
        Assert.Empty(ShortcutGuide.Filter("space zzz"));
    }

    [Fact]
    public void Levels_split_everyday_and_power_features()
    {
        var basic = ShortcutGuide.ForLevel(GuideLevel.Basic).SelectMany(g => g.Items).Select(s => s.Keys).ToList();
        var advanced = ShortcutGuide.ForLevel(GuideLevel.Advanced).SelectMany(g => g.Items).Select(s => s.Keys).ToList();
        Assert.Contains("F5 / F6", basic);
        Assert.Contains("Ctrl+K", basic);
        Assert.Contains("Ctrl+Shift+B", advanced);
        Assert.Contains("Ctrl+Y", advanced);
        Assert.Empty(basic.Intersect(advanced.Where(k => k != "Enter"))); // nothing listed twice
    }

    [Fact]
    public void Search_spans_both_levels()
    {
        var levels = ShortcutGuide.Filter("folder").Select(g => g.Level).Distinct().ToList();
        Assert.Equal(2, levels.Count);
    }

    [Fact]
    public void Matching_a_group_name_keeps_its_rows()
    {
        var two = Assert.Single(ShortcutGuide.Filter("two panels"));
        Assert.Equal(4, two.Items.Count);
    }
}
