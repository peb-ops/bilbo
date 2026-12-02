using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using Bilbo.Services;

namespace Bilbo.Models;

/// <summary>State of one tab in a panel: folder listing, view (sort + filter), and navigation history.</summary>
public sealed class PanelTab : INotifyPropertyChanged
{
    /// <summary>Returned by <see cref="LoadAsync"/> when a newer load replaced this one.</summary>
    public const string Superseded = "\0superseded";

    int loadVersion;
    string folderPath;
    NameFilter filter = new("");

    public PanelTab(string initialPath)
    {
        folderPath = initialPath;
        View = CreateView(Items, NewComparer());
    }

    public ObservableCollection<FileItem> Items { get; private set; } = new();
    public ListCollectionView View { get; private set; }

    public string FolderPath
    {
        get => folderPath;
        private set { folderPath = value; OnChanged(); OnChanged(nameof(Title)); }
    }

    public string Title
    {
        get
        {
            var name = Path.GetFileName(folderPath.TrimEnd('\\'));
            return string.IsNullOrEmpty(name) ? folderPath : name;
        }
    }

    bool isCurrent, isHighlighted, isLocked;

    /// <summary>A locked tab can't be closed and stays on its folder: opening another one opens a new tab.</summary>
    public bool IsLocked
    {
        get => isLocked;
        set { if (isLocked != value) { isLocked = value; OnChanged(); } }
    }

    /// <summary>The tab shown in its panel.</summary>
    public bool IsCurrent
    {
        get => isCurrent;
        set { if (isCurrent != value) { isCurrent = value; OnChanged(); } }
    }

    /// <summary>Current tab of the active panel (gets the accent bar).</summary>
    public bool IsHighlighted
    {
        get => isHighlighted;
        set { if (isHighlighted != value) { isHighlighted = value; OnChanged(); } }
    }

    public Stack<string> Back { get; } = new();
    public Stack<string> Forward { get; } = new();
    public List<string> History { get; } = new();

    public string SortMember { get; private set; } = "Name";
    public ListSortDirection SortDirection { get; private set; } = ListSortDirection.Ascending;
    public bool ShowHidden { get; set; }

    /// <summary>Most files a flat view lists.</summary>
    public const int MaxFlatItems = 200_000;

    bool flatView, spaceMap;
    (string Member, ListSortDirection Direction) sortBeforeSpaceMap = ("Name", ListSortDirection.Ascending);

    /// <summary>Flat view: every file below the folder in one list (a snapshot; not watched).</summary>
    public bool FlatView
    {
        get => flatView;
        set { if (flatView != value) { flatView = value; OnChanged(); } }
    }

    /// <summary>Space map: biggest first (folders and files mixed), with each item's share of the total.</summary>
    public bool SpaceMap
    {
        get => spaceMap;
        set
        {
            if (spaceMap == value) return;
            spaceMap = value;
            if (value)
            {
                sortBeforeSpaceMap = (SortMember, SortDirection);
                SetSort("Size", ListSortDirection.Descending);
            }
            else
            {
                SetSort(sortBeforeSpaceMap.Member, sortBeforeSpaceMap.Direction);
            }
            OnChanged();
        }
    }

    /// <summary>The sort outside the space map (what gets saved and copied to new tabs).</summary>
    public (string Member, ListSortDirection Direction) NormalSort => spaceMap ? sortBeforeSpaceMap : (SortMember, SortDirection);

    /// <summary>Flat view only: why the list is incomplete (cap reached, stopped), else null.</summary>
    public string? LoadNote { get; private set; }
    public string? LastFocusedName { get; set; }

    /// <summary>Quick filter. Plain text matches substrings; wildcards (* ?) match names; ';' separates patterns.</summary>
    public string Filter
    {
        get => filter.Text;
        set
        {
            value ??= "";
            if (value == filter.Text) return;
            filter = new NameFilter(value);
            View.Filter = filter.IsEmpty ? null : Matches; // refreshes; no filter at all is much faster on big lists
            OnChanged();
        }
    }

    public void SetSort(string member, ListSortDirection direction)
    {
        SortMember = member;
        SortDirection = direction;
        View.CustomSort = new FileComparer(member, direction, foldersFirst: !spaceMap);
    }

