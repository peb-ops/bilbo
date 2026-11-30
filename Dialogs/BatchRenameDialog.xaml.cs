using System.Windows;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Dialogs;

/// <summary>
/// Ctrl+M: rename many items with a template ([N] name, [E] extension, [C] counter, [D] date, [T] time, [P] folder),
/// optional find/replace (plain or regex) and case change, with a live before → after preview.
/// The naming rules and the rename itself live in <see cref="BatchRename"/>.
/// </summary>
public partial class BatchRenameDialog : Window
{
    readonly IReadOnlyList<FileItem> items;
    HashSet<string> otherPaths = new();
    List<RenameRow> rows = new();
    bool ready;

    /// <summary>Name to put the cursor on after renaming.</summary>
    public string? FirstNewName { get; private set; }

    /// <summary>Where finished renames are recorded.</summary>
    public UndoHistory? Undo { get; init; }

    public BatchRenameDialog(IReadOnlyList<FileItem> items, string folder)
    {
        InitializeComponent();
        this.items = items;
        HeaderText.Text = items.Count == 1 ? $"Rename \"{items[0].Name}\"" : $"Rename {items.Count} items";
        int folders = items.Select(i => i.Folder).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        SubText.Text = folders > 1 ? $"in {folders:N0} folders below {folder} (each item stays in its folder)" : $"in {items[0].Folder}";
        OkButton.IsEnabled = false;
        StatusText.Text = "Checking existing names…";
        Loaded += async (_, _) =>
        {
            PatternBox.Focus();
            PatternBox.Select(0, 3);
            // Flat view selections can span very many folders.
            otherPaths = await Task.Run(() => BatchRename.OtherPaths(items));
            ready = true;
            Refresh();
        };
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

    RenameOptions ReadOptions() => new()
    {
        Pattern = PatternBox.Text,
        Start = int.TryParse(StartBox.Text, out var s) ? s : 1,
        Step = int.TryParse(StepBox.Text, out var st) ? st : 1,
        Digits = int.TryParse(DigitsBox.Text, out var d) ? d : 1,
        Find = FindBox.Text,
        Replace = ReplaceBox.Text,
        UseRegex = RegexBox.IsChecked == true,
        MatchCase = MatchCaseBox.IsChecked == true,
        Case = (RenameCase)Math.Max(0, CaseBox.SelectedIndex),
    };

    void Refresh()
    {
        if (!ready) return;
        rows = BatchRename.Compute(items, ReadOptions(), otherPaths, out var error);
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

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            BatchRename.Apply(rows, Undo);
            FirstNewName = rows.FirstOrDefault(r => r.Changed)?.NewName;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Renaming stopped: " + ex.Message + "\n\nItems that weren't renamed were moved back to their original names where possible.",
                "Batch rename", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        DialogResult = true; // refresh the panel either way: some items may have been renamed
    }
}
