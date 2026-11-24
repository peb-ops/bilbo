using Bilbo.Models;

namespace Bilbo.Tests;

public class NameFilterTests
{
    [Theory]
    [InlineData("", "anything.txt", true)]
    [InlineData("rep", "Report.pdf", true)]          // substring, case-insensitive
    [InlineData("rep", "notes.txt", false)]
    [InlineData("*.jpg", "a.JPG", true)]             // wildcard matches whole name
    [InlineData("*.jpg", "a.jpg.bak", false)]
    [InlineData("*.jpg;*.png", "b.png", true)]       // alternatives
    [InlineData(" *.jpg ; doc ", "my doc.txt", true)] // parts are trimmed
    [InlineData("a?c", "abc", true)]
    [InlineData("a?c", "abbc", false)]
    public void Matches(string filter, string name, bool expected) =>
        Assert.Equal(expected, new NameFilter(filter).Matches(name));
}

public class FolderCompareTests
{
    static readonly DateTime T = new(2026, 5, 1, 10, 0, 0);

    [Fact]
    public void Missing_on_either_side_is_selected()
    {
        var (l, r) = FolderCompare.Compare([Items.File("only-left.txt"), Items.Dir("left-dir")], [Items.File("only-right.txt")]);
        Assert.Equal(["only-left.txt", "left-dir"], l);
        Assert.Equal(["only-right.txt"], r);
    }

    [Fact]
    public void Newer_side_is_selected_beyond_two_seconds()
    {
        var (l, r) = FolderCompare.Compare(
            [Items.File("a", modified: T.AddSeconds(5)), Items.File("b", modified: T)],
            [Items.File("a", modified: T), Items.File("b", modified: T.AddMinutes(1))]);
        Assert.Equal(["a"], l);
        Assert.Equal(["b"], r);
    }

    [Fact]
    public void Within_tolerance_and_same_size_is_equal()
    {
        var (l, r) = FolderCompare.Compare([Items.File("a", 10, T.AddSeconds(2))], [Items.File("A", 10, T)]);
        Assert.Empty(l);
        Assert.Empty(r);
    }

    [Fact]
    public void Same_date_different_size_selects_both()
    {
        var (l, r) = FolderCompare.Compare([Items.File("a", 10, T)], [Items.File("a", 11, T)]);
        Assert.Equal(["a"], l);
        Assert.Equal(["a"], r);
    }

    [Fact]
    public void Folders_present_on_both_sides_are_not_compared()
    {
        var (l, r) = FolderCompare.Compare([Items.Dir("d")], [Items.Dir("d")]);
        Assert.Empty(l);
        Assert.Empty(r);
    }
}
