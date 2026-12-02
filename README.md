# Bilbo

A fast, two-panel file manager for Windows 11. See two folders side by side, copy and move between them with one
key, and keep your favorite places one click away.

**[⬇ Download the latest Bilbo.exe](https://github.com/peb-ops/bilbo/releases/latest/download/Bilbo.exe)**
· Windows 11 (64-bit) · nothing to install, just run it · [all versions](https://github.com/peb-ops/bilbo/releases)

![Bilbo with two folders side by side](docs/screenshots/bilbo-light.png)

## Why Bilbo

- **Two folders at once.** The folder on the left and the folder on the right are always in view, so copying or
  moving files is one key: select, press F5 (copy) or F6 (move), done.
- **Everything you can do is on screen.** The strip at the bottom shows each action with its key. Actions that need
  a selection stay faded until you select something, and Copy tells you where the files will go.
- **Your places on the left.** Favorites sit at the top of the sidebar, and the folder tree below follows wherever
  you are. Drag files onto any folder in the tree to copy or move them there.
- **Tabs in each panel**, like a web browser. Drag them to reorder, or onto the other panel. Lock a tab (right-click)
  to keep it on its folder. Closed one by mistake? Ctrl+Shift+T brings it back.
- **Undo** renames and moves with Ctrl+Z.
- **Themes** to suit your eyes: Light and Dark (the same colors as VS Code), plus Linen, Evergreen, Harbor, Sandstone
  and Lavender. Pick one under View → Theme.

![Bilbo in the Dark theme](docs/screenshots/bilbo-dark.png)

## More handy things

- **Instant search** (Ctrl+K) finds files on all your drives as you type, and lists your recent folders.
- **Select by pattern**: Num + selects matching files (`*.jpg;*.png`), Num − unselects, Num * inverts.
- **Checksums** (Ctrl+Shift+H): SHA-256, SHA-1 and MD5; paste a hash to compare, or check a `.sha256` / `.md5` list.
- **Each folder keeps its own sort**, so Downloads can stay newest-first while everything else is by name.
- **Copies and moves queue up** and run one after another; a notification tells you when a long one finishes.
- **Preview pane** (Ctrl+Q) shows pictures, text and file details without opening anything.
- **Open several files at once**: select them and press Enter.
- **Folder links** (Ctrl+Shift+L): make a folder appear in a second place without copying it.
- **Rename many files at once** (Ctrl+M), with a live preview before anything changes.
- **Compare two folders** (Shift+F2) and copy only what's missing or newer.
- **Space map** (Ctrl+Shift+S) shows which folders take up the most room.
- The usual Windows right-click menu, drag and drop with Explorer, and Ctrl+C / Ctrl+V all work as you'd expect.

| Linen | Lavender |
|---|---|
| ![Linen theme](docs/screenshots/bilbo-linen.png) | ![Lavender theme](docs/screenshots/bilbo-lavender.png) |

## Getting started

1. [Download Bilbo.exe](https://github.com/peb-ops/bilbo/releases/latest/download/Bilbo.exe) and run it.
   Windows may say it "protected your PC" because the app is new: click **More info**, then **Run anyway**.
2. Press **F1** at any time to see every feature and shortcut, with a search box.

### The keys you'll use most

| Key | What it does | Key | What it does |
|---|---|---|---|
| Tab | Switch between left and right | Enter | Open |
| Backspace | Go up one folder | F2 | Rename |
| F3 | View a file | F4 | Edit a file |
| F5 | Copy to the other side | F6 | Move to the other side |
| F7 | New folder | F8 / Del | Move to the Recycle Bin |
| Insert | Select and go to the next | Ctrl+Z | Undo |
| Ctrl+T | New tab | Ctrl+W | Close tab |
| Ctrl+K | Search | Ctrl+D | Add to favorites |

## For developers

Bilbo is a WPF app on .NET 10. Run it with `dotnet run`, test it with `dotnet test tests\Bilbo.Tests`.
