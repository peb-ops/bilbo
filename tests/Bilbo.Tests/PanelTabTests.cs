using System.IO;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Tests;

/// <summary>Watcher updates: only the named entries are re-read; existing rows are updated in place.</summary>
public class PanelTabTests
{
    static List<string> Names(PanelTab tab) => tab.View.Cast<FileItem>().Where(i => !i.IsParent).Select(i => i.Name).ToList();

    [Fact]
    public void Adds_removes_and_updates_only_named_entries() => Ui.Run(async () =>
    {
        using var t = new TempDir();
        t.File("a.txt", "1");
        t.File("b.txt", "1");
        var tab = new PanelTab(t.Path);
        Assert.Null(await tab.LoadAsync(t.Path));
        var a = tab.Items.Single(i => i.Name == "a.txt");

        File.Delete(Path.Combine(t.Path, "b.txt"));
        t.File("c.txt", "1");
        File.WriteAllText(Path.Combine(t.Path, "a.txt"), "12345");

        Assert.True(await tab.ApplyChangesAsync(["a.txt", "b.txt", "c.txt"]));
        Assert.Equal(["a.txt", "c.txt"], Names(tab));
        Assert.Same(a, tab.Items.Single(i => i.Name == "a.txt")); // same object: selection survives
        Assert.Equal(5, a.Size);
    });

    [Fact]
    public void Unchanged_entries_not_named_are_left_alone() => Ui.Run(async () =>
    {
        using var t = new TempDir();
        t.File("a.txt");
        var tab = new PanelTab(t.Path);
        await tab.LoadAsync(t.Path);
        t.File("unseen.txt"); // created but not reported
        Assert.True(await tab.ApplyChangesAsync(["a.txt"]));
        Assert.Equal(["a.txt"], Names(tab));
    });

    [Fact]
    public void Case_only_rename_replaces_the_row() => Ui.Run(async () =>
    {
        using var t = new TempDir();
        t.File("readme.md");
        var tab = new PanelTab(t.Path);
        await tab.LoadAsync(t.Path);
        File.Move(Path.Combine(t.Path, "readme.md"), Path.Combine(t.Path, "README.md"));
        Assert.True(await tab.ApplyChangesAsync(["readme.md", "README.md"]));
        Assert.Equal(["README.md"], Names(tab));
    });

    [Fact]
    public void Hidden_entries_follow_the_show_hidden_setting() => Ui.Run(async () =>
    {
        using var t = new TempDir();
        var tab = new PanelTab(t.Path) { ShowHidden = false };
        await tab.LoadAsync(t.Path);
        var h = t.File("hidden.txt");
        File.SetAttributes(h, FileAttributes.Hidden);
        Assert.True(await tab.ApplyChangesAsync(["hidden.txt"]));
        Assert.Empty(Names(tab));
    });

    [Fact]
    public void A_newer_full_load_supersedes_pending_changes() => Ui.Run(async () =>
    {
        using var t = new TempDir();
        var tab = new PanelTab(t.Path);
        await tab.LoadAsync(t.Path);
        t.File("new.txt");
        var apply = tab.ApplyChangesAsync(["new.txt"]);
        await tab.LoadAsync(t.Path);
        Assert.False(await apply);
        Assert.Equal(["new.txt"], Names(tab)); // from the full load, not duplicated
    });

    [Fact]
    public void Filter_applies_to_added_rows() => Ui.Run(async () =>
    {
        using var t = new TempDir();
        var tab = new PanelTab(t.Path);
        await tab.LoadAsync(t.Path);
        tab.Filter = "*.jpg";
        t.File("a.jpg");
        t.File("b.txt");
        await tab.ApplyChangesAsync(["a.jpg", "b.txt"]);
        Assert.Equal(["a.jpg"], Names(tab));
    });
}

public class DirectorySizeTests
{
    [Fact]
    public void Sums_all_files_including_hidden()
    {
        using var t = new TempDir();
        t.File(@"a\1.bin", new string('x', 100));
        var h = t.File(@"a\b\2.bin", new string('x', 50));
        File.SetAttributes(h, FileAttributes.Hidden);
        Assert.Equal(150, PathUtil.DirectorySize(t.Path));
    }

    [Fact]
    public void Cancelled_token_throws()
    {
        using var t = new TempDir();
        t.File("1.bin");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => PathUtil.DirectorySize(t.Path, cts.Token));
    }

    [Fact]
    public void ActualName_returns_real_casing_or_null()
    {
        using var t = new TempDir();
        t.File("MixedCase.TXT");
        Assert.Equal("MixedCase.TXT", PathUtil.ActualName(Path.Combine(t.Path, "mixedcase.txt")));
        Assert.Null(PathUtil.ActualName(Path.Combine(t.Path, "missing.txt")));
    }
}