    /// <summary>
    /// Loads a folder (or, in flat view, all files below it). Returns null on success, an error message,
    /// or <see cref="Superseded"/>. A flat scan reports its running file count and stops early, keeping what it
    /// found, when <paramref name="stopFlat"/> is cancelled.
    /// </summary>
    /// <param name="folderSort">The new folder's own sort, applied together with its listing (the old one isn't re-sorted).</param>
    public async Task<string?> LoadAsync(string dir, IProgress<int>? flatProgress = null, CancellationToken stopFlat = default,
        (string Member, ListSortDirection Direction)? folderSort = null)
    {
        int version = ++loadVersion;
        bool hidden = ShowHidden, flat = flatView;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        var comparer = folderSort is { } fs && !spaceMap ? new FileComparer(fs.Member, fs.Direction) : NewComparer();
        List<FileItem> list;
        string? note = null;
        try
        {
            (list, note) = await Task.Run(() =>
            {
                var result = flat ? EnumerateFlat(dir, hidden, flatProgress, stopFlat) : (Enumerate(dir, hidden), null);
                comparer.Rank(result.Item1); // the expensive comparisons happen here, off the UI thread
                return result;
            });
        }
        catch (Exception ex)
        {
            return version == loadVersion ? ex.Message : Superseded;
        }
        if (version != loadVersion) return Superseded;

        // A fresh collection + view is far faster than mutating a sorted view item by item.
        if (folderSort is { } sort)
        {
            if (spaceMap) sortBeforeSpaceMap = sort; // back to it when the space map closes
            else (SortMember, SortDirection) = sort;
        }
        SetListing(list, dir, note, comparer);
        Perf.Record(flat ? Perf.FlatScan : Perf.FolderLoad, Perf.Since(started)); // read + sort + view, not painting
        return null;
    }

    /// <summary>
    /// Shows a loaded listing. <paramref name="comparer"/> ranked <paramref name="list"/> off the UI thread, so sorting
    /// the view here is cheap (unless the sort changed meanwhile).
    /// </summary>
    internal void SetListing(List<FileItem> list, string dir, string? note, FileComparer comparer)
    {
        Items = new ObservableCollection<FileItem>(list);
        if (!comparer.Sorts(SortMember, SortDirection, !spaceMap)) comparer = NewComparer(); // sort changed while loading
        View = CreateView(Items, comparer);
        comparer.ForgetRanks();
        LoadNote = note;
        FolderPath = dir;
        OnChanged(nameof(View));
    }

    /// <summary>Drops the listing (and any load still running) but keeps history, filter, sort and view. Load again to show it.</summary>
    public void Unload()
    {
        loadVersion++;
        Items = new ObservableCollection<FileItem>();
        View = CreateView(Items, NewComparer());
        LoadNote = null;
        OnChanged(nameof(View));
    }

    public void AddHistory(string path)
    {
        History.RemoveAll(h => PathUtil.Same(h, path));
        History.Insert(0, path);
        if (History.Count > 30) History.RemoveRange(30, History.Count - 30);
    }

    internal FileComparer NewComparer() => new(SortMember, SortDirection, foldersFirst: !spaceMap);

    /// <summary>A view with the given sort and the current filter, built in one pass (not one per property).</summary>
    ListCollectionView CreateView(ObservableCollection<FileItem> items, FileComparer comparer)
    {
        var view = new ListCollectionView(items);
        using (view.DeferRefresh())
        {
            view.CustomSort = comparer;
            view.Filter = filter.IsEmpty ? null : Matches;
        }
        return view;
    }

    bool Matches(object o)
    {
        var f = (FileItem)o;
        return f.IsParent || filter.Matches(f.Name);
    }

    /// <summary>
    /// Watcher update: re-reads only the named entries of the current folder and adds, removes or updates their rows.
    /// Existing rows are updated in place (selection and cursor survive). Returns false if a full load replaced
    /// the listing meanwhile. Note: an updated row keeps its position until the next full load, even if its
    /// new size/date would sort it elsewhere.
    /// </summary>
    public async Task<bool> ApplyChangesAsync(IReadOnlyCollection<string> names)
    {
        int version = loadVersion;
        var items = Items;
        var dir = FolderPath;
        bool hidden = ShowHidden;
        var fresh = await Task.Run(() => names.Select(n => (Name: n, Item: Stat(dir, n, hidden))).ToList());
        if (version != loadVersion || items != Items) return false;

        var index = new Dictionary<string, FileItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in items) if (!i.IsParent) index[i.Name] = i;

