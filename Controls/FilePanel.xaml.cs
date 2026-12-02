using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Controls;

/// <summary>One segment of the breadcrumb path bar.</summary>
public sealed record Crumb(string Label, string Path, bool IsFirst, bool IsLast);

/// <summary>One side of the dual-pane view: tabs, breadcrumb, filter, file grid and status line.</summary>
public partial class FilePanel : UserControl
{
    public static readonly DependencyProperty IsActivePanelProperty =
        DependencyProperty.Register(nameof(IsActivePanel), typeof(bool), typeof(FilePanel), new PropertyMetadata(false));

    /// <summary>True for the panel that keyboard commands act on. Row visuals bind to it.</summary>
    public bool IsActivePanel
    {
        get => (bool)GetValue(IsActivePanelProperty);
        private set => SetValue(IsActivePanelProperty, value);
    }

    const double MeterWidth = 64;
    /// <summary>More changed names than this in one batch: re-read the whole folder instead.</summary>
    const int MaxIncrementalChanges = 300;
    /// <summary>Under constant activity (a long copy into this folder), still refresh at least this often.</summary>
    static readonly TimeSpan MaxRefreshDelay = TimeSpan.FromMilliseconds(1500);
    const int MaxParallelSizes = 4;

    readonly ObservableCollection<PanelTab> tabs = new();
    readonly ClosedTabs<PanelTab> closedTabs = new(capacity: 10);
    readonly Dictionary<string, string> lastPathPerDrive = new(StringComparer.OrdinalIgnoreCase);
    readonly DispatcherTimer refreshTimer, loadingTimer;
    readonly List<FileItem> markedItems = new();
    readonly HashSet<string> pendingChanges = new(StringComparer.OrdinalIgnoreCase);
    bool pendingFullReload;
    DateTime firstPendingAt;
    PanelTab active = null!;
    FileSystemWatcher? watcher;
    FileItem? cursorItem;
    CancellationTokenSource? sizeCts, flatCts;
    int loadsRunning, sizeRuns;
    long spaceTotal;

    string typeAhead = "";
    DateTime typeAheadAt;

    Point dragStart;
    FileItem? pressedItem;
    bool selectOnMouseUp;
    List<FileItem>? pressSelection; // the multi-selection under the first click of a possible double-click

    long visibleBytes;
    int visibleFiles, visibleDirs;

    public event Action<FilePanel>? Activated;
    public event Action<FilePanel>? PathChanged;
    /// <summary>Something <see cref="SaveState"/> returns changed: the tabs, the current one, or its sort (folders: see PathChanged).</summary>
    public event Action? StateChanged;
    /// <summary>Selection or cursor changed (the main window updates its action labels).</summary>
    public event Action<FilePanel>? SelectionInfoChanged;
    public event Action<FilePanel, IReadOnlyList<string>>? ContextMenuRequested;
    /// <summary>A tab (not necessarily the current one) was right-clicked.</summary>
    public event Action<FilePanel, PanelTab>? TabMenuRequested;
    /// <summary>(panel, source paths, target folder, move?)</summary>
    public event Action<FilePanel, string[], string, bool>? FilesDropped;

    public bool ShowHidden { get; private set; }
    public PanelTab ActiveTab => active;
    public IReadOnlyList<PanelTab> Tabs => tabs;
    public string CurrentPath => active.FolderPath;
    public FileItem? FocusedItem => FileGrid.CurrentItem as FileItem ?? FileGrid.SelectedItem as FileItem;

    public FilePanel()
    {
        InitializeComponent();
        TabsList.ItemsSource = tabs;
        tabs.CollectionChanged += (_, _) => StateChanged?.Invoke();

        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        refreshTimer.Tick += async (_, _) => { refreshTimer.Stop(); await FlushChangesAsync(); };
        loadingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        loadingTimer.Tick += (_, _) => { loadingTimer.Stop(); ShowLoading(true); };

        GotKeyboardFocus += (_, _) => Activated?.Invoke(this);
        PreviewMouseDown += Panel_PreviewMouseDown;
        Loaded += (_, _) =>
        {
            ApplyHeaderStyle();
            ThemeService.Changed += ApplyHeaderStyle;
        };
        Unloaded += (_, _) =>
        {
            ThemeService.Changed -= ApplyHeaderStyle;
            watcher?.Dispose();
            CancelSizeCalc();
        };
    }

    #region Setup / persistence / appearance

    public async Task InitAsync(PanelSettings state, bool showHidden, string fallback)
    {
        ShowHidden = showHidden;
        var paths = state.Tabs.Count > 0 ? state.Tabs : [fallback];
        foreach (var p in paths)
            tabs.Add(CreateTab(PathUtil.ExistingAncestor(p) ?? fallback));
        foreach (var i in state.LockedTabs)
            if (i >= 0 && i < tabs.Count && state.Tabs.Count > 0) tabs[i].IsLocked = true;
        await SwitchToTabAsync(tabs[Math.Clamp(state.ActiveTab, 0, tabs.Count - 1)]);
    }

    public PanelSettings SaveState() => new()
    {
        Tabs = tabs.Select(t => t.FolderPath).ToList(),
        ActiveTab = tabs.IndexOf(active),
        LockedTabs = tabs.Select((t, i) => t.IsLocked ? i : -1).Where(i => i >= 0).ToList(),
    };

    /// <summary>Each folder's own sort (shared by both panels). Set before <see cref="InitAsync"/>.</summary>
    public FolderSorts Sorts { get; set; } = new([]);

    PanelTab CreateTab(string path)
    {
        var tab = new PanelTab(path) { ShowHidden = ShowHidden };
        var (member, direction) = Sorts.For(path);
        tab.SetSort(member, direction);
        return tab;
    }

    public void SetActive(bool isActive)
    {
        IsActivePanel = isActive;
        Frame.SetResourceReference(Border.BorderBrushProperty, isActive ? "BilboAccentBorder" : "BilboStroke");
        UpdateTabStates();
    }

    public void SetRowHeight(double height) => FileGrid.RowHeight = height;

    public async Task SetShowHiddenAsync(bool show)
    {
        ShowHidden = show;
        foreach (var t in tabs) t.ShowHidden = show;
        await ReloadAsync();
    }

    /// <summary>Smaller, muted column headers on top of the theme's header style (rebuilt when the theme changes).</summary>
    void ApplyHeaderStyle()
    {
        FileGrid.ClearValue(DataGrid.ColumnHeaderStyleProperty);
        var baseStyle = FileGrid.ColumnHeaderStyle ?? TryFindResource(typeof(DataGridColumnHeader)) as Style;
        var style = new Style(typeof(DataGridColumnHeader), baseStyle);
        style.Setters.Add(new Setter(FontSizeProperty, 12.0));
        style.Setters.Add(new Setter(FontWeightProperty, FontWeights.SemiBold));
        style.Setters.Add(new Setter(PaddingProperty, new Thickness(9, 0, 8, 0)));
        style.Setters.Add(new Setter(BackgroundProperty, Brushes.Transparent));
        if (TryFindResource("BilboMuted") is Brush muted) style.Setters.Add(new Setter(ForegroundProperty, muted));
        FileGrid.ColumnHeaderStyle = style;
    }

