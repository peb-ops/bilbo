using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using Bilbo.Services;

namespace Bilbo.Models;

/// <summary>
/// The sidebar's folder tree: drives at the top, subfolders read only when a node is first expanded
/// (in the background, so slow or network drives don't block the window).
/// </summary>
public sealed class FolderTree
{
    int revealVersion;
    FolderNode? current;

    public ObservableCollection<FolderNode> Roots { get; } = new();
    public bool ShowHidden { get; private set; }

    public FolderTree(bool showHidden) => ShowHidden = showHidden;

    /// <summary>
    /// Drive list changed (USB plugged in, etc.): keeps existing drive nodes and their expanded folders.
    /// Returns whether a drive was added.
    /// </summary>
    public bool SetDrives(IReadOnlyList<FolderNode> drives)
    {
        bool added = false;
        for (int i = Roots.Count - 1; i >= 0; i--)
            if (!drives.Any(d => PathUtil.Same(d.Path, Roots[i].Path))) Roots.RemoveAt(i);
        for (int i = 0; i < drives.Count; i++)
        {
            var existing = Roots.FirstOrDefault(r => PathUtil.Same(r.Path, drives[i].Path));
            if (existing == null) { Roots.Insert(Math.Min(i, Roots.Count), drives[i]); added = true; }
            else existing.UpdateDrive(drives[i]);
        }
        return added;
    }

    /// <summary>Re-reads every loaded folder, keeping what is expanded.</summary>
    public async Task SetShowHiddenAsync(bool showHidden)
    {
        ShowHidden = showHidden;
        foreach (var node in Roots.ToList()) await node.ReloadLoadedAsync();
    }

    /// <summary>
    /// Marks <paramref name="path"/> current and returns its node. With <paramref name="expand"/>, opens the tree down
    /// to it (reading folders as needed); without, only finds it among folders already open. Null if not reachable
    /// (e.g. a hidden folder while hidden ones are off). A newer call makes an older one stop.
    /// </summary>
    public async Task<FolderNode?> RevealAsync(string path, bool expand = true)
    {
        int version = ++revealVersion;
        var node = Roots.Where(r => PathUtil.Same(r.Path, path) || IsInside(path, r.Path!)).MaxBy(r => r.Path!.Length);
        if (node != null)
        {
            var rest = Path.GetRelativePath(node.Path!, path);
            if (rest != ".")
                foreach (var part in rest.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!expand && !node.Expanded) { node = null; break; }
                    await node.LoadAsync();
                    if (version != revealVersion) return null;
                    node.ExpandLoaded();
                    node = node.Children.FirstOrDefault(c => string.Equals(c.Name, part, StringComparison.OrdinalIgnoreCase));
                    if (node == null) break;
                }
        }
        if (version != revealVersion) return null;
        if (current != null) current.IsCurrent = false;
        current = node;
        if (node != null) node.IsCurrent = true;
        return node;
    }

    static bool IsInside(string path, string folder)
    {
        var prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Subfolders of <paramref name="path"/>, in Explorer's order; empty if it can't be read.</summary>
    public static List<string> ListFolders(string path, bool showHidden)
    {
        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = showHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
            };
            var names = Directory.EnumerateDirectories(path, "*", options).Select(Path.GetFileName).OfType<string>().ToList();
            names.Sort(FileComparer.StrCmpLogicalW);
            return names;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }
}

/// <summary>A drive or folder in the <see cref="FolderTree"/>. "Loading…" placeholder child until first expanded.</summary>
public sealed class FolderNode : INotifyPropertyChanged
{
    readonly FolderTree tree;
    bool expanded, isCurrent, loaded;
    Task? loading;
    string freeText = "";
    double usedWidth;

    FolderNode(FolderTree tree, string? path, string name)
    {
        this.tree = tree;
        Path = path;
        Name = name;
        if (path != null) Children.Add(new FolderNode(tree, null, "Loading…"));
    }

    public static FolderNode Folder(FolderTree tree, string path) =>
        new(tree, path, System.IO.Path.GetFileName(path.TrimEnd('\\')));

    public static FolderNode Drive(FolderTree tree, string root, string label, ImageSource? icon, string freeText, double usedWidth) =>
        new(tree, root, label) { IsDrive = true, Icon = icon, freeText = freeText, usedWidth = usedWidth };

    public string Name { get; }
    /// <summary>Null for the "Loading…" placeholder.</summary>
    public string? Path { get; }
    public bool IsDrive { get; private init; }
    public ImageSource? Icon { get => icon ?? (Path == null ? null : ShellIcons.FolderIcon); private init => icon = value; }
    readonly ImageSource? icon;
    public string FreeText { get => freeText; private set { freeText = value; OnChanged(); } }
    public double UsedWidth { get => usedWidth; private set { usedWidth = value; OnChanged(); } }
    public ObservableCollection<FolderNode> Children { get; } = new();

    public bool Expanded
    {
        get => expanded;
        set
        {
            if (expanded == value) return;
            expanded = value;
            OnChanged();
            if (value) _ = loaded ? ReloadAsync() : LoadAsync(); // re-read on re-open: picks up new and removed folders
        }
    }

    /// <summary>The active panel shows this folder.</summary>
    public bool IsCurrent
    {
        get => isCurrent;
        set { if (isCurrent != value) { isCurrent = value; OnChanged(); } }
    }

    /// <summary>Expands after the children were just read (no second read, unlike setting <see cref="Expanded"/>).</summary>
    internal void ExpandLoaded()
    {
        if (expanded) return;
        expanded = true;
        OnChanged(nameof(Expanded));
    }

    internal void UpdateDrive(FolderNode fresh)
    {
        FreeText = fresh.FreeText;
        UsedWidth = fresh.UsedWidth;
    }

    /// <summary>Reads the subfolders once; later calls wait for the same read.</summary>
    public Task LoadAsync() => Path == null ? Task.CompletedTask : loading ??= ReloadAsync();

    /// <summary>Re-reads subfolders, keeping nodes that are still there (and what's expanded inside them).</summary>
    async Task ReloadAsync()
    {
        var path = Path!;
        var names = await Task.Run(() => FolderTree.ListFolders(path, tree.ShowHidden));
        // Update in place rather than clear and refill, so the tree doesn't flicker or lose its scroll position.
        var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        for (int i = Children.Count - 1; i >= 0; i--)
            if (Children[i].Path == null || !wanted.Contains(Children[i].Name)) Children.RemoveAt(i);
        for (int i = 0; i < names.Count; i++)
        {
            if (i < Children.Count && string.Equals(Children[i].Name, names[i], StringComparison.OrdinalIgnoreCase)) continue;
            var old = Children.Skip(i).FirstOrDefault(c => string.Equals(c.Name, names[i], StringComparison.OrdinalIgnoreCase));
            if (old != null) Children.Move(Children.IndexOf(old), i);
            else Children.Insert(i, Folder(tree, System.IO.Path.Combine(path, names[i])));
        }
        loaded = true;
        loading ??= Task.CompletedTask;
    }

    internal async Task ReloadLoadedAsync()
    {
        if (!loaded) return;
        await ReloadAsync();
        foreach (var child in Children.ToList()) await child.ReloadLoadedAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
