using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Bilbo.Controls;
using Bilbo.Dialogs;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo;

public partial class MainWindow : Window
{
    readonly AppSettings settings = App.Settings;
    readonly RecentFolders recent = new(App.Settings.RecentFolders);
    readonly DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    readonly Dictionary<FilePanel, PanelTab> syncTabs = new();
    readonly UndoHistory undo = new();
    bool undoing;
    readonly SessionSaver session;
    /// <summary>Held by the first Bilbo window, the only one that saves its tabs as they change; null in later ones.</summary>
    readonly Mutex? firstWindow = SessionSaver.TryClaim(@"Local\Bilbo.FirstWindow");
    FilePanel active;
    /// <summary>Preview or Git pane, shown in place of the inactive panel; null when both panels show.</summary>
    UserControl? sidePane;
    bool previewOn => sidePane == Preview;
    bool gitOn => sidePane == GitView;
    InstantSearch? search;
    PerfWindow? perfWindow;
    PanelSync? sync;
    /// <summary>The panel sync is moving right now (its own PathChanged is not mapped back).</summary>
    FilePanel? syncFollower;
    /// <summary>Relative folder the other side has no match for, or null.</summary>
    string? syncMiss;

    FilePanel Other => active == LeftPanel ? RightPanel : LeftPanel;
    IntPtr Hwnd => new WindowInteropHelper(this).Handle;

