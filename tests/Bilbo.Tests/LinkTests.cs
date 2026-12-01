using System.IO;
using Bilbo.Services;
using Xunit;

namespace Bilbo.Tests;

public class LinkTests
{
    [Fact]
    public void Junction_to_a_local_folder_shows_its_contents()
    {
        using var t = new TempDir();
        var target = Directory.CreateDirectory(Path.Combine(t.Path, "real")).FullName;
        File.WriteAllText(Path.Combine(target, "a.txt"), "hi");
        var link = Path.Combine(t.Path, "link");

        Assert.Equal(LinkKind.Junction, Links.Create(link, target));

        Assert.True(Links.IsLink(link));
        Assert.Equal("hi", File.ReadAllText(Path.Combine(link, "a.txt")));
        Assert.Equal(target, new DirectoryInfo(link).LinkTarget);
    }

    [Fact]
    public void Existing_name_is_never_overwritten()
    {
        using var t = new TempDir();
        var target = Directory.CreateDirectory(Path.Combine(t.Path, "real")).FullName;
        var existing = Directory.CreateDirectory(Path.Combine(t.Path, "taken")).FullName;

        Assert.Throws<IOException>(() => Links.Create(existing, target));
        Assert.False(Links.IsLink(existing));
    }

    [Fact]
    public void Free_name_adds_link_suffix_when_taken()
    {
        using var t = new TempDir();
        var src = Directory.CreateDirectory(Path.Combine(t.Path, "src")).FullName;
        var dest = Directory.CreateDirectory(Path.Combine(t.Path, "dest")).FullName;
        var target = Path.Combine(src, "notes.txt");
        File.WriteAllText(target, "");

        Assert.Equal(Path.Combine(dest, "notes.txt"), Links.LinkPath(target, dest, true));
        File.WriteAllText(Path.Combine(dest, "notes.txt"), "");
        Assert.Equal(Path.Combine(dest, "notes - Link.txt"), Links.LinkPath(target, dest, true));
        File.WriteAllText(Path.Combine(dest, "notes - Link.txt"), "");
        Assert.Equal(Path.Combine(dest, "notes - Link (2).txt"), Links.LinkPath(target, dest, true));
    }

    [Fact]
    public void Remove_refuses_a_real_folder()
    {
        using var t = new TempDir();
        var real = Directory.CreateDirectory(Path.Combine(t.Path, "real")).FullName;
        Assert.Throws<IOException>(() => Links.Remove(real));
        Assert.True(Directory.Exists(real));
    }

    [Fact]
    public async Task Undo_removes_the_link_and_keeps_the_target_contents()
    {
        using var t = new TempDir();
        var target = Directory.CreateDirectory(Path.Combine(t.Path, "real")).FullName;
        var file = Path.Combine(target, "keep.txt");
        File.WriteAllText(file, "keep");
        var link = Path.Combine(t.Path, "link");
        Links.Create(link, target);

        var entry = UndoEntry.Create(UndoKind.Link, [(target, link)])!;
        Assert.Empty(Undo.Check(entry));
        var result = await Undo.RunAsync(entry, IntPtr.Zero);

        Assert.True(result.Complete, result.Error);
        Assert.False(Undo.Exists(link));
        Assert.Equal("keep", File.ReadAllText(file));
    }

    [Fact]
    public void Undo_check_refuses_when_a_real_folder_replaced_the_link()
    {
        using var t = new TempDir();
        var target = Directory.CreateDirectory(Path.Combine(t.Path, "real")).FullName;
        var link = Path.Combine(t.Path, "link");
        Links.Create(link, target);
        var entry = UndoEntry.Create(UndoKind.Link, [(target, link)])!;

        Directory.Delete(link);
        Directory.CreateDirectory(link);

        Assert.NotEmpty(Undo.Check(entry));
    }
}
