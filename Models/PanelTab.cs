using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.IO.Enumeration;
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
    string filter = "";
    string[] filterParts = [];

    public PanelTab(string initialPath)
    {
        folderPath = initialPath;
        View = CreateView(Items);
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

    bool isCurrent, isHighlighted;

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
    public string? LastFocusedName { get; set; }

    /// <summary>Quick filter. Plain text matches substrings; wildcards (* ?) match names; ';' separates patterns.</summary>
    public string Filter
    {
        get => filter;
        set
        {
            value ??= "";
            if (value == filter) return;
            filter = value;
            filterParts = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            View.Refresh();
            OnChanged();
        }
    }

    public void SetSort(string member, ListSortDirection direction)
    {
        SortMember = member;
        SortDirection = direction;
        View.CustomSort = new FileComparer(member, direction);
    }

    /// <summary>Loads a folder. Returns null on success, an error message, or <see cref="Superseded"/>.</summary>
    public async Task<string?> LoadAsync(string dir)
    {
        int version = ++loadVersion;
        bool hidden = ShowHidden;
        List<FileItem> list;
        try
        {
            list = await Task.Run(() => Enumerate(dir, hidden));
        }
        catch (Exception ex)
        {
            return version == loadVersion ? ex.Message : Superseded;
        }
        if (version != loadVersion) return Superseded;

        // A fresh collection + view is far faster than mutating a sorted view item by item.
        Items = new ObservableCollection<FileItem>(list);
        View = CreateView(Items);
        FolderPath = dir;
        OnChanged(nameof(View));
        return null;
    }

    public void AddHistory(string path)
    {
        History.RemoveAll(h => PathUtil.Same(h, path));
        History.Insert(0, path);
        if (History.Count > 30) History.RemoveRange(30, History.Count - 30);
    }

    ListCollectionView CreateView(ObservableCollection<FileItem> items) => new(items)
    {
        CustomSort = new FileComparer(SortMember, SortDirection),
        Filter = Matches,
    };

    bool Matches(object o)
    {
        var f = (FileItem)o;
        if (f.IsParent || filterParts.Length == 0) return true;
        foreach (var part in filterParts)
        {
            bool wildcard = part.Contains('*') || part.Contains('?');
            if (wildcard ? FileSystemName.MatchesWin32Expression(part, f.Name, ignoreCase: true)
                         : f.Name.Contains(part, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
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

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
