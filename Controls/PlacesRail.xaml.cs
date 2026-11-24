using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Bilbo.Dialogs;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Controls;

public sealed record DriveItem(string Label, string Path, ImageSource? Icon, string FreeText, double UsedWidth);

public sealed record Shortcut(string Label, string Keys, string Tip);
public sealed record ShortcutGroup(string Name, Shortcut[] Items);

/// <summary>Left sidebar: favorites (organized in folders, drag & drop) and drives with usage bars.</summary>
public partial class PlacesRail : UserControl
{
    const double MeterWidth = 176;
    const string FavoriteFormat = "Bilbo.Favorite";

    ObservableCollection<FavoriteNode> root = new();
    string current = "";

    Point dragStart;
    FavoriteNode? pressed;
    TreeViewItem? dropHighlight;

    public event Action<string>? NavigateRequested;
    public event Action<string>? OpenInOtherRequested;
    /// <summary>Favorites were added, removed, renamed or rearranged (time to save).</summary>
    public event Action? FavoritesChanged;

    /// <summary>
    /// The cheat sheet: the most useful shortcuts only (F1 has all of them).
    /// Keep in sync with MainWindow's key map and FilePanel's grid keys.
    /// </summary>
    static readonly ShortcutGroup[] Shortcuts =
    [
        new("Navigate", [
            new("Switch panel", "Tab", "Move between the left and right panel"),
            new("Parent folder", "Backspace", "Go up one folder (also Alt+Up)"),
            new("Back / Forward", "Alt+← →", "Folder history of this tab; mouse side buttons work too"),
            new("Type a path", "Ctrl+L", "Edit the path bar; Enter goes there"),
            new("Filter", "Ctrl+F", "Show only names containing text, or wildcards like *.jpg;*.png"),
        ]),
        new("Files", [
            new("Rename", "F2", "Rename the item under the cursor"),
            new("View / Edit", "F3 / F4", "Built-in viewer / your editor"),
            new("Copy / Move", "F5 / F6", "To the other panel, with conflict options"),
            new("New folder", "F7", "Use \\ to create nested folders"),
            new("Delete", "F8", "To the Recycle Bin; Shift+Del deletes permanently"),
            new("Batch rename", "Ctrl+M", "Rename the selection with a template, find/replace and preview"),
            new("Copy full path", "Ctrl+Shift+C", "Paths of the selection to the clipboard"),
        ]),
        new("Views", [
            new("Flat view", "Ctrl+Shift+B", "All files in all subfolders in one list; Shift+Enter goes to a file's folder"),
            new("Space map", "Ctrl+Shift+S", "What uses the space here: biggest first with share bars"),
            new("Folder size", "Space", "Calculate the size of the folder under the cursor; Esc stops"),
            new("Preview pane", "Ctrl+Q", "Preview replaces the other panel and follows the cursor"),
            new("Hidden files", "Ctrl+H", "Show or hide hidden and system files"),
        ]),
        new("Two panels", [
            new("Sync panels", "Ctrl+Y", "Both panels follow each other into matching subfolders"),
            new("Compare", "Shift+F2", "Selects files that are missing or newer; F5 then copies them"),
            new("Swap panels", "Ctrl+U", "Exchange the left and right folders"),
            new("Same folder", "Ctrl+E", "Open this folder in the other panel too"),
        ]),
        new("Search", [
            new("Search / go to", "Ctrl+K", "Instant results from all drives, or type a path"),
            new("Find files", "Alt+F7", "Search below a folder by name and content"),
            new("All shortcuts", "F1", "The complete list"),
        ]),
    ];

    public PlacesRail()
    {
        InitializeComponent();
        ShortcutGroups.ItemsSource = Shortcuts;
        ApplyShortcutsCollapsed();
    }