    #endregion

    #region Navigation

    public async Task<bool> NavigateAsync(string raw, string? focusName = null, bool recordHistory = true)
    {
        var tab = active;
        string path;
        try
        {
            var input = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
            if (!Path.IsPathRooted(input) && tab.FolderPath.Length > 0)
                input = Path.Combine(tab.FolderPath, input);
            path = PathUtil.Normalize(input);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            return false;
        }

        // A file path: open its folder and put the cursor on it.
        if (!Directory.Exists(path) && File.Exists(path))
        {
            focusName ??= Path.GetFileName(path);
            path = Path.GetDirectoryName(path)!;
        }

        string old = tab.FolderPath;
        bool changed = !PathUtil.Same(old, path);
        if (changed && tab.IsLocked)
        {
            // A locked tab keeps its folder: the other one opens in a new tab next to it.
            if (!Directory.Exists(path)) { ShowError($"Folder not found:\n{path}"); return false; }
            var opened = CreateTab(path);
            opened.LastFocusedName = focusName;
            if (recordHistory) opened.Back.Push(old);
            tabs.Insert(tabs.IndexOf(tab) + 1, opened);
            await SwitchToTabAsync(opened);
            return true;
        }
        if (changed)
        {
            CancelSizeCalc();
            tab.FlatView = false; // flat view belongs to the folder it was opened on
        }

        var error = await LoadTabAsync(tab, path);
        if (error == PanelTab.Superseded) return false;
        if (error != null)
        {
            ShowError(error);
            return false;
        }

        if (changed)
        {
            tab.Filter = "";
            if (recordHistory && old.Length > 0)
            {
                tab.Back.Push(old);
                tab.Forward.Clear();
            }
            // Going up: put the cursor on the folder we came from.
            var prefix = PathUtil.WithSeparator(path);
            if (focusName == null && old.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                focusName = old[prefix.Length..].Split('\\')[0];
        }
        tab.AddHistory(path);
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root)) lastPathPerDrive[root] = path;

