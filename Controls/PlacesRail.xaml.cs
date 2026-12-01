using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Bilbo.Dialogs;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Controls;

/// <summary>
/// Left sidebar: favorites (organized in folders, drag & drop) and drives with usage bars, each expandable into
/// its folder tree. The tree follows the active panel's folder unless <see cref="FollowPanel"/> is off.
/// </summary>
public partial class PlacesRail : UserControl
{
    const double MeterWidth = 150; // matches the usage bar's width in FolderTemplate
    const string FavoriteFormat = "Bilbo.Favorite";

    ObservableCollection<FavoriteNode> root = new();
    string current = "";
    string revealed = "";
    FolderTree folders = new(showHidden: false);

    Point dragStart;
    FavoriteNode? pressed;
    FolderNode? pressedFolder;
    TreeViewItem? dropHighlight, folderDropHighlight;

    public event Action<string>? NavigateRequested;
    public event Action<string>? OpenInOtherRequested;
    /// <summary>Favorites were added, removed, renamed or rearranged (time to save).</summary>
    public event Action? FavoritesChanged;
    /// <summary>Files dropped on a folder in the tree: (files, target folder, move).</summary>
    public event Action<string[], string, bool>? FilesDropped;
    /// <summary>Right-click on a folder in the tree: show the Windows context menu for it.</summary>
    public event Action<string>? ShellMenuRequested;

    /// <summary>Open the tree down to the active panel's folder as you navigate (else it's only highlighted if open).</summary>
    public bool FollowPanel { get; set; } = true;

    public PlacesRail()
    {
        InitializeComponent();
        FolderView.ItemsSource = folders.Roots;
    }

    /// <summary>Height of the favorites section; the folder tree gets the rest.</summary>
    public double FavoritesHeight
    {
        get => FavRow.ActualHeight > 0 ? FavRow.ActualHeight : FavRow.Height.Value;
        set { if (value > 0) FavRow.Height = new GridLength(value); }
    }

    /// <summary>The user resized the favorites section (time to save).</summary>
    public event Action? LayoutChanged;

    void Splitter_DragCompleted(object sender, DragCompletedEventArgs e) => LayoutChanged?.Invoke();

    /// <summary>The "Shortcuts & features" button was clicked.</summary>
    public event Action? GuideRequested;

    void Guide_Click(object sender, RoutedEventArgs e) => GuideRequested?.Invoke();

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

    /// <summary>
    /// Menu item for any folder: "Remove from favorites" if it is one, else "Add to favorites"
    /// (a submenu to pick the group when there are groups; null = top level).
    /// </summary>
    public MenuItem FavoriteMenuItem(string path, Action<FavoriteNode?> add)
    {
        if (FavoriteTree.ContainsPath(root, path))
            return Item("Remove from favorites", () => { if (FavoriteTree.RemovePath(root, path)) FavoritesChanged?.Invoke(); });

        var groups = FavoriteTree.Groups(root).ToList();
        if (groups.Count == 0) return Item("Add to favorites", () => add(null));

        var menu = new MenuItem { Header = "Add to favorites" };
        menu.Items.Add(Item("Top level", () => add(null)));
        menu.Items.Add(new Separator());
        foreach (var (group, depth) in groups)
            menu.Items.Add(Item(new string(' ', depth * 4) + group.Name, () => add(group)));
        return menu;
    }

    public void NewGroup(FavoriteNode? parent = null)
    {
        var name = InputDialog.Ask(Owner!, "New folder", "Name of the new favorites folder:", "New folder")?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        (parent?.Children ?? root).Add(FavoriteNode.ForGroup(name));
        if (parent != null) parent.Expanded = true;
        FavoritesChanged?.Invoke();
    }

    /// <summary>
    /// Highlights favorites pointing at the active panel's folder, and that folder in the tree
    /// (opening the tree down to it when <see cref="FollowPanel"/> is on).
    /// </summary>
    public void SetCurrent(string path, bool force = false)
    {
        current = path;
        foreach (var n in FavoriteTree.Walk(root)) n.IsCurrent = !n.IsGroup && PathUtil.Same(n.Path, path);
        if (!force && PathUtil.Same(path, revealed)) return; // called on every selection change; only act when the folder changes
        revealed = path;
        _ = RevealAsync(path);
    }

    async Task RevealAsync(string path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return;
        var node = await folders.RevealAsync(path, FollowPanel);
        if (node == null || !FollowPanel) return;
        // Scroll it into view once its row exists (rows for newly opened folders are built on the next layout pass).
        await Dispatcher.InvokeAsync(() => ContainerFor(node)?.BringIntoView(), DispatcherPriority.Background);
    }

