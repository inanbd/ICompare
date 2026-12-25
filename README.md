# ICompare

A free, open-source file comparison tool for Windows, built to stay fast on very large files.

> **Status:** early development. Comparing text, documents, tables, pictures, binary files, folders and archives works,
> also on servers, and so does 3-way merge.

## Download

Take one of the two files from the [latest release](https://github.com/inanbd/ICompare/releases/latest). Both are for
64-bit Windows 10 and 11, and need nothing else.

- **`ICompare-setup.exe`** installs it, for you only or for all users of the computer. The installer asks which.
- **`ICompare-portable.exe`** is the whole program in a single file. Save it wherever you like and start it.

The files are not signed, so Windows warns when you start them for the first time: choose *More info* and then
*Run anyway*.

Once a day, ICompare asks GitHub whether there is a new version, and tells you what is new. Nothing is downloaded or
changed before you click *Update*; then it replaces itself and starts again. Saved and recent
comparisons, settings and the undo history stay as they are. You can turn this off in the settings.

## What works today

### Start page

- Your last comparisons on the left, sorted by day, with a search; open them again, or change the paths first
- Comparisons that you need again and again above them: the star at the top of the window saves the current one with a
  name, its paths and its options, like filters or what to ignore. It stays that way until you save it again
- Everything that can be compared in the middle, to start with one click

### Text files

- Compare two text files side by side, with changed characters highlighted
- Files of 1 GB and more: only an index is kept in memory
- Code in colour for about 40 languages, also in files of any size; the settings have a tab to turn it off
- Type in both files (up to 100 MB each); the differences update with every key
- Copy differences to either side, one at a time or all at once, with undo and redo
- Search both files at once, with whole words and regular expressions, and go to any line
- Find and replace, one match at a time or all at once with a single undo; regular expressions can use parts of the match (`$1`)
- Show only the differences, with a few equal lines around each
- Ignore case, whitespace or line endings
- Ignore unimportant differences: comments in code, blank lines, and whatever your own regular expressions find. They stay
  visible in a pale blue, but they are not counted, and you do not stop at them. Code that somebody commented out still counts
- Tidy up JSON, XML, CSS and HTML before comparing: two files with the same content but another layout, such as one that was
  minified, then show only what is really different. The order of names can be ignored too. The files stay as they are,
  and files of up to 100 MB take a few seconds
- Find errors in JSON, XML, CSS, JavaScript and HTML files: broken places are underlined in red while you type, and a bar
  above the text says what is wrong and leads from one to the next. The settings can turn it off
- UTF-8, UTF-16, UTF-32 and Windows-1252, detected automatically and kept when saving
- Safe saving: files are swapped in only once fully written, and changes made by other programs are noticed

### Word and PDF files

- Compare the text of Word (`.docx`, `.docm`, `.doc`) and PDF files paragraph by paragraph, also one of each kind, or one
  of them with a text file
- Lines and pages that end somewhere else are no differences, not even between a Word file and the PDF made from it
- Changed words are highlighted, and long paragraphs take up as many rows as they need
- Tables, lists, footnotes and text boxes are read too, and headers and footers once instead of on every page
- Numbers of lists are left out for two Word files, because one more item would change all that follow. They are an option
- Tracked changes count as accepted, and hidden text and comments are left out
- Search both files, show only the differences, and copy text. A PDF file with 600 pages is read in about three seconds

Documents are only shown, and only their text is compared, not fonts, colours or pictures. If the text is the same but the
files are not, ICompare says so. Scanned PDF files have no text to compare; if only some pages are scanned, it says how
many. Files that are protected with a password cannot be read, and neither can the numbers of lists in `.doc` files.
A PDF file does not know its paragraphs, so unusual layouts can be put together in the wrong way.

### Tables

- Compare CSV and Excel files (`.xlsx`, `.xlsm`, `.xlsb`, `.xls`) cell by cell, also one of each kind
- Rows with new values are recognised and stay next to each other, with only the changed cells highlighted
- Rows in another order are no problem: choose the column that identifies them, or several with a right-click
- Columns are matched by their names, so they can be at another place, or exist on one side only
- Ignore a column, upper and lower case, or how numbers are written (1.5 and 1.50)
- Separators, encodings and quoted cells with line breaks are detected, and Excel files let you choose the sheets
- Search both tables, show only the differences, and copy a cell or a row
- Two CSV files of 300 MB with five million rows each are compared in two to four seconds

Tables are only shown. To edit a CSV file, switch to *Text* in the toolbar. In Excel files only values are compared, not
formulas or colours.

### Binary files

- See the bytes of two files side by side, as numbers and as characters. This is how all files open that nothing else
  can show, and a list in the toolbar switches to it for any file
- Inserted and deleted bytes are recognised, so everything after them is still next to its counterpart
- Two files of 1 GB are compared in one to five seconds on a fast disk
- Search both files for bytes (`4D 5A 90`) or text, or go to an offset
- Show only the differences, and copy bytes as numbers or as text

Binary files are only shown. They cannot be edited here.

### Pictures

- See two pictures side by side with the differences painted over them, on top of each other with a slider between
  them, or only what differs
- Zoom and move both at once: turn the mouse wheel, drag, or double-click to switch between all and actual size
- Go from one changed area to the next, however small, and read the colours of both pictures under the mouse
- Set a tolerance to ignore small differences, such as those that saving as JPEG makes
- Know if the files differ although the pictures look the same
- PNG, JPEG, GIF (first picture), BMP, TIFF (all pages) and icons, plus WebP, HEIF and AVIF if Windows has the extension
  for them. Colour profiles are ignored, and colours are compared with 8 bits per channel

### Folders

- Compare two folder trees side by side; 100,000 files on each side are listed in well under a second on a fast disk
- Compare by size and date, or by contents, which are read in the background
- Compare the contents of selected files byte by byte, by their checksum, or as text without looking at line endings.
  JSON, XML, CSS and HTML files can be tidied up first, so that another layout is no difference
- Show everything, only the differences or only what is the same, or for example just what is newer on the left
- See the size of whole folders, which is that of all files in them. Every second row is shaded a little, so that the
  eye finds the size and date that belong to a name
- See the version of programs and libraries, with the higher one of both sides in bold. The small button between the
  headings, or a right click on them, adds and removes columns: extension, size, modified, created, attributes, version,
  product version, description and company. Your choice stays for all folders. Versions are read from files on this
  computer and on Windows shares, but not on servers and in archives, where every file would have to be downloaded or unpacked
- Sort by any column with a click on its heading; another click turns the order around
- Select on one side at a time, and right-click for everything that can be done with it: copy, move, rename, delete,
  change dates and attributes, open with another view or program, show in Explorer, and Explorer's own menu
- *Check for errors* in the same menu finds all broken JSON, XML, CSS, JavaScript and HTML files in the selection, also
  in archives and on servers, and leads to the line with the error
- Compare any two items with each other, or tell ICompare that two files with different names belong together
- Copy or delete selected items, bring one or both sides up to date, or mirror one side to the other
- Leave out files and folders by name: `*.cs;*.xaml` compares only these, `-bin;-*.tmp` leaves these out
- Compare only files of some sizes, or for example only what was changed in the last seven days or between two days. The
  funnel in the toolbar opens these filters. A file on both sides is compared if one of the two fits
- Open a pair of files, or a file that has no partner, in its own tab; the folder tab notices when you have edited it

Nothing on disk is changed without a preview of every step. Each file is checked again right before it is
replaced or deleted, and left alone if it changed after the comparison. Deleted files go to the Recycle Bin.
The old versions of replaced files, and of files that are deleted where there is no Recycle Bin, are kept for seven
days, so that this can be undone. Links are compared by their target and never followed.

Ctrl+Z takes back the last action in the two folders: copying, moving, deleting, synchronising, renaming, new folders,
dates and attributes. The small arrow next to the undo button lists everything that was done in the last seven days, in
all folders, and any of it can be undone, also after ICompare was closed. Ctrl+Y does again what was undone, and so does
Redo in the list. Files that were changed since then are left alone and reported. Links that were deleted cannot be restored, and neither can files once the Recycle Bin is empty.

### ZIP and 7z archives

- Archives open like folders: compare one with a folder, for example a backup, or with another archive of any kind
- Archives store a checksum of every file, so ICompare often knows what is the same without unpacking anything. Choose
  *Contents of all files* to read everything, which also finds damaged files
- Open the files inside as text, documents, tables, pictures or bytes, and archives inside archives as well
- Copy files and folders out of an archive, or bring a folder up to date with it, with the same preview as always
- All common ways to pack, including LZMA, PPMd, Zstandard, ZIP files over 4 GB and solid 7z archives. Files with other
  names than `.zip` and `.7z` work too, such as `.jar`, `.nupkg` or self-extracting ZIP archives

Archives are only read. ICompare never changes them, and does not open files that are protected with a password; if the
names are readable, it still compares their checksums where the archive has them. Names that Windows does not allow, or
that lead out of the folder, are never written to disk. To compare the bytes of two archives, choose *Hex* in the toolbar.

### Snapshots of folders

- The camera button next to a path writes down how a folder looks now: the names, sizes and dates of everything in it, and
  a fingerprint (SHA-256) of every file. The files themselves are not in it, so it stays small
- Later, open the snapshot like an archive, or with a double click in Explorer if ICompare is in its menu. It is compared
  with the same folder, and you see what is new, gone or changed since then, also if a file has the same size and date
- Snapshots also work with archives and with folders on servers, and with each other
- A name filter limits a snapshot to some files. The comparison then leaves out everything else by itself

Nothing can be copied out of a snapshot, so it does not replace a backup.

### Servers and cloud storage

- SFTP, FTP, encrypted FTP (FTPS), WebDAV as in Nextcloud and many network drives, S3 storage from Amazon and all others
  that work the same way, and Windows shares (SMB)
- Compare folders on servers with each other or with folders on your computer, and copy, delete and synchronise in all
  directions
- Files and archives on servers open in every view. Text and merge results are saved back to the server
- The network button next to every path connects, shows what is there, and remembers the servers that you used. You can
  also type an address: `sftp://name@server/var/www`, `ftps://name@server`, `https://cloud/remote.php/webdav`,
  `s3://bucket/folder` or `\\server\share\folder`
- *Credentials* in the settings shows all your servers with user names, key files and passwords. You can add, test,
  change and remove them there
- Sign in to SFTP with a password, a key file, or a code from your phone if the server asks for one. Keys that OpenSSH
  uses by itself work without a question
- Many small files are read and copied at the same time, because every question to a server takes a while

Before the first connection to an SFTP server, ICompare shows its key, and it warns you if the key ever changes. Servers
that you know from OpenSSH are trusted already. In the same way it asks before it trusts a certificate that Windows does
not know. Passwords are kept only if you want it, in the Credential Manager of Windows, and never in settings, addresses
or messages. FTP, `http://` and `s3+http://` are not encrypted, and ICompare says so before you sign in.

The old version of a file stays in place until the new one has arrived completely. Servers have no Recycle Bin, so old
versions are downloaded before they are replaced or deleted, unless you turn that off in the preview. Servers do not tell
whether two files are the same, so *Contents of all files* has to download them. Some do not keep the date of a file
either; ICompare then remembers the date of everything that it has uploaded itself.

### 3-way merge

- Two versions of a file and the base they started from are shown next to each other, with the result below in the same rows
- Changes that fit together are merged at once; only real conflicts are left for you, the same ones that Git finds
- Take the left, base or right version of any change, or both one after the other, or type in the result
- Red is still to decide, green was merged automatically, yellow is what you decided
- Undo and redo, find and replace, and all file sizes and encodings as in text comparisons
- A result with open conflicts can be saved too, with the same conflict markers that Git uses

### Folder merge

- Two versions of a whole folder and the one they started from in one list, with what each side has added, changed or
  deleted, and what will be in the result. Folders, ZIP and 7z archives and folders on servers work together
- What only one side has changed is taken, and texts that both sides have changed in different places are merged line by
  line. Only the rest is left for you
- Take the left, base or right version of a file or of a whole folder. A double click merges a file line by line in a tab
  of its own, or shows what was changed. The colours mean the same as in a merge of one file
- Nothing is written before you have seen what will be copied and deleted. The result can go to a new folder or replace
  one of the versions, files in it that none of the versions knows stay there, and it can be undone for seven days
- Reading the folders again keeps what you have decided, except for files that have been changed meanwhile

Without the base, you decide about every file that differs. The base can also be a snapshot; files are not merged line by
line then, because their old contents are not known. `ICompare.exe --merge left base right result` opens folders too.

### Automatic synchronising

- *Synchronise automatically…* in the *Synchronise* menu of two folders: a nightly backup, an upload every hour, or on
  some days of the week. The folders get a name, and are on the start page with their filters and other options
- It runs without a window, also when ICompare is closed, as long as you are signed in to Windows. If the computer was
  off at that time, it runs later
- The start page shows what was done the last time, starts it at any time, and keeps a log of the last 100 times with
  every file that was copied, replaced or deleted
- If something went wrong, Windows shows a message that leads to the log
- From a script, with the name of the comparison: `ICompare.exe --sync "Nightly backup"`

Nobody is there to look at a preview, so it is more careful than usual. It does nothing at all if a folder cannot be read,
if the side that should be mirrored is empty, or if more files would be deleted or replaced by older ones than you allow.
The old versions are kept for seven days, and *Undo history* takes back what it has done. For servers, it uses the
passwords that you have saved.

### Reports

- Save any comparison as a web page (HTML) or as a PDF, or print it: the printer button at the top right, or `Ctrl+P`
- Only the differences, or everything. Differences are marked with characters too, so they can be seen without colours
- A report says when it was made, what was ignored, and for each file its size, date and fingerprint (SHA-256), so that
  anybody can check later which files were compared
- Both formats are single files that need nothing else. The text of a PDF can be searched and copied

### Explorer and Git

Both are off until you turn them on in the settings (the gear at the top right), and turning them off undoes
the changes. They are set up only for you, so no administrator rights are needed.

- **Explorer:** select two files or folders, right-click and choose *Compare in ICompare*. Or choose
  *Select left side to compare* on one, and then *Compare with …* on another. That also works for a folder and an
  archive. Everything opens as tabs in one window. On Windows 11 the entries are under *Show more options*.
- **Git:** `git difftool` shows one changed file after the other, and `git difftool -d` shows all of them in a
  folder comparison. Git asks before each file; `git difftool -y` skips that.
- **Git conflicts:** after a merge, rebase or pull with conflicts, run `git mergetool`. Decide the conflicts, save, and
  close the window; Git then opens the next file. If you close it without deciding everything, the file stays in
  conflict. Git keeps the file with its markers as `*.orig`, unless you set `mergetool.keepBackup` to `false`.

If you used other tools before, Git goes back to them when you turn this off.

If you move `ICompare.exe`, turn both on again.

### Everywhere

- Tabs, and drag and drop
- Light and dark theme: as in Windows, or whichever you choose in the settings

| Key | Action |
| --- | --- |
| F7 / F8 | Previous / next difference, or conflict that is still to decide |
| Shift+F7 / Shift+F8 | In merges: previous / next change of any kind |
| Alt+Left / Alt+Right | Copy difference, or selected files, to the left / right |
| Alt+Left / Alt+Down / Alt+Right | In merges: take the left / base / right version |
| Enter / Del | In folders: open / delete the selected item |
| Ctrl+L / Ctrl+R | In folders: copy the selected items to the left / right |
| F2 / Ins | In folders: rename / create a folder |
| F6 / Shift+F6 | In folders: pair with / compare to the item that you click next |
| Shift+F5 | In folders: look at the selected items again |
| Left / Right | In folders: close / open a folder |
| Ctrl+S | Save changed files |
| Ctrl+Shift+S | Save the comparison with a name |
| Ctrl+P | Save or print a report |
| Ctrl+Z / Ctrl+Y | Undo / redo |
| Ctrl+X / Ctrl+C / Ctrl+V | Cut, copy, paste (the whole line if nothing is selected) |
| Ctrl+F / Ctrl+H | Find / replace |
| Ctrl+G | Go to a line, or to an offset in binary files |
| Tab | In tables and binary files: go to the other side |
| + / - / 0 / 1 | In pictures: larger, smaller, show all, actual size |
| Shift+Left / Shift+Right | In pictures: move the slider |
| F3 / Shift+F3 | Next / previous match |
| Shift+Tab | Leave the text, for using the app without a mouse |
| F5 | Compare again |
| Ctrl+T / Ctrl+W | New tab / close tab |

From the command line:

```
ICompare.exe left.txt right.txt
ICompare.exe left-folder right-folder
ICompare.exe backup.zip right-folder
ICompare.exe left-folder sftp://name@server/folder
ICompare.exe left-folder s3://bucket/folder
ICompare.exe --contents left-folder right-folder
ICompare.exe --merge left.txt base.txt right.txt result.txt
ICompare.exe --sync "Nightly backup" --preview
ICompare.exe --enable explorer
ICompare.exe --disable git
```

`--contents` reads all files in the folders instead of relying on size and date. `--merge` ends with code 0 if the
result was saved without open conflicts, and with 1 otherwise. `--sync` ends with 0 if everything is up to date, with 1 if
some files could not be copied or deleted, and with 2 if nothing was done; with `--preview` it only lists what it would do.
Windows does not wait for programs that have windows, so write `start /wait ICompare.exe --sync …` at a prompt to see the
result. In batch files that is not needed. `--help` lists all options.

## Roadmap

1. Pages of PDF files as pictures, to see what else has changed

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
| `tools/ICompare.Bench` | Times comparisons of large generated files and folders |
| `tools/test-integration.ps1` | Tests a published app with the real Explorer menu and Git |
| `tools/make-icon.py` | Draws the icon |
| `installer/ICompare.iss` | The installer, for [Inno Setup 6](https://jrsoftware.org/isinfo.php) |
| `tools/build-release.ps1` | Builds the installer and the portable program |
| `tools/test-installer.ps1`, `tools/test-update.ps1` | Install, update and remove the real thing, on a computer that is thrown away |

### Publishing a new version

Publish a release on GitHub with a tag like `v1.2.3`, and write what is new into its description, which users see in
the program. GitHub Actions then runs all tests, builds both files, and adds them to the release after about ten minutes.
Only then is it offered as an update. Afterwards, the version before it is updated for real, as a last check.

Or start the *Release* workflow by hand and type the version there. Then the release appears only if everything worked.

## Licence

[MIT](LICENSE)

ICompare uses these libraries under the MIT licence too: [.NET](https://github.com/dotnet),
[CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) by the .NET Foundation and contributors,
[ExcelDataReader](https://github.com/ExcelDataReader/ExcelDataReader) by the ExcelDataReader developers,
[SharpCompress](https://github.com/adamhathcock/sharpcompress) by Adam Hathcock and contributors,
[Tmds.Ssh](https://github.com/tmds/Tmds.Ssh) by Tom Deseyn, and [Bouncy Castle](https://www.bouncycastle.org) by the
Legion of the Bouncy Castle. PDF files are read with
[PdfPig](https://github.com/UglyToad/PdfPig) by UglyToad and contributors, under the
[Apache licence 2.0](https://www.apache.org/licenses/LICENSE-2.0). [All licences](THIRD-PARTY-NOTICES.txt) come with the program.
