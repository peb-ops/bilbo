using System.Windows;
using System.Windows.Controls;
using Bilbo.Dialogs;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Controls;

/// <summary>Git commands for the active panel's folder (Ctrl+G). Replaces the inactive panel, like the preview.</summary>
public partial class GitPane : UserControl
{
    /// <summary>The command list's sections; each command has a Segoe Fluent Icons glyph. "{input}" asks for a value before running.</summary>
    static readonly (string Header, (string Glyph, GitButton Command)[] Items)[] Sections =
    [
        ("LOOK", [
            ("", new() { Label = "Status", Arguments = "status" }),
            ("", new() { Label = "History", Arguments = "log --oneline --graph --decorate -n 50" }),
            ("", new() { Label = "Changes", Arguments = "diff --stat" }),
            ("", new() { Label = "Branches", Arguments = "branch -a -vv" }),
        ]),
        ("SYNC", [
            ("", new() { Label = "Fetch", Arguments = "fetch --all --prune" }),
            ("", new() { Label = "Pull", Arguments = "pull" }),
            ("", new() { Label = "Push", Arguments = "push" }),
        ]),
        ("WORK", [
            ("", new() { Label = "Commit all…", Arguments = "commit -a -m {input}" }),
            ("", new() { Label = "New branch…", Arguments = "switch -c {input}" }),
            ("", new() { Label = "Switch branch…", Arguments = "switch {input}" }),
            ("", new() { Label = "Stash", Arguments = "stash" }),
            ("", new() { Label = "Unstash", Arguments = "stash pop" }),
        ]),
        ("REPO", [
            ("", new() { Label = "Clone…", Arguments = "clone -- {input}" }), // "--": a pasted value is never read as an option
            ("", new() { Label = "New repository", Arguments = "init" }),
        ]),
    ];

    public static readonly IReadOnlyList<GitButton> Commands = [.. Sections.SelectMany(s => s.Items.Select(i => i.Command))];

    const int MaxOutputChars = 200_000;
    const int MaxCommits = 200;
    const int MaxDiffLines = 5000;
    const int MaxListedFiles = 500;
    const long MaxNewFileBytes = 2_000_000;
    const double BarWidth = 54;

    /// <summary>The views behind the LOOK commands; Output shows a command that changes things.</summary>
    enum View { Output, Status, History, Changes, Branches }

    AppSettings settings = new();
    CancellationTokenSource? running; // a command in the output view
    CancellationTokenSource? loading; // a view's data
    CancellationTokenSource? detailLoading; // the selected commit's or file's detail
    Button? shown; // the highlighted command
    View current = View.Status;
    readonly Dictionary<GitButton, Button> buttons = [];
    int outputChars;
    string root = ""; // the repository's top folder: git's paths are relative to it
    GitStatus? status;
    List<GitBranch> branches = [];
    string? selectPath; // Changes: the file to select once loaded (clicked in Status)

    /// <summary>The folder commands run in: the active panel's.</summary>
    public Func<string> Folder { get; set; } = () => Environment.CurrentDirectory;

    public event Action? CloseRequested;
    /// <summary>A command finished; the folder may have changed (clone, switch, pull…).</summary>
    public event Action? CommandFinished;

    public GitPane()
    {
        InitializeComponent();
        foreach (var (header, items) in Sections)
        {
            BuiltIn.Children.Add(new TextBlock { Text = header, Style = (Style)FindResource("GitNavHeader") });
            foreach (var (glyph, command) in items) BuiltIn.Children.Add(buttons[command] = MakeButton(command, glyph, custom: false));
        }
    }

    public void Init(AppSettings appSettings)
    {
        settings = appSettings;
        BuildCustom();
    }

    /// <summary>Shows which folder commands run in, and reloads the view showing (Status after a command's output).
    /// A running command is left alone; the new folder just shows its header.</summary>
    /// <param name="opening">The pane just opened: reload even if the folder is the same.</param>
    public void ShowFolder(string path, bool opening = false)
    {
        // Same folder: a panel reload (e.g. after a pull), which must not replace that command's output.
        if (FolderText.Text == path && shown != null && !opening) return;
        FolderText.Text = path;
        if (current == View.Output)
        {
            if (running != null) return;
            current = View.Status;
        }
        LoadView();
    }

