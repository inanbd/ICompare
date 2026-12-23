# ICompare

A free, open-source file comparison tool for Windows, built to stay fast on very large files.

> **Status:** early development. Text comparison works; folder comparison, 3-way merge and the
> specialised viewers are planned.

## What works today

- Compare two text files side by side, with changed characters highlighted
- Files of 1 GB and more: only an index is kept in memory
- Type in both files (up to 100 MB each); the differences update with every key
- Copy differences to either side, one at a time or all at once, with undo and redo
- Search both files at once, with whole words and regular expressions
- Show only the differences, with a few equal lines around each
- Ignore case, whitespace or line endings
- UTF-8, UTF-16, UTF-32 and Windows-1252, detected automatically and kept when saving
- Safe saving: files are swapped in only once fully written, and changes made by other programs are noticed
- Tabs, drag and drop, light and dark theme

| Key | Action |
| --- | --- |
| F7 / F8 | Previous / next difference |
| Alt+Left / Alt+Right | Copy difference to the left / right |
| Ctrl+S | Save changed files |
| Ctrl+Z / Ctrl+Y | Undo / redo |
| Ctrl+X / Ctrl+C / Ctrl+V | Cut, copy, paste (the whole line if nothing is selected) |
| Ctrl+F | Find |
| F3 / Shift+F3 | Next / previous match |
| Shift+Tab | Leave the text, for using the app without a mouse |
| F5 | Compare again |
| Ctrl+T / Ctrl+W | New tab / close tab |

From the command line:

```
ICompare.exe left.txt right.txt
```

## Roadmap

1. Command line and Git difftool, Explorer context menu
2. Folder comparison and synchronisation
3. 3-way merge, usable as Git mergetool
4. Viewers for binary files, images and CSV/Excel tables
5. ZIP and 7z archives as folders

## Building

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```
dotnet build
dotnet run --project src/ICompare.App
dotnet test
```

The app runs only on Windows. On Linux and macOS everything still compiles, and the engine can be
tested with `dotnet test tests/ICompare.Core.Tests`.

| Project | Purpose |
| --- | --- |
| `src/ICompare.Core` | Comparison engine, without any user interface |
| `src/ICompare.App` | WPF application |
| `tests/` | Tests for both |
| `tools/ICompare.Bench` | Times comparisons of large generated files |

## Licence

[MIT](LICENSE)