    void ShortcutsHeader_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.ShortcutsCollapsed = !App.Settings.ShortcutsCollapsed;
        ApplyShortcutsCollapsed();
        SettingsStore.Save(App.Settings);
    }

    void ApplyShortcutsCollapsed()
    {
        bool collapsed = App.Settings.ShortcutsCollapsed;
        ShortcutsBody.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        ShortcutsChevron.Text = collapsed ? "\uE70E" : "\uE70D"; // chevron up = expand, down = collapse
    }

    Window? Owner => Window.GetWindow(this);

    #region Public API

    public void SetTree(ObservableCollection<FavoriteNode> tree)
    {
        root = tree;
        FavTree.ItemsSource = root;
        root.CollectionChanged += (_, _) => UpdateEmptyHint();
        UpdateEmptyHint();
        SetCurrent(current);
    }

    /// <summary>Adds a folder to the end of the favorites (or into a group). False if it's already a favorite.</summary>
    public bool AddFavorite(string path, FavoriteNode? group = null)
    {
        if (string.IsNullOrEmpty(path) || FavoriteTree.ContainsPath(root, path)) return false;
        var list = group?.Children ?? root;
        list.Add(FavoriteNode.ForFolder(path));
        if (group != null) group.Expanded = true;
        SetCurrent(current);
        FavoritesChanged?.Invoke();
        return true;
    }

    public void NewGroup(FavoriteNode? parent = null)
    {
        var name = InputDialog.Ask(Owner!, "New folder", "Name of the new favorites folder:", "New folder")?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        (parent?.Children ?? root).Add(FavoriteNode.ForGroup(name));
        if (parent != null) parent.Expanded = true;
        FavoritesChanged?.Invoke();
    }

    /// <summary>Highlights favorites pointing at the active panel's folder.</summary>
    public void SetCurrent(string path)
    {
        current = path;
        foreach (var n in FavoriteTree.Walk(root)) n.IsCurrent = !n.IsGroup && PathUtil.Same(n.Path, path);
    }

    public void RefreshDrives()
    {
        var list = new List<DriveItem>();
        foreach (var d in DriveInfo.GetDrives())
        {
            var (label, free, used) = DriveText.Describe(d);
            list.Add(new DriveItem(label, d.Name, ShellIcons.GetDrive(d.Name), free, Math.Round(MeterWidth * used)));
        }
        DriveList.ItemsSource = list;
    }

    #endregion

    void UpdateEmptyHint() => FavEmpty.Visibility = root.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    void NewGroup_Click(object sender, RoutedEventArgs e) => NewGroup();
    void AddCurrent_Click(object sender, RoutedEventArgs e) => AddFavorite(current);

    void Drive_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DriveItem d }) NavigateRequested?.Invoke(d.Path);
    }

    #region Click, drag & drop

    void FavTree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        pressed = FindAncestor<ToggleButton>(e.OriginalSource) == null ? NodeAt(e.OriginalSource) : null;
        dragStart = e.GetPosition(FavTree);
    }

    void FavTree_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var node = pressed;
        pressed = null;
        if (node == null || NodeAt(e.OriginalSource) != node) return;
        if (node.IsGroup) node.Expanded = !node.Expanded;
        else NavigateRequested?.Invoke(node.Path!);
        e.Handled = true;
    }

    void FavTree_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (pressed == null || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(FavTree) - dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var node = pressed;
        pressed = null;
        DragDrop.DoDragDrop(FavTree, new DataObject(FavoriteFormat, node), DragDropEffects.Move);
        ClearDropHighlight();
    }

    void FavTree_DragOver(object sender, DragEventArgs e)
    {
        var item = FindAncestor<TreeViewItem>(e.OriginalSource);
        var target = item?.DataContext as FavoriteNode;
        e.Effects = DropEffect(e, target);
        // Highlight groups being dropped into; dropping on a favorite inserts before it.
        SetDropHighlight(e.Effects != DragDropEffects.None && target is { IsGroup: true } ? item : null);
        e.Handled = true;
    }

    void FavTree_DragLeave(object sender, DragEventArgs e) => ClearDropHighlight();

    DragDropEffects DropEffect(DragEventArgs e, FavoriteNode? target)
    {
        if (e.Data.GetData(FavoriteFormat) is FavoriteNode node)
        {
            if (target == node || (node.IsGroup && target != null && FavoriteTree.IsInside(node, target)))
                return DragDropEffects.None;
            return DragDropEffects.Move;
        }
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Any(Directory.Exists))
            return DragDropEffects.Link;
        return DragDropEffects.None;
    }

    void FavTree_Drop(object sender, DragEventArgs e)
    {
        var target = NodeAt(e.OriginalSource);
        var effect = DropEffect(e, target);
        ClearDropHighlight();
        e.Handled = true;
        if (effect == DragDropEffects.None) return;

        // Where it goes: into a group, before a favorite, or at the end.
        ObservableCollection<FavoriteNode> list;
        int index;
        if (target == null) { list = root; index = root.Count; }
        else if (target.IsGroup) { list = target.Children; index = list.Count; target.Expanded = true; }
        else { list = FavoriteTree.ParentList(root, target) ?? root; index = list.IndexOf(target); }

        if (e.Data.GetData(FavoriteFormat) is FavoriteNode node)
        {
            var from = FavoriteTree.ParentList(root, node);
            if (from == null) return;
            int old = from.IndexOf(node);
            from.RemoveAt(old);
            if (from == list && old < index) index--;
            list.Insert(Math.Clamp(index, 0, list.Count), node);
        }
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (var dir in files.Where(Directory.Exists))
                if (!FavoriteTree.ContainsPath(root, dir))
                    list.Insert(Math.Clamp(index++, 0, list.Count), FavoriteNode.ForFolder(dir));
        }
        SetCurrent(current);
        FavoritesChanged?.Invoke();
    }

    void SetDropHighlight(TreeViewItem? item)
    {
        if (dropHighlight == item) return;
        ClearDropHighlight();
        dropHighlight = item;
        if (item != null) item.Tag = "drop";
    }

    void ClearDropHighlight()
    {
        if (dropHighlight != null) dropHighlight.Tag = null;
        dropHighlight = null;
    }

    #endregion

    #region Context menu

    void FavTree_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var node = NodeAt(e.OriginalSource);
        var menu = new ContextMenu { PlacementTarget = FavTree };

        if (node == null)
        {
            menu.Items.Add(Item("Add current folder", () => AddFavorite(current), "Ctrl+D"));
            menu.Items.Add(Item("New folder…", () => NewGroup()));
        }
        else if (node.IsGroup)
        {
            menu.Items.Add(Item("Add current folder here", () => AddFavorite(current, node), enabled: !FavoriteTree.ContainsPath(root, current)));
            menu.Items.Add(Item("New folder inside…", () => NewGroup(node)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Rename…", () => Rename(node)));
            menu.Items.Add(MoveToMenu(node));
            menu.Items.Add(Item("Delete folder", () => DeleteGroup(node)));
        }
        else
        {
            menu.Items.Add(Item("Open", () => NavigateRequested?.Invoke(node.Path!)));
            menu.Items.Add(Item("Open in other panel", () => OpenInOtherRequested?.Invoke(node.Path!)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Rename…", () => Rename(node)));
            menu.Items.Add(MoveToMenu(node));
            menu.Items.Add(Item("Remove from favorites", () => Remove(node)));
        }
        menu.IsOpen = true;
        e.Handled = true;
    }

    MenuItem MoveToMenu(FavoriteNode node)
    {
        var move = new MenuItem { Header = "Move to" };
        var parent = FavoriteTree.ParentList(root, node);
        move.Items.Add(Item("Top level", () => MoveTo(node, null), enabled: parent != root));
        foreach (var (group, depth) in FavoriteTree.Groups(root))
        {
            if (group == node || (node.IsGroup && FavoriteTree.IsInside(node, group))) continue;
            move.Items.Add(Item(new string(' ', depth * 4) + group.Name, () => MoveTo(node, group), enabled: parent != group.Children));
        }
        return move;
    }

    void MoveTo(FavoriteNode node, FavoriteNode? group)
    {
        FavoriteTree.ParentList(root, node)?.Remove(node);
        (group?.Children ?? root).Add(node);
        if (group != null) group.Expanded = true;
        FavoritesChanged?.Invoke();
    }

    void Rename(FavoriteNode node)
    {
        var prompt = node.IsGroup ? "Folder name:" : $"Display name for {node.Path}:";
        var name = InputDialog.Ask(Owner!, "Rename", prompt, node.Name)?.Trim();
        if (string.IsNullOrEmpty(name) || name == node.Name) return;
        node.Name = name;
        FavoritesChanged?.Invoke();
    }

    void Remove(FavoriteNode node)
    {
        FavoriteTree.ParentList(root, node)?.Remove(node);
        FavoritesChanged?.Invoke();
    }

    /// <summary>Deletes a folder of favorites; its contents move up one level (nothing is lost).</summary>
    void DeleteGroup(FavoriteNode group)
    {
        int count = FavoriteTree.Walk(group.Children).Count();
        if (count > 0 && MessageBox.Show(Owner!,
                $"Delete the folder \"{group.Name}\"?\n\nIts {count} item{(count == 1 ? "" : "s")} will move up one level.",
                "Delete folder", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        var parent = FavoriteTree.ParentList(root, group);
        if (parent == null) return;
        int index = parent.IndexOf(group);
        parent.RemoveAt(index);
        foreach (var child in group.Children.ToList()) parent.Insert(index++, child);
        FavoritesChanged?.Invoke();
    }

    static MenuItem Item(string header, Action action, string? gesture = null, bool enabled = true)
    {
        var item = new MenuItem { Header = header.Replace("_", "__"), InputGestureText = gesture ?? "", IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    #endregion

    static FavoriteNode? NodeAt(object? source) => FindAncestor<TreeViewItem>(source)?.DataContext as FavoriteNode;

    static T? FindAncestor<T>(object? source) where T : DependencyObject
    {
        var d = source as DependencyObject;
        while (d != null && d is not T)
            d = d is Visual or Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }
}