    /// <summary>The LOOK command that opens <paramref name="view"/>, in the order of <see cref="Sections"/>.</summary>
    GitButton LookCommand(View view) => Sections[0].Items[(int)view - 1].Command;

    View? ViewOf(GitButton command)
    {
        var items = Sections[0].Items;
        for (int i = 0; i < items.Length; i++) if (items[i].Command == command) return (View)(i + 1);
        return null;
    }

    void Highlight(Button? button)
    {
        if (shown != null) shown.Tag = null;
        shown = button;
        if (shown != null) shown.Tag = "on";
    }

    void ShowOnly(UIElement? element)
    {
        foreach (UIElement e in new UIElement[] { OutputView, HistoryView, StatusView, ChangesView, BranchesView, ViewMessage })
            e.Visibility = e == element ? Visibility.Visible : Visibility.Collapsed;
    }

    void ShowMessage(string text)
    {
        ViewMessage.Text = text;
        ShowOnly(ViewMessage);
    }

    /// <summary>Loads and shows <see cref="current"/>; a newer load cancels this one.</summary>
    async void LoadView()
    {
        if (running != null) return; // the output view stays until its command ends
        loading?.Cancel();
        detailLoading?.Cancel();
        var cts = loading = new CancellationTokenSource();
        var token = cts.Token;
        var view = current;
        Highlight(buttons[LookCommand(view)]);
        try
        {
            var git = Git.Find();
            if (git == null)
            {
                ShowMessage($"Git is not installed. Turn Git off and on again in the menu to install it, or get it from {Git.DownloadPage}");
                return;
            }
            var top = await Git.CaptureAsync(git, Folder(), ["rev-parse", "--show-toplevel"], token);
            if (top.Code != 0)
            {
                ShowMessage("This folder is not in a git repository.\nUse New repository or Clone\u2026 on the left to start one.");
                return;
            }
            root = top.Out.Trim().Replace('/', '\\');
            switch (view)
            {
                case View.Status: await LoadStatusView(git, token); break;
                case View.History: await LoadHistory(git, token); break;
                case View.Changes: await LoadChanges(git, token); break;
                case View.Branches: await LoadBranches(git, token); break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!token.IsCancellationRequested) { ShowMessage("Could not run git: " + ex.Message); }
        finally
        {
            if (loading == cts) loading = null;
            cts.Dispose();
        }
    }

    Task<(int Code, string Out, string Err)> Capture(string git, CancellationToken token, params string[] arguments) =>
        Git.CaptureAsync(git, root, arguments, token);

    /// <summary>Status entries with their line counts against HEAD.</summary>
    async Task<GitStatus> ReadStatus(string git, CancellationToken token)
    {
        var st = await Capture(git, token, "status", "--porcelain=v1", "-z", "--branch", "--untracked-files=all");
        if (st.Code != 0) throw new InvalidOperationException(st.Err.Trim());
        var parsed = GitData.ParseStatus(st.Out);
        if (parsed.NoCommits) return parsed;
        var numstat = await Capture(git, token, "diff", "HEAD", "--numstat", "-z");
        var stats = GitData.ParseNumstat(numstat.Out).GroupBy(s => s.Path).ToDictionary(g => g.Key, g => g.First());
        return parsed with { Entries = [.. parsed.Entries.Select(e => e with { Stat = stats.GetValueOrDefault(e.Path) })] };
    }

    // ---------- Status ----------

    async Task LoadStatusView(string git, CancellationToken token)
    {
        var st = status = await ReadStatus(git, token);
        token.ThrowIfCancellationRequested();
        BranchName.Text = st.Detached ? "Not on a branch" : st.Branch;
        BranchInfo.Text = st.Detached ? "A commit is checked out directly (detached HEAD)"
            : st.NoCommits ? "No commits yet"
            : st.Upstream == null ? "Not linked to a remote branch"
            : $"Linked to {st.Upstream} \u00b7 " + (st.Ahead == 0 && st.Behind == 0 ? "up to date"
                : string.Join(" \u00b7 ", new[] { st.Ahead > 0 ? $"\u2191 {st.Ahead} to push" : "", st.Behind > 0 ? $"\u2193 {st.Behind} to pull" : "" }.Where(s => s.Length > 0)));
        var changed = st.Entries.Where(e => !e.Untracked).ToList();
        var added = st.Entries.Where(e => e.Untracked).ToList();
        ChangedFiles.ItemsSource = changed.Take(MaxListedFiles).ToList();
        NewFiles.ItemsSource = added.Take(MaxListedFiles).ToList();
        int plus = changed.Sum(e => e.Stat?.Added ?? 0), minus = changed.Sum(e => e.Stat?.Deleted ?? 0);
        ChangedHeader.Text = $"CHANGED   {Files(changed.Count)} \u00b7 +{plus} \u2212{minus}" + More(changed.Count);
        NewHeader.Text = $"NEW   {Files(added.Count)}, not tracked yet" + More(added.Count);
        ChangedHeader.Visibility = ChangedFiles.Visibility = changed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NewHeader.Visibility = NewFiles.Visibility = added.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CleanText.Visibility = st.Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        IncludeNew.Content = $"Include the {Files(added.Count, "new file")}";
        IncludeNew.Visibility = added.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCommitButtons();
        ShowOnly(StatusView);
    }

    static string Files(int n, string what = "file") => n == 1 ? $"1 {what}" : $"{n} {what}s";
    static string More(int n) => n > MaxListedFiles ? $" (first {MaxListedFiles} shown)" : "";

    int CommitCount() => status == null ? 0
        : status.Entries.Count(e => !e.Untracked) + (IncludeNew.IsChecked == true ? status.Entries.Count(e => e.Untracked) : 0);

    void UpdateCommitButtons()
    {
        if (CommitPushButton == null) return; // the checkbox's IsChecked fires while the XAML is still loading
        int n = CommitCount();
        CommitButton.Content = n == 0 ? "Commit" : $"Commit {Files(n)}";
        CommitButton.IsEnabled = CommitPushButton.IsEnabled = n > 0 && CommitMessage.Text.Trim().Length > 0;
    }

    void CommitMessage_TextChanged(object sender, TextChangedEventArgs e) => UpdateCommitButtons();
    void IncludeNew_Changed(object sender, RoutedEventArgs e) => UpdateCommitButtons();
    void Commit_Click(object sender, RoutedEventArgs e) => Commit(push: false);
    void CommitPush_Click(object sender, RoutedEventArgs e) => Commit(push: true);

    void Commit(bool push)
    {
        var message = CommitMessage.Text.Trim();
        if (message.Length == 0 || CommitCount() == 0) return;
        bool addNew = IncludeNew.IsChecked == true && status!.Entries.Any(en => en.Untracked);
        var steps = new List<string>();
        if (addNew) steps.Add("add -A");
        steps.Add((addNew ? "commit -m " : "commit -a -m ") + Git.Quote(message));
        if (push) steps.Add("push");
        Run(new GitButton { Label = push ? "Commit and push" : "Commit", Arguments = "" }, null, [.. steps], View.Status,
            done: () => CommitMessage.Clear());
    }

    static T? Item<T>(object sender) where T : class => (sender as FrameworkElement)?.DataContext as T;

    void StatusFile_Click(object sender, RoutedEventArgs e)
    {
        if (Item<GitStatusEntry>(sender) is not { } entry) return;
        selectPath = entry.Path;
        current = View.Changes;
        LoadView();
    }

    void UndoRow_Click(object sender, RoutedEventArgs e)
    {
        if (Item<GitStatusEntry>(sender) is { } entry) Undo(entry);
    }

    void OpenRow_Click(object sender, RoutedEventArgs e)
    {
        if (Item<GitStatusEntry>(sender) is { } entry) Open(entry);
    }

    /// <summary>Puts a changed file back as it is in the last commit, after asking. Only for files HEAD has (<see cref="GitStatusEntry.CanUndo"/>),
    /// so nothing new is ever deleted.</summary>
    void Undo(GitStatusEntry entry)
    {
        if (!entry.CanUndo) return;
        if (MessageBox.Show(Window.GetWindow(this), $"Undo all changes to {entry.Path}?\nIt goes back to how it was in the last commit. This can't be undone.",
                "Undo changes", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        // ":(literal)": a name with * or ? is that one file, not a pattern.
        Run(new GitButton { Label = "Undo changes", Arguments = "" }, null,
            ["restore --source=HEAD --staged --worktree -- " + Git.Quote(":(literal)" + entry.Path)], current);
    }

    void Open(GitStatusEntry entry)
    {
        var path = System.IO.Path.Combine(root, entry.Path.Replace('/', '\\'));
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = "\u2717 Could not open " + entry.Name + ": " + ex.Message; }
    }

    // ---------- History ----------

    async Task LoadHistory(string git, CancellationToken token)
    {
        var log = await Capture(git, token, "log", "-z", "-n", MaxCommits.ToString(), GitData.LogFormat);
        token.ThrowIfCancellationRequested();
        if (log.Code != 0)
        {
            ShowMessage(log.Err.Contains("does not have any commits") ? "No commits yet. Make the first one in Status." : log.Err.Trim());
            return;
        }
        var commits = GitData.ParseLog(log.Out);
        var keep = (CommitList.SelectedItem as GitCommit)?.Hash;
        CommitList.ItemsSource = commits;
        CommitList.SelectedItem = commits.FirstOrDefault(c => c.Hash == keep) ?? commits.FirstOrDefault();
        CommitList.ScrollIntoView(CommitList.SelectedItem);
        StatusText.Text = commits.Count == MaxCommits ? $"The latest {MaxCommits} commits" : Files(commits.Count, "commit");
        ShowOnly(HistoryView);
    }

    async void CommitList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CommitList.SelectedItem is not GitCommit c) { CommitDetail.Visibility = Visibility.Hidden; return; }
        CommitDetail.Visibility = Visibility.Visible;
        CommitRefs.ItemsSource = c.Refs;
        CommitSubject.Text = c.Subject;
        CommitBody.Text = c.Body;
        CommitBody.Visibility = c.HasBody ? Visibility.Visible : Visibility.Collapsed;
        CommitInitial.Text = c.Initial;
        CommitWho.Text = $"{c.Author} committed {c.When}";
        CommitHash.Text = c.Short;
        CommitFilesHeader.Text = "FILES CHANGED";
        CommitFiles.ItemsSource = null;
        var git = Git.Find();
        if (git == null) return;
        detailLoading?.Cancel();
        var cts = detailLoading = new CancellationTokenSource();
        try
        {
            // A merge shows what it brought into its first parent.
            var show = await Capture(git, cts.Token, "show", "--numstat", "-z", "--format=", "--diff-merges=first-parent", c.Hash);
            if (cts.Token.IsCancellationRequested) return;
            var files = GitData.ParseNumstat(show.Out);
            int most = Math.Max(1, files.Max(f => (f.Added ?? 0) + (f.Deleted ?? 0) as int?) ?? 1);
            CommitFiles.ItemsSource = files.Select(f => f with
            {
                AddWidth = BarWidth * (f.Added ?? 0) / most,
                DelWidth = BarWidth * (f.Deleted ?? 0) / most,
            }).ToList();
            CommitFilesHeader.Text = $"FILES CHANGED   {Files(files.Count)} \u00b7 +{files.Sum(f => f.Added ?? 0)} \u2212{files.Sum(f => f.Deleted ?? 0)}";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!cts.Token.IsCancellationRequested) { CommitFilesHeader.Text = "Could not read the files: " + ex.Message; }
        finally
        {
            if (detailLoading == cts) detailLoading = null;
            cts.Dispose();
        }
    }

