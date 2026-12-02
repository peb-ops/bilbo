using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Bilbo.Services;

namespace Bilbo.Dialogs;

public enum CheckState { None, Ok, Bad }

public sealed class HashLine(string algorithm, string value) : INotifyPropertyChanged
{
    bool highlight;
    public string Algorithm { get; } = algorithm;
    public string Value { get; } = value;
    public bool Highlight
    {
        get => highlight;
        set { if (highlight != value) { highlight = value; PropertyChanged?.Invoke(this, new(nameof(Highlight))); } }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>One file in the window: its hashes once computed, and the verdict against a list or a pasted hash.</summary>
public sealed class ChecksumRow(string path, string? expected, string? listName) : INotifyPropertyChanged
{
    string status = "Waiting…", verdict = "";
    CheckState state;
    IReadOnlyList<HashLine> lines = [];

    public string Path { get; } = path;
    public string Name { get; } = System.IO.Path.GetFileName(path);
    /// <summary>The hash from a checksum list, if the row came from one.</summary>
    public string? Expected { get; } = expected;
    public string? ListName { get; } = listName;
    public FileHashes? Hashes { get; private set; }

    public string Status { get => status; set => Set(ref status, value); }
    public string Verdict { get => verdict; set => Set(ref verdict, value); }
    public CheckState State { get => state; set => Set(ref state, value); }
    public IReadOnlyList<HashLine> Lines { get => lines; private set => Set(ref lines, value); }

    public void SetHashes(FileHashes h)
    {
        Hashes = h;
        Lines = [new("SHA-256", h.Sha256), new("SHA-1", h.Sha1), new("MD5", h.Md5)];
    }

    /// <summary>Verdict against the list's hash, else against <paramref name="pasted"/>. True if the pasted hash matched.</summary>
    public bool Judge(string pasted)
    {
        if (Hashes == null) return false;
        var target = Expected ?? pasted;
        var algorithm = Hashes.Match(target);
        foreach (var l in Lines) l.Highlight = algorithm == l.Algorithm;
        if (Checksums.Normalize(target).Length == 0) { State = CheckState.None; Verdict = ""; return false; }
        State = algorithm != null ? CheckState.Ok : CheckState.Bad;
        Verdict = algorithm != null ? $"✓ {algorithm} matches" + (Expected != null ? $" {ListName}" : "")
                                    : Expected != null ? $"✗ Doesn't match {ListName}" : "✗ No match";
        return Expected == null && algorithm != null;
    }

    void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// SHA-256 / SHA-1 / MD5 of the selected files (Ctrl+Shift+H), one file at a time, each read once. A pasted hash is
/// compared with every file; a selected checksum list (.sha256, .md5, SHA256SUMS…) checks the files it names.
/// </summary>
public partial class ChecksumWindow : Window
{
    readonly List<ChecksumRow> rows;
    readonly CancellationTokenSource cts = new();

    public ChecksumWindow(IReadOnlyList<string> paths)
    {
        InitializeComponent();
        rows = BuildRows(paths);
        Rows.ItemsSource = rows;
        Loaded += async (_, _) => await ComputeAllAsync();
        Closed += (_, _) => cts.Cancel();
    }

    /// <summary>Checksum lists become one row per listed file; other files one row each.</summary>
    static List<ChecksumRow> BuildRows(IReadOnlyList<string> paths)
    {
        var result = new List<ChecksumRow>();
        foreach (var p in paths)
        {
            if (!Checksums.IsList(p))
            {
                result.Add(new ChecksumRow(p, null, null));
                continue;
            }
            List<ChecksumEntry> entries;
            try
            {
                var info = new FileInfo(p);
                entries = info.Length > 4 << 20 ? [] // not a checksum list
                    : Checksums.ParseList(File.ReadLines(p), System.IO.Path.GetFileNameWithoutExtension(p));
            }
            catch (Exception) { entries = []; }
            if (entries.Count == 0) { result.Add(new ChecksumRow(p, null, null)); continue; }
            var dir = System.IO.Path.GetDirectoryName(p)!;
            foreach (var e in entries)
                result.Add(new ChecksumRow(System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, e.FileName)), e.Hash, "the list"));
        }
        return result;
    }

    async Task ComputeAllAsync()
    {
        int done = 0;
        foreach (var row in rows)
        {
            if (cts.IsCancellationRequested) return;
            Summary.Text = $"Calculating {done + 1} of {rows.Count}…";
            long size;
            try { size = new FileInfo(row.Path).Length; }
            catch (Exception) { size = -1; }
            if (size < 0 || !File.Exists(row.Path))
            {
                row.Status = "File not found";
                if (row.Expected != null) { row.State = CheckState.Bad; row.Verdict = "✗ Missing"; }
                done++;
                continue;
            }
            var progress = new Progress<long>(b => row.Status = size > 0 ? $"Calculating… {100.0 * b / size:0}% of {Format.Size(size)}" : "Calculating…");
            try
            {
                var hashes = await Checksums.ComputeAsync(row.Path, progress, cts.Token);
                row.SetHashes(hashes);
                row.Status = Format.Size(size);
                row.Judge(ExpectedBox.Text);
                CompareWithPasted();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { row.Status = "Can't read: " + ex.Message; }
            done++;
        }
        int ok = rows.Count(r => r.Expected != null && r.State == CheckState.Ok);
        int bad = rows.Count(r => r.Expected != null && r.State == CheckState.Bad);
        Summary.Text = ok + bad > 0 ? $"{ok} OK · {bad} failed or missing" : $"{rows.Count} file{(rows.Count == 1 ? "" : "s")}";
        CopyAllButton.IsEnabled = rows.Any(r => r.Hashes != null);
    }

    void ExpectedBox_TextChanged(object sender, TextChangedEventArgs e) => CompareWithPasted();

    void CompareWithPasted()
    {
        var pasted = ExpectedBox.Text;
        int matches = 0;
        foreach (var r in rows) if (r.Judge(pasted)) matches++;
        bool any = Checksums.Normalize(pasted).Length > 0 && rows.Any(r => r.Expected == null);
        CompareResult.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        if (!any) return;
        bool stillComputing = rows.Any(r => r.Hashes == null && (r.Status.StartsWith("Calc") || r.Status == "Waiting…"));
        CompareResult.Text = matches > 0 ? $"✓ Matches {string.Join(", ", rows.Where(r => r.Expected == null && r.State == CheckState.Ok).Select(r => r.Name))}"
                           : stillComputing ? "No match so far…" : "✗ No file matches this hash";
        CompareResult.SetResourceReference(ForegroundProperty, matches > 0 ? "BilboAccent" : stillComputing ? "BilboMuted" : "BilboDanger");
    }

    void CopyHash_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string hash }) Clipboard.SetText(hash);
    }

    void CopyAll_Click(object sender, RoutedEventArgs e)
    {
        var text = new StringBuilder();
        foreach (var r in rows.Where(r => r.Hashes != null)) text.Append(r.Hashes!.Sha256).Append("  ").AppendLine(r.Name);
        Clipboard.SetText(text.ToString());
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
