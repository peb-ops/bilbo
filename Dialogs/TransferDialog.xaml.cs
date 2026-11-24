using System.IO;
using System.Windows;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Dialogs;

/// <summary>F5 / F6: shows what is copied or moved, where to, and what to do with name conflicts.</summary>
public partial class TransferDialog : Window
{
    const int MaxListed = 5;

    readonly bool move;
    readonly IReadOnlyList<FileItem> items;
    readonly string sourceDir;
    readonly string otherPanelDir;

    /// <summary>The destination exactly as typed (resolved by the caller).</summary>
    public string Destination { get; private set; } = "";
    public ConflictMode Conflict { get; private set; }

    public TransferDialog(bool move, IReadOnlyList<FileItem> items, string sourceDir, string otherPanelDir, ConflictMode mode)
    {
        InitializeComponent();
        this.move = move;
        this.items = items;
        this.sourceDir = sourceDir;
        this.otherPanelDir = otherPanelDir;

        string verb = move ? "Move" : "Copy";
        string what = items.Count == 1 ? $"\"{items[0].Name}\"" : $"{items.Count} items";
        Title = verb;
        HeaderText.Text = $"{verb} {what}";
        OkText.Text = items.Count == 1 ? verb : $"{verb} {items.Count} items";

        long bytes = items.Where(i => !i.IsDirectory).Sum(i => i.Size);
        int folders = items.Count(i => i.IsDirectory);
        string amount = folders == 0 ? Format.Size(bytes)
            : bytes == 0 ? (folders == 1 ? "1 folder" : $"{folders} folders")
            : $"{Format.Size(bytes)} + {(folders == 1 ? "1 folder" : $"{folders} folders")}";
        SubText.Text = $"{amount} from {sourceDir}";

        ItemsList.ItemsSource = items.Take(MaxListed).ToList();
        if (items.Count > MaxListed)
        {
            MoreText.Text = $"and {items.Count - MaxListed} more";
            MoreText.Visibility = Visibility.Visible;
        }

        (mode switch
        {
            ConflictMode.Replace => ReplaceRadio,
            ConflictMode.Skip => SkipRadio,
            ConflictMode.KeepBoth => KeepBothRadio,
            _ => AskRadio,
        }).IsChecked = true;

        TargetBox.Text = PathUtil.WithSeparator(otherPanelDir);
        TargetBox.TextChanged += (_, _) => Validate();
        Validate();
        Loaded += (_, _) => { TargetBox.Focus(); TargetBox.SelectAll(); };
    }

    void Validate()
    {
        string pastVerb = move ? "moved" : "copied";
        string raw = TargetBox.Text.Trim().Trim('"');
        if (raw.Length == 0) { SetStatus("Enter a destination folder", false); return; }
        try
        {
            var d = Environment.ExpandEnvironmentVariables(raw);
            if (!Path.IsPathRooted(d)) d = Path.Combine(sourceDir, d);
            bool folderIntent = d.EndsWith('\\') || d.EndsWith('/');
            d = Path.GetFullPath(d);

            if (Directory.Exists(d))
            {
                if (PathUtil.Same(d, sourceDir))
                    SetStatus(move ? "This is the folder the items are already in" : "Same folder · copies get a new name", !move);
                else
                    SetStatus("Existing folder" + (PathUtil.Same(d, otherPanelDir) ? " · the other panel" : "") + FreeSpace(d), true);
            }
            else if (!folderIntent && items.Count == 1 && Directory.Exists(Path.GetDirectoryName(d)))
                SetStatus($"Will be {pastVerb} under the new name \"{Path.GetFileName(d)}\"", true);
            else if (PathUtil.ExistingAncestor(d) != null)
                SetStatus("New folder will be created", true);
            else
                SetStatus("This location doesn't exist", false);
        }
        catch
        {
            SetStatus("Not a valid path", false);
        }
    }

    static string FreeSpace(string dir)
    {
        try
        {
            var root = Path.GetPathRoot(dir);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return "";
            var drive = new DriveInfo(root);
            return drive.IsReady ? $" · {Format.Size(drive.AvailableFreeSpace)} free" : "";
        }
        catch { return ""; }
    }

    void SetStatus(string text, bool ok)
    {
        TargetStatus.Text = text;
        StatusGlyph.Text = ok ? "" : "";
        OkButton.IsEnabled = ok;
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            InitialDirectory = PathUtil.ExistingAncestor(TargetBox.Text.Trim().Trim('"')) ?? otherPanelDir,
        };
        if (dialog.ShowDialog(this) == true) TargetBox.Text = PathUtil.WithSeparator(dialog.FolderName);
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        Destination = TargetBox.Text;
        Conflict = ReplaceRadio.IsChecked == true ? ConflictMode.Replace
                 : SkipRadio.IsChecked == true ? ConflictMode.Skip
                 : KeepBothRadio.IsChecked == true ? ConflictMode.KeepBoth
                 : ConflictMode.Ask;
        DialogResult = true;
    }
}