    void CopyHash_Click(object sender, RoutedEventArgs e)
    {
        if (CommitList.SelectedItem is not GitCommit c) return;
        try { Clipboard.SetText(c.Hash); StatusText.Text = "Copied " + c.Short; }
        catch (System.Runtime.InteropServices.COMException) { StatusText.Text = "\u2717 The clipboard is busy; try again"; }
    }

    void ShowCommitDiff_Click(object sender, RoutedEventArgs e)
    {
        if (CommitList.SelectedItem is GitCommit c)
            Run(new GitButton { Label = "Show diff", Arguments = "" }, null, ["show --stat --patch " + c.Hash], View.History, stay: true);
    }

    // ---------- Changes ----------

    async Task LoadChanges(string git, CancellationToken token)
    {
        var st = status = await ReadStatus(git, token);
        token.ThrowIfCancellationRequested();
        if (st.Entries.Count == 0)
        {
            ShowMessage("Nothing has changed since the last commit.");
            return;
        }
        var list = st.Entries.Where(e => !e.Untracked).Concat(st.Entries.Where(e => e.Untracked)).Take(MaxListedFiles).ToList();
        var keep = selectPath ?? (ChangeList.SelectedItem as GitStatusEntry)?.Path;
        selectPath = null;
        ChangeList.ItemsSource = list;
        ChangeList.SelectedItem = list.FirstOrDefault(e => e.Path == keep) ?? list[0];
        ChangeList.ScrollIntoView(ChangeList.SelectedItem);
        ShowOnly(ChangesView);
    }

