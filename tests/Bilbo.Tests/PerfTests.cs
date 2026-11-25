using System.Diagnostics;
using System.IO;
using Bilbo.Services;
using Xunit.Abstractions;

namespace Bilbo.Tests;

public class PerfTests
{
    [Fact]
    public void Summary_has_count_last_median_p95_and_worst()
    {
        var stats = new Perf.OpStats();
        foreach (var ms in Enumerable.Range(1, 100).Reverse()) stats.Add(ms); // last added: 1
        var s = stats.Summary("x");
        Assert.Equal(100, s.Count);
        Assert.Equal(1, s.Last);
        Assert.Equal(50, s.Median);
        Assert.Equal(95, s.P95);
        Assert.Equal(100, s.Max);
    }

    [Fact]
    public void Percentiles_cover_the_latest_window_but_worst_covers_everything()
    {
        var stats = new Perf.OpStats();
        stats.Add(10_000); // old outlier, pushed out of the window below
        for (int i = 0; i < Perf.OpStats.Window; i++) stats.Add(5);
        var s = stats.Summary("x");
        Assert.Equal(Perf.OpStats.Window + 1, s.Count);
        Assert.Equal(5, s.P95);
        Assert.Equal(10_000, s.Max);
    }

    [Fact]
    public void Recorded_operations_show_up_in_summaries()
    {
        var name = "test-op-" + Guid.NewGuid();
        Perf.Record(name, 3);
        Perf.Record(name, 7);
        var s = Assert.Single(Perf.Summaries(), o => o.Name == name);
        Assert.Equal(2, s.Count);
        Assert.Equal(7, s.Max);
    }

    [Fact]
    public void Cpu_percent_is_a_share_of_all_cores()
    {
        var before = new ProcessSnapshot(1000, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var after = before with { TickMs = 2000, CpuMs = 500.0 * Environment.ProcessorCount }; // half of every core
        Assert.Equal(50, ProcessSnapshot.CpuPercent(before, after), 3);
        Assert.Equal(0, ProcessSnapshot.CpuPercent(after, after)); // no time passed
    }

    [Fact]
    public void Helper_stats_survive_the_pipe_format()
    {
        var stats = new HelperStats(ProcessSnapshot.Take(),
            [new DriveStats(@"C:\", 1_234_567, 98_765_432), new DriveStats(@"D:\", 5, 6)], 42,
            [new OpSummary("Index search", 3, 1.5, 2, 9.25, 12)]);
        using var stream = new MemoryStream();
        stats.Write(new BinaryWriter(stream));
        stream.Position = 0;
        var back = HelperStats.Read(new BinaryReader(stream));

        Assert.Equal(stats.Process, back.Process);
        Assert.Equal(stats.Drives, back.Drives);
        Assert.Equal(42, back.JournalChanges);
        Assert.Equal(stats.Operations, back.Operations);
        Assert.Equal(stream.Length, stream.Position); // nothing left over
    }

    [Fact]
    public void Index_size_estimate_grows_with_entries()
    {
        var index = new FileIndex(@"C:\", 5);
        long empty = index.ApproxBytes;
        for (ulong i = 0; i < 10_000; i++) index.Set(100 + i, 5, $"file{i}.txt", 0);
        Assert.True(index.ApproxBytes > empty + 10_000 * 40, $"{index.ApproxBytes} bytes for 10k entries");
    }
}

/// <summary>Guards against big slowdowns of instant search. Budgets are generous so slow CI machines pass.</summary>
[Trait("Category", "Performance")]
public class IndexPerformanceTests(ITestOutputHelper output)
{
    const int Folders = 1_000, FilesPerFolder = 1_000; // 1M files + 1k folders
    const double BudgetMs = 750;

    static readonly Lazy<FileIndex> Big = new(() =>
    {
        const ulong Root = 5;
        var index = new FileIndex(@"C:\", Root);
        ulong frn = 100;
        for (int f = 0; f < Folders; f++)
        {
            ulong folder = frn++;
            index.Set(folder, Root, $"folder{f}", (uint)FileAttributes.Directory);
            for (int i = 0; i < FilesPerFolder; i++)
                index.Set(frn++, folder, $"document {f}-{i}.{(i % 10 == 0 ? "log" : "txt")}", 0);
        }
        return index;
    });

    [Theory]
    [InlineData("document 123-45")]   // substring, few hits
    [InlineData("doc")]               // everything matches: worst case for ranking
    [InlineData("*.log")]             // wildcard
    [InlineData("zzz-not-there")]     // full scan, no hits
    public void Search_of_a_million_entries_stays_fast(string query)
    {
        var index = Big.Value;
        Assert.Equal(Folders * (FilesPerFolder + 1), index.Count);
        index.Search(new IndexQuery(query), 200); // warm-up (JIT, thread pool)

        var times = new List<double>();
        for (int run = 0; run < 5; run++)
        {
            long start = Stopwatch.GetTimestamp();
            index.Search(new IndexQuery(query), 200);
            times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        times.Sort();
        double median = times[times.Count / 2];
        output.WriteLine($"'{query}': median {median:0.0} ms (runs: {string.Join(", ", times.Select(t => t.ToString("0.0")))})");
        Assert.True(median < BudgetMs, $"'{query}' took {median:0} ms (median of 5); budget {BudgetMs} ms");
    }
}
