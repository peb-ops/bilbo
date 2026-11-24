using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Bilbo.Models;

namespace Bilbo.Dialogs;

/// <summary>Alt+F7: recursive search by name pattern(s) and optional file content.</summary>
public partial class FindFilesWindow : Window
{
    readonly Action<string> goTo;
    readonly ObservableCollection<FileItem> hits = new();
    readonly ConcurrentQueue<FileItem> pending = new();
    readonly DispatcherTimer flushTimer;
    CancellationTokenSource? cts;
    int scanned;

    public FindFilesWindow(string startFolder, Action<string> goTo, string? pattern = null, bool autoStart = false)
    {
        InitializeComponent();
        this.goTo = goTo;
        FolderBox.Text = startFolder;
        if (!string.IsNullOrEmpty(pattern)) PatternBox.Text = pattern;
        Results.ItemsSource = hits;

        flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        flushTimer.Tick += (_, _) => Flush(searching: true);

        Loaded += (_, _) =>
        {
            PatternBox.Focus();
            PatternBox.SelectAll();
            if (autoStart) Start_Click(this, new RoutedEventArgs());
        };
        Closed += (_, _) => cts?.Cancel();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (StopButton.IsEnabled) cts?.Cancel(); else Close();
            e.Handled = true;
        };
    }

    async void Start_Click(object sender, RoutedEventArgs e)
    {
        string root = FolderBox.Text.Trim().Trim('"');
        if (!Directory.Exists(root))
        {
            StatusText.Text = "Folder not found.";
            return;
        }

        cts?.Cancel();
        var run = cts = new CancellationTokenSource();
        hits.Clear();
        pending.Clear();
        scanned = 0;

        var patterns = PatternBox.Text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (patterns.Length == 0) patterns = ["*"];
        string text = ContentBox.Text;
        bool recursive = SubfoldersBox.IsChecked == true;
        bool hidden = HiddenBox.IsChecked == true;

        StartButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        flushTimer.Start();
        var sw = Stopwatch.StartNew();
        string outcome = "Done";
        try
        {
            await Task.Run(() => Search(root, patterns, text, recursive, hidden, run.Token));
        }
        catch (OperationCanceledException) { outcome = "Stopped"; }
        catch (Exception ex) { outcome = "Error: " + ex.Message; }

        if (cts != run) return; // a newer search took over
        flushTimer.Stop();
        Flush(searching: false);
        StartButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        StatusText.Text = $"{outcome}: {hits.Count:N0} found, {scanned:N0} items scanned in {sw.Elapsed.TotalSeconds:0.0} s";
    }

    void Stop_Click(object sender, RoutedEventArgs e) => cts?.Cancel();

    void Search(string root, string[] patterns, string text, bool recursive, bool hidden, CancellationToken ct)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = hidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
            ReturnSpecialDirectories = false,
        };
        foreach (var fsi in new DirectoryInfo(root).EnumerateFileSystemInfos("*", options))
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref scanned);
            if (!patterns.Any(p => FileSystemName.MatchesWin32Expression(p, fsi.Name, ignoreCase: true))) continue;
            if (text.Length > 0 && (fsi is not FileInfo file || !FileContains(file, text, ct))) continue;
            pending.Enqueue(FileItem.From(fsi));
        }
    }

    static bool FileContains(FileInfo file, string text, CancellationToken ct)
    {
        if (file.Length > 200L * 1024 * 1024) return false;
        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            int lines = 0;
            while (reader.ReadLine() is { } line)
            {
                if (line.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
                if (++lines % 2000 == 0) ct.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* locked / unreadable */ }
        return false;
    }

    void Flush(bool searching)
    {
        while (pending.TryDequeue(out var item)) hits.Add(item);
        if (searching) StatusText.Text = $"Searching…  {hits.Count:N0} found, {scanned:N0} items scanned";
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = FolderBox.Text };
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    void Results_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Results.SelectedItem is FileItem item) goTo(item.FullPath);
    }

    void Results_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Results.SelectedItem is FileItem item)
        {
            goTo(item.FullPath);
            e.Handled = true;
        }
    }
}