    async void ChangeList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ChangeList.SelectedItem is not GitStatusEntry entry) { FileDetail.Visibility = Visibility.Hidden; return; }
        FileDetail.Visibility = Visibility.Visible;
        FileName.Text = entry.Name;
        FileDir.Text = (entry.Dir.Length > 0 ? entry.Dir + " \u00b7 " : "")
            + (entry.Untracked ? "new file, not tracked yet" : entry.Stat is { Added: { } a, Deleted: { } d } ? $"+{a} \u2212{d} lines" : entry.Badge == "D" ? "deleted" : "changed");
        UndoFileButton.Visibility = entry.CanUndo ? Visibility.Visible : Visibility.Collapsed;
        DiffLines.ItemsSource = null;
        var git = Git.Find();
        if (git == null) return;
        detailLoading?.Cancel();
        var cts = detailLoading = new CancellationTokenSource();
        try
        {
            List<DiffLine> lines;
            var full = System.IO.Path.Combine(root, entry.Path.Replace('/', '\\'));
            if (entry.Untracked && new System.IO.FileInfo(full) is { Exists: true, Length: > MaxNewFileBytes })
                lines = [new DiffLine(DiffKind.Note, "", "This file is too big to show here.")];
            else
            {
                // A new file is compared with nothing; a tracked one with the last commit (staged and not).
                var result = entry.Untracked ? await Capture(git, cts.Token, "diff", "--no-index", "--", "/dev/null", entry.Path)
                    : status?.NoCommits == true ? await Capture(git, cts.Token, "diff", "--cached", "--", ":(literal)" + entry.Path)
                    : await Capture(git, cts.Token, "diff", "HEAD", "--", ":(literal)" + entry.Path);
                lines = GitData.ParseDiff(result.Out, MaxDiffLines);
                if (lines.Count == 0) lines = [new DiffLine(DiffKind.Note, "", result.Err.Trim().Length > 0 ? result.Err.Trim() : "No line changes to show.")];
            }
            if (cts.Token.IsCancellationRequested) return;
            DiffLines.ItemsSource = lines;
            if (lines.Count > 0) DiffLines.ScrollIntoView(lines[0]);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!cts.Token.IsCancellationRequested) { DiffLines.ItemsSource = new[] { new DiffLine(DiffKind.Note, "", "Could not read the diff: " + ex.Message) }; }
        finally
        {
            if (detailLoading == cts) detailLoading = null;
            cts.Dispose();
        }
    }

    void UndoSelected_Click(object sender, RoutedEventArgs e)
    {
        if (ChangeList.SelectedItem is GitStatusEntry entry) Undo(entry);
    }

    void OpenSelected_Click(object sender, RoutedEventArgs e)
    {
        if (ChangeList.SelectedItem is GitStatusEntry entry) Open(entry);
    }

    // ---------- Branches ----------

    async Task LoadBranches(string git, CancellationToken token)
    {
        // Counts need git 2.41+ and a HEAD; without them the list still shows.
        var refs = await Capture(git, token, "for-each-ref", "--sort=-committerdate", GitData.BranchFormat(counts: true), "refs/heads", "refs/remotes");
        if (refs.Code != 0) refs = await Capture(git, token, "for-each-ref", "--sort=-committerdate", GitData.BranchFormat(counts: false), "refs/heads", "refs/remotes");
        token.ThrowIfCancellationRequested();
        if (refs.Code != 0) { ShowMessage(refs.Err.Trim()); return; }
        branches = GitData.ParseBranches(refs.Out);
        ShowBranches();
        ShowOnly(BranchesView);
    }

    void ShowBranches()
    {
        var find = BranchFilter.Text.Trim();
        var shownBranches = branches.Where(b => find.Length == 0 || b.Name.Contains(find, StringComparison.OrdinalIgnoreCase)).ToList();
        LocalBranches.ItemsSource = shownBranches.Where(b => !b.IsRemote).ToList();
        var remote = shownBranches.Where(b => b.IsRemote).ToList();
        RemoteBranches.ItemsSource = remote;
        RemoteHeader.Visibility = remote.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void BranchFilter_TextChanged(object sender, TextChangedEventArgs e) => ShowBranches();

    void SwitchBranch_Click(object sender, RoutedEventArgs e)
    {
        if (Item<GitBranch>(sender) is not { } b) return;
        Run(new GitButton { Label = "Switch", Arguments = "" }, null, [b.SwitchArguments], View.Branches);
    }

    void NewBranch_Click(object sender, RoutedEventArgs e)
    {
        var command = Commands.First(c => c.Arguments.StartsWith("switch -c"));
        Run(command, null, null, View.Branches);
    }

    // ---------- The command list ----------

    void BuildCustom()
    {
        Custom.Children.Clear();
        foreach (var command in settings.GitButtons) Custom.Children.Add(MakeButton(command, "\ue734", custom: true));
        var add = new Button
        {
            Style = (Style)FindResource("GitNavItem"), Content = NavContent("\ue710", "Add button"),
            ToolTip = "Make a button for any git command, e.g. log --author={input}",
        };
        add.SetResourceReference(ForegroundProperty, "BilboMuted"); // a reference, so it follows theme changes
        add.Click += (_, _) => AddCustom();
        Custom.Children.Add(add);
    }

    StackPanel NavContent(string glyph, string label)
    {
        var icon = new TextBlock { Style = (Style)FindResource("Glyph"), Text = glyph, Width = 16, Margin = new Thickness(0, 0, 9, 0) };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "BilboMuted");
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { icon, new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis } },
        };
    }

    Button MakeButton(GitButton command, string glyph, bool custom)
    {
        var button = new Button
        {
            Style = (Style)FindResource("GitNavItem"), Content = NavContent(glyph, command.Label),
            ToolTip = "git " + command.Arguments + (custom ? "\nRight-click to remove" : ""),
        };
        button.Click += (_, _) =>
        {
            if (ViewOf(command) is { } view)
            {
                if (running != null) return;
                current = view;
                LoadView();
            }
            else Run(command, button);
        };
        if (custom)
        {
            var remove = new MenuItem { Header = "Remove button" };
            remove.Click += (_, _) => { settings.GitButtons.Remove(command); SettingsStore.Save(settings); BuildCustom(); };
            button.ContextMenu = new ContextMenu { Items = { remove } };
        }
        return button;
    }

    void AddCustom()
    {
        var owner = Window.GetWindow(this);
        var arguments = InputDialog.Ask(owner, "Add a git button",
            "Git command, without \"git\". Write {input} where you want to be asked for a value each time:", "log --oneline -n 20");
        if (string.IsNullOrWhiteSpace(arguments)) return;
        arguments = arguments.Trim();
        if (arguments.StartsWith("git ", StringComparison.OrdinalIgnoreCase)) arguments = arguments[4..].TrimStart();
        var label = InputDialog.Ask(owner, "Add a git button", "Button name:", arguments.Split(' ')[0]);
        if (string.IsNullOrWhiteSpace(label)) return;
        settings.GitButtons.Add(new GitButton { Label = label.Trim(), Arguments = arguments });
        SettingsStore.Save(settings);
        BuildCustom();
    }

    /// <summary>
    /// Runs a command in the output view: <paramref name="steps"/> one after another (each already quoted), or the
    /// command's own arguments, asking for "{input}" first. When all succeed the view <paramref name="back"/> is shown
    /// again, reloaded, unless <paramref name="stay"/>; on a failure the output stays so git's message can be read.
    /// </summary>
    async void Run(GitButton command, Button? button, string[]? steps = null, View? back = null, bool stay = false, Action? done = null)
    {
        if (running != null) return; // one at a time: git itself refuses concurrent writes
        var git = Git.Find();
        if (git == null)
        {
            ShowMessage($"Git is not installed. Turn Git off and on again in the menu to install it, or get it from {Git.DownloadPage}");
            return;
        }
        if (steps == null)
        {
            var arguments = command.Arguments;
            if (arguments.Contains("{input}"))
            {
                var value = InputDialog.Ask(Window.GetWindow(this), command.Label.TrimEnd('\u2026'), "git " + arguments, "");
                if (string.IsNullOrWhiteSpace(value)) return;
                arguments = Git.Fill(arguments, value.Trim());
            }
            steps = [arguments];
        }

        // View actions run at the repository's top, where git's paths start; the command list runs in the panel's folder.
        var folder = back != null && root.Length > 0 ? root : Folder();
        loading?.Cancel();
        detailLoading?.Cancel();
        if (button != null) Highlight(button);
        current = View.Output;
        ShowOnly(OutputView);
        CommandText.Text = string.Join("  &&  ", steps.Select(s => "git " + s));
        CommandText.SetResourceReference(TextBlock.ForegroundProperty, "BilboText2");
        StatusText.Text = "Running\u2026";
        Output.Clear();
        outputChars = 0;
        StopButton.IsEnabled = true;
        var cts = running = new CancellationTokenSource();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string Took() => $" \u00b7 {clock.Elapsed.TotalSeconds:0.0} s";
        bool ok = false;
        try
        {
            int code = 0;
            foreach (var step in steps)
            {
                if (steps.Length > 1) Append("> git " + step);
                code = await Git.RunAsync(git, folder, step, line => Dispatcher.BeginInvoke(() => Append(line)), cts.Token);
                if (code != 0) break;
            }
            ok = code == 0;
            // Background priority: after the output lines still queued on the dispatcher.
            await Dispatcher.InvokeAsync(() => StatusText.Text = (ok ? "\u2713 Done" : $"\u2717 git stopped with code {code}") + Took(),
                System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (OperationCanceledException) { StatusText.Text = "Stopped" + Took(); }
        catch (Exception ex)
        {
            Append("Could not run git: " + ex.Message, final: true);
            StatusText.Text = "\u2717 Could not run git";
        }
        finally
        {
            running = null;
            cts.Dispose();
            StopButton.IsEnabled = false;
            CommandFinished?.Invoke();
        }
        if (!ok) return;
        done?.Invoke();
        if (back is { } view && !stay)
        {
            current = view;
            // Background priority: after the output lines still queued on the dispatcher.
            _ = Dispatcher.InvokeAsync(LoadView, System.Windows.Threading.DispatcherPriority.Background);
        }
    }


    /// <summary>Past the cap only <paramref name="final"/> lines get through, so a huge log can't freeze the box.</summary>
    void Append(string line, bool final = false)
    {
        if (outputChars > MaxOutputChars && !final) return;
        outputChars += line.Length + 1;
        if (outputChars > MaxOutputChars && !final) line = "\u2026 output truncated";
        Output.AppendText(line + "\n");
        Output.ScrollToEnd();
    }

    void Stop_Click(object sender, RoutedEventArgs e) => running?.Cancel();

    void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