        if (active == tab) Bind(focusName, IsActivePanel);
        return true;
    }

    public async Task ReloadAsync(string? focusName = null)
    {
        var tab = active;
        bool hadFocus = FileGrid.IsKeyboardFocusWithin;
        var selected = FileGrid.SelectedItems.Cast<FileItem>().Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        focusName ??= FocusedItem?.Name;
        // Running calculations belong to the old rows; keep finished folder sizes across the refresh.
        CancelSizeCalc();
        var sizes = tab.Items.Where(i => i.IsDirectory && !i.IsParent && i.Size >= 0)
                             .ToDictionary(i => i.Name, i => i.Size, StringComparer.OrdinalIgnoreCase);
        pendingChanges.Clear();
        pendingFullReload = false;

        string path = tab.FolderPath;
        if (!Directory.Exists(path))
            path = PathUtil.ExistingAncestor(path) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var error = await LoadTabAsync(tab, path);
        if (error != null || active != tab) return;

        foreach (var item in tab.Items)
            if (item.IsDirectory && sizes.TryGetValue(item.Name, out var s)) item.Size = s;

        Bind(focusName, hadFocus);
        if (selected.Count > 1)
            foreach (var item in tab.View.Cast<FileItem>())
                if (selected.Contains(item.Name) && !FileGrid.SelectedItems.Contains(item))
                    FileGrid.SelectedItems.Add(item);
    }

    public Task GoUpAsync()
    {
        var parent = Directory.GetParent(active.FolderPath);
        return parent == null ? Task.CompletedTask : NavigateAsync(parent.FullName);
    }

    public async Task GoBackAsync()
    {
        var tab = active;
        if (tab.Back.Count == 0) return;
        var current = tab.FolderPath;
        if (await NavigateAsync(tab.Back.Pop(), null, recordHistory: false))
            tab.Forward.Push(current);
    }

    public async Task GoForwardAsync()
    {
        var tab = active;
        if (tab.Forward.Count == 0) return;
        var current = tab.FolderPath;
        if (await NavigateAsync(tab.Forward.Pop(), null, recordHistory: false))
            tab.Back.Push(current);
    }

    /// <summary>
    /// Enter / double-click on <paramref name="item"/>. When it is one of several selected files, every selected
    /// file opens (as in Explorer); a folder or ".." just navigates. Asks first for more than <see cref="OpenManyAsk"/>.
    /// </summary>
    void OpenItems(FileItem item, IReadOnlyList<FileItem> selection)
    {
        if (item.IsDirectory || item.IsParent || !selection.Contains(item)) { OpenItem(item); return; }
        var files = selection.Where(i => !i.IsDirectory && !i.IsParent).ToList();
        if (files.Count <= 1) { OpenItem(item); return; }
        if (files.Count > OpenManyAsk && MessageBox.Show(Window.GetWindow(this), $"Open {files.Count} files?", "Open",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var failed = new List<string>();
        foreach (var f in files)
            try { ShellOps.Open(f.FullPath); }
            catch (Exception ex) { failed.Add($"{f.Name}: {ex.Message}"); }
        if (failed.Count > 0) ShowError(string.Join("\n", failed));
    }

    const int OpenManyAsk = 15;

    public void OpenItem(FileItem item)
    {
        if (item.IsParent) _ = GoUpAsync();
        else if (item.IsDirectory) _ = NavigateAsync(item.FullPath);
        else
        {
            try { ShellOps.Open(item.FullPath); }
            catch (Exception ex) { ShowError(ex.Message); }
        }
    }

    /// <summary>Puts the listing of the active tab into the grid and restores the cursor.</summary>
    void Bind(string? focusName, bool takeFocus)
    {
        cursorItem = null;
        markedItems.Clear();
        FileGrid.ItemsSource = active.View;
        UpdateSortGlyphs();
        HidePathBox();
        BuildCrumbs();
        if (FilterBox.Text != active.Filter) FilterBox.Text = active.Filter;
        Watch(active.FlatView ? null : active.FolderPath); // flat view is a snapshot
        UpdateFreeSpace();
        UpdateModeUi();
        RecalcTotals();

        var item = FindByName(focusName) ?? active.View.Cast<FileItem>().FirstOrDefault();
        if (item != null) FocusItem(item, takeFocus);
        else if (takeFocus) FileGrid.Focus();

        UpdateStatus();
        PathChanged?.Invoke(this);
        if (active.SpaceMap) _ = CalcSizesAsync(UnknownSizeFolders());
    }

    FileItem? FindByName(string? name) =>
        name == null ? null : active.View.Cast<FileItem>().FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));

    #endregion

    #region Breadcrumb + typed path

    void BuildCrumbs()
    {
        var path = active.FolderPath;
        var root = Path.GetPathRoot(path) ?? path;
        var rest = path.Length > root.Length ? path[root.Length..] : "";
        var segments = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries);

        var rootLabel = root.TrimEnd('\\');
        var list = new List<Crumb> { new(rootLabel.Length > 0 ? rootLabel : root, root, true, segments.Length == 0) };
        var acc = root;
        for (int i = 0; i < segments.Length; i++)
        {
            acc = Path.Combine(acc, segments[i]);
            list.Add(new Crumb(segments[i], acc, false, i == segments.Length - 1));
        }
        Crumbs.ItemsSource = list;
        // Long paths: keep the current folder in view.
        Dispatcher.BeginInvoke(() => CrumbScroll.ScrollToRightEnd(), DispatcherPriority.Loaded);
    }

    void Crumb_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string path }) _ = NavigateAsync(path);
    }

    /// <summary>Switches the breadcrumb into an editable path box (Ctrl+L, or click empty space).</summary>
    public void FocusPath()
    {
        PathBox.Text = active.FolderPath;
        CrumbScroll.Visibility = Visibility.Hidden;
        PathBox.Visibility = Visibility.Visible;
        PathBox.Focus();
        PathBox.SelectAll();
    }

    void HidePathBox()
    {
        PathBox.Visibility = Visibility.Collapsed;
        CrumbScroll.Visibility = Visibility.Visible;
    }

    void CrumbHost_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (PathBox.Visibility != Visibility.Visible) FocusPath();
    }

    void PathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            var text = PathBox.Text;
            HidePathBox();
            _ = NavigateAsync(text);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            HidePathBox();
            FocusGrid();
            e.Handled = true;
        }
    }

    void PathBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => HidePathBox();

    /// <summary>Drive list (Alt+F1 / Alt+F2), shown under the path bar.</summary>
    public void OpenDriveList()
    {
        var menu = new ContextMenu { PlacementTarget = CrumbHost, Placement = PlacementMode.Bottom };
        foreach (var d in DriveInfo.GetDrives())
        {
            var (label, free, _) = DriveText.Describe(d);
            var item = new MenuItem
            {
                Header = $"{label}    {free}".Replace("_", "__"),
                Icon = new Image { Source = ShellIcons.GetDrive(d.Name), Width = 16, Height = 16 },
            };
            var root = d.Name;
            item.Click += (_, _) =>
            {
                var target = lastPathPerDrive.TryGetValue(root, out var p) && Directory.Exists(p) ? p : root;
                _ = NavigateAsync(target);
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    #endregion

    #region Tabs

    /// <summary>Opens a tab next to <paramref name="after"/> (default: the current tab), with its folder unless a path is given; the folder brings its own sort.</summary>
    public async Task NewTabAsync(string? path = null, PanelTab? after = null)
    {
        after ??= active;
        var tab = CreateTab(path ?? after.FolderPath);
        tabs.Insert(tabs.IndexOf(after) + 1, tab);
        await SwitchToTabAsync(tab);
    }

    public Task CloseTabAsync(PanelTab? tab = null)
    {
        tab ??= active;
        int i = tabs.IndexOf(tab);
        if (i < 0 || tabs.Count <= 1 || tab.IsLocked) return Task.CompletedTask;
        return CloseTabsAsync([tab], tabs[i + 1 < tabs.Count ? i + 1 : i - 1]);
    }

    public bool CanReopenTab => closedTabs.Count > 0;

    /// <summary>Brings back this panel's last closed tab with its history, filter and sort, where it was.</summary>
    public Task ReopenTabAsync()
    {
        if (closedTabs.Reopen(tabs) is not { } tab) return Task.CompletedTask;
        tab.ShowHidden = ShowHidden; // may have changed while it was closed
        return SwitchToTabAsync(tab);
    }

    public Task CloseOtherTabsAsync(PanelTab tab) => CloseTabsAsync(TabRules.Others(tabs, tab, IsLocked), tab);

    public Task CloseTabsToRightAsync(PanelTab tab) => CloseTabsAsync(TabRules.ToTheRight(tabs, tab, IsLocked), tab);

    static bool IsLocked(PanelTab t) => t.IsLocked;

    public void SetLocked(PanelTab tab, bool locked)
    {
        tab.IsLocked = locked;
        StateChanged?.Invoke();
    }

    /// <summary>Closes several tabs; shows <paramref name="keep"/> if the current tab is one of them.</summary>
    async Task CloseTabsAsync(IReadOnlyList<PanelTab> closing, PanelTab keep)
    {
        // Remove right away, not after the load: a slow folder must not leave closing tabs clickable.
        var switching = closing.Contains(active) ? SwitchToTabAsync(keep) : Task.CompletedTask;
        foreach (var t in closing)
            if (closedTabs.Close(tabs, t)) t.Unload(); // don't keep big listings in memory for closed tabs
        await switching;
    }

    public Task CycleTabAsync(int delta)
    {
        if (tabs.Count < 2) return Task.CompletedTask;
        int i = (tabs.IndexOf(active) + delta + tabs.Count) % tabs.Count;
        return SwitchToTabAsync(tabs[i]);
    }

    async Task SwitchToTabAsync(PanelTab tab)
    {
        if (active != null && active != tab) active.LastFocusedName = FocusedItem?.Name;
        CancelSizeCalc();
        active = tab;
        UpdateTabStates();
        StateChanged?.Invoke();

        // Always re-read: inactive tabs are not watched for changes.
        var error = await LoadTabAsync(tab, tab.FolderPath);
        if (error == PanelTab.Superseded || active != tab) return;
        if (error != null)
        {
            var fallback = PathUtil.ExistingAncestor(tab.FolderPath) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (await LoadTabAsync(tab, fallback) != null || active != tab) return;
        }
        tab.AddHistory(tab.FolderPath);
        Bind(tab.LastFocusedName, IsActivePanel);
    }

    void UpdateTabStates()
    {
        foreach (var t in tabs)
        {
            t.IsCurrent = t == active;
            t.IsHighlighted = t.IsCurrent && IsActivePanel;
        }
    }

    void Tab_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this);
        if (sender is FrameworkElement { Tag: PanelTab t } && t != active) _ = SwitchToTabAsync(t);
        else FocusGrid();
    }

    void TabClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PanelTab t }) _ = CloseTabAsync(t);
    }

    void TabsList_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        if ((e.OriginalSource as FrameworkElement)?.DataContext is PanelTab t)
        {
            _ = CloseTabAsync(t);
            e.Handled = true;
        }
    }

    void TabsList_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not PanelTab t) return;
        TabMenuRequested?.Invoke(this, t);
        e.Handled = true;
    }

    // ---- Dragging tabs: reorder in this panel, or drop on the other panel's tab strip to move the tab there ----

    const string TabFormat = "Bilbo.Tab";
    sealed record DraggedTab(FilePanel From, PanelTab Tab);
    Point? tabPressAt;

    void Tab_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => tabPressAt = e.GetPosition(TabsList);

    void Tab_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (tabPressAt is not { } start || e.LeftButton != MouseButtonState.Pressed || sender is not FrameworkElement { Tag: PanelTab tab } source)
            return;
        var delta = e.GetPosition(TabsList) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        tabPressAt = null;
        source.ReleaseMouseCapture(); // the button holds the mouse; dropping must not end in a click
        DragDrop.DoDragDrop(source, new DataObject(TabFormat, new DraggedTab(this, tab)), DragDropEffects.Move);
    }

    void Tab_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => tabPressAt = null;

    int TabDropIndex(DragEventArgs e)
    {
        var bounds = new List<(double, double)>();
        for (int i = 0; i < tabs.Count; i++)
            if (TabsList.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement c)
                bounds.Add((c.TranslatePoint(new Point(), TabsList).X, c.ActualWidth));
        return TabRules.DropIndex(bounds, e.GetPosition(TabsList).X);
    }

    void TabStrip_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(TabFormat) is not DraggedTab d) { e.Effects = DragDropEffects.None; return; }
        if (d.From != this)
        {
            e.Effects = d.From.tabs.Count > 1 ? DragDropEffects.Move : DragDropEffects.None; // a panel keeps one tab
            return;
        }
        e.Effects = DragDropEffects.Move;
        // Same panel: move the tab as the mouse goes, so the strip shows where it will land.
        int from = tabs.IndexOf(d.Tab), to = TabDropIndex(e);
        if (to > from) to--; // the tab itself leaves its old place
        if (from >= 0 && to != from) { tabs.Move(from, to); StateChanged?.Invoke(); }
    }

    async void TabStrip_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(TabFormat) is not DraggedTab d || d.From == this || d.From.tabs.Count < 2) return;
        int index = TabDropIndex(e);
        Activated?.Invoke(this);
        await d.From.GiveAwayTabAsync(d.Tab);
        d.Tab.ShowHidden = ShowHidden;
        tabs.Insert(Math.Min(index, tabs.Count), d.Tab);
        await SwitchToTabAsync(d.Tab);
    }

    /// <summary>Removes a tab that moves to the other panel (not "closed": it can't be reopened here).</summary>
    async Task GiveAwayTabAsync(PanelTab tab)
    {
        int i = tabs.IndexOf(tab);
        if (i < 0 || tabs.Count < 2) return;
        var switching = tab == active ? SwitchToTabAsync(tabs[i + 1 < tabs.Count ? i + 1 : i - 1]) : Task.CompletedTask;
        tabs.Remove(tab);
        tab.IsCurrent = tab.IsHighlighted = false;
        await switching;
    }

    #endregion

    #region Cursor, marks, focus, sizes

    /// <summary>Selected items (excluding ".."), or the item under the cursor if nothing is selected.</summary>
    public IReadOnlyList<FileItem> GetTargets()
    {
        var list = FileGrid.SelectedItems.Cast<FileItem>().Where(i => !i.IsParent).ToList();
        if (list.Count == 0 && FileGrid.CurrentItem is FileItem { IsParent: false } current) list.Add(current);
        return list;
    }

    /// <summary>Items currently listed (filter applied), without "..".</summary>
    public IEnumerable<FileItem> VisibleItems => active.View.Cast<FileItem>().Where(i => !i.IsParent);

    /// <summary>Selects exactly the listed names (cursor stays put; first match is scrolled into view).</summary>
    public void SelectByNames(ICollection<string> names)
    {
        var set = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        FileGrid.SelectedItems.Clear();
        FileItem? first = null;
        foreach (var item in VisibleItems)
        {
            if (!set.Contains(item.Name)) continue;
            FileGrid.SelectedItems.Add(item);
            first ??= item;
        }
        if (first != null) FileGrid.ScrollIntoView(first);
        UpdateMarks();
        UpdateStatus();
        SelectionInfoChanged?.Invoke(this);
    }

    /// <summary>Selects (or unselects) the items picked by <paramref name="mask"/>, keeping the rest of the selection.</summary>
    public int MarkByMask(string mask, bool select)
    {
        var picked = NameFilter.Pick(VisibleItems, mask);
        foreach (var item in picked)
        {
            if (select && !FileGrid.SelectedItems.Contains(item)) FileGrid.SelectedItems.Add(item);
            else if (!select) FileGrid.SelectedItems.Remove(item);
        }
        AfterMarking();
        return picked.Count;
    }

    /// <summary>Selects what wasn't selected and unselects what was (files and folders).</summary>
    public void InvertMarks()
    {
        var selected = FileGrid.SelectedItems.Cast<FileItem>().ToHashSet();
        FileGrid.SelectedItems.Clear();
        foreach (var item in VisibleItems)
            if (!selected.Contains(item)) FileGrid.SelectedItems.Add(item);
        AfterMarking();
    }

    void AfterMarking()
    {
        UpdateMarks();
        UpdateStatus();
        SelectionInfoChanged?.Invoke(this);
    }

    /// <summary>Name of the item to put the cursor on after the given items disappear.</summary>
    public string? NeighborName(IReadOnlyList<FileItem> removing)
    {
        var set = removing.ToHashSet();
        var list = active.View.Cast<FileItem>().ToList();
        int last = list.FindLastIndex(set.Contains);
        for (int i = last + 1; i < list.Count; i++) if (!set.Contains(list[i])) return list[i].Name;
        for (int i = last - 1; i >= 0; i--) if (!set.Contains(list[i])) return list[i].Name;
        return null;
    }

    void FileGrid_CurrentCellChanged(object? sender, EventArgs e)
    {
        var current = FileGrid.CurrentItem as FileItem;
        if (cursorItem != current)
        {
            if (cursorItem != null) cursorItem.IsCursor = false;
            cursorItem = current;
            if (current != null) current.IsCursor = true;
        }
        UpdateMarks();
        UpdateStatus();
        SelectionInfoChanged?.Invoke(this);
    }

    void FileGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateMarks();
        UpdateStatus();
        SelectionInfoChanged?.Invoke(this);
    }

    /// <summary>
    /// A row shows as "marked" (check + tint) when it is part of a multi-selection,
    /// or selected while the cursor is elsewhere. A lone cursor row is just the cursor.
    /// </summary>
    void UpdateMarks()
    {
        foreach (var item in markedItems) item.IsMarked = false;
        markedItems.Clear();
        int count = FileGrid.SelectedItems.Count;
        foreach (FileItem item in FileGrid.SelectedItems)
        {
            if (item.IsParent || (count == 1 && item == cursorItem)) continue;
            item.IsMarked = true;
            markedItems.Add(item);
        }
    }

    void FocusItem(FileItem item, bool takeFocus)
    {
        FileGrid.SelectedItem = item;
        FileGrid.CurrentCell = new DataGridCellInfo(item, FileGrid.Columns[0]);
        FileGrid.ScrollIntoView(item);
        if (takeFocus) FocusCell(item);
    }

    void FocusCell(FileItem item)
    {
        FileGrid.UpdateLayout();
        if (FileGrid.ItemContainerGenerator.ContainerFromItem(item) is DataGridRow row
            && FindChild<DataGridCell>(row) is { } cell)
            cell.Focus();
        else
            FileGrid.Focus();
    }

    /// <summary>Gives keyboard focus back to the grid without changing the selection.</summary>
    public void FocusGrid()
    {
        if (FocusedItem is { } item && active.View.Contains(item))
        {
            FileGrid.ScrollIntoView(item);
            FocusCell(item);
        }
        else if (active.View.Cast<FileItem>().FirstOrDefault() is { } first)
            FocusItem(first, true);
        else
            FileGrid.Focus();
    }

    public void FocusFilter() { FilterBox.Focus(); FilterBox.SelectAll(); }

    /// <summary>
    /// Calculates folder sizes, up to <see cref="MaxParallelSizes"/> at a time, showing running totals.
    /// Stopped by <see cref="CancelSizeCalc"/> (navigating, switching tabs, refreshing, Esc).
    /// </summary>
    public async Task CalcSizesAsync(IEnumerable<FileItem> items)
    {
        var dirs = items.Where(i => i.IsDirectory && !i.IsParent && !i.IsCalculating).ToList();
        if (dirs.Count == 0) return;
        var cts = sizeCts ??= new CancellationTokenSource();
        var token = cts.Token;
        sizeRuns++;
        foreach (var d in dirs) d.BeginSizeCalc();
        UpdateStatus();

        var queue = new Queue<FileItem>(dirs);
        // Workers resume on the UI thread after each await, so the queue needs no locking.
        async Task Worker()
        {
            while (!token.IsCancellationRequested && queue.TryDequeue(out var dir))
            {
                var progress = new Progress<long>(bytes => { dir.ReportSizeProgress(bytes); UpdateShares(); UpdateStatus(); });
                try
                {
                    long started = System.Diagnostics.Stopwatch.GetTimestamp();
                    long size = await Task.Run(() => PathUtil.DirectorySize(dir.FullPath, token, progress), token);
                    Perf.Record(Perf.FolderSize, Perf.Since(started));
                    dir.EndSizeCalc(size);
                    UpdateShares();
                    UpdateStatus();
                }
                catch (OperationCanceledException) { dir.CancelSizeCalc(); }
            }
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Min(MaxParallelSizes, dirs.Count)).Select(_ => Worker()));
        foreach (var d in queue) d.CancelSizeCalc(); // never started
        if (--sizeRuns == 0 && sizeCts == cts) sizeCts = null;
        UpdateShares();
        UpdateStatus();
        // Space map: sizes are known now, so sort biggest first (once, rather than rows jumping while they count).
        if (!token.IsCancellationRequested && active.SpaceMap && sizeRuns == 0) Resort();
    }

    /// <summary>True while folder sizes are being calculated (Esc stops them).</summary>
    public bool IsCalculatingSizes => sizeCts != null;

    public void CancelSizeCalc()
    {
        var cts = sizeCts;
        if (cts == null) return;
        sizeCts = null;
        cts.Cancel();
    }

    public Task CalcAllSizesAsync() => CalcSizesAsync(active.View.Cast<FileItem>());

    List<FileItem> UnknownSizeFolders() => active.View.Cast<FileItem>().Where(i => i.IsDirectory && !i.IsParent && i.Size < 0).ToList();

    #endregion

    #region Flat view + space map

    /// <summary>Toggles flat view (all files below this folder) for the current tab.</summary>
    public async Task ToggleFlatViewAsync()
    {
        active.FlatView = !active.FlatView;
        await ReloadAsync();
    }

    /// <summary>Toggles the space map: biggest first, share bars, folder sizes calculated automatically.</summary>
    public void ToggleSpaceMap()
    {
        var focused = FocusedItem;
        active.SpaceMap = !active.SpaceMap;
        UpdateSortGlyphs();
        UpdateModeUi();
        RecalcTotals();
        UpdateShares();
        UpdateStatus();
        if (focused != null && active.View.Contains(focused)) FocusItem(focused, FileGrid.IsKeyboardFocusWithin);
        if (active.SpaceMap) _ = CalcSizesAsync(UnknownSizeFolders());
    }

    /// <summary>True while a flat view is scanning (Esc stops it and shows what was found).</summary>
    public bool IsScanningFlat => flatCts != null;

    public void StopFlatScan() => flatCts?.Cancel();

    void UpdateModeUi()
    {
        FolderColumn.Visibility = active.FlatView ? Visibility.Visible : Visibility.Collapsed;
        ShareColumn.Visibility = active.SpaceMap ? Visibility.Visible : Visibility.Collapsed;
        UpdateTypeColumn(FileGrid.ActualWidth);
        SetToggle(FlatButton, active.FlatView);
        SetToggle(SpaceButton, active.SpaceMap);

        static void SetToggle(Button b, bool on)
        {
            if (on) b.SetResourceReference(BackgroundProperty, "BilboSegmentOn");
            else b.ClearValue(BackgroundProperty);
        }
    }

    /// <summary>Space map: each listed item's part of the total (folders count once their size is known).</summary>
    void UpdateShares()
    {
        if (!active.SpaceMap) return;
        long total = 0;
        foreach (FileItem i in active.View) if (!i.IsParent && i.Size > 0) total += i.Size;
        spaceTotal = total;
        foreach (FileItem i in active.View) i.Share = total > 0 && i.Size > 0 ? (double)i.Size / total : 0;
    }

    /// <summary>Re-applies the sort, keeping the selection and the cursor.</summary>
    void Resort()
    {
        var focused = FocusedItem;
        bool hadFocus = FileGrid.IsKeyboardFocusWithin;
        var selected = FileGrid.SelectedItems.Cast<FileItem>().ToList();
        active.View.Refresh();
        if (selected.Count > 1)
        {
            foreach (var s in selected) if (!FileGrid.SelectedItems.Contains(s)) FileGrid.SelectedItems.Add(s);
            if (focused != null) FileGrid.CurrentCell = new DataGridCellInfo(focused, FileGrid.Columns[0]);
        }
        else if (focused != null && active.View.Contains(focused))
        {
            FocusItem(focused, hadFocus);
        }
        UpdateMarks();
    }

    void ToggleCurrentAndMoveDown()
    {
        if (FileGrid.CurrentItem is not FileItem item) return;
        if (!item.IsParent)
        {
            if (FileGrid.SelectedItems.Contains(item)) FileGrid.SelectedItems.Remove(item);
            else FileGrid.SelectedItems.Add(item);
        }
        var list = active.View.Cast<FileItem>().ToList();
        int idx = list.IndexOf(item);
        if (idx >= 0 && idx + 1 < list.Count)
        {
            var next = list[idx + 1];
            FileGrid.CurrentCell = new DataGridCellInfo(next, FileGrid.Columns[0]);
            FileGrid.ScrollIntoView(next);
            FocusCell(next);
        }
    }

    #endregion

    #region Status

    void RecalcTotals()
    {
        visibleBytes = 0;
        visibleFiles = visibleDirs = 0;
        foreach (FileItem i in active.View)
        {
            if (i.IsParent) continue;
            if (i.IsDirectory) visibleDirs++;
            else { visibleFiles++; visibleBytes += i.Size; }
        }
        UpdateShares(); // the filter may have changed what's listed
    }

    void UpdateFreeSpace()
    {
        FreeText.Text = "";
        MeterFill.Width = 0;
        try
        {
            var root = Path.GetPathRoot(active.FolderPath);
            if (!string.IsNullOrEmpty(root) && !root.StartsWith(@"\\"))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    FreeText.Text = $"{Format.Size(drive.AvailableFreeSpace)} free";
                    MeterFill.Width = MeterWidth * (1 - (double)drive.TotalFreeSpace / Math.Max(1, drive.TotalSize));
                }
            }
        }
        catch { /* not a local drive */ }
    }

    void UpdateStatus()
    {
        int files = 0, dirs = 0;
        long bytes = 0;
        foreach (var i in markedItems)
        {
            if (i.IsDirectory) { dirs++; if (i.Size > 0) bytes += i.Size; }
            else { files++; bytes += i.Size; }
        }
        int total = visibleFiles + visibleDirs;
        if (files + dirs > 0)
        {
            StatusMain.Text = $"{files + dirs} selected · {Format.Size(bytes)}";
            StatusMain.FontWeight = FontWeights.SemiBold;
            StatusMain.SetResourceReference(TextElement.ForegroundProperty, "BilboText");
            StatusDetail.Text = $"of {total} items";
        }
        else
        {
            StatusMain.Text = total == 1 ? "1 item" : $"{total} items";
            StatusMain.FontWeight = FontWeights.Normal;
            StatusMain.SetResourceReference(TextElement.ForegroundProperty, "BilboText2");
            StatusDetail.Text =
                active.FlatView ? $"Flat view · {visibleFiles:N0} files below this folder · {Format.Size(visibleBytes)}"
                                  + (active.LoadNote != null ? $" · {active.LoadNote}" : "") :
                active.SpaceMap ? $"Space map · {Format.Size(spaceTotal)} in {visibleDirs} folders and {visibleFiles} files"
                                  + (IsCalculatingSizes ? " · calculating…" : "") :
                $"{visibleDirs} folders · {visibleFiles} files · {Format.Size(visibleBytes)}";
        }
    }

    #endregion

    #region File system watcher

    /// <summary>Watches <paramref name="path"/> for changes; null stops watching.</summary>
    void Watch(string? path)
    {
        if (watcher != null && path != null && PathUtil.Same(watcher.Path, path)) return;
        watcher?.Dispose();
        watcher = null;
        pendingChanges.Clear();
        pendingFullReload = false;
        if (path == null) return;
        try
        {
            var w = new FileSystemWatcher(path)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size
                             | NotifyFilters.LastWrite | NotifyFilters.Attributes,
                InternalBufferSize = 64 * 1024,
            };
            // Events arrive on thread-pool threads; queue the names on the UI thread.
            FileSystemEventHandler changed = (_, e) => Dispatcher.BeginInvoke(() => QueueChange(w, e.Name, null, false));
            w.Created += changed;
            w.Deleted += changed;
            w.Changed += changed;
            w.Renamed += (_, e) => Dispatcher.BeginInvoke(() => QueueChange(w, e.Name, e.OldName, false));
            // Buffer overflow (or the folder went away): individual names were lost, re-read everything.
            w.Error += (_, _) => Dispatcher.BeginInvoke(() => QueueChange(w, null, null, true));
            w.EnableRaisingEvents = true;
            pendingChanges.Clear();
            pendingFullReload = false;
            watcher = w;
        }
        catch { /* some locations cannot be watched */ }
    }

    void QueueChange(FileSystemWatcher source, string? name, string? oldName, bool full)
    {
        if (source != watcher) return; // from a folder we already left
        if (full) pendingFullReload = true;
        if (!string.IsNullOrEmpty(name)) pendingChanges.Add(name);
        if (!string.IsNullOrEmpty(oldName)) pendingChanges.Add(oldName);
        if (pendingChanges.Count > MaxIncrementalChanges) pendingFullReload = true;
        ScheduleRefresh();
    }

    /// <summary>Debounced: 300 ms after the last change, but no later than <see cref="MaxRefreshDelay"/> after the first.</summary>
    void ScheduleRefresh()
    {
        var now = DateTime.UtcNow;
        if (!refreshTimer.IsEnabled) firstPendingAt = now;
        else if (now - firstPendingAt >= MaxRefreshDelay) return; // let the running timer fire
        refreshTimer.Stop();
        refreshTimer.Start();
    }

    /// <summary>Applies queued watcher changes: only the changed rows, or a full reload when that's cheaper or required.</summary>
    async Task FlushChangesAsync()
    {
        var tab = active;
        bool full = pendingFullReload || !Directory.Exists(tab.FolderPath);
        var names = pendingChanges.ToList();
        pendingChanges.Clear();
        pendingFullReload = false;
        if (full) { await ReloadAsync(); return; }
        if (names.Count == 0) return;

        bool hadFocus = FileGrid.IsKeyboardFocusWithin;
        var cursor = FocusedItem;
        var fallback = cursor != null && names.Contains(cursor.Name, StringComparer.OrdinalIgnoreCase) ? NeighborName([cursor]) : null;

        if (!await tab.ApplyChangesAsync(names) || active != tab) return;

        // The cursor row was removed (deleted, renamed, or replaced after a case change): put it somewhere sensible.
        if (cursor != null && !tab.Items.Contains(cursor))
        {
            var target = FindByName(cursor.Name) ?? FindByName(fallback) ?? tab.View.Cast<FileItem>().FirstOrDefault();
            if (target != null) FocusItem(target, hadFocus);
        }
        RecalcTotals();
        UpdateFreeSpace();
        UpdateMarks();
        UpdateStatus();
        SelectionInfoChanged?.Invoke(this);
        if (tab.SpaceMap) _ = CalcSizesAsync(UnknownSizeFolders());
    }

    #endregion

    #region Loading indicator

    /// <summary>Loads a folder into a tab; slow loads (over 250 ms) show a progress bar and "Loading…".</summary>
    async Task<string?> LoadTabAsync(PanelTab tab, string path)
    {
        // A newer load replaces a running flat scan; stop it instead of letting it finish unseen.
        flatCts?.Cancel();
        CancellationTokenSource? scan = null;
        Progress<int>? progress = null;
        if (tab.FlatView)
        {
            scan = flatCts = new CancellationTokenSource();
            progress = new Progress<int>(n =>
            {
                if (flatCts != scan) return;
                StatusMain.Text = $"Scanning… {n:N0} files";
                StatusDetail.Text = "Esc stops and shows what was found";
            });
        }
        if (loadsRunning++ == 0) loadingTimer.Start();
        try
        {
            // Another folder: show it in its own sort.
            var folderSort = PathUtil.Same(tab.FolderPath, path) ? ((string, ListSortDirection)?)null : Sorts.For(path);
            return await tab.LoadAsync(path, progress, scan?.Token ?? default, folderSort);
        }
        finally
        {
            if (scan != null && flatCts == scan) flatCts = null;
            if (--loadsRunning == 0)
            {
                loadingTimer.Stop();
                ShowLoading(false);
            }
        }
    }

    void ShowLoading(bool show)
    {
        bool shown = LoadingBar.Visibility == Visibility.Visible;
        if (show == shown) return;
        LoadingBar.Visibility = show ? Visibility.Visible : Visibility.Hidden;
        LoadingBar.IsIndeterminate = show;
        if (show)
        {
            StatusMain.Text = "Loading…";
            StatusDetail.Text = "";
        }
        else
        {
            UpdateStatus();
        }
    }

    #endregion

    #region Toolbar + filter

    void Back_Click(object sender, RoutedEventArgs e) => _ = GoBackAsync();
    void Forward_Click(object sender, RoutedEventArgs e) => _ = GoForwardAsync();
    void Up_Click(object sender, RoutedEventArgs e) => _ = GoUpAsync();
    void NewTab_Click(object sender, RoutedEventArgs e) => _ = NewTabAsync();
    void Flat_Click(object sender, RoutedEventArgs e) { Activated?.Invoke(this); _ = ToggleFlatViewAsync(); }
    void Space_Click(object sender, RoutedEventArgs e) { Activated?.Invoke(this); ToggleSpaceMap(); FocusGrid(); }

    void History_Click(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
        menu.SetResourceReference(FontFamilyProperty, "UiFont"); // else it inherits the button's icon font: no letters, just boxes
        foreach (var path in active.History)
        {
            var item = new MenuItem
            {
                Header = path.Replace("_", "__"),
                FontWeight = PathUtil.Same(path, active.FolderPath) ? FontWeights.SemiBold : FontWeights.Normal,
            };
            item.Click += (_, _) => _ = NavigateAsync(path);
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "(no recent folders)", IsEnabled = false });
        menu.IsOpen = true;
        e.Handled = true;
    }

    void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (active == null) return;
        active.Filter = FilterBox.Text;
        RecalcTotals();
        UpdateStatus();
    }

    void FilterBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            FilterBox.Text = "";
            FocusGrid();
            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Down)
        {
            var first = active.View.Cast<FileItem>().FirstOrDefault(i => !i.IsParent) ?? active.View.Cast<FileItem>().FirstOrDefault();
            if (first != null) FocusItem(first, true);
            e.Handled = true;
        }
    }

    #endregion

    #region Grid keyboard

    void FileGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        var items = active.View.Cast<FileItem>();

        switch (key)
        {
            case Key.Enter when mods == ModifierKeys.None:
                if (FocusedItem is { } item) OpenItems(item, FileGrid.SelectedItems.Cast<FileItem>().ToList());
                break;
            case Key.Enter when mods == ModifierKeys.Shift && active.FlatView:
                // Leave flat view and show the file in its own folder.
                if (FocusedItem is { IsParent: false } file)
                {
                    active.FlatView = false;
                    _ = NavigateAsync(file.Folder, file.Name);
                }
                break;
            case Key.Back when mods == ModifierKeys.None:
            case Key.Up when mods == ModifierKeys.Alt:
            case Key.PageUp when mods == ModifierKeys.Control:
                _ = GoUpAsync();
                break;
            case Key.Left when mods == ModifierKeys.Alt:
                _ = GoBackAsync();
                break;
            case Key.Right when mods == ModifierKeys.Alt:
                _ = GoForwardAsync();
                break;
            case Key.Space when mods == ModifierKeys.None:
                if (FocusedItem is { IsDirectory: true, IsParent: false } dir) _ = CalcSizesAsync([dir]);
                break;
            case Key.Insert when mods == ModifierKeys.None:
                ToggleCurrentAndMoveDown();
                break;
            case Key.Home when mods == ModifierKeys.None:
                if (items.FirstOrDefault() is { } first) FocusItem(first, true);
                break;
            case Key.End when mods == ModifierKeys.None:
                if (items.LastOrDefault() is { } last) FocusItem(last, true);
                break;
            case Key.Apps:
            case Key.F10 when mods == ModifierKeys.Shift:
                RequestContextMenu();
                break;
            case Key.Escape when IsScanningFlat:
                StopFlatScan();
                break;
            case Key.Escape when IsCalculatingSizes:
                CancelSizeCalc();
                break;
            case Key.Escape when active.Filter.Length > 0:
                FilterBox.Text = "";
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    /// <summary>Type-ahead: typing jumps to the first name starting with the typed text.</summary>
    void FileGrid_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0) return;

        var now = DateTime.Now;
        if ((now - typeAheadAt).TotalMilliseconds > 900) typeAhead = "";
        typeAheadAt = now;
        if (typeAhead.Length == 0 && e.Text == " ") return;

        typeAhead += e.Text;
        var match = active.View.Cast<FileItem>()
            .FirstOrDefault(i => !i.IsParent && i.Name.StartsWith(typeAhead, StringComparison.OrdinalIgnoreCase));
        if (match != null) FocusItem(match, true);
        e.Handled = true;
    }

    void FileGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var member = e.Column.SortMemberPath;
        var direction = active.SortMember == member && active.SortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;
        var focused = FocusedItem;
        active.SetSort(member, direction);
        if (!active.SpaceMap) Sorts.Remember(active.FolderPath, member, direction); // the space map's sort is its own
        StateChanged?.Invoke();
        UpdateSortGlyphs();
        if (focused != null) FileGrid.ScrollIntoView(focused);
    }

    void FileGrid_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTypeColumn(e.NewSize.Width);

    /// <summary>Narrow panel, flat view or space map: drop the Type column so names (and the extra column) keep their room.</summary>
    void UpdateTypeColumn(double width)
    {
        bool busy = active != null && (active.FlatView || active.SpaceMap);
        var visibility = width < 620 || busy ? Visibility.Collapsed : Visibility.Visible;
        if (TypeColumn.Visibility != visibility) TypeColumn.Visibility = visibility;
    }

    void UpdateSortGlyphs()
    {
        foreach (var col in FileGrid.Columns)
            col.SortDirection = col.SortMemberPath == active.SortMember ? active.SortDirection : null;
    }

    #endregion

    #region Mouse: activation, double-click, context menu, drag & drop

    void Panel_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        Activated?.Invoke(this);
        if (e.ChangedButton == MouseButton.XButton1) { _ = GoBackAsync(); e.Handled = true; }
        else if (e.ChangedButton == MouseButton.XButton2) { _ = GoForwardAsync(); e.Handled = true; }
    }

    void FileGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        pressedItem = null;
        selectOnMouseUp = false;
        if (FindAncestor<ScrollBar>(e.OriginalSource) != null || FindAncestor<DataGridColumnHeader>(e.OriginalSource) != null) return;
        var row = FindAncestor<DataGridRow>(e.OriginalSource);
        if (row?.Item is not FileItem item) return;

        if (e.ClickCount == 2)
        {
            // The first click may already have narrowed a multi-selection to this item; use the one it found.
            OpenItems(item, pressSelection ?? []);
            pressSelection = null;
            e.Handled = true;
            return;
        }
        pressSelection = row.IsSelected && FileGrid.SelectedItems.Count > 1 ? FileGrid.SelectedItems.Cast<FileItem>().ToList() : null;

        dragStart = e.GetPosition(FileGrid);
        pressedItem = item;

        // Keep a multi-selection intact so it can be dragged; collapse it on mouse-up if no drag happened.
        if (row.IsSelected && FileGrid.SelectedItems.Count > 1 && Keyboard.Modifiers == ModifierKeys.None)
        {
            selectOnMouseUp = true;
            if (!FileGrid.IsKeyboardFocusWithin) FileGrid.Focus();
            e.Handled = true;
        }
    }

    void FileGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (selectOnMouseUp && pressedItem != null) FocusItem(pressedItem, true);
        selectOnMouseUp = false;
        pressedItem = null;
    }

    void FileGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || pressedItem is null || pressedItem.IsParent) return;
        var delta = e.GetPosition(FileGrid) - dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        IReadOnlyList<FileItem> dragged = FileGrid.SelectedItems.Contains(pressedItem) ? GetTargets() : [pressedItem];
        var paths = dragged.Select(i => i.FullPath).ToArray();
        pressedItem = null;
        selectOnMouseUp = false;
        if (paths.Length == 0) return;
        DragDrop.DoDragDrop(FileGrid, new DataObject(DataFormats.FileDrop, paths),
            DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
    }

    void FileGrid_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = ComputeDropEffect(e, out _);
        e.Handled = true;
    }

    void FileGrid_Drop(object sender, DragEventArgs e)
    {
        var effect = ComputeDropEffect(e, out var target);
        // Report "copy" back to the source even for moves: we move the files ourselves (asynchronously),
        // and a reported "move" can make Explorer delete the originals itself before we're done.
        e.Effects = effect == DragDropEffects.None ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
        if (effect == DragDropEffects.None) return;
        var files = (string[])e.Data.GetData(DataFormats.FileDrop);
        Activated?.Invoke(this);
        FilesDropped?.Invoke(this, files, target, effect == DragDropEffects.Move);
    }

    DragDropEffects ComputeDropEffect(DragEventArgs e, out string target)
    {
        target = active.FolderPath;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files)
            return DragDropEffects.None;

        if (FindAncestor<DataGridRow>(e.OriginalSource)?.Item is FileItem { IsDirectory: true } dir)
            target = dir.FullPath;

        return DropEffect(files, target, e.KeyStates, e.AllowedEffects);
    }

    /// <summary>
    /// Dropping <paramref name="files"/> on <paramref name="target"/>: Explorer's rules (move on the same drive, copy
    /// across drives; Ctrl copies, Shift moves). None when dropping a folder on itself or files where they already are.
    /// </summary>
    public static DragDropEffects DropEffect(string[] files, string target, DragDropKeyStates keys, DragDropEffects allowed)
    {
        if (files.Length == 0) return DragDropEffects.None;
        if (files.Any(f => PathUtil.Same(f, target)) || files.All(f => PathUtil.Same(Path.GetDirectoryName(f), target)))
            return DragDropEffects.None;

        bool ctrl = (keys & DragDropKeyStates.ControlKey) != 0;
        bool shift = (keys & DragDropKeyStates.ShiftKey) != 0;
        bool sameDrive = string.Equals(Path.GetPathRoot(files[0]), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase);
        var wanted = ctrl ? DragDropEffects.Copy : shift ? DragDropEffects.Move : sameDrive ? DragDropEffects.Move : DragDropEffects.Copy;

        if ((allowed & wanted) != 0) return wanted;
        return (allowed & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.None;
    }

    void FileGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<DataGridColumnHeader>(e.OriginalSource) != null) return;
        var row = FindAncestor<DataGridRow>(e.OriginalSource);
        if (row?.Item is FileItem { IsParent: false } item)
        {
            if (!row.IsSelected) FileGrid.SelectedItem = item;
            FileGrid.CurrentCell = new DataGridCellInfo(item, FileGrid.Columns[0]);
            ContextMenuRequested?.Invoke(this, GetTargets().Select(i => i.FullPath).ToList());
        }
        else
        {
            ContextMenuRequested?.Invoke(this, [active.FolderPath]);
        }
        e.Handled = true;
    }

    void RequestContextMenu()
    {
        var targets = GetTargets();
        ContextMenuRequested?.Invoke(this, targets.Count > 0 ? targets.Select(i => i.FullPath).ToList() : [active.FolderPath]);
    }

    #endregion

    #region Helpers

    void ShowError(string message) =>
        MessageBox.Show(Window.GetWindow(this), message, "Bilbo", MessageBoxButton.OK, MessageBoxImage.Warning);

    static T? FindAncestor<T>(object? source) where T : DependencyObject
    {
        var d = source as DependencyObject;
        while (d != null && d is not T)
            d = d is Visual or Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int n = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) return t;
            if (FindChild<T>(child) is { } found) return found;
        }
        return null;
    }

    #endregion
}
