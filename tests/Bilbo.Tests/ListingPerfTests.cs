using System.ComponentModel;
using System.Diagnostics;
using Bilbo.Models;
using Xunit.Abstractions;

namespace Bilbo.Tests;

/// <summary>Showing a big listing (flat view) must not freeze the window. Budgets are generous so slow CI machines pass.</summary>
[Trait("Category", "Performance")]
public class ListingPerfTests(ITestOutputHelper output)
{
    /// <summary>A flat view's worth of rows, with names that exercise the logical (digit-aware) sort.</summary>
    static List<FileItem> FlatRows(int count) =>
        Enumerable.Range(0, count).Select(i => Items.File($"photo {i % 997} copy {i}.{(i % 3 == 0 ? "jpg" : "txt")}",
            size: i * 7919L % 100_000, folder: $@"C:\x\sub{i % 211}")).ToList();

    [Fact]
    public void Showing_200k_ranked_rows_stays_fast()
    {
        // Before ranking: about 2.3 s on the UI thread for 200k files (sort 1.2 s + a separate filter pass 1.1 s).
        const double BudgetMs = 400;
        Ui.Run(async () =>
        {
            var tab = new PanelTab(@"C:\x");
            var rows = FlatRows(PanelTab.MaxFlatItems);
            var comparer = tab.NewComparer();
            await Task.Run(() => comparer.Rank(rows)); // LoadAsync does this off the UI thread

            long start = Stopwatch.GetTimestamp();
            tab.SetListing(rows, @"C:\x", null, comparer);
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            output.WriteLine($"UI thread: {ms:0} ms for {rows.Count:N0} rows");

            var plain = new FileComparer("Name", ListSortDirection.Ascending);
            var expected = rows.ToList();
            expected.Sort(plain.Compare);
            Assert.Equal(expected, tab.View.Cast<FileItem>());
            Assert.True(ms < BudgetMs, $"showing took {ms:0} ms; budget {BudgetMs} ms");
        });
    }

    [Fact]
    public void Ranks_are_dropped_once_shown_so_later_changes_sort_by_the_real_values()
    {
        Ui.Run(async () =>
        {
            var tab = new PanelTab(@"C:\x");
            tab.SetSort("Size", ListSortDirection.Ascending);
            var rows = new List<FileItem> { Items.File("a", 1), Items.File("b", 2), Items.File("c", 3) };
            var comparer = tab.NewComparer();
            await Task.Run(() => comparer.Rank(rows));
            tab.SetListing(rows, @"C:\x", null, comparer);

            rows[0].Size = 10; // e.g. the watcher saw "a" grow
            tab.View.Refresh();
            Assert.Equal(["b", "c", "a"], tab.View.Cast<FileItem>().Select(i => i.Name));
        });
    }

    [Fact]
    public void A_sort_changed_while_loading_wins_over_the_ranks()
    {
        Ui.Run(async () =>
        {
            var tab = new PanelTab(@"C:\x");
            var rows = new List<FileItem> { Items.File("a", 3), Items.File("b", 1), Items.File("c", 2) };
            var comparer = tab.NewComparer(); // by name
            await Task.Run(() => comparer.Rank(rows));
            tab.SetSort("Size", ListSortDirection.Ascending); // clicked while the folder was loading
            tab.SetListing(rows, @"C:\x", null, comparer);
            Assert.Equal(["b", "c", "a"], tab.View.Cast<FileItem>().Select(i => i.Name));
        });
    }
}