    /// <summary>Hidden folders show in the tree when they show in the panels (Ctrl+H).</summary>
    public Task SetShowHiddenAsync(bool showHidden) => folders.SetShowHiddenAsync(showHidden);

    public void RefreshDrives()
    {
        var list = new List<FolderNode>();
        foreach (var d in DriveInfo.GetDrives())
        {
            var (label, free, used) = DriveText.Describe(d);
            list.Add(FolderNode.Drive(folders, d.Name, label, ShellIcons.GetDrive(d.Name), free, Math.Round(MeterWidth * used)));
        }
        if (folders.SetDrives(list) && revealed.Length > 0) _ = RevealAsync(revealed); // its drive may just have appeared
    }

    #endregion

    void UpdateEmptyHint() => FavEmpty.Visibility = root.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    void NewGroup_Click(object sender, RoutedEventArgs e) => NewGroup();
    void AddCurrent_Click(object sender, RoutedEventArgs e) => AddFavorite(current);

    #region Folder tree: click, right-click, drop

    void FolderView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        pressedFolder = FindAncestor<ToggleButton>(e.OriginalSource) == null ? FolderAt(e.OriginalSource) : null;

    void FolderView_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var node = pressedFolder;
        pressedFolder = null;
        if (node?.Path == null || FolderAt(e.OriginalSource) != node) return;
        NavigateRequested?.Invoke(node.Path);
        e.Handled = true;
    }

    void FolderView_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (FolderAt(e.OriginalSource) is not { Path: { } path }) return;
        var menu = new ContextMenu { PlacementTarget = FolderView };
        menu.Items.Add(Item("Open", () => NavigateRequested?.Invoke(path)));
        menu.Items.Add(Item("Open in other panel", () => OpenInOtherRequested?.Invoke(path)));
        menu.Items.Add(FavoriteMenuItem(path, group => AddFavorite(path, group)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("More options (Windows menu)", () => ShellMenuRequested?.Invoke(path)));
        menu.IsOpen = true;
        e.Handled = true;
    }

    void FolderView_DragOver(object sender, DragEventArgs e)
    {
        var item = FindAncestor<TreeViewItem>(e.OriginalSource);
        var effect = item?.DataContext is FolderNode { Path: { } target } && e.Data.GetData(DataFormats.FileDrop) is string[] files
            ? FilePanel.DropEffect(files, target, e.KeyStates, e.AllowedEffects)
            : DragDropEffects.None;
        SetFolderDropHighlight(effect == DragDropEffects.None ? null : item);
        e.Effects = effect;
        e.Handled = true;
    }

    void FolderView_DragLeave(object sender, DragEventArgs e) => SetFolderDropHighlight(null);

    void FolderView_Drop(object sender, DragEventArgs e)
    {
        SetFolderDropHighlight(null);
        e.Handled = true;
        if (FolderAt(e.OriginalSource) is not { Path: { } target } || e.Data.GetData(DataFormats.FileDrop) is not string[] files)
            return;
        var effect = FilePanel.DropEffect(files, target, e.KeyStates, e.AllowedEffects);
        // Report "copy" even for moves (see FilePanel.FileGrid_Drop): we move the files ourselves.
        e.Effects = effect == DragDropEffects.None ? DragDropEffects.None : DragDropEffects.Copy;
        if (effect != DragDropEffects.None) FilesDropped?.Invoke(files, target, effect == DragDropEffects.Move);
    }

    void SetFolderDropHighlight(TreeViewItem? item)
    {
        if (folderDropHighlight == item) return;
        if (folderDropHighlight != null) folderDropHighlight.Tag = null;
        folderDropHighlight = item;
        if (item != null) item.Tag = "drop";
    }

    /// <summary>The row of <paramref name="node"/>, if built (all its parents are open).</summary>
    TreeViewItem? ContainerFor(FolderNode node)
    {
        ItemsControl parent = FolderView;
        foreach (var step in PathTo(node))
        {
            if (parent.ItemContainerGenerator.ContainerFromItem(step) is not TreeViewItem item) return null;
            if (step == node) return item;
            parent = item;
        }
        return null;
    }

    List<FolderNode> PathTo(FolderNode node)
    {
        var path = new List<FolderNode>();
        bool Find(IEnumerable<FolderNode> level)
        {
            foreach (var n in level)
            {
                path.Add(n);
                if (n == node || (n.Expanded && Find(n.Children))) return true;
                path.RemoveAt(path.Count - 1);
            }
            return false;
        }
        Find(folders.Roots);
        return path;
    }

    static FolderNode? FolderAt(object? source) => FindAncestor<TreeViewItem>(source)?.DataContext as FolderNode;

    #endregion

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
