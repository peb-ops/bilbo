using System.IO;
using Bilbo.Models;

namespace Bilbo.Tests;

public class FolderTreeTests
{
    static (FolderTree Tree, FolderNode Root) TreeAt(string path, bool showHidden = false)
    {
        var tree = new FolderTree(showHidden);
        var root = FolderNode.Drive(tree, path, "Test", null, "", 0);
        tree.SetDrives([root]);
        return (tree, root);
    }

    static string[] Names(FolderNode node) => node.Children.Select(c => c.Name).ToArray();

    [Fact]
    public async Task Folders_are_read_only_when_opened_and_in_natural_order()
    {
        using var t = new TempDir();
        t.Sub("b10"); t.Sub("b2"); t.Sub("a");
        t.File("file.txt");
        var (_, root) = TreeAt(t.Path);

        Assert.Equal(["Loading…"], Names(root)); // nothing read yet
        await root.LoadAsync();
        Assert.Equal(["a", "b2", "b10"], Names(root)); // folders only, Explorer's order
    }

    [Fact]
    public async Task Reveal_opens_the_tree_down_to_the_folder_and_marks_only_it_current()
    {
        using var t = new TempDir();
        var deep = Path.Combine(t.Sub("one"), "two", "three");
        Directory.CreateDirectory(deep);
        t.Sub("other");
        var (tree, root) = TreeAt(t.Path);

        var node = await tree.RevealAsync(deep);
        Assert.NotNull(node);
        Assert.Equal("three", node!.Name);
        Assert.True(node.IsCurrent);
        var one = root.Children.Single(c => c.Name == "one");
        Assert.True(root.Expanded && one.Expanded && one.Children.Single().Expanded);

        var other = await tree.RevealAsync(Path.Combine(t.Path, "other"));
        Assert.True(other!.IsCurrent);
        Assert.False(node.IsCurrent);
    }

    [Fact]
    public async Task Without_following_it_only_finds_folders_already_open()
    {
        using var t = new TempDir();
        var sub = t.Sub("sub");
        var (tree, root) = TreeAt(t.Path);

        Assert.Null(await tree.RevealAsync(sub, expand: false));
        Assert.False(root.Expanded);

        await tree.RevealAsync(sub); // opens it
        Assert.NotNull(await tree.RevealAsync(sub, expand: false));
    }

    [Fact]
    public async Task Hidden_folders_follow_the_setting_and_reload_keeps_open_nodes()
    {
        using var t = new TempDir();
        var hidden = t.Sub("secret");
        new DirectoryInfo(hidden).Attributes |= FileAttributes.Hidden;
        var visible = t.Sub("visible");
        Directory.CreateDirectory(Path.Combine(visible, "inner"));
        var (tree, root) = TreeAt(t.Path);

        var inner = await tree.RevealAsync(Path.Combine(visible, "inner"));
        Assert.Equal(["visible"], Names(root));

        await tree.SetShowHiddenAsync(true);
        Assert.Equal(["secret", "visible"], Names(root));
        var keptVisible = root.Children.Single(c => c.Name == "visible");
        Assert.True(keptVisible.Expanded);
        Assert.Same(inner, keptVisible.Children.Single()); // same node: still marked current, still open
    }

    [Fact]
    public async Task Reopening_a_folder_picks_up_new_and_removed_subfolders()
    {
        using var t = new TempDir();
        var gone = t.Sub("gone");
        var (_, root) = TreeAt(t.Path);
        root.Expanded = true;
        await root.LoadAsync();
        Assert.Equal(["gone"], Names(root));

        Directory.Delete(gone);
        t.Sub("new");
        root.Expanded = false;
        root.Expanded = true;
        for (int i = 0; i < 50 && Names(root).SequenceEqual(["gone"]); i++) await Task.Delay(20);
        Assert.Equal(["new"], Names(root));
    }
}
