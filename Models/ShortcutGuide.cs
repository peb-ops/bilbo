namespace Bilbo.Models;

public enum GuideLevel { Basic, Advanced }

public sealed record Shortcut(string Label, string Keys, string Tip);

public sealed record ShortcutGroup(string Name, string Glyph, GuideLevel Level, IReadOnlyList<Shortcut> Items)
{
    public bool IsAdvanced => Level == GuideLevel.Advanced;
}

/// <summary>
/// Every feature and shortcut shown in the guide (F1), split into everyday basics and advanced features.
/// Maintained by hand: keep it in sync with MainWindow's key map and FilePanel's grid keys.
/// </summary>
public static class ShortcutGuide
{
    public static readonly IReadOnlyList<ShortcutGroup> Groups =
    [
        // ---- Basics: what a new user needs every day ----
        new("Navigate", "", GuideLevel.Basic, [
            new("Open", "Enter", "Open a folder or file; with several files selected, opens them all (double-click works too)"),
            new("Parent folder", "Backspace", "Go up one folder (also Alt+Up)"),
            new("Back / Forward", "Alt+← / →", "Folder history of this tab; mouse side buttons too"),
            new("Switch panel", "Tab", "Move between the left and right panel"),
            new("Filter", "Ctrl+F", "Show only matching names: text, or *.jpg;*.png"),
            new("Jump to name", "a–z", "Type the first letters of a name"),
        ]),
        new("Files", "", GuideLevel.Basic, [
            new("Rename", "F2", "Rename the item under the cursor"),
            new("View / Edit", "F3 / F4", "Built-in viewer / your editor (Settings → Set editor)"),
            new("Copy / Move", "F5 / F6", "To the other panel, with Ask / Replace / Skip / Keep both; they run one after another"),
            new("Create link", "Ctrl+Shift+L", "In the other panel: junction for local folders, symbolic link otherwise"),
            new("Undo", "Ctrl+Z", "Takes back renames, moves and links made in Bilbo; never overwrites"),
            new("New folder", "F7", "Use \\ to create nested folders"),
            new("New file", "Shift+F4", "Create a file and open it in the editor"),
            new("Recycle Bin", "F8 / Del", "Move to the Recycle Bin (Ctrl+Z in Explorer undoes)"),
            new("Clipboard", "Ctrl+C / X / V", "Works with Explorer"),
            new("Select", "Ctrl+click", "Shift+click selects a range, Ctrl+A everything"),
            new("Select by pattern", "Num + / Num −", "Select or unselect matching files, e.g. *.jpg;*.png (end with \\ for folders)"),
        ]),
        new("View & tabs", "", GuideLevel.Basic, [
            new("Refresh", "Ctrl+R", "Re-read the folder"),
            new("Hidden files", "Ctrl+H", "Show or hide hidden and system files"),
            new("Preview pane", "Ctrl+Q", "Replaces the other panel and follows the cursor"),
            new("Sidebar", "Ctrl+B", "Show or hide favorites and drives"),
            new("Folder tree", "Sidebar", "Open a drive's ▸ to browse its folders; click opens, drop copies or moves there"),
            new("New / close tab", "Ctrl+T / W", "Middle-click a tab to close it, right-click for more"),
            new("Reopen closed tab", "Ctrl+Shift+T", "This panel's last 10, with their history, filter and sort"),
            new("Move a tab", "Drag", "Drag a tab to reorder it, or onto the other panel's tabs to move it there"),
            new("Lock a tab", "Right-click tab", "Can't be closed; other folders open in a new tab next to it"),
            new("Sort", "Click a column", "Each folder remembers its own sort; the others sort by name"),
            new("Next / previous tab", "Ctrl+Tab", "Add Shift for the previous tab"),
        ]),
        new("Search & help", "", GuideLevel.Basic, [
            new("Search / go to", "Ctrl+K", "Your recent folders, instant results from all drives as you type, or a path"),
            new("Search results", "Enter", "Go to it; Ctrl+Enter opens it; Shift+Enter searches this folder"),
            new("This guide", "F1", "Shortcuts & features"),
        ]),

        // ---- Advanced: power features and less common keys ----
        new("Power views", "", GuideLevel.Advanced, [
            new("Flat view", "Ctrl+Shift+B", "All files in all subfolders in one list; Shift+Enter goes to a file's folder"),
            new("Space map", "Ctrl+Shift+S", "What uses the space: biggest first, with share bars"),
            new("Folder size", "Space", "Size of the folder under the cursor (live total)"),
            new("All folder sizes", "Alt+Shift+Enter", "Up to 4 folders at a time"),
            new("Stop", "Esc", "Stops size calculations and flat-view scans"),
        ]),
        new("Two panels", "", GuideLevel.Advanced, [
            new("Sync panels", "Ctrl+Y", "Both panels follow each other into matching subfolders"),
            new("Compare folders", "Shift+F2", "Selects missing or newer files; F5 then copies them"),
            new("Swap panels", "Ctrl+U", "Exchange the left and right folders"),
            new("Same folder", "Ctrl+E", "Open this folder in the other panel too"),
        ]),
        new("File power tools", "", GuideLevel.Advanced, [
            new("Batch rename", "Ctrl+M", "Template, counters, find/replace and case, with preview"),
            new("Mark and move down", "Insert", "Toggle the cursor row, then go to the next one"),
            new("Delete permanently", "Shift+Del", "Skip the Recycle Bin"),
            new("Copy full path", "Ctrl+Shift+C", "Paths of the selection as text"),
            new("Invert selection", "Num *", "Select what isn't selected, and unselect what is"),
            new("Checksums", "Ctrl+Shift+H", "SHA-256, SHA-1 and MD5; paste a hash or select a .sha256 / .md5 list to check"),
            new("Properties", "Alt+Enter", "The Windows properties dialog"),
            new("Context menu", "Menu key", "The Explorer right-click menu; Shift for extended verbs"),
        ]),
        new("Getting around faster", "", GuideLevel.Advanced, [
            new("Type a path", "Ctrl+L", "Edit the path bar, or click empty space in it"),
            new("Drive list", "Alt+F1 / F2", "Pick a drive for the left / right panel"),
            new("Add favorite", "Ctrl+D", "Favorites can be organized in folders by drag and drop"),
        ]),
        new("Tools", "", GuideLevel.Advanced, [
            new("Find files", "Alt+F7", "Below a folder, by name patterns and content"),
            new("Terminal here", "F9", "Windows Terminal if installed, else cmd"),
            new("Git pane", "Ctrl+G", "Turn on in Settings › Git features: status, commit, pull, push, clone, and your own git buttons"),
            new("Command line", "cd path", "Bottom box: cd navigates, anything else runs in cmd"),
            new("Performance", "Ctrl+Shift+F12", "Live CPU, memory, UI delay and operation timings"),
        ]),
    ];

    /// <summary>The groups of one level, unfiltered.</summary>
    public static List<ShortcutGroup> ForLevel(GuideLevel level) => Groups.Where(g => g.Level == level).ToList();

    /// <summary>
    /// Groups (of both levels) with only the rows matching all words of <paramref name="query"/>
    /// (label, keys, description or group name). An empty query returns everything.
    /// </summary>
    public static List<ShortcutGroup> Filter(string? query)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return Groups.ToList();
        var result = new List<ShortcutGroup>();
        foreach (var g in Groups)
        {
            var rows = g.Items.Where(s => words.All(w =>
                s.Label.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                s.Keys.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                s.Tip.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                g.Name.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
            if (rows.Count > 0) result.Add(g with { Items = rows });
        }
        return result;
    }
}
