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
    readonly DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    FilePanel active;
    bool previewOn;

    FilePanel Other => active == LeftPanel ? RightPanel : LeftPanel;
    IntPtr Hwnd => new WindowInteropHelper(this).Handle;

    public MainWindow()
    {
        InitializeComponent();
        active = LeftPanel;

        foreach (var panel in new[] { LeftPanel, RightPanel })
        {
            panel.Activated += SetActivePanel;
            panel.PathChanged += p => { UpdateActions(); if (p == active) SchedulePreview(); };
            panel.SelectionInfoChanged += p => { if (p == active) { UpdateActions(); SchedulePreview(); } };
            panel.ContextMenuRequested += OnContextMenuRequested;
            panel.FilesDropped += OnFilesDropped;
            panel.SetRowHeight(settings.CompactRows ? 30 : 34);
        }

        Places.NavigateRequested += async path => { await active.NavigateAsync(path); active.FocusGrid(); };
        Places.OpenInOtherRequested += async path => { await Other.NavigateAsync(path); };
        Places.FavoritesChanged += () => SettingsStore.Save(settings);
        Places.SetTree(FavoriteTree.Initialize(settings));

        Preview.CloseRequested += () => SetPreview(false);
        previewTimer.Tick += (_, _) =>
        {
            previewTimer.Stop();
            if (previewOn) Preview.Show(active.FocusedItem);
        };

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
        if (App.StartupPath is { } startPath) await active.NavigateAsync(startPath);
        active.FocusGrid();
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

        settings.LeftPanel = LeftPanel.SaveState();
        settings.RightPanel = RightPanel.SaveState();
        settings.ActivePanel = active == RightPanel ? 1 : 0;
        settings.Theme = ThemeService.Mode;
        SettingsStore.Save(settings);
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
        CopyLabel.Text = (n > 1 ? $"Copy {n} items to " : "Copy to ") + target;
        MoveLabel.Text = (n > 1 ? $"Move {n} items to " : "Move to ") + target;
        DeleteLabel.Text = n > 1 ? $"Delete {n} items" : "Delete";
        PromptText.Text = active.CurrentPath + ">";
        Places.SetCurrent(active.CurrentPath);
    }

    void UpdateToggleButtons()
    {
        bool dark = ThemeService.IsDark;
        ThemeButton.Content = dark ? "\uE706" : "\uE708";
        ThemeButton.ToolTip = dark ? "Switch to light theme" : "Switch to dark theme";

        HiddenButton.ToolTip = settings.ShowHidden ? "Hide hidden files (Ctrl+H)" : "Show hidden files (Ctrl+H)";
        if (settings.ShowHidden) HiddenButton.SetResourceReference(BackgroundProperty, "BilboSegmentOn");
        else HiddenButton.ClearValue(BackgroundProperty);

        PreviewButton.ToolTip = previewOn ? "Close preview (Ctrl+Q)" : "Preview pane (Ctrl+Q)";
        if (previewOn) PreviewButton.SetResourceReference(BackgroundProperty, "BilboSegmentOn");
        else PreviewButton.ClearValue(BackgroundProperty);
    }

    /// <summary>Quick view replaces the inactive panel; it follows the active panel's cursor.</summary>
    void SetPreview(bool on)
    {
        previewOn = on;
        LeftPanel.Visibility = Visibility.Visible;
        RightPanel.Visibility = Visibility.Visible;
        if (on)
        {
            var hidden = Other;
            hidden.Visibility = Visibility.Collapsed;
            Grid.SetColumn(Preview, hidden == LeftPanel ? 2 : 4);
            Preview.Visibility = Visibility.Visible;
            Preview.Invalidate();
            Preview.Show(active.FocusedItem);
        }
        else
        {
            previewTimer.Stop();
            Preview.Visibility = Visibility.Collapsed;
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
        HiddenMenuItem.IsChecked = settings.ShowHidden;
        SidebarMenuItem.IsChecked = settings.ShowPlaces;
        CompactMenuItem.IsChecked = settings.CompactRows;
        ThemeSystemItem.IsChecked = ThemeService.Mode == "System";
        ThemeLightItem.IsChecked = ThemeService.Mode == "Light";
        ThemeDarkItem.IsChecked = ThemeService.Mode == "Dark";
    }

    #endregion

    #region Keyboard + command dispatch

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var m = Keyboard.Modifiers;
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
            (Key.M, Ctrl) => "batchrename",
            (Key.F3, None) => "view",
            (Key.F4, None) => "edit",
            (Key.F4, Shift) => "newfile",
            (Key.F5, None) => "copy",
            (Key.F6, None) => "move",
            (Key.F7, None) => "mkdir",
            (Key.F7, Alt) => "find",
            (Key.F8, None) => "delete",
            (Key.F9, None) => "terminal",
            (Key.Tab, None) when !inText => "switch",
            (Key.Tab, Ctrl) => "nexttab",
            (Key.Tab, Ctrl | Shift) => "prevtab",
            (Key.T, Ctrl) => "newtab",
            (Key.W, Ctrl) => "closetab",
            (Key.D, Ctrl) => "favadd",
            (Key.H, Ctrl) => "hidden",
            (Key.B, Ctrl) => "sidebar",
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
                case "rename": await RenameAsync(); break;
                case "batchrename": await BatchRenameAsync(); break;
                case "compare": CompareFolders(); break;
                case "preview": SetPreview(!previewOn); return;
                case "mkdir": await NewFolderAsync(); break;
                case "newfile": await NewFileAsync(); break;
                case "delete": await DeleteAsync(permanent: false); break;
                case "deleteperm": await DeleteAsync(permanent: true); break;
                case "copypath": CopyPaths(); break;
                case "props": Properties(); break;
                case "clipcopy": ClipboardFiles.Set(active.GetTargets().Select(i => i.FullPath), cut: false); break;
                case "clipcut": ClipboardFiles.Set(active.GetTargets().Select(i => i.FullPath), cut: true); break;
                case "paste": await PasteAsync(); break;
                case "find": Find(null); return;
                case "search": SearchBox.Focus(); SearchBox.SelectAll(); return;
                case "calcall": await active.CalcAllSizesAsync(); break;
                case "swap": await SwapAsync(); break;
                case "samedir": await Other.NavigateAsync(active.CurrentPath); break;
                case "terminal": OpenTerminal(active.CurrentPath); return;
                case "editor": SetEditor(); break;
                case "hidden": await ToggleHiddenAsync(); break;
                case "sidebar": settings.ShowPlaces = !settings.ShowPlaces; ApplySidebar(); break;
                case "density": SetCompact(!settings.CompactRows); break;
                case "themetoggle": SetTheme(ThemeService.IsDark ? "Light" : "Dark"); break;
                case "refresh": await active.ReloadAsync(); break;
                case "filter": active.FocusFilter(); return;
                case "path": active.FocusPath(); return;
                case "switch":
                    if (previewOn) SetPreview(false); // the other panel is hidden behind the preview
                    SetActivePanel(Other);
                    break;
                case "newtab": await active.NewTabAsync(); break;
                case "closetab": await active.CloseTabAsync(); break;
                case "nexttab": await active.CycleTabAsync(1); break;
                case "prevtab": await active.CycleTabAsync(-1); break;
                case "favadd": AddFavorite(active.CurrentPath); break;
                case "drivesleft": SetActivePanel(LeftPanel); LeftPanel.OpenDriveList(); return;
                case "drivesright": SetActivePanel(RightPanel); RightPanel.OpenDriveList(); return;
                case "keys": ShowKeys(); break;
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

        var theme = new MenuItem { Header = "Theme" };
        foreach (var (label, mode) in new[] { ("Follow Windows", "System"), ("Light", "Light"), ("Dark", "Dark") })
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = ThemeService.Mode == mode };
            item.Click += (_, _) => SetTheme(mode);
            theme.Items.Add(item);
        }
        menu.Items.Add(theme);

        menu.Items.Add(Toggle("Compact rows", settings.CompactRows, () => SetCompact(!settings.CompactRows)));
        menu.Items.Add(Toggle("Show sidebar", settings.ShowPlaces, () => { settings.ShowPlaces = !settings.ShowPlaces; ApplySidebar(); }, "Ctrl+B"));
        menu.Items.Add(Toggle("Show hidden files", settings.ShowHidden, () => RunCommand("hidden"), "Ctrl+H"));
        menu.Items.Add(Toggle("Ask before moving to Recycle Bin", settings.ConfirmDelete, () => settings.ConfirmDelete = !settings.ConfirmDelete));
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
        if (move) await ShellOps.MoveAsync(paths, destination, Hwnd, dialog.Conflict);
        else await ShellOps.CopyAsync(paths, destination, Hwnd, dialog.Conflict);
        await RefreshBothAsync();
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
        await ShellOps.DeleteAsync(items.Select(i => i.FullPath).ToList(), recycle: !permanent, Hwnd);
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
        await active.ReloadAsync(newName);
    }

    async Task BatchRenameAsync()
    {
        var items = active.GetTargets();
        if (items.Count == 0) return;
        var dialog = new BatchRenameDialog(items, active.CurrentPath) { Owner = this };
        if (dialog.ShowDialog() == true) await active.ReloadAsync(dialog.FirstNewName);
    }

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
        var left = LeftPanel.VisibleItems.ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
        var right = RightPanel.VisibleItems.ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
        var markLeft = new List<string>();
        var markRight = new List<string>();

        foreach (var (name, l) in left)
        {
            if (!right.TryGetValue(name, out var r)) { markLeft.Add(name); continue; }
            if (l.IsDirectory || r.IsDirectory) continue;
            double diff = (l.Modified - r.Modified).TotalSeconds; // 2 s tolerance for FAT timestamps
            if (diff > 2) markLeft.Add(name);
            else if (diff < -2) markRight.Add(name);
            else if (l.Size != r.Size) { markLeft.Add(name); markRight.Add(name); }
        }
        markRight.AddRange(right.Keys.Where(n => !left.ContainsKey(n)));

        LeftPanel.SelectByNames(markLeft);
        RightPanel.SelectByNames(markRight);
        if (markLeft.Count + markRight.Count == 0)
            MessageBox.Show(this, "The two folders match: same names, sizes and dates.", "Compare folders",
                MessageBoxButton.OK, MessageBoxImage.Information);
    }

    async Task NewFolderAsync()
    {
        var name = InputDialog.Ask(this, "New folder", "Folder name (use \\ to create nested folders):", "New folder")?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        Directory.CreateDirectory(Path.Combine(active.CurrentPath, name));
        await active.ReloadAsync(name.Split('\\', '/')[0]);
    }

    async Task NewFileAsync()
    {
        var name = InputDialog.Ask(this, "New file", "File name:", "New file.txt", 0, "New file".Length)?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        var path = Path.Combine(active.CurrentPath, name);
        if (!File.Exists(path)) File.Create(path).Dispose();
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

    async Task PasteAsync()
    {
        var (files, cut) = ClipboardFiles.Get();
        if (files.Length == 0) return;
        if (cut)
        {
            await ShellOps.MoveAsync(files, active.CurrentPath, Hwnd);
            Clipboard.Clear();
        }
        else
        {
            await ShellOps.CopyAsync(files, active.CurrentPath, Hwnd);
        }
        await RefreshBothAsync();
    }

    async void OnFilesDropped(FilePanel panel, string[] files, string target, bool move)
    {
        try
        {
            SetActivePanel(panel);
            if (move) await ShellOps.MoveAsync(files, target, Hwnd);
            else await ShellOps.CopyAsync(files, target, Hwnd);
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
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    async Task RefreshBothAsync()
    {
        await active.ReloadAsync();
        await Other.ReloadAsync();
    }

    #endregion

    #region Search + other commands

    async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SearchBox.Clear();
            active.FocusGrid();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var text = SearchBox.Text.Trim();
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

        // Otherwise: search by name below the active folder.
        SearchBox.Clear();
        Find(text.Contains('*') || text.Contains('?') ? text : $"*{text}*");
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

    void AddFavorite(string path)
    {
        if (!settings.ShowPlaces) { settings.ShowPlaces = true; ApplySidebar(); } // show where it went
        Places.AddFavorite(path);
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

    void ShowKeys() => MessageBox.Show(this, """
        Navigation
          Enter / double-click     Open folder or file
          Backspace, Alt+Up        Parent folder
          Alt+Left / Alt+Right     Back / Forward (mouse side buttons too)
          Tab                      Switch panel
          Ctrl+L                   Type a path (or click empty space in the path bar)
          Alt+F1 / Alt+F2          Drive list (left / right)
          Ctrl+F                   Filter this folder
          Ctrl+K                   Search files, or jump to a typed path
          Type letters             Jump to matching name

        Files
          F2 Rename     F3 View     F4 Edit     Shift+F4 New file
          Ctrl+M                   Batch rename selected items
          F5 Copy       F6 Move     F7 New folder
          F8 / Del      Recycle Bin     Shift+Del  Delete permanently
          Ctrl+C / X / V           Clipboard (works with Explorer)
          Ctrl+Shift+C             Copy full path
          Alt+Enter                Properties
          Right-click / Menu key   Windows context menu (Shift = extended)

        Selection & folders
          Ctrl+click, Shift+click, Ctrl+A   Select (selected rows show a check)
          Insert                   Toggle selection and move down
          Space                    Calculate folder size
          Alt+Shift+Enter          Calculate all folder sizes
          Shift+F2                 Compare folders (selects differences; F5 copies them)

        Tabs & view
          Ctrl+T / Ctrl+W          New / close tab (middle-click closes)
          Ctrl+Tab                 Next tab
          Ctrl+D                   Add to favorites
          Ctrl+B                   Show / hide sidebar
          Ctrl+Q                   Preview pane (replaces the other panel)
          Ctrl+H                   Show hidden files
          Ctrl+R                   Refresh
          Ctrl+U                   Swap panels    Ctrl+E  Same folder in other panel
          Alt+F7                   Find files
          F9                       Terminal here
        """, "Keyboard shortcuts");

    void ShowAbout() => MessageBox.Show(this,
        $"Bilbo — dual-pane file manager\n\n.NET {Environment.Version}\nSettings: {SettingsStore.FilePath}",
        "About Bilbo");

    void ShowError(string message) => MessageBox.Show(this, message, "Bilbo", MessageBoxButton.OK, MessageBoxImage.Warning);

    #endregion
}