    public MainWindow()
    {
        InitializeComponent();
        foreach (var (mode, label) in ThemeService.Choices)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, Tag = "theme:" + mode };
            item.Click += Cmd_Click;
            ThemeMenu.Items.Add(item);
        }
        active = LeftPanel;
        // Only the first window auto-saves; a later one saves on close, merging just its own window and tabs.
        session = new SessionSaver(CapturePanels,
            () => { if (firstWindow != null) SettingsStore.Save(settings); else SettingsStore.SaveWindowState(settings); },
            TimeSpan.FromSeconds(2));

        var folderSorts = new FolderSorts(settings.FolderSorts);
        foreach (var panel in new[] { LeftPanel, RightPanel })
        {
            panel.Sorts = folderSorts;
            panel.Activated += SetActivePanel;
            panel.PathChanged += p => { recent.Add(p.CurrentPath); UpdateActions(); if (p == active) { SchedulePreview(); if (gitOn) GitView.ShowFolder(p.CurrentPath); } FollowSync(p); session.Changed(); };
            panel.StateChanged += () => session.Changed();
            panel.SelectionInfoChanged += p => { if (p == active) { UpdateActions(); SchedulePreview(); } };
            panel.ContextMenuRequested += OnContextMenuRequested;
            panel.TabMenuRequested += OnTabMenuRequested;
            panel.FilesDropped += OnFilesDropped;
            panel.SetRowHeight(settings.CompactRows ? 30 : 34);
        }

        Places.NavigateRequested += async path => { await active.NavigateAsync(path); active.FocusGrid(); };
        Places.OpenInOtherRequested += async path => await WithoutSync(() => Other.NavigateAsync(path));
        Places.FavoritesChanged += () => SettingsStore.Save(settings);
        Places.GuideRequested += () => Guide.Open();
        Places.FilesDropped += (files, target, move) => OnFilesDropped(active, files, target, move);
        Places.ShellMenuRequested += path => OnContextMenuRequested(active, [path]);
        Places.FollowPanel = settings.FollowFolderTree;
        Places.FavoritesHeight = settings.FavoritesHeight;
        Places.LayoutChanged += () => { settings.FavoritesHeight = Places.FavoritesHeight; SettingsStore.Save(settings); };
        _ = Places.SetShowHiddenAsync(settings.ShowHidden);
        Guide.Closed += () => { if (IsActive) active.FocusGrid(); };
        Places.SetTree(FavoriteTree.Initialize(settings));

        Preview.CloseRequested += () => ShowSidePane(null);
        GitView.CloseRequested += () => ShowSidePane(null);
        GitView.Folder = () => active.CurrentPath;
        GitView.CommandFinished += () => _ = active.ReloadAsync(); // clone, switch, pull… change files
        GitView.Init(settings);
        ApplyGitEnabled();
        previewTimer.Tick += (_, _) =>
        {
            previewTimer.Stop();
            if (previewOn) Preview.Show(active.FocusedItem);
        };

        searchTimer.Tick += async (_, _) => { searchTimer.Stop(); await RunSearchAsync(); };

        ThemeService.Changed += UpdateToggleButtons;
        UpdateToggleButtons();
        ApplySidebar();
        RestorePlacement();
    }

    #region Startup / shutdown

    void RestorePlacement()
    {
        Width = Math.Max(MinWidth, settings.Width);
        Height = Math.Max(MinHeight, settings.Height);

        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                              SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (settings.Left is double left && settings.Top is double top && screen.Contains(new Point(left + 60, top + 20)))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        if (settings.Maximized) WindowState = WindowState.Maximized;

        double ratio = Math.Clamp(settings.SplitRatio, 0.15, 0.85);
        PanelsGrid.ColumnDefinitions[2].Width = new GridLength(ratio, GridUnitType.Star);
        PanelsGrid.ColumnDefinitions[4].Width = new GridLength(1 - ratio, GridUnitType.Star);
    }

    async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string downloads = Path.Combine(home, "Downloads");

        await LeftPanel.InitAsync(settings.LeftPanel, settings.ShowHidden, home);
        await RightPanel.InitAsync(settings.RightPanel, settings.ShowHidden, Directory.Exists(downloads) ? downloads : home);

        SetActivePanel(settings.ActivePanel == 1 ? RightPanel : LeftPanel);
        session.Start(autoSave: firstWindow != null);
        notifier = new Notifier(Hwnd);
        ShellOps.Transfers.Changed += UpdateQueueButton;
        ShellOps.Transfers.Finished += OnTransferFinished;
        if (App.StartupPath is { } startPath) await active.NavigateAsync(startPath);
        active.FocusGrid();

        // First launch: introduce the features once.
        if (!settings.GuideShown)
        {
            settings.GuideShown = true;
            SettingsStore.Save(settings);
            Guide.Open();
        }
    }

    void Window_Activated(object? sender, EventArgs e) => Places.RefreshDrives();

    void Window_Closing(object? sender, CancelEventArgs e)
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        settings.Left = bounds.Left;
        settings.Top = bounds.Top;
        settings.Width = bounds.Width;
        settings.Height = bounds.Height;
        settings.Maximized = WindowState == WindowState.Maximized;

        double l = PanelsGrid.ColumnDefinitions[2].ActualWidth, r = PanelsGrid.ColumnDefinitions[4].ActualWidth;
        if (l + r > 0) settings.SplitRatio = l / (l + r);

        settings.Theme = ThemeService.Mode;
        session.Close();
        ShellOps.Transfers.Changed -= UpdateQueueButton;
        ShellOps.Transfers.Finished -= OnTransferFinished;
        notifier?.Dispose();
        firstWindow?.Dispose();
        search?.Dispose(); // the helper exits when its pipe closes
    }

    // ---- Transfer queue + "done" notifications ----

    Notifier? notifier;

    /// <summary>Copies and moves at least this long get a notification when Bilbo isn't the front window.</summary>
    static readonly TimeSpan NotifyAfter = TimeSpan.FromSeconds(10);

    void UpdateQueueButton()
    {
        int n = ShellOps.Transfers.Waiting.Count;
        QueueButton.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueButton.Content = $"{n} waiting";
    }

    void Queue_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = QueueButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.SetResourceReference(FontFamilyProperty, "UiFont");
        if (ShellOps.Transfers.Running is { } now) menu.Items.Add(new MenuItem { Header = "Now: " + now, IsEnabled = false });
        foreach (var w in ShellOps.Transfers.Waiting) menu.Items.Add(new MenuItem { Header = "Waiting: " + w, IsEnabled = false });
        menu.Items.Add(new Separator());
        var cancel = new MenuItem { Header = "Cancel the waiting ones" };
        cancel.Click += (_, _) => ShellOps.Transfers.CancelWaiting();
        menu.Items.Add(cancel);
        menu.IsOpen = true;
    }

    void OnTransferFinished(string description, TimeSpan took, bool ok)
    {
        if (took < NotifyAfter || IsActive) return;
        notifier?.Notify(ok ? "Done" : "Stopped or failed", description);
    }

    void CapturePanels()
    {
        settings.LeftPanel = LeftPanel.SaveState();
        settings.RightPanel = RightPanel.SaveState();
        settings.ActivePanel = active == RightPanel ? 1 : 0;
    }

    #endregion

    #region Active panel + live labels

    void SetActivePanel(FilePanel panel)
    {
        if (active == panel && panel.IsActivePanel) return;
        active = panel;
        LeftPanel.SetActive(panel == LeftPanel);
        RightPanel.SetActive(panel == RightPanel);
        UpdateActions();
    }

    /// <summary>Action labels name the item count and the destination ("Copy 2 items to Downloads").</summary>
    void UpdateActions()
    {
        if (active.ActiveTab == null || Other.ActiveTab == null) return;
        int n = active.GetTargets().Count;
        string target = Other.ActiveTab.Title;
        CopyLabel.Text = (n > 1 ? $"Copy {n} → " : "Copy → ") + target;
        MoveLabel.Text = (n > 1 ? $"Move {n} → " : "Move → ") + target;
        DeleteLabel.Text = n > 1 ? $"Delete {n}" : "Delete";
        CopyButton.IsEnabled = MoveButton.IsEnabled = DeleteButton.IsEnabled = LinkButton.IsEnabled = n > 0;
        SelectionText.Text = n > 1 ? $"{n} selected" : "";
        PromptText.Text = active.CurrentPath + ">";
        Places.SetCurrent(active.CurrentPath);
    }

    void UpdateToggleButtons()
    {
        HiddenButton.ToolTip = settings.ShowHidden ? "Hide hidden files (Ctrl+H)" : "Show hidden files (Ctrl+H)";
        if (settings.ShowHidden) HiddenButton.SetResourceReference(BackgroundProperty, "BilboSegmentOn");
        else HiddenButton.ClearValue(BackgroundProperty);

        PreviewButton.ToolTip = previewOn ? "Close preview (Ctrl+Q)" : "Preview pane (Ctrl+Q)";
        if (previewOn) PreviewButton.SetResourceReference(BackgroundProperty, "BilboSegmentOn");
        else PreviewButton.ClearValue(BackgroundProperty);

        GitButton.ToolTip = gitOn ? "Close Git (Ctrl+G)" : "Git pane (Ctrl+G)";
        if (gitOn) GitButton.SetResourceReference(BackgroundProperty, "BilboSegmentOn");
        else GitButton.ClearValue(BackgroundProperty);

        if (sync != null) SyncButton.SetResourceReference(BackgroundProperty, "BilboSegmentOn");
        else SyncButton.ClearValue(BackgroundProperty);
        SyncButton.SetResourceReference(ForegroundProperty, syncMiss != null ? "BilboWarn" : "BilboText");
        SyncNote.Visibility = syncMiss != null ? Visibility.Visible : Visibility.Collapsed;
        SyncButton.ToolTip =
            sync == null ? "Synchronize panels (Ctrl+Y): both follow each other into matching subfolders" :
            syncMiss != null ? $"Synchronized, but the other panel has no folder matching \"{syncMiss}\".\nIt follows again once both sides line up. Ctrl+Y turns sync off." :
            $"Panels are synchronized (Ctrl+Y turns it off)\n{sync.LeftBase}  ⇄  {sync.RightBase}";
    }

    /// <summary>Quick view replaces the inactive panel; it follows the active panel's cursor.</summary>
    void SetPreview(bool on) => ShowSidePane(on ? Preview : null);

    /// <summary>Shows <paramref name="pane"/> (Preview or Git) in place of the inactive panel; null shows both panels.</summary>
    void ShowSidePane(UserControl? pane)
    {
        previewTimer.Stop();
        if (sidePane != null) sidePane.Visibility = Visibility.Collapsed;
        sidePane = pane;
        LeftPanel.Visibility = Visibility.Visible;
        RightPanel.Visibility = Visibility.Visible;
        if (pane != null)
        {
            var hidden = Other;
            hidden.Visibility = Visibility.Collapsed;
            Grid.SetColumn(pane, hidden == LeftPanel ? 2 : 4);
            pane.Visibility = Visibility.Visible;
            if (pane == Preview)
            {
                Preview.Invalidate();
                Preview.Show(active.FocusedItem);
            }
            else GitView.ShowFolder(active.CurrentPath, opening: true);
        }
        UpdateToggleButtons();
        if (IsActive) active.FocusGrid();
    }

    void SchedulePreview()
    {
        if (!previewOn) return;
        previewTimer.Stop();
        previewTimer.Start();
    }

    void ApplySidebar()
    {
        RailColumn.Width = new GridLength(settings.ShowPlaces ? 216 : 0);
        RailGapColumn.Width = new GridLength(settings.ShowPlaces ? 12 : 0);
        Places.Visibility = settings.ShowPlaces ? Visibility.Visible : Visibility.Collapsed;
    }

    void ViewMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        PreviewMenuItem.IsChecked = previewOn;
        GitMenuItem.IsChecked = gitOn;
        HiddenMenuItem.IsChecked = settings.ShowHidden;
        SidebarMenuItem.IsChecked = settings.ShowPlaces;
        CompactMenuItem.IsChecked = settings.CompactRows;
        FlatMenuItem.IsChecked = active.ActiveTab.FlatView;
        SpaceMenuItem.IsChecked = active.ActiveTab.SpaceMap;
        foreach (MenuItem item in ThemeMenu.Items) item.IsChecked = (string)item.Tag == "theme:" + ThemeService.Mode;
    }

    #endregion

    #region Keyboard + command dispatch

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var m = Keyboard.Modifiers;

        // While the guide is open, only its own keys work (typing in its filter, Esc, F1 to close).
        if (Guide.IsOpen)
        {
            if (key is Key.Escape or Key.F1) { Guide.Close(); e.Handled = true; }
            return;
        }

        bool inText = Keyboard.FocusedElement is TextBox;
        bool inGrid = !inText && active.IsKeyboardFocusWithin;

        const ModifierKeys None = ModifierKeys.None, Ctrl = ModifierKeys.Control,
                           Shift = ModifierKeys.Shift, Alt = ModifierKeys.Alt;

        string? cmd = (key, m) switch
        {
            (Key.F1, None) => "keys",
            (Key.F1, Alt) => "drivesleft",
            (Key.F2, None) => "rename",
            (Key.F2, Alt) => "drivesright",
            (Key.F2, Shift) => "compare",
            (Key.Q, Ctrl) => "preview",
            (Key.G, Ctrl) => "git",
            (Key.M, Ctrl) => "batchrename",
            (Key.F3, None) => "view",
            (Key.F4, None) => "edit",
            (Key.F4, Shift) => "newfile",
            (Key.F5, None) => "copy",
            (Key.F6, None) => "move",
            (Key.L, Ctrl | Shift) => "link",
            (Key.F7, None) => "mkdir",
            (Key.F7, Alt) => "find",
            (Key.F8, None) => "delete",
            (Key.F9, None) => "terminal",
            (Key.F12, Ctrl | Shift) => "perf",
            (Key.Tab, None) when !inText => "switch",
            (Key.Tab, Ctrl) => "nexttab",
            (Key.Tab, Ctrl | Shift) => "prevtab",
            (Key.T, Ctrl) => "newtab",
            (Key.T, Ctrl | Shift) => "reopentab",
            (Key.W, Ctrl) => "closetab",
            (Key.D, Ctrl) => "favadd",
            (Key.H, Ctrl) => "hidden",
            (Key.H, Ctrl | Shift) => "checksum",
            (Key.B, Ctrl) => "sidebar",
            (Key.B, Ctrl | Shift) => "flat",
            (Key.S, Ctrl | Shift) => "space",
            (Key.Y, Ctrl) => "sync",
            (Key.K, Ctrl) => "search",
            (Key.R, Ctrl) => "refresh",
            (Key.F, Ctrl) => "filter",
            (Key.L, Ctrl) => "path",
            (Key.U, Ctrl) => "swap",
            (Key.E, Ctrl) => "samedir",
            (Key.Delete, None) when inGrid => "delete",
            (Key.Delete, Shift) when inGrid => "deleteperm",
            (Key.C, Ctrl) when inGrid => "clipcopy",
            (Key.X, Ctrl) when inGrid => "clipcut",
            (Key.V, Ctrl) when inGrid => "paste",
            (Key.Z, Ctrl) when inGrid => "undo", // text boxes keep their own
            (Key.Add, None) when inGrid => "selectmask",
            (Key.Subtract, None) when inGrid => "unselectmask",
            (Key.Multiply, None) when inGrid => "invertsel",
            (Key.C, Ctrl | Shift) when inGrid => "copypath",
            (Key.Enter, Alt) when inGrid => "props",
            (Key.Enter, Alt | Shift) when inGrid => "calcall",
            _ => null,
        };
        if (cmd == null) return;
        e.Handled = true;
        RunCommand(cmd);
    }

    void Cmd_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id }) RunCommand(id);
    }

    async void RunCommand(string id)
    {
        try
        {
            if (id.StartsWith("theme:"))
            {
                SetTheme(id["theme:".Length..]);
                return;
            }
            switch (id)
            {
                case "view": await ViewAsync(); break;
                case "edit": Edit(); break;
                case "copy": await CopyMoveAsync(move: false); break;
                case "move": await CopyMoveAsync(move: true); break;
                case "link": await CreateLinksAsync(); break;
                case "rename": await RenameAsync(); break;
                case "batchrename": await BatchRenameAsync(); break;
                case "undo": await UndoAsync(); break;
                case "compare": CompareFolders(); break;
                case "preview": SetPreview(!previewOn); return;
                case "git":
                    if (settings.GitEnabled) ShowSidePane(gitOn ? null : GitView);
                    return;
                case "mkdir": await NewFolderAsync(); break;
                case "newfile": await NewFileAsync(); break;
                case "delete": await DeleteAsync(permanent: false); break;
                case "deleteperm": await DeleteAsync(permanent: true); break;
                case "copypath": CopyPaths(); break;
                case "props": Properties(); break;
                case "clipcopy": ClipboardFiles.Set(active.GetTargets().Select(i => i.FullPath), cut: false); break;
                case "clipcut": ClipboardFiles.Set(active.GetTargets().Select(i => i.FullPath), cut: true); break;
                case "paste": await PasteAsync(); break;
                case "selectmask": MarkByMask(select: true); break;
                case "unselectmask": MarkByMask(select: false); break;
                case "invertsel": active.InvertMarks(); break;
                case "checksum": ShowChecksums(); break;
                case "find": Find(null); return;
                case "search": SearchBox.Focus(); SearchBox.SelectAll(); return;
                case "calcall": await active.CalcAllSizesAsync(); break;
                case "swap": await WithoutSync(SwapAsync); break;
                case "samedir": await WithoutSync(() => Other.NavigateAsync(active.CurrentPath)); break;
                case "flat": await active.ToggleFlatViewAsync(); break;
                case "space": active.ToggleSpaceMap(); break;
                case "sync": ToggleSync(); break;
                case "terminal": OpenTerminal(active.CurrentPath); return;
                case "editor": SetEditor(); break;
                case "hidden": await ToggleHiddenAsync(); break;
                case "sidebar": settings.ShowPlaces = !settings.ShowPlaces; ApplySidebar(); break;
                case "density": SetCompact(!settings.CompactRows); break;
                case "refresh": await active.ReloadAsync(); break;
                case "filter": active.FocusFilter(); return;
                case "path": active.FocusPath(); return;
                case "switch":
                    if (sidePane != null) ShowSidePane(null); // the other panel is hidden behind the pane
                    SetActivePanel(Other);
                    break;
                case "newtab": await active.NewTabAsync(); break;
                case "closetab": await active.CloseTabAsync(); break;
                case "reopentab": await active.ReopenTabAsync(); break;
                case "nexttab": await active.CycleTabAsync(1); break;
                case "prevtab": await active.CycleTabAsync(-1); break;
                case "favadd": AddFavorite(active.CurrentPath); break;
                case "drivesleft": SetActivePanel(LeftPanel); LeftPanel.OpenDriveList(); return;
                case "drivesright": SetActivePanel(RightPanel); RightPanel.OpenDriveList(); return;
                case "keys": Guide.Open(); return;
                case "perf": ShowPerf(); return;
                case "about": ShowAbout(); break;
                case "exit": Close(); return;
            }
            if (IsActive) active.FocusGrid();
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    void SetTheme(string mode)
    {
        ThemeService.Apply(mode);
        settings.Theme = ThemeService.Mode;
    }

    void SetCompact(bool compact)
    {
        settings.CompactRows = compact;
        LeftPanel.SetRowHeight(compact ? 30 : 34);
        RightPanel.SetRowHeight(compact ? 30 : 34);
    }

    void Settings_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SettingsButton, Placement = PlacementMode.Bottom };
        menu.SetResourceReference(FontFamilyProperty, "UiFont"); // else it inherits the button's icon font: no letters, just boxes

        var theme = new MenuItem { Header = "Theme" };
        foreach (var (mode, label) in ThemeService.Choices)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = ThemeService.Mode == mode };
            item.Click += (_, _) => SetTheme(mode);
            theme.Items.Add(item);
        }
        menu.Items.Add(theme);

        menu.Items.Add(Toggle("Compact rows", settings.CompactRows, () => SetCompact(!settings.CompactRows)));
        menu.Items.Add(Toggle("Show sidebar", settings.ShowPlaces, () => { settings.ShowPlaces = !settings.ShowPlaces; ApplySidebar(); }, "Ctrl+B"));
        menu.Items.Add(Toggle("Show hidden files", settings.ShowHidden, () => RunCommand("hidden"), "Ctrl+H"));
        menu.Items.Add(Toggle("Folder tree follows the current folder", settings.FollowFolderTree, () =>
        {
            settings.FollowFolderTree = Places.FollowPanel = !settings.FollowFolderTree;
            if (Places.FollowPanel) Places.SetCurrent(active.CurrentPath, force: true);
        }));
        menu.Items.Add(Toggle("Ask before moving to Recycle Bin", settings.ConfirmDelete, () => settings.ConfirmDelete = !settings.ConfirmDelete));
        menu.Items.Add(Toggle("Instant search on all drives (asks for admin once per session)", settings.InstantSearch, () => _ = SetInstantSearchAsync(!settings.InstantSearch)));
        menu.Items.Add(Toggle("Git features", settings.GitEnabled, () => _ = SetGitEnabledAsync(!settings.GitEnabled)));
        menu.Items.Add(new Separator());

        var editor = new MenuItem { Header = "Set editor…" };
        editor.Click += (_, _) => SetEditor();
        menu.Items.Add(editor);
        var folder = new MenuItem { Header = "Open settings folder" };
        folder.Click += (_, _) =>
        {
            Directory.CreateDirectory(SettingsStore.Folder);
            Process.Start(new ProcessStartInfo("explorer.exe", SettingsStore.Folder));
        };
        menu.Items.Add(folder);
        menu.IsOpen = true;

        static MenuItem Toggle(string header, bool on, Action toggle, string? gesture = null)
        {
            var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = on, InputGestureText = gesture ?? "" };
            item.Click += (_, _) => toggle();
            return item;
        }
    }

    #endregion

    #region File commands

    async Task ViewAsync()
    {
        if (active.FocusedItem is not { IsParent: false } item) return;
        if (item.IsDirectory) await active.CalcSizesAsync([item]);
        else new ViewerWindow(item.FullPath).Show();
    }

    void Edit()
    {
        if (active.FocusedItem is { IsDirectory: false } item) StartEditor(item.FullPath);
    }

    void StartEditor(string path)
    {
        try
        {
            var psi = new ProcessStartInfo(settings.Editor) { UseShellExecute = false };
            psi.ArgumentList.Add(path);
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            ShowError($"Could not start editor \"{settings.Editor}\":\n{ex.Message}\n\nChange it via Settings → Set editor.");
        }
    }

    async Task CopyMoveAsync(bool move)
    {
        var items = active.GetTargets();
        if (items.Count == 0) return;

        var mode = Enum.TryParse<ConflictMode>(settings.ConflictMode, out var m) ? m : ConflictMode.Ask;
        var dialog = new TransferDialog(move, items, active.CurrentPath, Other.CurrentPath, mode) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        settings.ConflictMode = dialog.Conflict.ToString();

        var destination = ResolveDestination(dialog.Destination, items.Count);
        var paths = items.Select(i => i.FullPath).ToList();
        if (move) await ShellOps.MoveAsync(paths, destination, Hwnd, dialog.Conflict, undo);
        else await CopyFilesAsync(paths, destination, dialog.Conflict);
        await RefreshBothAsync();
    }

    /// <summary>Every copy goes through here, so undo knows about it (even a cancelled one may have copied something).</summary>
    async Task CopyFilesAsync(IReadOnlyList<string> sources, string destination, ConflictMode mode = ConflictMode.Ask)
    {
        await ShellOps.CopyAsync(sources, destination, Hwnd, mode);
        undo.NoteUncovered("your last copy");
    }

    /// <summary>
    /// "folder\" (trailing slash) or several sources = copy into that folder (created if missing).
    /// A single source and a non-existing name = copy under that new name.
    /// </summary>
    string ResolveDestination(string raw, int count)
    {
        var d = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
        if (!Path.IsPathRooted(d)) d = Path.Combine(active.CurrentPath, d);
        bool folderIntent = d.EndsWith('\\') || d.EndsWith('/');
        d = Path.GetFullPath(d);
        if ((folderIntent || count > 1) && !Directory.Exists(d)) Directory.CreateDirectory(d);
        var root = Path.GetPathRoot(d) ?? "";
        return d.Length > root.Length ? d.TrimEnd('\\', '/') : d;
    }

    async Task DeleteAsync(bool permanent)
    {
        var items = active.GetTargets();
        if (items.Count == 0) return;
        string what = items.Count == 1 ? $"\"{items[0].Name}\"" : $"these {items.Count} items";

        if (!permanent && settings.ConfirmDelete &&
            MessageBox.Show(this, $"Move {what} to the Recycle Bin?", "Delete",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        var next = active.NeighborName(items);
        // Permanent deletes get the shell's own confirmation dialog.
        bool deleted = await ShellOps.DeleteAsync(items.Select(i => i.FullPath).ToList(), recycle: !permanent, Hwnd);
        // Failed or cancelled: folders may still have lost some files; a single file that is still there hasn't.
        if (deleted || await Task.Run(() => items.Any(i => i.IsDirectory || !File.Exists(i.FullPath))))
            undo.NoteUncovered("your last deletion");
        await active.ReloadAsync(next);
    }

    async Task RenameAsync()
    {
        if (active.FocusedItem is not { IsParent: false } item) return;
        int baseLength = item.IsDirectory ? item.Name.Length : Path.GetFileNameWithoutExtension(item.Name).Length;
        if (baseLength == 0) baseLength = item.Name.Length;

        var newName = InputDialog.Ask(this, "Rename", $"New name for \"{item.Name}\":", item.Name, 0, baseLength)?.Trim();
        if (string.IsNullOrEmpty(newName) || newName == item.Name) return;
        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            ShowError("The name contains characters that are not allowed: \\ / : * ? \" < > |");
            return;
        }

        var destination = Path.Combine(Path.GetDirectoryName(item.FullPath)!, newName);
        if (item.IsDirectory) Directory.Move(item.FullPath, destination);
        else File.Move(item.FullPath, destination);
        // Full path: Windows drops trailing dots and spaces from names.
        undo.Add(UndoEntry.Create(UndoKind.Rename, [(item.FullPath, Path.GetFullPath(destination))]));
        await active.ReloadAsync(newName);
    }

    async Task BatchRenameAsync()
    {
        var items = active.GetTargets();
        if (items.Count == 0) return;
        var dialog = new BatchRenameDialog(items, active.CurrentPath) { Owner = this, Undo = undo };
        if (dialog.ShowDialog() == true) await active.ReloadAsync(dialog.FirstNewName);
    }

    /// <summary>
    /// Undoes the last rename, batch rename or move made in Bilbo. All items are checked first: if one can't be
    /// put back, nothing changes. An entry that can't be undone is never skipped to reach an older one.
    /// </summary>
    async Task UndoAsync()
    {
        if (undoing) return;
        undoing = true;
        try
        {
            if (undo.Last is not { } entry)
            {
                MessageBox.Show(this, "There are no renames, moves or new links to undo.\n\nCopies, deletions and new files or folders aren't covered.",
                    "Undo", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (entry.Blocked != null)
            {
                string what = entry.Kind switch { UndoKind.Move => "move", UndoKind.Link => "link creation", _ => "rename" };
                ShowError($"The last {what} can't be undone, so nothing was changed.\n\n{entry.Blocked}");
                return;
            }
            if (!await CanUndoAsync(entry)) return;
            var question = undo.Question;
            if (question != null)
            {
                if (MessageBox.Show(this, question, "Undo", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                if (!await CanUndoAsync(entry)) return; // the question may have been open for a while
            }
            if (undo.Last != entry || undo.Question != question) // e.g. a move or copy that was still running finished
            {
                ShowError("Something else finished in the meantime, so nothing was undone. Press Ctrl+Z to try again.");
                return;
            }

            var result = await Undo.RunAsync(entry, Hwnd);
            undo.Complete(entry, result.Remaining);

            var back = result.PutBack.FirstOrDefault()?.From;
            bool shownHere = back != null && PathUtil.Same(Path.GetDirectoryName(back), active.CurrentPath);
            await active.ReloadAsync(shownHere ? Path.GetFileName(back) : null);
            await Other.ReloadAsync();

            if (!result.Complete) ShowError(Describe(result));
            else if (entry.Kind == UndoKind.Rename && !shownHere && !PathUtil.Same(Path.GetDirectoryName(back), Other.CurrentPath))
                MessageBox.Show(this, $"Renamed back to:\n{back}", "Undo", MessageBoxButton.OK, MessageBoxImage.Information); // not visible in either panel
        }
        finally { undoing = false; }
    }

    async Task<bool> CanUndoAsync(UndoEntry entry)
    {
        var problems = await Task.Run(() => Undo.Check(entry));
        if (problems.Count == 0) return true;
        ShowError("This can't be undone right now, so nothing was changed.\n\n" + Lines(problems));
        return false;
    }

    static string Describe(UndoResult r)
    {
        var parts = new List<string> { r.PutBack.Count == 0 ? "Nothing was put back to its old place." : $"Put back: {r.PutBack.Count}." };
        if (r.Error != null) parts.Add(r.Error);
        if (r.Remaining.Count > 0)
            parts.Add("Not put back (Ctrl+Z tries again). Now at:\n" + Lines(r.Remaining.Select(i => i.To).ToList()));
        if (r.Elsewhere.Count > 0)
            parts.Add("Not at the old name:\n" + Lines(r.Elsewhere.Select(e =>
                e.Where != null ? $"{e.Item.From}\n   is now {e.Where}" : $"{e.Item.From}\n   Bilbo couldn't tell where it is now").ToList()));
        return "The undo didn't finish completely.\n\n" + string.Join("\n\n", parts);
    }

    /// <summary>The first lines of a list, so a message box stays on the screen.</summary>
    static string Lines(IReadOnlyList<string> lines, int max = 8) =>
        string.Join("\n", lines.Take(max)) + (lines.Count > max ? $"\n…and {lines.Count - max} more" : "");

    /// <summary>
    /// Selects, in each panel, the files missing from the other side or newer than their counterpart
    /// (same name, different size and equal dates selects both). F5 then copies exactly the differences.
    /// </summary>
    void CompareFolders()
    {
        if (PathUtil.Same(LeftPanel.CurrentPath, RightPanel.CurrentPath))
        {
            MessageBox.Show(this, "Both panels show the same folder.", "Compare folders", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var (markLeft, markRight) = FolderCompare.Compare(LeftPanel.VisibleItems, RightPanel.VisibleItems);
        LeftPanel.SelectByNames(markLeft);
        RightPanel.SelectByNames(markRight);
        if (markLeft.Count + markRight.Count == 0)
            MessageBox.Show(this, "The two folders match: same names, sizes and dates.", "Compare folders",
                MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// Ctrl+Shift+L: a link to each selected item, in the other panel's folder. Local folders get junctions,
    /// files and network folders symbolic links. Taken names are asked about; never overwritten.
    /// </summary>
    async Task CreateLinksAsync()
    {
        var items = active.GetTargets();
        if (items.Count == 0) return;
        var folder = Other.CurrentPath;
        var targets = items.Select(i => i.FullPath).ToList();

        var taken = await Task.Run(() => targets.Where(t => Undo.Exists(Links.LinkPath(t, folder, renameIfTaken: false))).ToList());
        bool rename = true;
        if (taken.Count > 0)
        {
            var answer = MessageBox.Show(this,
                $"These names already exist in {folder}:\n\n{Lines(taken.Select(t => Path.GetFileName(t.TrimEnd('\\'))).ToList())}\n\n" +
                "Yes: create those links as \"name - Link\".\nNo: skip them.",
                "Create links", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) return;
            rename = answer == MessageBoxResult.Yes;
            if (!rename) targets = targets.Except(taken).ToList();
            if (targets.Count == 0) return;
        }

        var (made, errors, noRights) = await Task.Run(() =>
        {
            var made = new List<(string From, string To)>();
            var errors = new List<string>();
            bool noRights = false;
            foreach (var target in targets)
            {
                var link = Links.LinkPath(target, folder, rename);
                try { Links.Create(link, target); made.Add((target, link)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    bool rights = ex.Message == Links.NoRightsMessage;
                    noRights |= rights;
                    errors.Add(rights ? $"{Path.GetFileName(target)}: not allowed to create a symbolic link" : ex.Message);
                }
            }
            return (made, errors, noRights);
        });

        undo.Add(UndoEntry.Create(UndoKind.Link, made));
        await Other.ReloadAsync(made.Count > 0 ? Path.GetFileName(made[0].To) : null);
        if (errors.Count > 0)
            ShowError($"Created {made.Count} of {targets.Count} links.\n\n{Lines(errors)}" + (noRights ? $"\n\n{Links.NoRightsMessage}" : ""));
    }

    async Task NewFolderAsync()
    {
        var name = InputDialog.Ask(this, "New folder", "Folder name (use \\ to create nested folders):", "New folder")?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        Directory.CreateDirectory(Path.Combine(active.CurrentPath, name));
        undo.NoteUncovered("creating your last folder");
        await active.ReloadAsync(name.Split('\\', '/')[0]);
    }

    async Task NewFileAsync()
    {
        var name = InputDialog.Ask(this, "New file", "File name:", "New file.txt", 0, "New file".Length)?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        var path = Path.Combine(active.CurrentPath, name);
        if (!File.Exists(path))
        {
            File.Create(path).Dispose();
            undo.NoteUncovered("creating your last file");
        }
        await active.ReloadAsync(Path.GetFileName(path));
        StartEditor(path);
    }

    void CopyPaths()
    {
        var items = active.GetTargets();
        var text = items.Count > 0 ? string.Join(Environment.NewLine, items.Select(i => i.FullPath)) : active.CurrentPath;
        Clipboard.SetText(text);
    }

    void Properties()
    {
        var path = active.GetTargets().FirstOrDefault()?.FullPath ?? active.CurrentPath;
        ShellOps.ShowProperties(Hwnd, path);
    }

    void ShowChecksums()
    {
        var files = active.GetTargets().Where(i => !i.IsDirectory).Select(i => i.FullPath).ToList();
        if (files.Count == 0)
        {
            MessageBox.Show(this, "Select one or more files (folders have no checksum).", "Checksums", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        new ChecksumWindow(files) { Owner = this }.Show();
    }

    string lastMask = "";

    void MarkByMask(bool select)
    {
        var ext = active.FocusedItem is { IsDirectory: false } f ? Path.GetExtension(f.Name) : "";
        var suggestion = lastMask.Length > 0 ? lastMask : ext.Length > 0 ? "*" + ext : "*.*";
        var mask = InputDialog.Ask(this, select ? "Select" : "Unselect",
            $"{(select ? "Select" : "Unselect")} files matching (e.g. *.jpg;*.png; end with \\ for folders, as in 2024*\\):", suggestion)?.Trim();
        if (string.IsNullOrEmpty(mask)) return;
        lastMask = mask;
        if (active.MarkByMask(mask, select) == 0)
            MessageBox.Show(this, $"Nothing here matches {mask}.", select ? "Select" : "Unselect", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    async Task PasteAsync()
    {
        var (files, cut) = ClipboardFiles.Get();
        if (files.Length == 0) return;
        if (cut)
        {
            await ShellOps.MoveAsync(files, active.CurrentPath, Hwnd, undo: undo);
            Clipboard.Clear();
        }
        else
        {
            await CopyFilesAsync(files, active.CurrentPath);
        }
        await RefreshBothAsync();
    }

    async void OnFilesDropped(FilePanel panel, string[] files, string target, bool move)
    {
        try
        {
            SetActivePanel(panel);
            if (move) await ShellOps.MoveAsync(files, target, Hwnd, undo: undo);
            else await CopyFilesAsync(files, target);
            await RefreshBothAsync();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    void OnContextMenuRequested(FilePanel panel, IReadOnlyList<string> paths)
    {
        SetActivePanel(panel);
        try
        {
            var verb = ShellContextMenu.Show(this, paths, extendedVerbs: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            if (verb == "rename") RunCommand("rename");
            else if (verb?.ToLowerInvariant() is "delete" or "paste") undo.NoteUncovered("your last change from the right-click menu");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    /// <summary>Tab menu: everything acts on the clicked tab, which need not be the current one.</summary>
    void OnTabMenuRequested(FilePanel panel, PanelTab tab)
    {
        SetActivePanel(panel);
        var path = tab.FolderPath;
        var menu = new ContextMenu { PlacementTarget = panel };

        void Add(string header, Func<Task> action, string? gesture = null, bool enabled = true)
        {
            var item = new MenuItem { Header = header, InputGestureText = gesture ?? "", IsEnabled = enabled };
            item.Click += async (_, _) =>
            {
                try
                {
                    await action();
                    if (IsActive) active.FocusGrid();
                }
                catch (Exception ex) { ShowError(ex.Message); }
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(Places.FavoriteMenuItem(path, group => AddFavorite(path, group)));
        menu.Items.Add(new Separator());
        Add("New tab here", () => panel.NewTabAsync(path, tab));
        Add("Open in new tab in other panel", () => OpenInOtherTabAsync(panel, path));
        menu.Items.Add(new Separator());
        Add("Copy path", () => { Clipboard.SetText(path); return Task.CompletedTask; });
        Add("Open in File Explorer", () => OpenInExplorerAsync(path));
        menu.Items.Add(new Separator());
        Add(tab.IsLocked ? "Unlock tab" : "Lock tab", () => { panel.SetLocked(tab, !tab.IsLocked); return Task.CompletedTask; });
        Add("Close tab", () => panel.CloseTabAsync(tab), tab == panel.ActiveTab ? "Ctrl+W" : null, panel.Tabs.Count > 1 && !tab.IsLocked);
        Add("Close other tabs", () => panel.CloseOtherTabsAsync(tab), enabled: TabRules.Others(panel.Tabs, tab, t => t.IsLocked).Count > 0);
        Add("Close tabs to the right", () => panel.CloseTabsToRightAsync(tab), enabled: TabRules.ToTheRight(panel.Tabs, tab, t => t.IsLocked).Count > 0);
        menu.Items.Add(new Separator());
        Add("Reopen closed tab", () => panel.ReopenTabAsync(), "Ctrl+Shift+T", panel.CanReopenTab);
        menu.IsOpen = true;
    }

    async Task OpenInOtherTabAsync(FilePanel from, string path)
    {
        if (sidePane != null) ShowSidePane(null); // the other panel is hidden behind the pane
        var other = from == LeftPanel ? RightPanel : LeftPanel;
        await WithoutSync(() => other.NewTabAsync(path));
    }

    static async Task OpenInExplorerAsync(string path)
    {
        // Explorer silently opens another folder if this one is gone.
        if (!await Task.Run(() => Directory.Exists(path))) throw new DirectoryNotFoundException($"Folder not found:\n{path}");
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\""))?.Dispose();
    }

    async Task RefreshBothAsync()
    {
        await active.ReloadAsync();
        await Other.ReloadAsync();
    }

    #endregion

    #region Search + other commands

    /// <summary>One instant-search result row.</summary>
    sealed record SearchRow(string Name, string Folder, string FullPath, bool IsDirectory, System.Windows.Media.ImageSource? Icon);

    const int RecentShown = 12, RecentWithResults = 5;

    /// <summary>Recent folders matching the search text (all of them, newest first, for an empty box).</summary>
    List<SearchRow> RecentRows(string text, int limit) =>
        recent.Matching(text, limit).Select(p => new SearchRow(
            Path.GetFileName(p.TrimEnd('\\')) is { Length: > 0 } n ? n : p,
            "Recent · " + (Path.GetDirectoryName(p) ?? p), p, true, ShellIcons.FolderIcon)).ToList();

    void SearchBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (SearchBox.Text.Trim().Length == 0) ShowRecent();
    }

    /// <summary>Empty search box: the recent folders, ready for Up / Down and Enter.</summary>
    void ShowRecent()
    {
        var rows = RecentRows("", RecentShown);
        if (rows.Count == 0) { SearchPopup.IsOpen = false; return; }
        SearchResults.ItemsSource = rows;
        SearchResults.SelectedIndex = -1; // Enter on an empty box does nothing until a row is picked
        EnableSearchButton.Visibility = Visibility.Collapsed;
        SearchStatus.Text = "Recent folders · ↓ ↑ pick · Enter go there · type to search";
        SearchPopup.IsOpen = true;
    }

    async void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        int count = SearchResults.Items.Count;
        if (e.Key is Key.Down or Key.Up && SearchPopup.IsOpen && count > 0)
        {
            int i = SearchResults.SelectedIndex + (e.Key == Key.Down ? 1 : -1);
            SearchResults.SelectedIndex = Math.Clamp(i, 0, count - 1);
            SearchResults.ScrollIntoView(SearchResults.SelectedItem);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (SearchPopup.IsOpen) SearchPopup.IsOpen = false;
            else { SearchBox.Clear(); active.FocusGrid(); }
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var text = SearchBox.Text.Trim();

        // A highlighted result or recent folder: go there (Ctrl+Enter opens it instead).
        if (Keyboard.Modifiers != ModifierKeys.Shift && SearchPopup.IsOpen && SearchResults.SelectedItem is SearchRow row)
        {
            OpenSearchRow(row, open: Keyboard.Modifiers == ModifierKeys.Control);
            return;
        }
        if (text.Length == 0) return;

        try
        {
            // A path: go there.
            var expanded = Environment.ExpandEnvironmentVariables(text.Trim('"'));
            if (Path.IsPathRooted(expanded) && (Directory.Exists(expanded) || File.Exists(expanded)))
            {
                SearchBox.Clear();
                await active.NavigateAsync(expanded);
                active.FocusGrid();
                return;
            }
        }
        catch { /* not a path */ }

        // Otherwise (or Shift+Enter): search by name below the active folder.
        SearchPopup.IsOpen = false;
        SearchBox.Clear();
        Find(text.Contains('*') || text.Contains('?') ? text : $"*{text}*");
    }

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        searchTimer.Stop();
        var text = SearchBox.Text.Trim();
        if (text.Length == 0)
        {
            if (SearchBox.IsKeyboardFocused) ShowRecent();
            else SearchPopup.IsOpen = false;
            return;
        }
        if (LooksLikePath(text))
        {
            SearchPopup.IsOpen = false;
            return;
        }
        if (search?.Current == InstantSearch.State.Running)
        {
            searchTimer.Start();
            return;
        }
        if (settings.InstantSearch && search?.Current is null or InstantSearch.State.Off) _ = StartSearchAsync();
        else ShowSearchHint();
    }

    static bool LooksLikePath(string text) =>
        text.Contains(':') || text.StartsWith('\\') || text.StartsWith('%') || text.StartsWith('"') || text.StartsWith(@".\") || text.StartsWith("..");

    /// <summary>Popup without results: what instant search is doing, or how to turn it on.</summary>
    void ShowSearchHint()
    {
        if (!SearchBox.IsKeyboardFocused) return;
        // Recent folders still match without instant search; not preselected, so Enter keeps searching this folder.
        SearchResults.ItemsSource = RecentRows(SearchBox.Text.Trim(), RecentWithResults);
        var state = search?.Current ?? InstantSearch.State.Off;
        EnableSearchButton.Visibility = state is InstantSearch.State.Off or InstantSearch.State.Failed ? Visibility.Visible : Visibility.Collapsed;
        EnableSearchButton.Content = state == InstantSearch.State.Failed ? "Try again" : "Enable instant search";
        SearchStatus.Text = state switch
        {
            InstantSearch.State.Starting => "Waiting for admin permission… (Shift+Enter searches below the active folder instead)",
            InstantSearch.State.Failed => $"{search!.StatusText}. Enter searches below the active folder.",
            _ => "Enter searches below the active folder. Instant search finds names on all drives as you type: " +
                 "a helper reads the NTFS file index, which needs admin permission once per session.",
        };
        SearchPopup.IsOpen = true;
    }

    async Task SetInstantSearchAsync(bool on)
    {
        settings.InstantSearch = on;
        SettingsStore.Save(settings);
        if (on) await StartSearchAsync();
        else search?.Dispose();
    }

    async Task StartSearchAsync()
    {
        if (search == null)
        {
            search = new InstantSearch();
            search.Changed += OnSearchChanged;
        }
        ShowSearchHint();
        if (await search.StartAsync() && SearchBox.Text.Trim().Length > 0) searchTimer.Start();
        else ShowSearchHint();
    }

    void OnSearchChanged()
    {
        if (!SearchPopup.IsOpen) return;
        if (search?.Current == InstantSearch.State.Running) { searchTimer.Stop(); searchTimer.Start(); }
        else ShowSearchHint();
    }

    async void EnableSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Focus();
        await SetInstantSearchAsync(true);
    }

    async Task RunSearchAsync()
    {
        var text = SearchBox.Text.Trim();
        if (search == null || text.Length == 0 || LooksLikePath(text)) return;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = await search.QueryAsync(text, settings.ShowHidden, 200);
        if (result == null || SearchBox.Text.Trim() != text) return; // superseded by newer typing
        Perf.Record(Perf.SearchRoundTrip, Perf.Since(started));
        var recentRows = RecentRows(text, RecentWithResults);
        var recentPaths = recentRows.Select(r => r.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hits = await Task.Run(() => result.Hits.Where(h => !recentPaths.Contains(h.Path)).Select(h => new SearchRow(
            Path.GetFileName(h.Path), Path.GetDirectoryName(h.Path) ?? "", h.Path, h.IsDirectory,
            ShellIcons.Get(h.Path, h.IsDirectory, h.Attributes))).ToList());
        if (SearchBox.Text.Trim() != text || !SearchBox.IsKeyboardFocused) return;
        var rows = recentRows.Concat(hits).ToList();

        SearchResults.ItemsSource = rows;
        if (rows.Count > 0) SearchResults.SelectedIndex = 0;
        EnableSearchButton.Visibility = Visibility.Collapsed;
        var shown = result.Total > rows.Count ? $" (showing {rows.Count})" : "";
        var progress = search.Ready ? "" : $" · still indexing, {search.Items:N0} items so far";
        SearchStatus.Text = $"{result.Total:N0} matches{shown} · {result.Milliseconds} ms{progress} · Enter go to · Ctrl+Enter open · Shift+Enter search this folder";
        SearchPopup.IsOpen = true;
    }

    void SearchResults_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is SearchRow row)
            OpenSearchRow(row, open: Keyboard.Modifiers == ModifierKeys.Control);
    }

    async void OpenSearchRow(SearchRow row, bool open)
    {
        SearchPopup.IsOpen = false;
        SearchBox.Clear();
        try
        {
            if (open) { ShellOps.Open(row.FullPath); return; }
            if (!row.IsDirectory && !File.Exists(row.FullPath) || row.IsDirectory && !Directory.Exists(row.FullPath))
            {
                ShowError($"It no longer exists:\n{row.FullPath}");
                return;
            }
            if (row.IsDirectory) await active.NavigateAsync(row.FullPath);
            else await active.NavigateAsync(row.Folder, row.Name);
            active.FocusGrid();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    void Find(string? pattern)
    {
        new FindFilesWindow(active.CurrentPath, GoToFile, pattern, autoStart: pattern != null) { Owner = this }.Show();
    }

    void GoToFile(string path)
    {
        Activate();
        var dir = Path.GetDirectoryName(path);
        if (dir == null) _ = active.NavigateAsync(path);
        else _ = active.NavigateAsync(dir, Path.GetFileName(path));
    }

    #endregion

    #region Synchronized browsing

    void ToggleSync()
    {
        if (sync != null) sync = null;
        else PairPanels();
        syncMiss = null;
        UpdateToggleButtons();
    }

    /// <summary>Pairs the folders the two panels show right now.</summary>
    void PairPanels()
    {
        sync = new PanelSync(LeftPanel.CurrentPath, RightPanel.CurrentPath);
        syncTabs[LeftPanel] = LeftPanel.ActiveTab;
        syncTabs[RightPanel] = RightPanel.ActiveTab;
        syncMiss = null;
    }

    /// <summary>Commands that set both panels on purpose (swap, same folder, open in other): re-pair afterwards.</summary>
    async Task WithoutSync(Func<Task> action)
    {
        var was = sync;
        sync = null;
        try { await action(); }
        finally
        {
            if (was != null) PairPanels();
            UpdateToggleButtons();
        }
    }

    /// <summary>One panel moved: move the other the same way, or flag that it has no matching folder.</summary>
    async void FollowSync(FilePanel moved)
    {
        if (sync == null || moved == syncFollower) return;
        if (syncTabs.TryGetValue(moved, out var tab) && tab != moved.ActiveTab)
        {
            // Switching tabs pairs the newly shown folders instead of dragging the other panel along.
            PairPanels();
            UpdateToggleButtons();
            return;
        }
        var other = moved == LeftPanel ? RightPanel : LeftPanel;
        var target = sync.Target(moved == LeftPanel, moved.CurrentPath);
        if (target == null || !Directory.Exists(target))
        {
            var from = moved == LeftPanel ? sync.LeftBase : sync.RightBase;
            string relative;
            try { relative = Path.GetRelativePath(from, moved.CurrentPath); } catch { relative = moved.CurrentPath; }
            syncMiss = relative;
            UpdateToggleButtons();
            return;
        }
        syncMiss = null;
        UpdateToggleButtons();
        if (PathUtil.Same(target, other.CurrentPath)) return;
        syncFollower = other;
        try { await other.NavigateAsync(target); }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { if (syncFollower == other) syncFollower = null; }
    }

    #endregion

    #region Panels

    async Task SwapAsync()
    {
        string left = LeftPanel.CurrentPath, right = RightPanel.CurrentPath;
        await LeftPanel.NavigateAsync(right);
        await RightPanel.NavigateAsync(left);
    }

    async Task ToggleHiddenAsync()
    {
        settings.ShowHidden = !settings.ShowHidden;
        UpdateToggleButtons();
        await LeftPanel.SetShowHiddenAsync(settings.ShowHidden);
        await RightPanel.SetShowHiddenAsync(settings.ShowHidden);
        await Places.SetShowHiddenAsync(settings.ShowHidden);
    }

    static void OpenTerminal(string dir)
    {
        var wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
        ProcessStartInfo psi;
        if (File.Exists(wt))
        {
            psi = new ProcessStartInfo(wt);
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add(dir);
        }
        else
        {
            psi = new ProcessStartInfo("cmd.exe") { WorkingDirectory = dir };
        }
        psi.UseShellExecute = false;
        Process.Start(psi);
    }

    void SetEditor()
    {
        var editor = InputDialog.Ask(this, "Editor", "Program used by F4 (Edit). The file path is passed as the argument:", settings.Editor);
        if (!string.IsNullOrWhiteSpace(editor)) settings.Editor = editor.Trim().Trim('"');
    }

    async void CommandBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CommandBox.Clear();
            active.FocusGrid();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var text = CommandBox.Text.Trim();
        CommandBox.Clear();
        if (text.Length == 0) return;

        try
        {
            // cd, cd.., cd \, cd /d D:\x, and bare "D:" navigate the active panel.
            var cd = Regex.Match(text, @"^cd(?:\s+(?:/d\s+)?|(?=\.\.|\\))(.+)$", RegexOptions.IgnoreCase);
            if (cd.Success) { await active.NavigateAsync(cd.Groups[1].Value); return; }
            if (Regex.IsMatch(text, @"^[a-zA-Z]:$")) { await active.NavigateAsync(text + "\\"); return; }

            Process.Start(new ProcessStartInfo("cmd.exe", "/k " + text)
            {
                WorkingDirectory = active.CurrentPath,
                UseShellExecute = false,
            });
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    #endregion

    #region Favorites

    void AddFavorite(string path, FavoriteNode? group = null)
    {
        if (!settings.ShowPlaces) { settings.ShowPlaces = true; ApplySidebar(); } // show where it went
        Places.AddFavorite(path, group);
    }

    void FavMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != FavMenu) return;
        FavMenu.Items.Clear();
        var tree = FavoriteTree.Initialize(settings);

        var add = new MenuItem { Header = "Add current folder", InputGestureText = "Ctrl+D",
                                 IsEnabled = !FavoriteTree.ContainsPath(tree, active.CurrentPath) };
        add.Click += (_, _) => AddFavorite(active.CurrentPath);
        FavMenu.Items.Add(add);

        var group = new MenuItem { Header = "New folder…" };
        group.Click += (_, _) => Places.NewGroup();
        FavMenu.Items.Add(group);

        if (tree.Count > 0) FavMenu.Items.Add(new Separator());
        AddFavoriteMenuItems(FavMenu.Items, tree);
    }

    /// <summary>The Favorites menu mirrors the sidebar tree: folders become submenus.</summary>
    void AddFavoriteMenuItems(ItemCollection items, IEnumerable<FavoriteNode> nodes)
    {
        foreach (var node in nodes)
        {
            var item = new MenuItem { Header = node.Name.Replace("_", "__") };
            if (node.IsGroup)
            {
                AddFavoriteMenuItems(item.Items, node.Children);
                if (item.Items.Count == 0) item.Items.Add(new MenuItem { Header = "(empty)", IsEnabled = false });
            }
            else
            {
                var path = node.Path!;
                item.Icon = new Image { Source = node.Icon, Width = 16, Height = 16 };
                item.ToolTip = path;
                item.Click += async (_, _) => await active.NavigateAsync(path);
            }
            items.Add(item);
        }
    }

    #endregion

    #region Help

    /// <summary>One Performance window; it measures only while open.</summary>
    void ShowPerf()
    {
        if (perfWindow != null) { perfWindow.Activate(); return; }
        perfWindow = new PerfWindow(() => search) { Owner = this };
        perfWindow.Closed += (_, _) => perfWindow = null;
        perfWindow.Show();
    }

    void ShowAbout() => MessageBox.Show(this,
        $"Bilbo — dual-pane file manager\n\n.NET {Environment.Version}\nSettings: {SettingsStore.FilePath}",
        "About Bilbo");

    #region Git

    /// <summary>Turning Git on needs git.exe; offers to install it (winget) or shows where to get it.</summary>
    async Task SetGitEnabledAsync(bool on)
    {
        if (on && Git.Find() == null && !await InstallGitAsync()) return;
        settings.GitEnabled = on;
        SettingsStore.Save(settings);
        ApplyGitEnabled();
        if (on) ShowSidePane(GitView);
    }

    void ApplyGitEnabled()
    {
        var visibility = settings.GitEnabled ? Visibility.Visible : Visibility.Collapsed;
        GitButton.Visibility = visibility;
        GitMenuItem.Visibility = visibility;
        if (!settings.GitEnabled && gitOn) ShowSidePane(null);
    }

    /// <returns>True once git is installed.</returns>
    async Task<bool> InstallGitAsync()
    {
        var winget = Git.FindWinget();
        var answer = MessageBox.Show(this,
            winget != null
                ? "Git is not installed on this PC.\n\nYes: Bilbo installs Git for Windows now with winget (Windows asks for permission).\nNo: open the download page to install it yourself.\n\n" +
                  "To install it later from a terminal: winget install --id Git.Git -e"
                : $"Git is not installed on this PC.\n\nOpen the download page? Install Git for Windows with its default options, then turn Git features on again.",
            "Bilbo · Git", winget != null ? MessageBoxButton.YesNoCancel : MessageBoxButton.OKCancel, MessageBoxImage.Information);
        if (answer == MessageBoxResult.Yes && winget != null)
        {
            if (await Git.InstallAsync(winget)) return true;
            ShowError($"Git was not installed. You can get it from {Git.DownloadPage}");
            return false;
        }
        if (answer is MessageBoxResult.No or MessageBoxResult.OK)
            Process.Start(new ProcessStartInfo(Git.DownloadPage) { UseShellExecute = true });
        return false;
    }

    #endregion

    void ShowError(string message) => MessageBox.Show(this, message, "Bilbo", MessageBoxButton.OK, MessageBoxImage.Warning);

    #endregion
}
