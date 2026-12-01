# Bilbo

A dual-pane file manager for Windows 11, in the spirit of Total Commander / FreeCommander.

**[⬇ Download the latest Bilbo.exe](https://github.com/peb-ops/bilbo/releases/latest/download/Bilbo.exe)**
(Windows 11 x64, nothing to install) · [all releases](https://github.com/peb-ops/bilbo/releases)
WPF on .NET 10, Fluent theme (follows the Windows light/dark setting).

## Build & run

```powershell
dotnet run                     # debug run
dotnet build -c Release        # bin\Release\net10.0-windows\Bilbo.exe
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
dotnet test tests\Bilbo.Tests    # xUnit: file ops on temp folders, batch rename, compare, filter, watcher updates
```

`Bilbo.exe "D:\some\folder"` opens that folder in the active panel.

## Download

[Releases](https://github.com/peb-ops/bilbo/releases) have a single self-contained `Bilbo.exe` (Windows 11 x64,
nothing to install). Every push is built and tested by GitHub Actions (`.github/workflows/build.yml`); pushing a
version tag such as `v1.2.0` also publishes the exe and creates the release.

## Features

- Two panels with always-visible tabs (accent bar marks the active panel's tab), clickable breadcrumb path bar (click empty space / Ctrl+L to type), back/forward/up, recent folders (right-click Back)
- Right-click a tab: add to (or remove from) favorites, new tab here, open in a new tab in the other panel, copy path, open in File Explorer, close this / other tabs / tabs to the right, reopen closed tab
- **Reopen closed tab** (Ctrl+Shift+T): each panel's last 10 closed tabs come back where they were, with history, filter and sort (until Bilbo closes)
- **Undo** (Ctrl+Z in a panel, Files menu): the last 20 renames, batch renames and moves made in Bilbo (F6, cut & paste, drops into a panel), until it closes. All items are checked first; if one is missing, was swapped for another item, or its old name is taken, nothing changes. Never overwrites. Asks before undoing batches and moves, and before any undo if you deleted, copied or created something since that change (Ctrl+Z can't undo those). Not covered: copies, deletions, new files and folders, changes made by Explorer or its menu, and moves that replaced or merged something (older changes then stay as they are)
- Sidebar (Ctrl+B): favorites organized in folders (nested, collapsible, drag & drop to reorder/move, drop a folder to add; right-click to rename/move/remove), drives with usage bars
- Sortable columns (Name / Type / Size / Modified) with friendly dates ("Today 16:19"); Type hides when a panel is narrow
- Cursor vs. selection are distinct: cursor = outlined row, selected = check mark + tint; status line leads with the selection ("2 selected · 86.9 MB")
- Action bar says what and where: "Copy 2 items to Downloads (F5)"
- Copy/move dialog lists the items, validates the destination (free space, new folder, rename) and offers Ask / Replace / Skip / Keep both
- Search box (Ctrl+K): a path jumps there. Anything else shows **instant results from all local NTFS drives** as you type (Up/Down, Enter go to, Ctrl+Enter open, Shift+Enter searches below the active folder instead). Terms are AND-ed; `*`/`?` are wildcards. Turn it on from the search popup or Settings
- Instant search runs a small **elevated helper** (`Bilbo.exe --indexer`, one UAC prompt per session) that reads the NTFS file table (MFT) and follows the change journal. Bilbo itself stays unelevated (drag & drop and shell menus keep working); they talk over a current-user-only pipe and each checks the other's process id. The helper only reads and exits when Bilbo closes. Like Everything, it lists names from all folders on the drive
- **Flat view** (Ctrl+Shift+B): all files below the current folder in one list with a Folder column; sort/filter/copy/delete work as usual. Snapshot (F5/Ctrl+R rescans), up to 200,000 files, Esc stops a long scan and keeps what was found, Shift+Enter jumps to a file's own folder. Leaving the folder ends it
- **Space map** (Ctrl+Shift+S): folder sizes are calculated automatically, then folders and files are sorted biggest first with a share bar and percentage; Enter drills down (the map stays on for the tab), Backspace goes up
- **Synchronized panels** (Ctrl+Y or the sync button): both panels follow each other into and out of matching subfolders. If the other side has no matching folder it stays put and the button shows "No match" until both line up again. Switching tabs, swap and "same folder" re-pair the panels
- Light / dark / follow-Windows theme with the Windows accent color; compact rows option
- Preview pane (Ctrl+Q): replaces the inactive panel and follows the cursor — images, text (first 64 KB), folder contents, details
- Compare folders (Shift+F2): selects files missing on the other side or newer there; F5 then copies exactly those
- Batch rename (Ctrl+M): template `[N]` name, `[E]` extension, `[C]`/`[C:3]` counter, `[D]` date, `[T]` time, `[P]` folder, plus find/replace (regex optional) and case, with live preview and conflict checks. In flat view every file stays in its own folder
- App icon generated by `tools\make-icon.ps1` → `Assets\Bilbo.ico`
- Quick filter per tab: text or wildcards (`*.jpg;*.png`)
- Type-ahead jump, Insert to mark, Space to calculate folder size (up to 4 folders in parallel, live running total, Esc stops)
- File operations through the Windows shell (`IFileOperation`): Windows 11 progress/conflict dialogs, Recycle Bin, undo, UAC prompts. Like Explorer, it can't copy paths longer than 260 characters
- Real Explorer right-click menu (Open with, Send to, 7-Zip, …; Shift for extended verbs)
- Drag & drop between panels and to/from Explorer; Explorer-compatible Ctrl+C / Ctrl+X / Ctrl+V
- Auto-refresh via FileSystemWatcher: only changed rows are updated (selection and cursor survive); full reload on overflow or large bursts. Slow folders show a loading bar
- F3 viewer (text with encoding detection, hex for binaries, images), F4 external editor
- Alt+F7 Find Files (name patterns, optional containing text, subfolders)
- Favorites, command line (`cd` navigates, anything else runs via `cmd /k`), F9 terminal (Windows Terminal if installed)
- **Shortcuts & features guide** (F1, Help menu, or the button at the bottom of the sidebar): a card over the dimmed window listing every feature and key in groups, with a filter box; Esc or a click outside closes it. Opens once by itself on first launch
- **Performance window** (Ctrl+Shift+F12, Help menu): live CPU, memory, managed heap, GC and threads for Bilbo and the search helper (which reports its own index size per drive and journal activity over the pipe); UI input delay with hitches over 100 ms; count / last / median / p95 / worst of folder loads, flat scans, folder sizes, instant searches, index builds and journal checks. Samples once a second only while open; "Copy report" puts a text snapshot on the clipboard. The timings are also published as the .NET meter `Bilbo`: `dotnet-counters monitor -n Bilbo --counters Bilbo,System.Runtime`
- Settings persisted to `%APPDATA%\Bilbo\settings.json` (window, tabs, sort, favorites, editor, hidden files). Tabs, folders and sort are also saved about 2 seconds after they change, by the first Bilbo window only; every window saves when it closes, and the last one to save wins

## Keyboard

| Key | Action | Key | Action |
|---|---|---|---|
| Tab | Switch panel | Enter | Open |
| Backspace / Alt+Up | Parent folder | Alt+Left/Right | Back / Forward |
| F2 | Rename | F3 | View |
| F4 / Shift+F4 | Edit / New file | F5 / F6 | Copy / Move |
| F7 | New folder | F8 / Del | Recycle Bin |
| Shift+Del | Delete permanently | Alt+Enter | Properties |
| Ctrl+T / Ctrl+W | New / close tab | Ctrl+Tab | Next tab |
| Ctrl+F | Filter | Ctrl+L | Edit path |
| Ctrl+H | Hidden files | Ctrl+R | Refresh |
| Ctrl+Z | Undo rename / move | Ctrl+Shift+T | Reopen closed tab |
| Ctrl+D | Add favorite | Ctrl+U | Swap panels |
| Ctrl+E | Same folder in other panel | Alt+F7 | Find files |
| Alt+F1 / Alt+F2 | Drive list left / right | F9 | Terminal here |
| Insert | Mark + move down | Space | Folder size |
| Ctrl+Shift+C | Copy full path | F1 | Shortcuts & features guide |
| Ctrl+K | Search / go to path | Ctrl+B | Sidebar |
| Ctrl+Q | Preview pane | Shift+F2 | Compare folders |
| Ctrl+M | Batch rename | Ctrl+Y | Synchronize panels |
| Ctrl+Shift+B | Flat view | Ctrl+Shift+S | Space map |
| Ctrl+Shift+F12 | Performance window | | |

## Layout

```
Models/    FileItem, PanelTab (listing/sort/filter/history, incremental updates, flat view, space map), FileComparer,
           NameFilter, FolderCompare, PanelSync, FavoriteNode, AppSettings
Services/  ShellOps (IFileOperation, conflicts, clipboard), ShellContextMenu (IContextMenu), ShellIcons (icons + type names),
           BatchRename, ThemeService (palette + accent, BilboXxx brushes), SettingsStore, Util,
           FileIndex (instant-search index), NtfsVolume (MFT + USN journal), IndexerHost (elevated helper), InstantSearch (client),
           Perf (operation timings, process snapshots, UI delay probe, helper stats)
Controls/  FilePanel (tabs, breadcrumb, filter, grid, status, drag/drop, watcher), PlacesRail (sidebar), PreviewPane, GuideOverlay (F1)
Dialogs/   TransferDialog (F5/F6), BatchRenameDialog, InputDialog, ViewerWindow, FindFilesWindow, PerfWindow
Assets/    Bilbo.ico (generated)      tools/  make-icon.ps1      tests/  Bilbo.Tests (xUnit)
MainWindow  menu, panels, command line, F-key bar, command dispatch
```
