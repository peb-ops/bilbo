using System.ComponentModel;
using System.IO;
using System.Text;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Tests;

/// <summary>Select by pattern, sort per folder, recent folders, locked and dragged tabs, the transfer queue, checksums.</summary>
public class QolTests
{
    // ---- Tabs ----

    [Fact]
    public void Close_others_and_to_the_right_leave_locked_tabs()
    {
        string[] tabs = ["a", "b", "c", "d"];
        Func<string, bool> locked = t => t is "a" or "d";
        Assert.Equal(["c"], TabRules.Others(tabs, "b", locked));
        Assert.Equal(["c"], TabRules.ToTheRight(tabs, "b", locked));
    }

    [Fact]
    public void A_dragged_tab_lands_before_the_first_tab_whose_middle_is_right_of_the_mouse()
    {
        (double, double)[] tabs = [(0, 100), (100, 100), (200, 100)];
        Assert.Equal(0, TabRules.DropIndex(tabs, 10));
        Assert.Equal(1, TabRules.DropIndex(tabs, 60));
        Assert.Equal(2, TabRules.DropIndex(tabs, 249));
        Assert.Equal(3, TabRules.DropIndex(tabs, 260));
        Assert.Equal(0, TabRules.DropIndex([], 50));
    }

    // ---- Sort per folder ----

