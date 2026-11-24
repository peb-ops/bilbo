using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Bilbo.Models;

namespace Bilbo.Dialogs;

public sealed record RenameRow(FileItem Item, string NewName, string Problem)
{
    public string OldName => Item.Name;
    public bool Changed => NewName != Item.Name;
    public bool HasProblem => Problem.Length > 0;
}

/// <summary>
/// Ctrl+M: rename many items with a template ([N] name, [E] extension, [C] counter, [D] date, [T] time, [P] folder),
/// optional find/replace (plain or regex) and case change, with a live before → after preview.
/// </summary>
public partial class BatchRenameDialog : Window
{
    static readonly Regex TokenRegex = new(@"\[(N|E|C|D|T|P)(?::(\d{1,2}))?\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    readonly IReadOnlyList<FileItem> items;
    readonly string folder;
    readonly HashSet<string> otherNames;
    List<RenameRow> rows = new();
    bool ready;

    /// <summary>Name to put the cursor on after renaming.</summary>
    public string? FirstNewName { get; private set; }

    public BatchRenameDialog(IReadOnlyList<FileItem> items, string folder)
    {
        InitializeComponent();
        this.items = items;
        this.folder = folder;
        HeaderText.Text = items.Count == 1 ? $"Rename \"{items[0].Name}\"" : $"Rename {items.Count} items";
        SubText.Text = $"in {folder}";

        // Names in the folder that are not being renamed (targets must not collide with them).
        var renaming = new HashSet<string>(items.Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
        otherNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var name = Path.GetFileName(path);
                if (!renaming.Contains(name)) otherNames.Add(name);
            }
        }
        catch { /* best effort */ }

        ready = true;
        Refresh();
        Loaded += (_, _) => { PatternBox.Focus(); PatternBox.Select(0, 3); };
    }

    void Input_Changed(object sender, RoutedEventArgs e) => Refresh();

    void Token_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string token }) return;
        int caret = PatternBox.CaretIndex;
        PatternBox.Text = PatternBox.Text.Insert(caret, token);
        PatternBox.Focus();
        PatternBox.CaretIndex = caret + token.Length;
    }

    void Refresh()
    {
        if (!ready) return;
        string? error = null;
        rows = Compute(ref error);
        PreviewList.ItemsSource = rows;

        int changed = rows.Count(r => r.Changed);
        int problems = rows.Count(r => r.HasProblem);
        if (error != null)
            StatusText.Text = error;
        else if (problems > 0)
            StatusText.Text = $"{problems} problem{(problems == 1 ? "" : "s")} to fix before renaming";
        else
            StatusText.Text = changed == 0 ? "No names change yet" : $"{changed} of {rows.Count} items will be renamed";

        OkButton.IsEnabled = error == null && problems == 0 && changed > 0;
        OkText.Text = changed > 1 ? $"Rename {changed} items" : "Rename";
    }

    List<RenameRow> Compute(ref string? error)
    {
        int start = int.TryParse(StartBox.Text, out var s) ? s : 1;
        int step = int.TryParse(StepBox.Text, out var st) ? st : 1;
        int digits = int.TryParse(DigitsBox.Text, out var d) ? Math.Clamp(d, 1, 12) : 1;
        string pattern = PatternBox.Text;
        string find = FindBox.Text, replace = ReplaceBox.Text;
        bool matchCase = MatchCaseBox.IsChecked == true;

        Regex? regex = null;
        if (RegexBox.IsChecked == true && find.Length > 0)
        {
            try { regex = new Regex(find, matchCase ? RegexOptions.None : RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)); }
            catch (ArgumentException ex) { error = "Regular expression: " + ex.Message; }
        }

        var names = new List<string>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            string baseName = item.IsDirectory ? item.Name : Path.GetFileNameWithoutExtension(item.Name);
            string ext = item.IsDirectory ? "" : Path.GetExtension(item.Name).TrimStart('.');
            int counter = start + i * step;

            string name = TokenRegex.Replace(pattern, m => char.ToUpperInvariant(m.Groups[1].Value[0]) switch
            {
                'N' => baseName,
                'E' => ext,
                'C' => counter.ToString(CultureInfo.InvariantCulture)
                        .PadLeft(m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : digits, '0'),
                'D' => item.Modified.ToString("yyyy-MM-dd"),
                'T' => item.Modified.ToString("HHmmss"),
                'P' => Path.GetFileName(folder.TrimEnd('\\')),
                _ => m.Value,
            });

            if (find.Length > 0)
            {
                try
                {
                    name = regex != null ? regex.Replace(name, replace)
                         : error == null ? name.Replace(find, replace, matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                         : name;
                }
                catch (RegexMatchTimeoutException) { error = "Regular expression took too long"; }
            }

            name = (CaseBox.SelectedIndex switch
            {
                1 => name.ToLower(CultureInfo.CurrentCulture),
                2 => name.ToUpper(CultureInfo.CurrentCulture),
                3 => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(name.ToLower(CultureInfo.CurrentCulture)),
                _ => name,
            }).Trim();

            // "[N].[E]" on a file without extension leaves a trailing dot; Windows drops those anyway.
            name = name.TrimEnd('.', ' ');
            names.Add(name);
        }

        var counts = names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var result = new List<RenameRow>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            string n = names[i];
            string problem =
                n.Length == 0 ? "Empty name" :
                n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? "Invalid character" :
                counts[n] > 1 ? "Duplicate name" :
                otherNames.Contains(n) ? "Already exists" : "";
            result.Add(new RenameRow(items[i], n, problem));
        }
        return result;
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        var changes = rows.Where(r => r.Changed).ToList();
        // Two passes via temporary names, so swaps (a→b, b→a) and case-only renames work.
        var moved = new List<(string Temp, string Original, string Final)>();
        try
        {
            foreach (var r in changes)
            {
                var temp = Path.Combine(folder, $".bilbo-rename-{Guid.NewGuid():N}");
                Move(r.Item.FullPath, temp, r.Item.IsDirectory);
                moved.Add((temp, r.Item.FullPath, Path.Combine(folder, r.NewName)));
            }
            for (int i = 0; i < moved.Count; i++)
            {
                Move(moved[i].Temp, moved[i].Final, changes[i].Item.IsDirectory);
                moved[i] = (moved[i].Final, moved[i].Original, moved[i].Final); // done: nothing to roll back
            }
        }
        catch (Exception ex)
        {
            // Put anything still under a temporary name back where it was.
            for (int i = 0; i < moved.Count; i++)
            {
                if (moved[i].Temp == moved[i].Final) continue;
                try { Move(moved[i].Temp, moved[i].Original, changes[i].Item.IsDirectory); } catch { /* reported below */ }
            }
            MessageBox.Show(this, "Renaming stopped: " + ex.Message + "\n\nItems that weren't renamed were moved back to their original names where possible.",
                "Batch rename", MessageBoxButton.OK, MessageBoxImage.Warning);
            DialogResult = true; // some may have been renamed: refresh the panel
            return;
        }
        FirstNewName = changes.FirstOrDefault()?.NewName;
        DialogResult = true;
    }

    static void Move(string from, string to, bool isDirectory)
    {
        if (isDirectory) Directory.Move(from, to);
        else File.Move(from, to);
    }
}
