using System.Collections.ObjectModel;
using Bilbo.Models;

namespace Bilbo.Tests;

/// <summary>Rules behind the tab context menu.</summary>
public class TabMenuTests
{
    static readonly string[] Tabs = ["a", "b", "c", "d"];

    [Fact]
    public void Close_others_keeps_only_the_clicked_tab()
    {
        Assert.Equal(["a", "c", "d"], TabRules.Others(Tabs, "b"));
        Assert.Empty(TabRules.Others(["a"], "a"));
    }

    [Fact]
    public void Close_to_the_right_keeps_the_clicked_tab_and_those_before_it()
    {
        Assert.Equal(["c", "d"], TabRules.ToTheRight(Tabs, "b"));
        Assert.Empty(TabRules.ToTheRight(Tabs, "d"));
    }

    [Fact]
    public void Nothing_closes_if_the_clicked_tab_is_already_gone()
    {
        Assert.Empty(TabRules.Others(Tabs, "x"));
        Assert.Empty(TabRules.ToTheRight(Tabs, "x"));
    }

    [Fact]
    public void Remove_from_favorites_finds_the_folder_inside_groups()
    {
        var outer = FavoriteNode.ForGroup("Outer");
        var inner = FavoriteNode.ForGroup("Inner");
        outer.Children.Add(inner);
        inner.Children.Add(FavoriteNode.ForFolder(@"C:\work"));
        var root = new ObservableCollection<FavoriteNode> { outer, FavoriteNode.ForFolder(@"C:\other") };

        Assert.True(FavoriteTree.RemovePath(root, @"c:\WORK\"));
        Assert.Empty(inner.Children);
        Assert.Equal(2, root.Count); // groups and other favorites stay
        Assert.False(FavoriteTree.RemovePath(root, @"C:\work"));
    }
}