        foreach (var (name, item) in fresh)
        {
            index.TryGetValue(name, out var existing);
            if (item == null)
            {
                if (existing != null) { items.Remove(existing); index.Remove(name); }
            }
            else if (existing == null)
            {
                items.Add(item);
                index[item.Name] = item;
            }
            else if (existing.IsDirectory != item.IsDirectory || existing.Name != item.Name) // type or case changed
            {
                items.Remove(existing);
                items.Add(item);
                index[item.Name] = item;
            }
            else
            {
                existing.UpdateFrom(item);
            }
        }
        return true;
    }

    /// <summary>One entry of <paramref name="dir"/> as a row, or null if it is gone or hidden by the current setting.</summary>
    static FileItem? Stat(string dir, string name, bool showHidden)
    {
        try
        {
            var path = Path.Combine(dir, name);
            var actual = PathUtil.ActualName(path); // real casing; null if it doesn't exist
            if (actual == null) return null;
            path = Path.Combine(dir, actual);
            FileSystemInfo fsi = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (!fsi.Exists) return null;
            if (!showHidden && (fsi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) return null;
            return FileItem.From(fsi);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static List<FileItem> Enumerate(string dir, bool showHidden)
    {
        var di = new DirectoryInfo(dir);
        if (!di.Exists) throw new DirectoryNotFoundException($"Folder not found:\n{dir}");

        var list = new List<FileItem>();
        if (di.Parent != null) list.Add(FileItem.CreateParent(di.Parent.FullName));

        var options = new EnumerationOptions
        {
            // Not ignoring: an unreadable folder should report "access denied", not look empty.
            IgnoreInaccessible = false,
            AttributesToSkip = showHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
            ReturnSpecialDirectories = false,
        };
        foreach (var fsi in di.EnumerateFileSystemInfos("*", options))
            list.Add(FileItem.From(fsi));
        return list;
    }

    /// <summary>All files below <paramref name="dir"/> (no folder rows), each tagged with its relative folder.</summary>
    internal static (List<FileItem> Items, string? Note) EnumerateFlat(string dir, bool showHidden, IProgress<int>? progress, CancellationToken stop)
    {
        var di = new DirectoryInfo(dir);
        if (!di.Exists) throw new DirectoryNotFoundException($"Folder not found:\n{dir}");

        var list = new List<FileItem>();
        if (di.Parent != null) list.Add(FileItem.CreateParent(di.Parent.FullName));
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true, // one unreadable subfolder shouldn't fail the whole view
            // Skipped (hidden) folders are not descended into either.
            AttributesToSkip = showHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
            ReturnSpecialDirectories = false,
        };
        int files = 0;
        long nextReport = Environment.TickCount64 + 150;
        string? note = null;
        foreach (var fi in di.EnumerateFiles("*", options))
        {
            if (stop.IsCancellationRequested) { note = $"Stopped after {files:N0} files"; break; }
            if (files == MaxFlatItems) { note = $"Showing the first {MaxFlatItems:N0} files"; break; }
            var item = FileItem.From(fi);
            var relative = Path.GetRelativePath(di.FullName, fi.DirectoryName ?? di.FullName);
            item.RelativeFolder = relative == "." ? "" : relative;
            list.Add(item);
            files++;
            if (Environment.TickCount64 >= nextReport)
            {
                progress?.Report(files);
                nextReport = Environment.TickCount64 + 150;
            }
        }
        return (list, note);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// The last closed tabs and where they were. Positions are taken as each tab is removed, so reopening
/// in reverse order puts every tab back in its place, also after closing several at once.
/// </summary>
public sealed class ClosedTabs<T>(int capacity) where T : class
{
    readonly List<(T Tab, int Index)> closed = new();

    public int Count => closed.Count;

    /// <summary>Removes a tab and remembers it. False if it was already gone.</summary>
    public bool Close(IList<T> tabs, T tab)
    {
        int index = tabs.IndexOf(tab);
        if (index < 0) return false;
        tabs.RemoveAt(index);
        closed.Add((tab, index));
        if (closed.Count > capacity) closed.RemoveAt(0);
        return true;
    }

    /// <summary>Puts the last closed tab back and returns it; null if there is none.</summary>
    public T? Reopen(IList<T> tabs)
    {
        if (closed.Count == 0) return null;
        var (tab, index) = closed[^1];
        closed.RemoveAt(closed.Count - 1);
        tabs.Insert(Math.Min(index, tabs.Count), tab);
        return tab;
    }
}

/// <summary>Which tabs the "close several" commands close. The tab itself and locked tabs always stay.</summary>
public static class TabRules
{
    public static List<T> Others<T>(IReadOnlyList<T> tabs, T tab, Func<T, bool>? locked = null) where T : class =>
        tabs.Contains(tab) ? tabs.Where(t => !t.Equals(tab) && locked?.Invoke(t) != true).ToList() : [];

    public static List<T> ToTheRight<T>(IReadOnlyList<T> tabs, T tab, Func<T, bool>? locked = null) where T : class =>
        tabs.SkipWhile(t => !t.Equals(tab)).Skip(1).Where(t => locked?.Invoke(t) != true).ToList();

    /// <summary>Where a dragged tab goes: the index of the first tab whose middle is right of <paramref name="x"/>.</summary>
    public static int DropIndex(IReadOnlyList<(double Left, double Width)> tabs, double x)
    {
        for (int i = 0; i < tabs.Count; i++)
            if (x < tabs[i].Left + tabs[i].Width / 2) return i;
        return tabs.Count;
    }
}
