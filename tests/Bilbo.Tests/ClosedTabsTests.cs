using System.ComponentModel;
using Bilbo.Models;

namespace Bilbo.Tests;

public class ClosedTabsTests
{
    [Fact]
    public void Tabs_closed_together_come_back_one_by_one_in_their_old_places()
    {
        var tabs = new List<string> { "a", "b", "c", "d" };
        var closed = new ClosedTabs<string>(10);
        foreach (var t in TabRules.Others(tabs, "b")) Assert.True(closed.Close(tabs, t));
        Assert.Equal(["b"], tabs);

        Assert.Equal("d", closed.Reopen(tabs));
        Assert.Equal(["b", "d"], tabs);
        Assert.Equal("c", closed.Reopen(tabs));
        Assert.Equal(["b", "c", "d"], tabs);
        Assert.Equal("a", closed.Reopen(tabs));
        Assert.Equal(["a", "b", "c", "d"], tabs);
        Assert.Null(closed.Reopen(tabs));
    }

    [Fact]
    public void Only_the_last_ones_are_kept()
    {
        var tabs = new List<string> { "a", "b", "c", "d" };
        var closed = new ClosedTabs<string>(2);
        foreach (var t in new[] { "a", "b", "c" }) closed.Close(tabs, t);
        Assert.Equal(2, closed.Count);
        Assert.Equal("c", closed.Reopen(tabs));
        Assert.Equal("b", closed.Reopen(tabs));
        Assert.Null(closed.Reopen(tabs));
    }

    [Fact]
    public void Closing_twice_counts_once_and_a_missing_place_becomes_the_end()
    {
        var tabs = new List<string> { "a", "b", "c" };
        var closed = new ClosedTabs<string>(10);
        Assert.True(closed.Close(tabs, "c"));
        Assert.False(closed.Close(tabs, "c"));
        tabs.Remove("b");
        Assert.Equal("c", closed.Reopen(tabs));
        Assert.Equal(["a", "c"], tabs);
        Assert.Equal(0, closed.Count);
    }

    [Fact]
    public void An_unloaded_tab_frees_its_list_and_keeps_its_history_filter_and_sort() => Ui.Run(async () =>
    {
        using var t = new TempDir();
        t.File("a.txt");
        t.File("b.log");
        var tab = new PanelTab(t.Path) { Filter = "*.txt" };
        tab.SetSort("Size", ListSortDirection.Descending);
        tab.Back.Push(@"C:\");
        tab.AddHistory(t.Path);
        await tab.LoadAsync(t.Path);
        Assert.NotEmpty(tab.Items);

        tab.Unload();
        Assert.Empty(tab.Items);

        Assert.Null(await tab.LoadAsync(tab.FolderPath));
        Assert.Equal(["a.txt"], tab.View.Cast<FileItem>().Where(i => !i.IsParent).Select(i => i.Name));
        Assert.Equal(("Size", ListSortDirection.Descending), (tab.SortMember, tab.SortDirection));
        Assert.Equal([@"C:\"], tab.Back);
        Assert.Equal([t.Path], tab.History);
    });
}