    [Fact]
    public void Folders_remember_their_own_sort_and_others_sort_by_name()
    {
        var saved = new List<FolderSort>();
        var sorts = new FolderSorts(saved);
        sorts.Remember(@"C:\Downloads", "Modified", ListSortDirection.Descending);

        Assert.Equal(("Modified", ListSortDirection.Descending), sorts.For(@"c:\downloads\"));
        Assert.Equal(("Name", ListSortDirection.Ascending), sorts.For(@"C:\Downloads\sub"));
        Assert.Single(saved); // lives in the settings

        sorts.Remember(@"C:\Downloads", "Name", ListSortDirection.Ascending); // back to the default: forgotten
        Assert.Empty(saved);
    }

    [Fact]
    public void Folder_sorts_keep_the_most_recent()
    {
        var saved = new List<FolderSort>();
        var sorts = new FolderSorts(saved);
        for (int i = 0; i < FolderSorts.Max + 5; i++) sorts.Remember($@"C:\f{i}", "Size", ListSortDirection.Descending);
        sorts.Remember(@"C:\f0", "Size", ListSortDirection.Ascending); // was dropped; now newest again
        Assert.Equal(FolderSorts.Max, saved.Count);
        Assert.Equal(("Size", ListSortDirection.Ascending), sorts.For(@"C:\f0"));
        Assert.Equal(("Name", ListSortDirection.Ascending), sorts.For(@"C:\f5")); // the oldest left: pushed out by f0
        Assert.Equal(("Size", ListSortDirection.Descending), sorts.For(@"C:\f6"));
    }

    [Fact]
    public void A_loaded_folder_shows_in_its_own_sort() => Ui.Run(async () =>
    {
        using var dir = new TempDir();
        dir.File("b.txt", "12345");
        dir.File("a.txt", "1");
        var tab = new PanelTab(dir.Path);
        await tab.LoadAsync(dir.Path, folderSort: ("Size", ListSortDirection.Descending));
        Assert.Equal(("Size", ListSortDirection.Descending), (tab.SortMember, tab.SortDirection));
        Assert.Equal(["b.txt", "a.txt"], tab.View.Cast<FileItem>().Where(i => !i.IsParent).Select(i => i.Name));
    });

    [Fact]
    public void A_folder_sort_while_in_the_space_map_waits_until_it_closes() => Ui.Run(async () =>
    {
        using var dir = new TempDir();
        dir.File("a.txt");
        var tab = new PanelTab(dir.Path) { SpaceMap = true };
        await tab.LoadAsync(dir.Path, folderSort: ("Modified", ListSortDirection.Ascending));
        Assert.Equal("Size", tab.SortMember); // the space map keeps biggest first
        tab.SpaceMap = false;
        Assert.Equal(("Modified", ListSortDirection.Ascending), (tab.SortMember, tab.SortDirection));
    });

    // ---- Recent folders ----

    [Fact]
    public void Recent_folders_are_newest_first_without_duplicates_and_capped()
    {
        var list = new List<string>();
        var recent = new RecentFolders(list);
        recent.Add(@"C:\a");
        recent.Add(@"C:\b");
        recent.Add(@"c:\A\"); // same folder
        Assert.Equal([@"c:\A\", @"C:\b"], list);

        for (int i = 0; i < RecentFolders.Max + 3; i++) recent.Add($@"D:\x{i}");
        Assert.Equal(RecentFolders.Max, list.Count);
        Assert.Equal($@"D:\x{RecentFolders.Max + 2}", list[0]);
    }

    [Fact]
    public void Recent_folders_match_every_word()
    {
        var recent = new RecentFolders([@"C:\work\bilbo\docs", @"C:\work\frodo", @"D:\photos\2024"]);
        Assert.Equal([@"C:\work\bilbo\docs"], recent.Matching("work docs", 5));
        Assert.Equal(2, recent.Matching("WORK", 5).Count);
        Assert.Single(recent.Matching("", 1));
    }

    // ---- Select by pattern ----

    [Fact]
    public void Masks_pick_files_and_backslash_masks_pick_folders()
    {
        FileItem[] items =
        [
            FileItem.CreateParent(@"C:\"), Items.File("a.jpg"), Items.File("b.PNG"), Items.File("c.txt"),
            Items.Dir("2024 trip"), Items.Dir("jpg"),
        ];
        Assert.Equal(["a.jpg", "b.PNG"], NameFilter.Pick(items, "*.jpg; *.png").Select(i => i.Name));
        Assert.Equal(["2024 trip"], NameFilter.Pick(items, @"2024*\").Select(i => i.Name));
        Assert.Equal(["a.jpg", "2024 trip"], NameFilter.Pick(items, @"*.jpg;2024*\").Select(i => i.Name));
        Assert.Equal(5, NameFilter.Pick(items, @"*;*\").Count); // never ".."
        Assert.Empty(NameFilter.Pick(items, ""));
    }

    // ---- Transfer queue ----

    [Fact]
    public void Transfers_run_one_at_a_time_in_order() => Ui.Run(async () =>
    {
        var queue = new TransferQueue();
        var log = new List<string>();
        var firstGate = new TaskCompletionSource<bool>();
        int running = 0, most = 0;

        async Task<bool> Job(string name, Task gate)
        {
            most = Math.Max(most, ++running);
            log.Add("start " + name);
            await gate;
            log.Add("end " + name);
            running--;
            return true;
        }

        var a = queue.RunAsync("a", () => Job("a", firstGate.Task));
        var b = queue.RunAsync("b", () => Job("b", Task.CompletedTask));
        var c = queue.RunAsync("c", () => Job("c", Task.CompletedTask));
        Assert.Equal("a", queue.Running);
        Assert.Equal(["b", "c"], queue.Waiting);

        firstGate.SetResult(true);
        Assert.True(await a && await b && await c);
        Assert.Equal(["start a", "end a", "start b", "end b", "start c", "end c"], log);
        Assert.Equal(1, most);
        Assert.Null(queue.Running);
    });

    [Fact]
    public void Cancelling_drops_only_the_waiting_transfers() => Ui.Run(async () =>
    {
        var queue = new TransferQueue();
        var gate = new TaskCompletionSource<bool>();
        bool bRan = false;
        var finished = new List<(string, bool)>();
        queue.Finished += (d, _, ok) => finished.Add((d, ok));

        var a = queue.RunAsync("a", async () => { await gate.Task; return true; });
        var b = queue.RunAsync("b", () => { bRan = true; return Task.FromResult(true); });
        queue.CancelWaiting();
        Assert.False(await b);
        gate.SetResult(true);
        Assert.True(await a);
        Assert.False(bRan);
        Assert.Equal([("a", true)], finished);
    });

    [Fact]
    public void A_failing_transfer_lets_the_next_one_run() => Ui.Run(async () =>
    {
        var queue = new TransferQueue();
        var a = queue.RunAsync("a", () => throw new IOException("disk gone"));
        var b = queue.RunAsync("b", () => Task.FromResult(true));
        await Assert.ThrowsAsync<IOException>(() => a);
        Assert.True(await b);
    });

    // ---- Checksums ----

    [Fact]
    public async Task Hashes_match_the_known_values()
    {
        using var dir = new TempDir();
        var path = dir.File("abc.txt", "abc");
        var h = await Checksums.ComputeAsync(path);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", h.Sha256);
        Assert.Equal("a9993e364706816aba3e25717850c26c9cd0d89d", h.Sha1);
        Assert.Equal("900150983cd24fb0d6963f7d28e17f72", h.Md5);

        Assert.Equal("SHA-256", h.Match(" BA7816BF 8F01CFEA 414140DE 5DAE2223 B00361A3 96177A9C B410FF61 F20015AD "));
        Assert.Equal("MD5", h.Match("90:01:50:98:3c:d2:4f:b0:d6:96:3f:7d:28:e1:7f:72"));
        Assert.Null(h.Match("900150983cd24fb0d6963f7d28e17f73"));
        Assert.Null(h.Match(""));
    }

    [Fact]
    public async Task Hashing_reads_big_files_in_pieces_and_reports_progress()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "big.bin");
        var data = new byte[3 * (1 << 20) + 17];
        new Random(1).NextBytes(data);
        await File.WriteAllBytesAsync(path, data);

        long last = 0;
        var h = await Checksums.ComputeAsync(path, new SyncProgress<long>(b => last = b));
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant(), h.Sha256);
        Assert.Equal(data.Length, last);
    }

    [Fact]
    public void Checksum_lists_in_both_common_formats_are_read()
    {
        var lines = new[]
        {
            "# made by sha256sum",
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad  abc.txt",
            "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD *sub dir/with space.bin",
            "SHA256 (other.iso) = ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            "MD5 (old.zip) = 900150983cd24fb0d6963f7d28e17f72",
            "not a checksum line",
        };
        var entries = Checksums.ParseList(lines);
        Assert.Equal(["abc.txt", "sub dir/with space.bin", "other.iso", "old.zip"], entries.Select(e => e.FileName));
        Assert.All(entries, e => Assert.Equal(e.Hash, e.Hash.ToLowerInvariant()));
    }

    [Fact]
    public void A_list_with_only_a_hash_is_for_the_file_it_is_named_after()
    {
        var entries = Checksums.ParseList(["900150983cd24fb0d6963f7d28e17f72"], defaultName: "Bilbo.exe");
        Assert.Equal([new ChecksumEntry("900150983cd24fb0d6963f7d28e17f72", "Bilbo.exe")], entries);
        Assert.True(Checksums.IsList(@"C:\x\Bilbo.exe.sha256"));
        Assert.True(Checksums.IsList(@"C:\x\SHA256SUMS"));
        Assert.False(Checksums.IsList(@"C:\x\notes.txt"));
    }

    /// <summary>Progress that reports right away (Progress&lt;T&gt; posts to the thread pool).</summary>
    sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
