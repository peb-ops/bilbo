using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;
using Bilbo.Services;

namespace Bilbo.Models;

/// <summary>A favorite folder (Path set) or a folder for organizing favorites (Path null, has Children).</summary>
public sealed class FavoriteNode : INotifyPropertyChanged
{
    string name = "";
    bool expanded = true, isCurrent;

    public string Name
    {
        get => name;
        set { name = value; OnChanged(); }
    }

    /// <summary>The favorite's target folder; null for a group.</summary>
    public string? Path { get; set; }

    public bool Expanded
    {
        get => expanded;
        set { if (expanded != value) { expanded = value; OnChanged(); } }
    }

    public ObservableCollection<FavoriteNode> Children { get; set; } = new();

    [JsonIgnore] public bool IsGroup => Path == null;
    [JsonIgnore] public ImageSource? Icon => IsGroup ? null : ShellIcons.GetFolder(Path!);

    /// <summary>The active panel is in this favorite's folder.</summary>
    [JsonIgnore]
    public bool IsCurrent
    {
        get => isCurrent;
        set { if (isCurrent != value) { isCurrent = value; OnChanged(); } }
    }

    public static FavoriteNode ForFolder(string path, string? name = null)
    {
        var n = System.IO.Path.GetFileName(path.TrimEnd('\\'));
        return new FavoriteNode { Path = path, Name = name ?? (string.IsNullOrEmpty(n) ? path : n) };
    }

    public static FavoriteNode ForGroup(string name) => new() { Name = name };

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnChanged([CallerMemberName] string? prop = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public static class FavoriteTree
{
    public static IEnumerable<FavoriteNode> Walk(IEnumerable<FavoriteNode> nodes)
    {
        foreach (var n in nodes)
        {
            yield return n;
            foreach (var c in Walk(n.Children)) yield return c;
        }
    }

    /// <summary>Groups with their nesting depth, in display order.</summary>
    public static IEnumerable<(FavoriteNode Group, int Depth)> Groups(IEnumerable<FavoriteNode> nodes, int depth = 0)
    {
        foreach (var n in nodes.Where(n => n.IsGroup))
        {
            yield return (n, depth);
            foreach (var g in Groups(n.Children, depth + 1)) yield return g;
        }
    }

    public static ObservableCollection<FavoriteNode>? ParentList(ObservableCollection<FavoriteNode> list, FavoriteNode node)
    {
        if (list.Contains(node)) return list;
        foreach (var g in list.Where(n => n.IsGroup))
            if (ParentList(g.Children, node) is { } found) return found;
        return null;
    }

    public static bool IsInside(FavoriteNode group, FavoriteNode node) => Walk(group.Children).Contains(node);

    public static bool ContainsPath(IEnumerable<FavoriteNode> root, string path) =>
        Walk(root).Any(n => !n.IsGroup && PathUtil.Same(n.Path, path));

    /// <summary>Removes the favorite pointing at a folder, whichever group it is in. False if there is none.</summary>
    public static bool RemovePath(ObservableCollection<FavoriteNode> root, string path)
    {
        var found = Walk(root).Where(n => !n.IsGroup && PathUtil.Same(n.Path, path)).ToList();
        foreach (var node in found) ParentList(root, node)?.Remove(node);
        return found.Count > 0;
    }

    /// <summary>
    /// Returns the settings' favorites tree, creating it on first use from the old flat list
    /// plus the usual Windows folders (they used to be the sidebar's "Quick access").
    /// </summary>
    public static ObservableCollection<FavoriteNode> Initialize(AppSettings settings)
    {
        if (settings.FavoriteTree != null) return settings.FavoriteTree;

        var root = new ObservableCollection<FavoriteNode>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var known = new (string Name, string Path)[]
        {
            ("Home", home),
            ("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            ("Downloads", System.IO.Path.Combine(home, "Downloads")),
            ("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
        };
        foreach (var (name, path) in known)
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path)) root.Add(FavoriteNode.ForFolder(path, name));
        foreach (var path in settings.Favorites)
            if (!ContainsPath(root, path)) root.Add(FavoriteNode.ForFolder(path));

        settings.FavoriteTree = root;
        settings.Favorites = new();
        return root;
    }
}
