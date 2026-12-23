# ICompare

A free, open-source file comparison tool for Windows, built to stay fast on very large files.

> **Status:** early development. Text comparison works; folder comparison, 3-way merge and the
> specialised viewers are planned.

## What works today

- Compare two text files side by side, with changed characters highlighted
- Files of 1 GB and more: only an index is kept in memory
- Copy differences to either side, one at a time or all at once, with undo and redo
- Ignore case, whitespace or line endings
- UTF-8, UTF-16, UTF-32 and Windows-1252, detected automatically and kept when saving
- Safe saving: files are swapped in only once fully written, and changes made by other programs are noticed
- Tabs, drag and drop, light and dark theme

Typing in the files is not supported yet.

| Key | Action |
| --- | --- |
| F7 / F8 | Previous / next difference |
| Alt+Left / Alt+Right | Copy difference to the left / right |
| Ctrl+S | Save changed files |
| Ctrl+Z / Ctrl+Y | Undo / redo |
| Ctrl+C | Copy selected lines |
| F5 | Compare again |
| Ctrl+T / Ctrl+W | New tab / close tab |

From the command line:

```
ICompare.exe left.txt right.txt
```

## Roadmap

1. Text comparison: typing in files, search, show only differences
2. Command line and Git difftool, Explorer context menu
3. Folder comparison and synchronisation
4. 3-way merge, usable as Git mergetool
5. Viewers for binary files, images and CSV/Excel tables
6. ZIP and 7z archives as folders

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
